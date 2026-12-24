// SPDX-License-Identifier: GPL-3.0-only
// Inside a game interior, the preview drops the sun and sky.
// The game marks the space of an interior with light channel volumes (worldLightChannelVolumeNode, a
// worldAreaShapeNode: an outline of points and a height, placed by its node transform, plus
// `channels`, a rendLightChannel mask). Lights, fog volumes and probes carry channels too; the
// sun is assumed to light the LC_ChannelWorld channel (256) only (inferred from the enum: the
// engine code is not readable). Read around the Arasaka jungle: one volume of about
// 102 x 76 x 31 m covers the room (view_settings check_scan, NodeScan.cs).
// InteriorFeed reads the volumes of the resident sectors near the camera once (on FogFeed's read
// chain: the archive index is read by one thread at a time), and five times a second tests whether
// the camera stands inside one whose channels lack LC_ChannelWorld. Inside, with AutoInterior on,
// D3DRenderer.LightsOnly is true: the world view is lit by its own lights only, day or night.
// The outline: game 2.x sectors keep a volume's real outline in AreaShapeOutline.buffer (a uint32 count, count points
// of four floats x, y, z, 1 in node space, then the height), and leave `points` at a unit square of height 2 with a
// node scale of 1. Read at the Arasaka Tower: the lobby's volume `lightchannel_main_lobby` (LC_Channel4,
// node at (-1445.3, 221.8, 16.3)) is a 13-point outline of about 80 x 47 m and 89.8 m high in its buffer; read from
// `points` it was a 2 m box, so the lobby read as outside while its 145 lights carry LC_Channel4. A volume whose
// buffer does not parse keeps `points` (the Arasaka jungle's volumes: unit boxes scaled by their node).
// worldLightChannelShapeNode (a GeometryShape: vertices in node space, scaled by its node) is read too, as the box
// of its vertices.
// Key: view_settings effects.auto_interior (default on); the reply gives "interior": inside/outside.
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using NCWE.Core;
using WolvenKit.RED4.Archive.CR2W;
using WolvenKit.RED4.Types;
using Vector3 = System.Numerics.Vector3;
using Quaternion = System.Numerics.Quaternion;
using Vector2 = System.Numerics.Vector2;
using Vector4 = System.Numerics.Vector4;
using NCWE.Render;
using NCWE.Formats;

namespace NCWE.Studio;

public static class InteriorFeed
{
	private const string Part = "interior";

	private const string NodeType = "worldLightChannelVolumeNode";

	private const string ShapeNodeType = "worldLightChannelShapeNode";

	// rendLightChannel.LC_ChannelWorld.
	private const ulong WorldChannel = 256;

	// Volumes are read for sectors whose volume centre lies within this distance of the camera.
	private const float ReadReach = 400f;

	private readonly record struct Placement(int Node, Matrix4x4 Inverse, Matrix4x4 InverseBoxView, Vector3 Centre, float Reach, string Id, PlacementTransform Transform);

	// What decided the last inside or outside: a GI space, a light channel volume, or nothing (GameVolumes.cs reply).
	public static string Source { get; private set; } = "";

	// What a volume's node holds: the outline in node space, its height and channels.
	public sealed record Volume(Vector2[] Outline, float Bottom, float Height, ulong Channels);

	private static readonly ConditionalWeakTable<SectorSnapshot, Placement[]> Placements = new();

	private static readonly ConcurrentDictionary<(ulong Sector, int Node), Volume> Volumes = new();

	private static readonly ConcurrentDictionary<ulong, bool> Requested = new();

	// Volumes read so far (FogFeed.Update skips a pass when nothing changed).
	public static int KnownVolumes => Volumes.Count;

	// A volume's reading when done (GameVolumes.cs).
	internal static Volume? TryVolume(ulong sector, int node) => Volumes.TryGetValue((sector, node), out Volume? v) ? v : null;

	private static bool _inside;

	// The last test done off the UI thread, waiting to be applied by the next Update.
	internal sealed record Result(InteriorState.ChannelVolume[] Near, bool Inside, string Holder);

	internal static Result? _result;

	// The last result handed to the UI thread; only the test thread (one at a time) touches it.
	private static Result? _published;

	internal static int _testing;

	// A pass came while a test was running: the state it saw is tested again when this one ends.
	internal static int _dropped;

