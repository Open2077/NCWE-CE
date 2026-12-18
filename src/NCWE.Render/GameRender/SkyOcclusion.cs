// SPDX-License-Identifier: GPL-3.0-only
// The sky's occlusion in the game render (D2c).
// Studio lights every daylit surface by the whole sky. In a street between tall buildings the game lights it by
// the part of the sky it sees: at 18:30 the City Hall plaza read 0.21 in Studio against the game's 0.19, and the
// auto exposure, settling on it, held the sunlit front at 0.23 against 0.53.
// - SkyMaps orthographic depth maps (one Texture2DArray, SkyMapSize² slices, SkyHalf x 2 metres across, centred on
//   the camera): one from the zenith, the others at SkyElevation degrees, evenly around. Casters: the world's parts
//   at least 2 m across within SkyReach of the centre, solid parts only, through the light cube pass's batching,
//   built once per redraw and kept for its slices.
// - When drawn: in the game render's day view, when the camera leaves the maps' middle half, or, five seconds
//   apart, when the world's prepared groups changed. One slice a frame; each slice's view-projection, direction and
//   centre go to the structured buffer (t116) when it is drawn, so a redraw in progress never mixes two centres
//   within a slice.
// - Shading: SunSky() multiplies its sky term by SkyVisibility(world, n): the slices' comparison taps
//   (t117, sampler s7), each weighted by max(dot(n, d), 0) plus a floor. StudioParams[11].w is 1 while any slice
//   is valid.
// - GPU time: frame_rate sky_gpu_ms (marks SkyBegin, SkyEnd), kept from the last slice drawn.
// Switch: view_settings effects.sky_occlusion (on in the game render).
using System;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using NCWE.Core;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	public static bool SkyOcclusion { get; set; } = true;

	private const int SkyMaps = 8;

	private const int SkyMapSize = 1024;

	private const float SkyHalf = 80f;

	private const float SkyBack = 400f;

	private const float SkyReach = 120f;

	private const float SkyElevation = 40f;

	[StructLayout(LayoutKind.Sequential)]
	private struct SkyMapGpu
	{
		public Matrix4x4 ViewProjection;

		public Vector4 Direction;

		// xyz: the slice's centre (absolute view space); w: 1 once drawn.
		public Vector4 Centre;
	}

	private readonly SkyMapGpu[] _skyMaps = new SkyMapGpu[SkyMaps];

	private ID3D11Texture2D? _skyTexture;

	private ID3D11DepthStencilView[]? _skyTargets;

	private ID3D11ShaderResourceView? _skyView;

	private ID3D11Buffer? _skyBuffer;

	private ID3D11ShaderResourceView? _skyBufferView;

	private (ShadowPart[] Parts, int[] Slots)[] _skyBatches = Array.Empty<(ShadowPart[], int[])>();

	private Vector3 _skyCentre;

	private Vector3 _skyLastEye;

	private int _skyNext = -1;

	private long _skyStarted;

	private int _skyWorld = -1;

	private bool _skyValid;

	private bool _skyBroken;

	public static int SkySlicesDrawn { get; private set; }

	public static int SkyCasters { get; private set; }

	private bool SkyActive => SkyOcclusion && DayLights && Hour.HasValue && !_skyBroken;

	private bool SkyDue(Vector3 eye)
	{
		if (!SkyActive || _skyNext >= 0)
		{
			return false;
		}
		Vector3 offset = eye - _skyCentre;
		return !_skyValid
			|| MathF.Max(MathF.Abs(offset.X), MathF.Max(MathF.Abs(offset.Y), MathF.Abs(offset.Z))) > SkyHalf * 0.5f
			|| (_skyWorld != WorldStamp && Environment.TickCount64 - _skyStarted > 5000);
	}

	// For the still-frame gate (StillFrames.cs): a slice to draw.
	private bool SkyWork() => SkyActive && (_skyNext >= 0 || SkyDue(_skyLastEye));

	// The slices' directions in view space (Y up): the zenith, then evenly around at SkyElevation.
	private static Vector3 SkyDirection(int slice)
	{
		if (slice == 0)
		{
			return Vector3.UnitY;
		}
		float azimuth = (slice - 1) * 2f * MathF.PI / (SkyMaps - 1), elevation = SkyElevation * MathF.PI / 180f;
		return new Vector3(MathF.Cos(elevation) * MathF.Cos(azimuth), MathF.Sin(elevation), MathF.Cos(elevation) * MathF.Sin(azimuth));
	}

	// StudioParams[11] (StudioParams.cs).
	private Vector4 SkyParams() => new(0f, 0f, 0f, SkyActive && _skyValid ? 1f : 0f);

	// Called after the sun's map: starts a redraw when due, then draws one slice a frame.
	private void DrawSkySlice(CameraFrame frame)
	{
		Vector3 eye = frame.Origin;
		_skyLastEye = eye;
		if (!SkyActive)
		{
			return;
		}
		try
		{
			if (SkyDue(eye))
			{
				long started = System.Diagnostics.Stopwatch.GetTimestamp();
				_skyCentre = eye;
				_skyStarted = Environment.TickCount64;
				_skyWorld = WorldStamp;
				_skyBatches = _worldGroups
					.Where(g => g.Items.Length > 0 && !g.Released && g.Mesh != 0L && Meets(g.Bounds, eye, SkyReach))
					.SelectMany(g => g.Items)
					.Where(p => p.Slot >= 0 && !p.Source.Proxy && Meets(p.Bounds, eye, SkyReach) && _worldLods.ContainsKey(p.Source.MeshHash)
						&& MathF.Max(p.Bounds.Extents.X, MathF.Max(p.Bounds.Extents.Y, p.Bounds.Extents.Z)) >= 1f)
					.GroupBy(p => (Mesh: p.Source.MeshHash, Lod: SkyLod(_worldLods[p.Source.MeshHash]), Appearance: p.Source.Appearance))
					.Where(g => _lodParts.ContainsKey((g.Key.Mesh, g.Key.Lod)))
					.Select(g => (Parts: ShadowParts(g.Key.Mesh, _lodParts[(g.Key.Mesh, g.Key.Lod)], g.Key.Appearance), Slots: g.Select(p => p.Slot).ToArray()))
					.ToArray();
				SkyCasters = _skyBatches.Sum(b => b.Slots.Length);
				_skyNext = 0;
				double ms = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
				if (ms > 20)
				{
					StudioLog.Debug("sky-occlusion", $"sky casters built in {ms:F1} ms of CPU: {SkyCasters} instances");
				}
			}
			if (_skyNext < 0)
			{
				return;
			}
			EnsureShadowPipeline();
			EnsureSkyTargets();
			Mark(GpuMark.SkyBegin);
			DrawSkyMap(_skyNext);
			Mark(GpuMark.SkyEnd);
			SkySlicesDrawn++;
			_skyNext++;
			if (_skyNext >= SkyMaps)
			{
				_skyNext = -1;
				_skyValid = true;
			}
			Touch();
		}
		catch (Exception ex)
		{
			_skyBroken = true;
			_skyValid = false;
			_skyNext = -1;
			StudioLog.Error("sky-occlusion", "sky occlusion map not drawn: sky occlusion off until Studio restarts", ex);
		}
		finally
		{
			Context.OMSetRenderTargets(_sceneView, _depthView);
			Context.RSSetViewport(0f, 0f, SceneWidth, SceneHeight);
			Context.RSSetState(_rasterizer);
			Context.OMSetDepthStencilState(_depthState);
			Context.PSSetShaderResource(121u, _shadowView);
			Context.PSSetSampler(7u, _shadowSampler);
			Context.PSSetShaderResource(125u, _gradeView);
			Context.PSSetSampler(6u, _gradeSampler);
			Context.PSSetShaderResource(118u, _sunView);
			Context.PSSetShaderResource(117u, _skyView);
			Context.PSSetShaderResource(116u, _skyBufferView);
		}
	}

	private void EnsureSkyTargets()
	{
		if (_skyTexture != null)
		{
			return;
		}
		_skyTexture = Device.CreateTexture2D(new Texture2DDescription
		{
			Width = SkyMapSize,
			Height = SkyMapSize,
			MipLevels = 1u,
			ArraySize = SkyMaps,
			Format = Format.R32_Typeless,
			SampleDescription = new SampleDescription(1u, 0u),
			Usage = ResourceUsage.Default,
			BindFlags = BindFlags.DepthStencil | BindFlags.ShaderResource,
		});
		_skyTargets = Enumerable.Range(0, SkyMaps).Select(i => Device.CreateDepthStencilView(_skyTexture, new DepthStencilViewDescription
		{
			Format = Format.D32_Float,
			ViewDimension = DepthStencilViewDimension.Texture2DArray,
			Texture2DArray = new Texture2DArrayDepthStencilView { MipSlice = 0u, FirstArraySlice = (uint)i, ArraySize = 1u },
		})).ToArray();
		_skyView = Device.CreateShaderResourceView(_skyTexture, new ShaderResourceViewDescription
		{
			Format = Format.R32_Float,
			ViewDimension = Vortice.Direct3D.ShaderResourceViewDimension.Texture2DArray,
			Texture2DArray = new Texture2DArrayShaderResourceView { MostDetailedMip = 0u, MipLevels = 1u, FirstArraySlice = 0u, ArraySize = SkyMaps },
		});
		int stride = Marshal.SizeOf<SkyMapGpu>();
		_skyBuffer = Device.CreateBuffer((uint)(stride * SkyMaps), BindFlags.ShaderResource, ResourceUsage.Default, CpuAccessFlags.None, ResourceOptionFlags.BufferStructured, (uint)stride);
		_skyBufferView = Device.CreateShaderResourceView(_skyBuffer);
		StudioLog.Info("sky-occlusion", $"sky occlusion maps ready: {SkyMaps} x {SkyMapSize} px, {SkyHalf * 2f:F0} m across");
	}

	private void DrawSkyMap(int slice)
	{
		var batches = _skyBatches;
		int total = batches.Sum(b => b.Slots.Length);
		if (total > _shadowSlotCapacity)
		{
			_shadowSlotStream?.Dispose();
			_shadowSlotCapacity = Math.Max(4096, total * 3 / 2);
			_shadowSlotStream = Device.CreateBuffer((uint)(_shadowSlotCapacity * 4), BindFlags.VertexBuffer, ResourceUsage.Dynamic, CpuAccessFlags.Write);
		}
		int[] starts = new int[batches.Length];
		if (total > 0)
		{
			MappedSubresource mapped = Context.Map(_shadowSlotStream!, 0u, MapMode.WriteDiscard);
			try
			{
				int at = 0;
				for (int i = 0; i < batches.Length; i++)
				{
					starts[i] = at;
					Marshal.Copy(batches[i].Slots, 0, mapped.DataPointer + at * 4, batches[i].Slots.Length);
					at += batches[i].Slots.Length;
				}
			}
			finally
			{
				Context.Unmap(_shadowSlotStream!, 0u);
			}
		}
		var solid = batches.SelectMany((b, i) => b.Parts.Where(s => !s.Skip && s.Base == null).Select(s => (Part: s, Batch: i))).ToArray();
		Vector3 direction = SkyDirection(slice);
		Vector3 up = MathF.Abs(direction.Y) > 0.99f ? Vector3.UnitZ : Vector3.UnitY;
		Matrix4x4 viewProjection = Matrix4x4.CreateLookAtLeftHanded(direction * SkyBack, Vector3.Zero, up)
			* Matrix4x4.CreateOrthographicLeftHanded(SkyHalf * 2f, SkyHalf * 2f, 0.1f, SkyBack * 2f);
		Context.IASetPrimitiveTopology(Vortice.Direct3D.PrimitiveTopology.TriangleList);
		Context.PSSetShaderResource(117u, null!);
		Context.VSSetShaderResource(0u, _instanceStaticView);
		Context.VSSetConstantBuffer(0u, _shadowConstants);
		Context.RSSetState(_shadowRaster);
		Context.OMSetDepthStencilState(_shadowDepth);
		Context.RSSetViewport(0f, 0f, SkyMapSize, SkyMapSize);
		Context.OMSetRenderTargets((ID3D11RenderTargetView?)null, _skyTargets![slice]);
		Context.ClearDepthStencilView(_skyTargets[slice], DepthStencilClearFlags.Depth, 1f, 0);
		if (total > 0)
		{
			Context.IASetVertexBuffer(1u, _shadowSlotStream!, 4u);
		}
		var constants = new ShadowFrameGpu { ViewProjection = viewProjection, Origin = new Vector4(_skyCentre, 0f) };
		Context.UpdateSubresource(in constants, _shadowConstants!);
		Context.IASetInputLayout(_instanceLayout);
		Context.VSSetShader(_shadowVs);
		Context.PSSetShader(null);
		Array.ForEach(solid, d => DrawShadowPart(d.Part.Part, batches[d.Batch].Slots.Length, starts[d.Batch]));
		_skyMaps[slice] = new SkyMapGpu { ViewProjection = viewProjection, Direction = new Vector4(direction, 0f), Centre = new Vector4(_skyCentre, 1f) };
		Context.UpdateSubresource(_skyMaps, _skyBuffer!);
	}
}
