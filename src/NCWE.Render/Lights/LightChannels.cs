// SPDX-License-Identifier: GPL-3.0-only
// Lights light only what shares their channel.
// In the game a light carries a rendLightChannel mask, and the space of an interior is put in a
// channel by a light channel volume (InteriorFeed.cs); what no volume holds is in
// LC_ChannelWorld (256). A light lights a surface when their channels meet (inferred from the
// node fields; the engine code is not readable). The preview's lights carry no channel, so each
// takes the channels of the volumes it stands in (256 when none): a lamp of a room lights that
// room, not the street through its wall, and the reverse.
// Each frame of the lights-only view, UploadPreviewLights first calls
// UploadChannelVolumes: the nearest MaximumChannelVolumes volumes go to t120, each as the inverse
// of its node's box matrix (camera-relative view space to node space), its outline's rectangle,
// its height range and channels; their count rides in LightInfo.w. The light loops of NightLight
// and of the material shading skip a light whose channels miss the pixel's (
// SHADER_EDITS). The fog's scattering does not test channels yet.
// Only the volumes that meet the camera's view go to the GPU: a pixel can lie in a
// volume only if that volume meets the view, so the result is the same, and each pixel tests a
// handful instead of up to 64 (6.4 of 22.5 ms in the Arasaka jungle). A light's own channels
// (LightChannelAt) still come from every near volume, seen or not. A per-cell list was tried
// first: its indirect loop made the material shader slower (37.7 ms against 12.3 at the city hall).
// A volume whose outline is not its rectangle (the 2.x outlines read from the buffer, InteriorFeed.cs) also
// sends its points to t119 (Poly = first point, count): a pixel inside the rectangle is then tested against the
// polygon (even-odd), so the street in front of an L-shaped lobby stays in the world channel.
// Switch: view_settings effects.light_channels (default on).
using System;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using NCWE.Core;
using Vortice.Direct3D11;

namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	public static bool LightChannels { get; set; }

	// NCWE_CHANNEL_DEBUG=1: the lights-only view paints each pixel by its channels
	// (red: the world channel, no volume; green: inside a light channel volume).
	public static bool ChannelDebug { get; set; } = Environment.GetEnvironmentVariable("NCWE_CHANNEL_DEBUG") == "1";

	private const int MaximumChannelVolumes = 64;

	private const uint WorldChannel = 256;

	// Outline points sent per volume; a longer outline is tested by its rectangle alone.
	private const int MaximumPolygonPoints = 64;

	[StructLayout(LayoutKind.Sequential)]
	private struct ChannelGpu
	{
		public Vector4 I0, I1, I2, Rect, Height, Poly;
	}

	private readonly ChannelGpu[] _channelScratch = new ChannelGpu[MaximumChannelVolumes];

	// The volumes that meet the view this frame: what the GPU gets.
	private readonly ChannelGpu[] _channelSeen = new ChannelGpu[MaximumChannelVolumes];

	// The outlines of the volumes uploaded this frame (node space), for LightChannelAt.
	private readonly Vector2[]?[] _channelOutlines = new Vector2[]?[MaximumChannelVolumes];

	private readonly Vector2[] _channelPoints = new Vector2[MaximumChannelVolumes * MaximumPolygonPoints];

	private ID3D11Buffer? _channelPointBuffer;

	private ID3D11ShaderResourceView? _channelPointView;

	private int _channelSeenCount;

	public static int ChannelVolumesSeen { get; private set; }

	private ID3D11Buffer? _channelBuffer;

	private ID3D11ShaderResourceView? _channelView;

	private bool _channelBroken;

	private long _channelLogged;

	// The volumes uploaded this frame, for LightChannelAt (camera-relative).
	private int _channelCount;

	// The shader's count (LightInfo.w): the volumes that meet the view.
	public int ChannelVolumeCount => _channelSeenCount;

	private void UploadChannelVolumes(CameraFrame frame)
	{
		_channelCount = 0;
		_channelSeenCount = 0;
		if (!LightChannels || _channelBroken)
		{
			return;
		}
		try
		{
			InteriorState.ChannelVolume[] volumes = InteriorState.NearVolumes;
			int count = Math.Min(volumes.Length, MaximumChannelVolumes);
			if (count == 0)
			{
				return;
			}
			Matrix4x4 viewProjection = frame.View * frame.Projection;
			int seen = 0, points = 0;
			for (int i = 0; i < count; i++)
			{
				_channelScratch[i] = ToGpu(volumes[i], frame.Origin);
				_channelOutlines[i] = IsRectangle(volumes[i].Outline, volumes[i].Rect) ? null : volumes[i].Outline;
				if (MeetsView(volumes[i], frame.Origin, viewProjection))
				{
					ChannelGpu gpu = _channelScratch[i];
					if (_channelOutlines[i] is { Length: <= MaximumPolygonPoints } outline)
					{
						outline.CopyTo(_channelPoints, points);
						gpu.Poly = new Vector4(points, outline.Length, 0f, 0f);
						points += outline.Length;
					}
					_channelSeen[seen++] = gpu;
				}
			}
			if (_channelBuffer == null)
			{
				int stride = Marshal.SizeOf<ChannelGpu>();
				_channelBuffer = Device.CreateBuffer(new BufferDescription((uint)(MaximumChannelVolumes * stride), BindFlags.ShaderResource, ResourceUsage.Dynamic, CpuAccessFlags.Write, ResourceOptionFlags.BufferStructured, (uint)stride));
				_channelView = Device.CreateShaderResourceView(_channelBuffer);
				_channelPointBuffer = Device.CreateBuffer(new BufferDescription((uint)(_channelPoints.Length * 8), BindFlags.ShaderResource, ResourceUsage.Dynamic, CpuAccessFlags.Write, ResourceOptionFlags.BufferStructured, 8u));
				_channelPointView = Device.CreateShaderResourceView(_channelPointBuffer);
			}
			if (points > 0)
			{
				MapCopy(_channelPointBuffer!, MemoryMarshal.AsBytes(_channelPoints.AsSpan(0, points)));
			}
			MappedSubresource mapped = Context.Map(_channelBuffer, 0u, MapMode.WriteDiscard);
			try
			{
				unsafe
				{
					fixed (ChannelGpu* source = _channelSeen)
					{
						Buffer.MemoryCopy(source, (void*)mapped.DataPointer, (long)MaximumChannelVolumes * sizeof(ChannelGpu), (long)seen * sizeof(ChannelGpu));
					}
				}
			}
			finally
			{
				Context.Unmap(_channelBuffer, 0u);
			}
			Context.PSSetShaderResource(120u, _channelView);
			Context.PSSetShaderResource(119u, _channelPointView);
			_channelCount = count;
			_channelSeenCount = seen;
			ChannelVolumesSeen = seen;
			if (count != _channelLogged)
			{
				_channelLogged = count;
				StudioLog.Debug("channels", $"{count} light channel volume(s) in use; the camera point is in channels {LightChannelAt(Vector3.Zero)}; {LightNodeState.Known} game light channel(s) known");
			}
		}
		catch (Exception ex)
		{
			_channelBroken = true;
			StudioLog.Error("channels", "light channel volumes not uploaded: channels off until Studio restarts", ex);
		}
	}

	// The volume's box (node space: rect x and y, bottom to bottom + height) meets the view: not all
	// eight corners beyond one clip plane. Conservative: a box that misses the view may pass, never
	// the reverse.
	private static bool MeetsView(in InteriorState.ChannelVolume v, Vector3 origin, Matrix4x4 viewProjection)
	{
		if (!Matrix4x4.Invert(v.InverseBoxView, out Matrix4x4 box))
		{
			return true;
		}
		Matrix4x4 toClip = box * Matrix4x4.CreateTranslation(-origin) * viewProjection;
		int left = 0, right = 0, below = 0, above = 0, near = 0, far = 0;
		for (int k = 0; k < 8; k++)
		{
			Vector3 corner = new((k & 1) == 0 ? v.Rect.X : v.Rect.Y, (k & 2) == 0 ? v.Rect.Z : v.Rect.W, (k & 4) == 0 ? v.Bottom : v.Bottom + v.Height);
			Vector4 c = Vector4.Transform(new Vector4(corner, 1f), toClip);
			left += c.X < -c.W ? 1 : 0;
			right += c.X > c.W ? 1 : 0;
			below += c.Y < -c.W ? 1 : 0;
			above += c.Y > c.W ? 1 : 0;
			near += c.Z < 0f ? 1 : 0;
			far += c.Z > c.W ? 1 : 0;
		}
		return left < 8 && right < 8 && below < 8 && above < 8 && near < 8 && far < 8;
	}

	// node space = (p + origin) * inverse(BoxViewMatrix): the rows of that matrix as dot products.
	private static ChannelGpu ToGpu(InteriorState.ChannelVolume v, Vector3 origin)
	{
		Matrix4x4 m = Matrix4x4.CreateTranslation(origin) * v.InverseBoxView;
		return new ChannelGpu
		{
			I0 = new Vector4(m.M11, m.M21, m.M31, m.M41),
			I1 = new Vector4(m.M12, m.M22, m.M32, m.M42),
			I2 = new Vector4(m.M13, m.M23, m.M33, m.M43),
			Rect = v.Rect,
			Height = new Vector4(v.Bottom, v.Bottom + v.Height, v.Channels, 0f),
		};
	}

	// A preview light's channels: its game node's mask when one matches its position
	// (LightNodeFeed), else those of the volumes it stands in. absolute: view space.
	private float LightChannelFor(Vector3 absolute, Vector3 origin)
	{
		// Channels off: every light lights every surface (0 reads as the world channel, as a pixel does).
		if (!LightChannels)
		{
			return 0f;
		}
		return LightNodeState.ChannelAtView(absolute) is uint mask ? mask : LightChannelAt(absolute - origin);
	}

	// How much a light lights the fog: its node's scaleVolFog / 100 (0 for about two thirds of the
	// lights read around the Arasaka jungle, 100 for the rest), 1 when no node matches. absolute: view space.
	private static float LightFogScaleFor(Vector3 absolute)
	{
		return LightNodeState.AtView(absolute) is { } node ? node.ScaleVolFog / 100f : 1f;
	}

	// The channels a light takes from the volumes it stands in, 256 when none (camera-relative).
	private float LightChannelAt(Vector3 position)
	{
		uint mask = (uint)Enumerable.Range(0, _channelCount)
			.Where(i => Inside(_channelScratch[i], _channelOutlines[i], position))
			.Aggregate(0u, (all, i) => all | (uint)_channelScratch[i].Height.Z);
		return mask == 0 ? WorldChannel : mask;
	}

	private static bool Inside(ChannelGpu v, Vector2[]? outline, Vector3 p)
	{
		float x = Vector3.Dot(p, new Vector3(v.I0.X, v.I0.Y, v.I0.Z)) + v.I0.W;
		float y = Vector3.Dot(p, new Vector3(v.I1.X, v.I1.Y, v.I1.Z)) + v.I1.W;
		float z = Vector3.Dot(p, new Vector3(v.I2.X, v.I2.Y, v.I2.Z)) + v.I2.W;
		return x >= v.Rect.X && x <= v.Rect.Y && y >= v.Rect.Z && y <= v.Rect.W && z >= v.Height.X && z <= v.Height.Y
			&& (outline == null || InPolygon(outline, new Vector2(x, y)));
	}

	// Even-odd rule over the outline's edges (node space), as the shader's ChannelPolygon.
	private static bool InPolygon(Vector2[] outline, Vector2 p)
	{
		bool inside = false;
		for (int i = 0, j = outline.Length - 1; i < outline.Length; j = i++)
		{
			Vector2 a = outline[i], b = outline[j];
			if ((a.Y > p.Y) != (b.Y > p.Y) && p.X < (b.X - a.X) * (p.Y - a.Y) / (b.Y - a.Y) + a.X)
			{
				inside = !inside;
			}
		}
		return inside;
	}

	// An outline that is exactly its rectangle's four corners needs no polygon test.
	private static bool IsRectangle(Vector2[] outline, Vector4 rect)
	{
		return outline.Length == 4 && outline.All(q => (q.X == rect.X || q.X == rect.Y) && (q.Y == rect.Z || q.Y == rect.W));
	}
}