	// Called by FogFeed.Update (5 times a second, UI thread). The test below takes up to 87 ms in
	// the jungle, so the UI thread only applies the
	// last result and copies the resident list; one test at a time runs on the thread pool, and its
	// result is applied one pass (200 ms) later.
	internal static void Update(EditorDocument document, object? index, Vector3 eye)
	{
		try
		{
			if (Interlocked.Exchange(ref _result, null) is { } done)
			{
				Apply(done);
			}
			if (Interlocked.CompareExchange(ref _testing, 1, 0) != 0)
			{
				Volatile.Write(ref _dropped, 1);
				return;
			}
			SectorSnapshot[] resident = document.ResidentSectors.Values.ToArray();
			var edits = document.Project.Changes.Modified;
			System.Threading.Tasks.Task.Run(() =>
			{
				try
				{
					GiVolumeFeed.Update(resident, edits, index, eye);
					// Published only when it differs from the last one: a new version forces a full pass.
					Result test = Test(resident, edits, index, eye);
					if (_published == null || test.Inside != _published.Inside || test.Holder != _published.Holder || !test.Near.AsSpan().SequenceEqual(_published.Near))
					{
						_published = test;
						Volatile.Write(ref _result, test);
						FogFeed.FeedChanged();
					}
				}
				catch (Exception ex)
				{
					StudioLog.Error(Part, "interior test failed", ex);
				}
				finally
				{
					Volatile.Write(ref _testing, 0);
					if (Interlocked.Exchange(ref _dropped, 0) == 1)
					{
						FogFeed.FeedChanged();
					}
				}
			});
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "interior test failed", ex);
		}
	}

	private static Result Test(SectorSnapshot[] resident, System.Collections.Immutable.ImmutableDictionary<string, PlacementEdit> edits, object? index, Vector3 eye)
	{
		// A volume the project moved, turned or scaled is tested where it now stands; a deleted one is skipped.
		var near = resident
			.Where(SectorIndex.Ready)
			.SelectMany(sector => PlacementsOf(sector).Select(p => (sector.Resource, p: Edited(p, edits))).Where(e => e.p != null).Select(e => (e.Resource, p: e.p!.Value)))
			.Where(e => Vector3.Distance(e.p.Centre, eye) <= ReadReach + e.p.Reach)
			.ToArray();
		Array.ForEach(near.Where(e => !Volumes.ContainsKey((e.Resource.Hash, e.p.Node))).Select(e => e.Resource).DistinctBy(r => r.Hash).ToArray(),
			sector => Load(index, sector));
		InteriorState.ChannelVolume[] volumes = near
			.Select(e => (e.p, found: Volumes.TryGetValue((e.Resource.Hash, e.p.Node), out Volume? v) ? v : null))
			.Where(e => e.found != null && e.found.Outline.Length >= 3)
			.OrderBy(e => Vector3.Distance(e.p.Centre, eye))
			.Select(e => new InteriorState.ChannelVolume(e.p.InverseBoxView,
				new Vector4(e.found!.Outline.Min(q => q.X), e.found.Outline.Max(q => q.X), e.found.Outline.Min(q => q.Y), e.found.Outline.Max(q => q.Y)),
				e.found.Bottom, e.found.Height, e.found.Channels, e.found.Outline))
			.ToArray();
		// A GI space holding the camera decides by its interior flag, as in the game; the light channel guess applies
		// only where none holds it (GameVolumes.cs GiAt).
		if (GameVolumes.GiAt(resident, edits, index, eye) is { } gi)
		{
			return new Result(volumes, gi.Interior, "GI space " + gi.Holder);
		}
		var holder = near.FirstOrDefault(e => Volumes.TryGetValue((e.Resource.Hash, e.p.Node), out Volume? v)
			&& (v.Channels & WorldChannel) == 0 && Contains(v, Vector3.Transform(eye, e.p.Inverse)));
		return new Result(volumes, holder.Resource is not null,
			holder.Resource is null ? "" : $"light channel volume {holder.Resource.Path}#{holder.p.Node} (channels {Volumes[(holder.Resource.Hash, holder.p.Node)].Channels})");
	}

	// The placement where the project's edit puts it, null when the project deleted it.
	private static Placement? Edited(Placement p, System.Collections.Immutable.ImmutableDictionary<string, PlacementEdit> edits)
	{
		if (!edits.ContainsKey(p.Id))
		{
			return p;
		}
		if (GameVolumeEdit.Effective(edits, p.Id, p.Transform) is not { } t)
		{
			return null;
		}
		Matrix4x4.Invert(t.GameMatrix, out Matrix4x4 inverse);
		Matrix4x4.Invert(t.BoxViewMatrix, out Matrix4x4 inverseBoxView);
		return p with { Inverse = inverse, InverseBoxView = inverseBoxView, Centre = t.Position, Reach = t.Scale.Length(), Transform = t };
	}

	// UI thread: publish a finished test.
	private static void Apply(Result done)
	{
		InteriorState.NearVolumes = done.Near;
		Source = done.Holder;
		if (done.Inside != _inside)
		{
			_inside = done.Inside;
			StudioLog.Debug(Part, done.Inside
				? $"camera inside: {done.Holder}: world light {(D3DRenderer.AutoInterior ? "off" : "kept, auto interior off")}"
				: "camera outside every interior volume: world light back");
		}
		if (D3DRenderer.Interior != done.Inside)
		{
			D3DRenderer.Touch();
		}
		D3DRenderer.Interior = done.Inside;
	}

	// For the indexing worker (SectorIndex.cs).
	internal static void IndexSector(SectorSnapshot sector) => PlacementsOf(sector);

	private static Placement[] PlacementsOf(SectorSnapshot sector)
	{
		return Placements.GetValue(sector, s => s.Placements
			.Where(p => p.Source.NodeType == NodeType || p.Source.NodeType == ShapeNodeType)
			.Select(p =>
			{
				Matrix4x4.Invert(p.Transform.GameMatrix, out Matrix4x4 inverse);
				Matrix4x4.Invert(p.Transform.BoxViewMatrix, out Matrix4x4 inverseBoxView);
				return new Placement(p.Source.NodeIndex, inverse, inverseBoxView, p.Transform.Position, p.Transform.Scale.Length(), p.Id, p.Transform);
			})
			.ToArray());
	}

	// local: the camera in the node's space. Inside: above the bottom, below bottom + height, and in
	// the outline (even-odd rule over its edges).
	private static bool Contains(Volume v, Vector3 local)
	{
		if (v.Outline.Length < 3 || local.Z < v.Bottom || local.Z > v.Bottom + v.Height)
		{
			return false;
		}
		Vector2 p = new Vector2(local.X, local.Y);
		return v.Outline.Select((a, i) => (a, b: v.Outline[(i + 1) % v.Outline.Length]))
			.Count(e => (e.a.Y > p.Y) != (e.b.Y > p.Y) && p.X < (e.b.X - e.a.X) * (p.Y - e.a.Y) / (e.b.Y - e.a.Y) + e.a.X) % 2 == 1;
	}

	private static void Load(object? index, ResourceIdentity sector)
	{
		if (index == null || !Requested.TryAdd(sector.Hash, true))
		{
			return;
		}
		FogFeed.QueueRead(() =>
		{
			if (((GameArchiveIndex)index).ReadBytes(sector.Path) is not byte[] bytes)
			{
				StudioLog.Warn(Part, $"{sector.Path}: not in the archives");
				return;
			}
			using var input = new System.IO.MemoryStream(bytes);
			using var reader = new WolvenKit.RED4.Archive.IO.CR2WReader(input);
			reader.ParsingError += SectorReading.Tolerate;
			if (reader.ReadFile(out CR2WFile? file) != WolvenKit.RED4.Archive.IO.EFileReadErrorCodes.NoError || file?.RootChunk is not worldStreamingSector streaming)
			{
				StudioLog.Warn(Part, $"{sector.Path}: not readable as a streaming sector");
				return;
			}
			var read2 = streaming.Nodes
				.Select((handle, i) => (i, volume: handle.Chunk switch
				{
					worldLightChannelVolumeNode v => ToVolume(v),
					worldLightChannelShapeNode s => ToVolume(s),
					_ => null,
				}))
				.Where(e => e.volume != null)
				.Select(e => (e.i, volume: e.volume!))
				.ToArray();
			Array.ForEach(read2, e => Volumes[(sector.Hash, e.i)] = e.volume);
			// The same parse gives the GI spaces and environment areas of the volumes layer.
			GameVolumes.Harvest(sector.Hash, streaming);
			StudioLog.Debug(Part, $"{sector.Path}: {read2.Length} light channel volume(s) read: "
				+ string.Join("; ", read2.Take(6).Select(e => $"#{e.i} channels {e.volume.Channels} ({(Enums.rendLightChannel)e.volume.Channels}), {e.volume.Outline.Length} points, bottom {e.volume.Bottom:G3}, height {e.volume.Height:G3}, x {e.volume.Outline.Min(p => p.X):G3}..{e.volume.Outline.Max(p => p.X):G3}, y {e.volume.Outline.Min(p => p.Y):G3}..{e.volume.Outline.Max(p => p.Y):G3}")));
		}, $"{sector.Path}: light channel volumes not read");
	}

	private static Volume ToVolume(worldLightChannelVolumeNode node)
	{
		Enums.rendLightChannel channels = node.Channels;
		AreaShapeOutline? outline = node.Outline?.Chunk;
		Vector2[] points = outline?.Points?.Select(p => new Vector2(p.X, p.Y)).ToArray() ?? Array.Empty<Vector2>();
		float bottom = outline?.Points is { Count: > 0 } all ? all.Min(p => (float)p.Z) : 0f;
		float height = outline != null ? (float)outline.Height : 0f;
		if (BufferOutline(outline) is { } fromBuffer)
		{
			(points, bottom, height) = fromBuffer;
		}
		if (points.Length == 0)
		{
			StudioLog.Warn(Part, $"a light channel volume has no outline points (outline buffer {(outline?.Buffer != null ? "present" : "absent")}): not used");
		}
		return new Volume(points.Length > 0 ? points : new[] { Vector2.Zero, Vector2.Zero }, bottom, height, Convert.ToUInt64(channels));
	}

	// The outline kept in the buffer: uint32 count, count x (x, y, z, w) floats, then the height. Null when the
	// buffer is absent or its size does not match that layout.
	private static (Vector2[] Points, float Bottom, float Height)? BufferOutline(AreaShapeOutline? outline)
	{
		try
		{
			if (outline?.Buffer is not { } buffer)
			{
				return null;
			}
			byte[] bytes = (byte[])buffer;
			if (bytes.Length < 8)
			{
				return null;
			}
			int count = BitConverter.ToInt32(bytes, 0);
			if (count < 3 || bytes.Length != 4 + count * 16 + 4)
			{
				return null;
			}
			Vector2[] points = Enumerable.Range(0, count).Select(i => new Vector2(BitConverter.ToSingle(bytes, 4 + i * 16), BitConverter.ToSingle(bytes, 8 + i * 16))).ToArray();
			float bottom = Enumerable.Range(0, count).Min(i => BitConverter.ToSingle(bytes, 12 + i * 16));
			float height = BitConverter.ToSingle(bytes, 4 + count * 16);
			return float.IsFinite(height) && height > 0f && points.All(q => float.IsFinite(q.X) && float.IsFinite(q.Y)) ? (points, bottom, height) : null;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "a light channel volume's outline buffer could not be read: its points are used", ex);
			return null;
		}
	}

	// A light channel shape node: the box of its shape's vertices, in node space.
	private static Volume? ToVolume(worldLightChannelShapeNode node)
	{
		var vertices = node.Shape?.Chunk?.Vertices?.Select(v => new Vector3(v.X, v.Y, v.Z)).ToArray() ?? Array.Empty<Vector3>();
		if (vertices.Length < 4)
		{
			StudioLog.Warn(Part, $"a light channel shape node has {vertices.Length} vertices: not used");
			return null;
		}
		float x0 = vertices.Min(v => v.X), x1 = vertices.Max(v => v.X), y0 = vertices.Min(v => v.Y), y1 = vertices.Max(v => v.Y);
		float z0 = vertices.Min(v => v.Z), z1 = vertices.Max(v => v.Z);
		return new Volume(new[] { new Vector2(x0, y0), new Vector2(x1, y0), new Vector2(x1, y1), new Vector2(x0, y1) }, z0, z1 - z0, Convert.ToUInt64((Enums.rendLightChannel)node.Channels));
	}
}
