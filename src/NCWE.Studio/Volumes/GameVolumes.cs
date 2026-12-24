// SPDX-License-Identifier: GPL-3.0-only
// The game's volumes shown in the 3D view.
// REDengine marks spaces with boxes that draw nothing: fog volumes (worldStaticFogVolumeNode), light channel volumes
// (worldLightChannelVolumeNode, worldLightChannelShapeNode), GI spaces (worldGISpaceNode, worldGIShapeNode),
// performance areas (worldPerformanceAreaNode: entity budgets and streaming and LOD distance scales per quality level),
// reflection probes (worldReflectionProbeNode) and environment areas (a worldTriggerAreaNode carrying a
// worldEnvAreaNotifier: where the height fog, exposure and the rest of the environment change). Studio lists them as
// placements and draws none. This layer draws each one's outline and a faint fill.
// - Shapes, in node space, placed by the node's transform (the edited one when the project moved it):
//   fog: the cube from -.5 to +.5 (FogVolumes.cs); probes: from -1 to +1 (ReflectionProbes.cs);
//   channel volumes: InteriorFeed's reading (the outline buffer of 2.x sectors, else the points);
//   GI spaces and environment areas: their AreaShapeOutline, read as Studio reads zones (ZoneNodes.ReadOutline, the
//   buffer first); shape nodes: the triangle mesh they carry (VolumeSolid), drawn by the edges where it folds.
// - Reads: no new parse for fog, probes and channel volumes. GI spaces and environment areas are taken from each
//   sector InteriorFeed parses anyway (Harvest), and the other sectors that hold one within reach are parsed once on
//   FogFeed's read chain, at below-normal priority, kept on disk (VolumeDiskCache) for the next launch. Nothing is
//   read while the layer is off.
// - Drawing: the lists are built off the UI thread when the set changes; each tick only appends them to Studio's
//   lists (StudioSession.BuildOverlays, RepeatHooks.Overlays): outlines in SceneLines and fills in
//   OverlayFills, both depth-tested, faded with distance, drawn by Studio's one line draw and one fill draw. Nothing
//   shown: nothing gathered, nothing appended. A selected volume is drawn bright in OverlayLines (no depth), in every
//   mode.
// - Picking: the volumes are whole nodes with a marker (GameVolumeEdit.cs), so Studio's icon picks them in any
//   mode. In the volumes mode, Pick also takes a click on a box: the nearest face the view ray enters, or for a box
//   that holds the camera its far face, so a small box ahead wins over the room around the camera.
// Keys: view_settings volumes.mode, overlay.fog_boxes, overlay.reflection_boxes, overlay.gi_volumes,
// overlay.light_channels, overlay.performance_areas, volumes.fill, volumes.range, volumes.labels. Requests:
// check_volumes {"list": metres} answers the drawn volumes with their fields (the label data);
// check_volumes {"pick": [x, y]} answers the volume under that pixel of the 3D view.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NCWE.Core;
using WolvenKit.RED4.Archive.CR2W;
using WolvenKit.RED4.Types;
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;
using NCWE.Render;
using NCWE.Formats;
using NCWE.Studio.Session;

namespace NCWE.Studio;

// The GI spaces and environment areas read from the game's sectors, kept on disk as FogDiskCache keeps the fog:
// Cache\Volumes-v2.json in the state folder, tagged with the game build. Deleting the file is safe. (v1 had the GI shapes as
// boxes; an older Studio on the same state folder still reads it.)
internal static class VolumeDiskCache
{
	private const string Part = "volumes-cache";

	private const int FlushDelayMs = 3000;

	private static readonly string FilePath = StudioState.File(System.IO.Path.Combine("Cache", "Volumes-v2.json"));

	private static readonly object Gate = new();

	private static Dictionary<ulong, JsonArray>? _sectors;

	private static string _game = "";

	private static bool _dirty, _flushScheduled;

	public static List<(int Node, GameVolumes.Read Read)>? Get(object index, ulong sector)
	{
		lock (Gate)
		{
			EnsureLoaded(index);
			return _sectors!.TryGetValue(sector, out JsonArray? entries) ? entries.Select(Decode).ToList() : null;
		}
	}

	public static void Put(object? index, ulong sector, List<(int Node, GameVolumes.Read Read)> entries)
	{
		if (index == null)
		{
			return;
		}
		lock (Gate)
		{
			EnsureLoaded(index);
			_sectors![sector] = new JsonArray(entries.Select(Encode).ToArray());
			_dirty = true;
			if (_flushScheduled)
			{
				return;
			}
			_flushScheduled = true;
		}
		Task.Delay(FlushDelayMs).ContinueWith(_ => Flush(), TaskScheduler.Default);
	}

	private static void EnsureLoaded(object index)
	{
		if (_sectors != null)
		{
			return;
		}
		_game = FogDiskCache.GameTag(index);
		_sectors = new Dictionary<ulong, JsonArray>();
		try
		{
			if (!System.IO.File.Exists(FilePath))
			{
				return;
			}
			if (JsonNode.Parse(System.IO.File.ReadAllText(FilePath)) is not JsonObject root || root["game"]?.GetValue<string>() != _game)
			{
				StudioLog.Info(Part, $"{FilePath}: another game build or not readable, starting empty");
				return;
			}
			_sectors = (root["sectors"] as JsonObject ?? new JsonObject()).ToDictionary(kv => ulong.Parse(kv.Key), kv => (JsonArray)(kv.Value as JsonArray ?? new JsonArray()).DeepClone());
			StudioLog.Debug(Part, $"{_sectors.Count} sector(s) of GI spaces and environment areas read from {FilePath}");
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, $"{FilePath} not read, starting empty", ex);
			_sectors = new Dictionary<ulong, JsonArray>();
		}
	}

	private static void Flush()
	{
		try
		{
			string text;
			lock (Gate)
			{
				_flushScheduled = false;
				if (!_dirty || _sectors == null)
				{
					return;
				}
				_dirty = false;
				var sectors = new JsonObject();
				foreach (var (key, value) in _sectors)
				{
					sectors[key.ToString()] = value.DeepClone();
				}
				text = new JsonObject { ["game"] = _game, ["sectors"] = sectors }.ToJsonString();
			}
			System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(FilePath)!);
			string temp = FilePath + ".tmp";
			System.IO.File.WriteAllText(temp, text);
			System.IO.File.Move(temp, FilePath, overwrite: true);
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, $"{FilePath} not written", ex);
		}
	}

	// {"n": node, "o": [x, y, ...] or absent, "b": bottom, "h": height, "v": [x, y, z, ...] and "t": [a, b, c, ...] of a mesh or absent, "f": fields, "i": interior, "p": priority}
	private static JsonNode Encode((int Node, GameVolumes.Read Read) e)
	{
		var o = new JsonObject { ["n"] = e.Node, ["f"] = e.Read.Fields.DeepClone(), ["i"] = e.Read.Interior, ["p"] = e.Read.Priority };
		if (e.Read.Shape is { } s)
		{
			o["o"] = new JsonArray(s.Outline.SelectMany(q => new[] { q.X, q.Y }).Select(f => (JsonNode?)JsonValue.Create(f)).ToArray());
			o["b"] = s.Bottom;
			o["h"] = s.Height;
			if (s.Solid is { } solid)
			{
				o["v"] = new JsonArray(solid.Points.SelectMany(q => new[] { q.X, q.Y, q.Z }).Select(f => (JsonNode?)JsonValue.Create(f)).ToArray());
				o["t"] = new JsonArray(solid.Triangles.Select(t => (JsonNode?)JsonValue.Create(t)).ToArray());
			}
		}
		return o;
	}

	private static (int, GameVolumes.Read) Decode(JsonNode? node)
	{
		JsonObject o = node as JsonObject ?? throw new FormatException("a volume entry is not an object");
		GameVolumes.Shape? shape = null;
		if (o["o"] is JsonArray a)
		{
			float[] f = a.Select(x => x!.GetValue<float>()).ToArray();
			shape = new GameVolumes.Shape(Enumerable.Range(0, f.Length / 2).Select(i => new Vector2(f[2 * i], f[2 * i + 1])).ToArray(), o["b"]!.GetValue<float>(), o["h"]!.GetValue<float>());
			if (o["v"] is JsonArray v && o["t"] is JsonArray t)
			{
				float[] c = v.Select(x => x!.GetValue<float>()).ToArray();
				shape = shape with { Solid = VolumeSolid.Of(Enumerable.Range(0, c.Length / 3).Select(i => new Vector3(c[3 * i], c[3 * i + 1], c[3 * i + 2])).ToArray(), t.Select(x => x!.GetValue<int>()).ToArray()) };
			}
		}
		return (o["n"]!.GetValue<int>(), new GameVolumes.Read(shape, (JsonObject)(o["f"]?.DeepClone() ?? new JsonObject()), o["i"]?.GetValue<bool>() ?? false, o["p"]?.GetValue<uint>() ?? 0));
	}
}

internal static class GameVolumes
{
	private const string Part = "volumes";

	public static readonly string[] TypeNames = { "fog", "channel", "gi", "probe", "env", "performance" };

	// The node types each volume type comes from.
	internal static VolumeType? TypeOf(string nodeType) => nodeType switch
	{
		"worldStaticFogVolumeNode" => VolumeType.Fog,
		"worldLightChannelVolumeNode" or "worldLightChannelShapeNode" => VolumeType.Channel,
		"worldGISpaceNode" or "worldGIShapeNode" => VolumeType.Gi,
		"worldReflectionProbeNode" => VolumeType.Probe,
		"worldTriggerAreaNode" => VolumeType.Env,
		"worldPerformanceAreaNode" => VolumeType.Performance,
		_ => null,
	};

	// Where the boxes show (view_settings):
	// - overlay.*: in the other modes, one switch per kind, all off by default: fog_boxes (fog volumes, and the
	//   environment areas where the height fog changes), reflection_boxes, gi_volumes, light_channels,
	//   performance_areas.
	// - a selected volume is drawn in every mode (AppendSelected).
	public static bool Mode { get; private set; }

	public static int Overlay { get; private set; }

	public static readonly (string Key, int Mask)[] OverlayKeys =
	{
		("fog_boxes", 1 << (int)VolumeType.Fog | 1 << (int)VolumeType.Env),
		("reflection_boxes", 1 << (int)VolumeType.Probe),
		("gi_volumes", 1 << (int)VolumeType.Gi),
		("light_channels", 1 << (int)VolumeType.Channel),
		("performance_areas", 1 << (int)VolumeType.Performance),
	};

	private const int AllTypes = 0b111111;

	public static int Types => Mode ? AllTypes : Overlay;

	public static bool Show => Types != 0;

	public static bool Fill { get; private set; } = true;

	public static float Range { get; private set; } = 150f;

	public static bool Labels { get; private set; } = true;

	public const float RangeMin = 50f, RangeMax = 400f;

	// At most this many volumes drawn, nearest first.
	private const int MaxDrawn = 400;

	// A volume's shape in node space: an outline polygon, its bottom and height. Solid: the mesh of a shape node, drawn and
	// clicked in place of the prism, which is then the box around it.
	public sealed record Shape(Vector2[] Outline, float Bottom, float Height, VolumeSolid? Solid = null)
	{
		public static readonly Shape UnitCube = new(new[] { new Vector2(-1, -1), new Vector2(1, -1), new Vector2(1, 1), new Vector2(-1, 1) }, -1f, 2f);
		public static readonly Shape HalfCube = new(new[] { new Vector2(-.5f, -.5f), new Vector2(.5f, -.5f), new Vector2(.5f, .5f), new Vector2(-.5f, .5f) }, -.5f, 1f);
	}

	// What a node read gives: its shape and the fields shown in the label data. Null shape: not a volume (a trigger
	// area without an environment notifier).
	public sealed record Read(Shape? Shape, JsonObject Fields, bool Interior = false, uint Priority = 0);

	private readonly record struct Placement(int Node, string Id, VolumeType Type, string NodeType, PlacementTransform Transform);

	// One volume to draw, gathered off the UI thread.
	public readonly record struct Volume(VolumeType Type, ulong Sector, int Node, string Id, string SectorPath, string NodeType, Matrix4x4 Game, Shape Shape, float Distance);

	private static readonly ConditionalWeakTable<SectorSnapshot, Placement[]> Placements = new();

	// GI spaces and environment areas read so far; a trigger area without an environment notifier reads as a null shape.
	private static readonly ConcurrentDictionary<(ulong Sector, int Node), Read> Reads = new();

	private static readonly ConcurrentDictionary<ulong, bool> Harvested = new();

	private static readonly ConcurrentDictionary<ulong, bool> Requested = new();

	public static int KnownReads => Reads.Count;

	// The gathered volumes and the draw lists built from them.
	private sealed record Lists(Volume[] Volumes, DebugLine[] Lines, DebugTriangle[] Fills, double BuildMs);

	private static Lists? _lists;

	private static int _busy;

	private static int _dropped;


	public static double AppendMsMax { get; private set; }

	// The last 256 append times (ms), for the mean and the 95th percentile in the reply.
	private static readonly double[] AppendTimes = new double[256];

	private static int _appends;

	public static int Parsed { get; private set; }

	public static int FromCache { get; private set; }

	private const float LineAlpha = 0.85f, FillAlpha = 0.07f;

	// For the indexing worker (SectorIndex.cs).
	internal static void IndexSector(SectorSnapshot sector) => PlacementsOf(sector);

	private static Placement[] PlacementsOf(SectorSnapshot sector)
	{
		return Placements.GetValue(sector, s =>
		{
			Placement[] found = s.Placements
				.Where(p => p.Source.InstanceIndex < 0 && TypeOf(p.Source.NodeType) != null)
				.Select(p => new Placement(p.Source.NodeIndex, p.Id, TypeOf(p.Source.NodeType)!.Value, p.Source.NodeType, p.Transform))
				.ToArray();
			foreach (Placement p in found)
			{
				ById[p.Id] = new Indexed(s.Resource.Hash, p);
			}
			return found;
		});
	}

	// Called by FogFeed.Update (UI thread) when its key changed: a pass runs on the thread pool, one at a time.
	internal static void Update(EditorDocument document, object? index, Vector3 eye)
	{
		if (!Show)
		{
			if (_lists != null)
			{
				_lists = null;
				D3DRenderer.Touch();
			}
			return;
		}
		if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
		{
			Volatile.Write(ref _dropped, 1);
			return;
		}
		SectorSnapshot[] resident = document.ResidentSectors.Values.ToArray();
		ImmutableDictionary<string, PlacementEdit> edits = document.Project.Changes.Modified;
		int types = Types;
		bool fill = Fill;
		float range = Range;
		Task.Run(() =>
		{
			try
			{
				Lists built = Gather(resident, edits, index, eye, types, fill, range);
				Lists? last = _lists;
				if (last == null || !built.Volumes.AsSpan().SequenceEqual(last.Volumes) || built.Fills.Length != last.Fills.Length)
				{
					_lists = built;
					D3DRenderer.Touch();
				}
			}
			catch (Exception ex)
			{
				StudioLog.Error(Part, "game volumes not gathered", ex);
			}
			finally
			{
				Volatile.Write(ref _busy, 0);
				if (Interlocked.Exchange(ref _dropped, 0) == 1)
				{
					FogFeed.FeedChanged();
				}
			}
		});
	}

	private static Lists Gather(SectorSnapshot[] resident, ImmutableDictionary<string, PlacementEdit> edits, object? index, Vector3 eye, int types, bool fill, float range)
	{
		long start = Stopwatch.GetTimestamp();
		var near = new List<Volume>();
		var toRead = new Dictionary<ulong, ResourceIdentity>();
		foreach (SectorSnapshot sector in resident)
		{
			if (!SectorIndex.Ready(sector))
			{
				continue;
			}
			foreach (Placement p in PlacementsOf(sector))
			{
				if ((types & (1 << (int)p.Type)) == 0)
				{
					continue;
				}
				if (GameVolumeEdit.Effective(edits, p.Id, p.Transform) is not { } transform)
				{
					continue;
				}
				// A first cut by the node's origin and scale, before any shape is known.
				float reach = Vector3.Distance(transform.Position, eye) - 2f * transform.Scale.Length();
				if (reach > range + 200f)
				{
					continue;
				}
				Shape? shape = ShapeOf(sector.Resource.Hash, p, toRead, sector.Resource);
				if (shape == null)
				{
					continue;
				}
				Matrix4x4 game = transform.GameMatrix;
				float distance = Distance(shape, game, eye);
				if (distance <= range)
				{
					near.Add(new Volume(p.Type, sector.Resource.Hash, p.Node, p.Id, sector.Resource.Path, p.NodeType, game, shape, distance));
				}
			}
		}
		foreach (ResourceIdentity sector in toRead.Values)
		{
			Load(index, sector);
		}
		Volume[] volumes = near.OrderBy(v => v.Distance).Take(MaxDrawn).ToArray();
		(DebugLine[] lines, DebugTriangle[] fills) = Build(volumes, fill);
		double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
		if (ms > 8)
		{
			StudioLog.Debug(Part, $"gathered {volumes.Length} volume(s) in {ms:F1} ms off the UI thread ({resident.Length} resident sectors)");
		}
		return new Lists(volumes, lines, fills, ms);
	}

	// The shape of a placement, or null when it is not known yet (its read is queued) or not a volume.
	private static Shape? ShapeOf(ulong sector, Placement p, Dictionary<ulong, ResourceIdentity> toRead, ResourceIdentity resource)
	{
		switch (p.Type)
		{
			case VolumeType.Fog:
				return Shape.HalfCube;
			case VolumeType.Probe:
				return Shape.UnitCube;
			case VolumeType.Channel:
				return InteriorFeed.TryVolume(sector, p.Node) is { } v && v.Outline.Length >= 3 ? new Shape(v.Outline, v.Bottom, v.Height) : null;
			default:
				if (Reads.TryGetValue((sector, p.Node), out Read? read))
				{
					return read.Shape;
				}
				if (!Harvested.ContainsKey(sector))
				{
					toRead[sector] = resource;
				}
				return null;
		}
	}

	// The distance from the eye to the volume's outline prism, by its bounding box in game space.
	private static float Distance(Shape s, Matrix4x4 game, Vector3 eye)
	{
		Vector3 lo = new(float.PositiveInfinity), hi = new(float.NegativeInfinity);
		if (s.Solid is { } solid)
		{
			foreach (Vector3 q in solid.Points)
			{
				Vector3 c = Vector3.Transform(q, game);
				lo = Vector3.Min(lo, c);
				hi = Vector3.Max(hi, c);
			}
			return (Vector3.Clamp(eye, lo, hi) - eye).Length();
		}
		foreach (Vector2 q in s.Outline)
		{
			Vector3 c0 = Vector3.Transform(new Vector3(q, s.Bottom), game), c1 = Vector3.Transform(new Vector3(q, s.Bottom + s.Height), game);
			lo = Vector3.Min(lo, Vector3.Min(c0, c1));
			hi = Vector3.Max(hi, Vector3.Max(c0, c1));
		}
		return (Vector3.Clamp(eye, lo, hi) - eye).Length();
	}

	// The outline prism: per outline point a bottom edge, a top edge and an upright; fill: the sides, and the top and
	// bottom of a convex outline as fans. A mesh: its edges, and its triangles for the fill. A volume whose box holds the camera gets no fill: nested boxes around the
	// camera would tint the whole view.
	private static (DebugLine[], DebugTriangle[]) Build(Volume[] volumes, bool fillAll)
	{
		var lines = new List<DebugLine>(volumes.Length * 12);
		var fills = new List<DebugTriangle>(fillAll ? volumes.Length * 12 : 0);
		// One pair of scratch arrays for the whole build, grown to the longest outline.
		Vector3[] bottom = new Vector3[16], top = new Vector3[16];
		foreach (Volume v in volumes)
		{
			bool fill = fillAll && v.Distance > 0f;
			bool interior = v.Type == VolumeType.Gi && Reads.TryGetValue((v.Sector, v.Node), out Read? r) && r.Interior;
			Vector4 colour = GameVolumeEdit.ColourOf(v.Type, interior);
			// Distance fade: full within 65 % of the reach, down to a quarter at its edge.
			float fade = Math.Clamp((Range - v.Distance) / (Range * 0.35f), 0.25f, 1f);
			Vector4 line = colour with { W = LineAlpha * fade };
			Vector4 face = colour with { W = FillAlpha * fade };
			if (v.Shape.Solid is { } solid)
			{
				Vector3[] at = solid.Points.Select(p => Coordinates.GameToView(Vector3.Transform(p, v.Game))).ToArray();
				foreach (var (a, b) in solid.Edges)
				{
					lines.Add(new DebugLine(at[a], at[b], line));
				}
				for (int i = 0; fill && i < solid.Triangles.Length; i += 3)
				{
					fills.Add(new DebugTriangle(at[solid.Triangles[i]], at[solid.Triangles[i + 1]], at[solid.Triangles[i + 2]], face));
				}
				continue;
			}
			Vector2[] o = v.Shape.Outline;
			int n = o.Length;
			if (bottom.Length < n)
			{
				bottom = new Vector3[n];
				top = new Vector3[n];
			}
			for (int i = 0; i < n; i++)
			{
				bottom[i] = Coordinates.GameToView(Vector3.Transform(new Vector3(o[i], v.Shape.Bottom), v.Game));
				top[i] = Coordinates.GameToView(Vector3.Transform(new Vector3(o[i], v.Shape.Bottom + v.Shape.Height), v.Game));
			}
			for (int i = 0; i < n; i++)
			{
				int j = (i + 1) % n;
				lines.Add(new DebugLine(bottom[i], bottom[j], line));
				lines.Add(new DebugLine(top[i], top[j], line));
				lines.Add(new DebugLine(bottom[i], top[i], line));
				if (fill)
				{
					fills.Add(new DebugTriangle(bottom[i], bottom[j], top[j], face));
					fills.Add(new DebugTriangle(bottom[i], top[j], top[i], face));
				}
			}
			if (fill && Convex(o))
			{
				for (int i = 1; i + 1 < n; i++)
				{
					fills.Add(new DebugTriangle(bottom[0], bottom[i], bottom[i + 1], face));
					fills.Add(new DebugTriangle(top[0], top[i], top[i + 1], face));
				}
			}
		}
		return (lines.ToArray(), fills.ToArray());
	}

	private static bool Convex(Vector2[] o)
	{
		int sign = 0;
		for (int i = 0; i < o.Length; i++)
		{
			Vector2 a = o[i], b = o[(i + 1) % o.Length], c = o[(i + 2) % o.Length];
			float cross = (b.X - a.X) * (c.Y - b.Y) - (b.Y - a.Y) * (c.X - b.X);
			int s = Math.Sign(cross);
			if (s != 0 && sign != 0 && s != sign)
			{
				return false;
			}
			sign = s != 0 ? s : sign;
		}
		return true;
	}

	// From RepeatHooks.Overlays, at every return of StudioSession.BuildOverlays.
	// The selected volumes are drawn bright whether the layer is on or off, at the gizmo's live transform.
	public static void Overlays(StudioSession session)
	{
		Lists? lists = Show ? _lists : null;
		try
		{
			long start = Stopwatch.GetTimestamp();
			D3DRenderer renderer = session._renderer;
			if (D3DRenderer.GameWorldOff)
			{
				return;
			}
			if (lists != null)
			{
				renderer.SceneLines.AddRange(lists.Lines);
				renderer.OverlayFills.AddRange(lists.Fills);
			}
			if (session._selectionSet is { Count: > 0 and <= 64 } selection && !ById.IsEmpty)
			{
				AppendSelected(session, renderer, selection);
			}
			else if (_selectedSignature != 0)
			{
				_selectedSignature = 0;
				D3DRenderer.Touch();
			}
			double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
			AppendMsMax = Math.Max(AppendMsMax, ms);
			AppendTimes[_appends++ & 255] = ms;
			if (ms > 1)
			{
				StudioLog.Warn(Part, $"volumes appended in {ms:F2} ms ({lists?.Lines.Length ?? 0} lines, {lists?.Fills.Length ?? 0} triangles): over the 1 ms budget");
			}
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "game volumes not drawn, layer cleared", ex);
			_lists = null;
		}
	}

	private static readonly Vector4 SelectedLine = new(1f, 1f, 1f, 1f);

	// Each selected game volume's outline, written straight into Studio's list (no allocation per tick).
	private static void AppendSelected(StudioSession session, D3DRenderer renderer, HashSet<string> selection)
	{
		IReadOnlyDictionary<string, PlacementTransform>? previews = session.Previews;
		ImmutableDictionary<string, PlacementEdit>? edits = session.Document.Project.Changes.Modified;
		int drawn = 0, unknown = 0, noShape = 0, signature = 0;
		foreach (string id in selection)
		{
			if (!ById.TryGetValue(id, out Indexed e))
			{
				unknown++;
				continue;
			}
			PlacementTransform? transform = previews != null && previews.TryGetValue(id, out PlacementTransform live) ? live : GameVolumeEdit.Effective(edits, id, e.Transform);
			if (transform is not { } t || ShapeOf(e.Sector, e.Placement) is not { } shape)
			{
				noShape++;
				continue;
			}
			drawn++;
			signature = HashCode.Combine(signature, id, t);
			Matrix4x4 game = t.GameMatrix;
			if (shape.Solid is { } solid)
			{
				foreach (var (a, b) in solid.Edges)
				{
					renderer.OverlayLines.Add(new DebugLine(Coordinates.GameToView(Vector3.Transform(solid.Points[a], game)), Coordinates.GameToView(Vector3.Transform(solid.Points[b], game)), SelectedLine));
				}
				continue;
			}
			Vector2[] o = shape.Outline;
			for (int i = 0; i < o.Length; i++)
			{
				Vector2 a = o[i], b = o[(i + 1) % o.Length];
				Vector3 a0 = Coordinates.GameToView(Vector3.Transform(new Vector3(a, shape.Bottom), game));
				Vector3 b0 = Coordinates.GameToView(Vector3.Transform(new Vector3(b, shape.Bottom), game));
				Vector3 a1 = Coordinates.GameToView(Vector3.Transform(new Vector3(a, shape.Bottom + shape.Height), game));
				Vector3 b1 = Coordinates.GameToView(Vector3.Transform(new Vector3(b, shape.Bottom + shape.Height), game));
				renderer.OverlayLines.Add(new DebugLine(a0, b0, SelectedLine));
				renderer.OverlayLines.Add(new DebugLine(a1, b1, SelectedLine));
				renderer.OverlayLines.Add(new DebugLine(a0, a1, SelectedLine));
			}
		}
		SelectedState = (selection.Count, drawn, unknown, noShape);
		// Overlays are built after the frame is drawn: a still view keeps its last frame, so a new or moved outline asks
		// for one more (StillFrames.cs).
		if (signature != _selectedSignature)
		{
			_selectedSignature = signature;
			D3DRenderer.Touch();
		}
	}

	// The last tick's selection: selected objects, volumes outlined, ids not indexed as volumes, volumes without a shape.
	private static (int Selected, int Drawn, int Unknown, int NoShape) SelectedState;

	private static int _selectedSignature;

	// A known shape without queuing a read (the selection's outline).
	private static Shape? ShapeOf(ulong sector, Placement p)
	{
		return p.Type switch
		{
			VolumeType.Fog => Shape.HalfCube,
			VolumeType.Probe => Shape.UnitCube,
			VolumeType.Channel => InteriorFeed.TryVolume(sector, p.Node) is { } v && v.Outline.Length >= 3 ? new Shape(v.Outline, v.Bottom, v.Height) : null,
			_ => Reads.TryGetValue((sector, p.Node), out Read? read) ? read.Shape : null,
		};
	}

	// Every indexed volume placement by its object id, for the selection.
	private readonly record struct Indexed(ulong Sector, Placement Placement)
	{
		public PlacementTransform Transform => Placement.Transform;
	}

	private static readonly ConcurrentDictionary<string, Indexed> ById = new(StringComparer.Ordinal);

	// GI interior detection (effects.gi_interior, default on): with the automatic interior on, a GI space or GI shape
	// holding the camera decides inside or outside by its `interior` flag, the highest priority first; the light
	// channel guess applies only where no GI space holds the camera. Null: no GI space holds it.
	public static bool GiInterior { get; private set; } = true;

	internal static (bool Interior, string Holder)? GiAt(SectorSnapshot[] resident, ImmutableDictionary<string, PlacementEdit>? edits, object? index, Vector3 eye)
	{
		// Nothing is read while the automatic interior is off.
		if (!GiInterior || !D3DRenderer.AutoInterior)
		{
			return null;
		}
		var toRead = new Dictionary<ulong, ResourceIdentity>();
		(uint Priority, bool Interior, string Holder)? best = null;
		foreach (SectorSnapshot sector in resident)
		{
			if (!SectorIndex.Ready(sector))
			{
				continue;
			}
			foreach (Placement p in PlacementsOf(sector))
			{
				if (p.Type != VolumeType.Gi || GameVolumeEdit.Effective(edits, p.Id, p.Transform) is not { } t
					|| Vector3.Distance(t.Position, eye) > 400f + 2f * t.Scale.Length())
				{
					continue;
				}
				if (!Reads.TryGetValue((sector.Resource.Hash, p.Node), out Read? read))
				{
					if (!Harvested.ContainsKey(sector.Resource.Hash))
					{
						toRead[sector.Resource.Hash] = sector.Resource;
					}
					continue;
				}
				if (read.Shape is not { } shape || !Matrix4x4.Invert(t.GameMatrix, out Matrix4x4 inverse))
				{
					continue;
				}
				Vector3 local = Vector3.Transform(eye, inverse);
				if (local.Z < shape.Bottom || local.Z > shape.Bottom + shape.Height || !InPolygon(shape.Outline, new Vector2(local.X, local.Y)))
				{
					continue;
				}
				if (best == null || read.Priority > best.Value.Priority)
				{
					best = (read.Priority, read.Interior, $"{sector.Resource.Path}#{p.Node} {p.NodeType} (interior {read.Interior}, priority {read.Priority})");
				}
			}
		}
		foreach (ResourceIdentity sector in toRead.Values)
		{
			Load(index, sector);
		}
		return best is { } b ? (b.Interior, b.Holder) : null;
	}

	// Every GI space and shape that may reach the camera's surroundings, as surfaces in game space (GiVolumeFeed.cs).
	internal static List<GiVolume> GiNear(SectorSnapshot[] resident, ImmutableDictionary<string, PlacementEdit>? edits, object? index, Vector3 eye)
	{
		var found = new List<GiVolume>();
		var toRead = new Dictionary<ulong, ResourceIdentity>();
		foreach (SectorSnapshot sector in resident)
		{
			if (!SectorIndex.Ready(sector))
			{
				continue;
			}
			foreach (Placement p in PlacementsOf(sector))
			{
				if (p.Type != VolumeType.Gi || GameVolumeEdit.Effective(edits, p.Id, p.Transform) is not { } t
					|| Vector3.Distance(t.Position, eye) > 400f + 2f * t.Scale.Length())
				{
					continue;
				}
				if (!Reads.TryGetValue((sector.Resource.Hash, p.Node), out Read? read))
				{
					if (!Harvested.ContainsKey(sector.Resource.Hash))
					{
						toRead[sector.Resource.Hash] = sector.Resource;
					}
					continue;
				}
				int group = read.Fields["group"]?.GetValue<string>() == "GI_Group1" ? 1 : 0;
				if (read.Shape is { } shape && (shape.Solid is { } solid
					? GiVolume.Of(solid.Points, solid.Triangles, t.GameMatrix, read.Interior, read.Priority, group)
					: GiVolume.Upright(shape.Outline, shape.Bottom, shape.Height, t.GameMatrix, read.Interior, read.Priority, group)) is { } volume)
				{
					found.Add(volume with { Runtime = read.Fields["runtime"]?.GetValue<bool>() ?? true });
				}
			}
		}
		foreach (ResourceIdentity sector in toRead.Values)
		{
			Load(index, sector);
		}
		return found;
	}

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

	// From InteriorFeed.Load: a sector it parsed anyway gives its GI spaces and environment areas.
	internal static void Harvest(ulong sector, worldStreamingSector streaming)
	{
		try
		{
			var read = ReadNodes(streaming);
			foreach (var (node, r) in read)
			{
				Reads[(sector, node)] = r;
			}
			Harvested[sector] = true;
			VolumeDiskCache.Put(LightNodeState.Index, sector, read);
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "GI spaces and environment areas not taken from a parsed sector", ex);
		}
	}

	// A sector whose GI spaces or environment areas are needed: from the disk cache, else parsed once.
	private static void Load(object? index, ResourceIdentity sector)
	{
		if (index == null || !Requested.TryAdd(sector.Hash, true))
		{
			return;
		}
		FogFeed.QueueRead(() =>
		{
			if (Harvested.ContainsKey(sector.Hash))
			{
				return;
			}
			if (VolumeDiskCache.Get(index, sector.Hash) is { } cached)
			{
				foreach (var (node, r) in cached)
				{
					Reads[(sector.Hash, node)] = r;
				}
				Harvested[sector.Hash] = true;
				FromCache++;
				FogFeed.FeedChanged();
				return;
			}
			Thread thread = Thread.CurrentThread;
			ThreadPriority priority = thread.Priority;
			thread.Priority = ThreadPriority.BelowNormal;
			long start = Stopwatch.GetTimestamp();
			try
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
				Harvest(sector.Hash, streaming);
				Parsed++;
				FogFeed.FeedChanged();
				StudioLog.Debug(Part, $"{sector.Path}: parsed for its GI spaces and environment areas, {bytes.Length / 1024} KB in {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F0} ms");
			}
			finally
			{
				thread.Priority = priority;
			}
		}, $"{sector.Path}: GI spaces and environment areas not read");
	}

	// The GI spaces, GI shapes and trigger areas of a parsed sector, by node index.
	private static List<(int Node, Read Read)> ReadNodes(worldStreamingSector streaming)
	{
		var list = new List<(int, Read)>();
		for (int i = 0; i < streaming.Nodes.Count; i++)
		{
			Read? read = streaming.Nodes[i].Chunk switch
			{
				worldGISpaceNode g => Gi(OutlineShape(g.Outline?.Chunk), g.Priority, g.Group.ToString(), g.Interior, g.Runtime),
				worldGIShapeNode g => Gi(MeshShape(g.Shape?.Chunk), g.Priority, g.Group.ToString(), g.Interior, g.Runtime),
				worldPerformanceAreaNode a => Performance(a),
				worldTriggerAreaNode t when t.GetType() == typeof(worldTriggerAreaNode) => Env(t),
				_ => null,
			};
			if (read != null)
			{
				list.Add((i, read));
			}
		}
		return list;
	}

	private static Read Gi(Shape? shape, uint priority, string group, bool interior, bool runtime)
	{
		return new Read(shape, new JsonObject { ["interior"] = interior, ["priority"] = priority, ["group"] = group, ["runtime"] = runtime }, interior, priority);
	}

	// A trigger area is an environment area when one of its notifiers is a worldEnvAreaNotifier.
	private static Read Env(worldTriggerAreaNode node)
	{
		worldEnvAreaNotifier? env = node.Notifiers?.Select(h => h.Chunk).OfType<worldEnvAreaNotifier>().FirstOrDefault();
		if (env == null)
		{
			return new Read(null, new JsonObject());
		}
		string[] settings = env.Params?.AreaParameters?.Select(h => h.Chunk?.GetType().Name ?? "").Where(s => s.Length > 0).ToArray() ?? Array.Empty<string>();
		return new Read(OutlineShape(node.Outline?.Chunk), new JsonObject
		{
			["priority"] = (uint)(byte)env.Priority,
			["env"] = env.Env.DepotPath.GetResolvedText() ?? "",
			["settings"] = new JsonArray(settings.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
			["horizontal_fade"] = (float)env.HorizontalFadeDistance,
			["vertical_fade"] = (float)env.VerticalFadeDistance,
		}, false, (byte)env.Priority);
	}

	// A performance area: its outline and what it changes inside (the quality settings by level, the scales).
	private static Read Performance(worldPerformanceAreaNode node)
	{
		var levels = new JsonArray((node.QualitySettingsArray ?? new CArray<worldQualitySetting>())
			// Reflection stays: every field of WolvenKit's worldQualitySetting is listed by name, whatever its build holds.
			.Select(q => (JsonNode?)new JsonObject(q.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
				.Select(f => new KeyValuePair<string, JsonNode?>(f.Name, f.GetValue(q)?.ToString() ?? ""))))
			.ToArray());
		return new Read(OutlineShape(node.Outline?.Chunk), new JsonObject
		{
			["quality_settings"] = levels,
			["global_streaming_distance_scale"] = (float)node.GlobalStreamingDistanceScale,
			["global_entity_lod_distance_scale"] = (float)node.GlobalEntityLODDistanceScale,
			["disable_crowd_unique_name"] = node.DisableCrowdUniqueName.GetResolvedText() ?? "",
		});
	}

	// An area outline as Studio reads zones: the buffer of 2.x sectors first, else the points.
	private static Shape? OutlineShape(AreaShapeOutline? outline)
	{
		try
		{
			if (NCWE.Formats.ZoneNodes.ReadOutline(outline) is not { } read || read.Points.Length < 3)
			{
				return null;
			}
			return new Shape(read.Points.Select(p => new Vector2(p.X, p.Y)).ToArray(), read.Points.Min(p => p.Z), read.Height);
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "an area outline could not be read", ex);
			return null;
		}
	}

	// A shape node's mesh, with the box around it for the prism. No sound triangle: the box is all that is left to draw, and
	// the log says so.
	private static Shape? MeshShape(GeometryShape? shape)
	{
		Vector3[] v = shape?.Vertices?.Select(p => new Vector3(p.X, p.Y, p.Z)).ToArray() ?? Array.Empty<Vector3>();
		if (v.Length < 4)
		{
			return null;
		}
		float x0 = v.Min(p => p.X), x1 = v.Max(p => p.X), y0 = v.Min(p => p.Y), y1 = v.Max(p => p.Y), z0 = v.Min(p => p.Z), z1 = v.Max(p => p.Z);
		VolumeSolid? solid = VolumeSolid.Of(v, shape!.Indices?.Select(i => (int)(ushort)i).ToArray() ?? Array.Empty<int>());
		if (solid == null)
		{
			StudioLog.Warn(Part, $"a GI shape of {v.Length} points has no triangles: drawn as the box around it");
		}
		return new Shape(new[] { new Vector2(x0, y0), new Vector2(x1, y0), new Vector2(x1, y1), new Vector2(x0, y1) }, z0, z1 - z0, solid);
	}

	// view_settings: volumes.mode, overlay.fog_boxes, overlay.reflection_boxes, overlay.gi_volumes, overlay.light_channels,
	// overlay.performance_areas, volumes.fill, volumes.range, volumes.labels. Nested or dotted keys.
	internal static void ApplySettings(JsonElement command, List<JsonObject> ignored)
	{
		bool changed = false;
		int types = Types;
		if (Key(command, "mode") is { } mode)
		{
			if (mode.ValueKind is JsonValueKind.True or JsonValueKind.False)
			{
				Mode = mode.GetBoolean();
			}
			else
			{
				ignored.Add(Ignored("volumes.mode", "needs true or false"));
			}
		}
		foreach (var (key, mask) in OverlayKeys)
		{
			if (Key(command, key, "overlay") is not { } value)
			{
				continue;
			}
			if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
			{
				Overlay = value.GetBoolean() ? Overlay | mask : Overlay & ~mask;
			}
			else
			{
				ignored.Add(Ignored("overlay." + key, "needs true or false"));
			}
		}
		if (Types != types)
		{
			changed = true;
			AppendMsMax = 0;
			_appends = 0;
		}
		if (Key(command, "fill") is { } fill)
		{
			if (fill.ValueKind is JsonValueKind.True or JsonValueKind.False)
			{
				changed |= Fill != fill.GetBoolean();
				Fill = fill.GetBoolean();
			}
			else
			{
				ignored.Add(Ignored("volumes.fill", "needs true or false"));
			}
		}
		if (Key(command, "range") is { } range)
		{
			if (range.ValueKind == JsonValueKind.Number)
			{
				float metres = range.GetSingle();
				float clamped = Math.Clamp(metres, RangeMin, RangeMax);
				if (clamped != metres)
				{
					ignored.Add(Ignored("volumes.range", $"clamped to {clamped} (range {RangeMin} to {RangeMax})"));
				}
				changed |= clamped != Range;
				Range = clamped;
			}
			else
			{
				ignored.Add(Ignored("volumes.range", "needs a number of metres"));
			}
		}
		if (Key(command, "labels") is { } labels)
		{
			if (labels.ValueKind is JsonValueKind.True or JsonValueKind.False)
			{
				Labels = labels.GetBoolean();
			}
			else
			{
				ignored.Add(Ignored("volumes.labels", "needs true or false"));
			}
		}
		JsonElement? gi = command.TryGetProperty("effects", out JsonElement effects) && effects.ValueKind == JsonValueKind.Object && effects.TryGetProperty("gi_interior", out JsonElement nested) ? nested
			: command.TryGetProperty("effects.gi_interior", out JsonElement dotted) ? dotted : null;
		// The interior test reads GI spaces only with the automatic interior on: a switch of it starts a new pass.
		if ((command.TryGetProperty("effects", out JsonElement fx) && fx.ValueKind == JsonValueKind.Object && fx.TryGetProperty("auto_interior", out _))
			|| command.TryGetProperty("effects.auto_interior", out _))
		{
			changed = true;
		}
		if (gi is { } giValue)
		{
			if (giValue.ValueKind is JsonValueKind.True or JsonValueKind.False)
			{
				changed |= GiInterior != giValue.GetBoolean();
				GiInterior = giValue.GetBoolean();
			}
			else
			{
				ignored.Add(Ignored("effects.gi_interior", "needs true or false"));
			}
		}
		if (changed)
		{
			FogFeed.FeedChanged();
			D3DRenderer.Touch();
		}
	}

	private static JsonElement? Key(JsonElement command, string name, string groupName = "volumes")
	{
		if (command.TryGetProperty(groupName, out JsonElement group) && group.ValueKind == JsonValueKind.Object && group.TryGetProperty(name, out JsonElement nested))
		{
			return nested;
		}
		return command.TryGetProperty(groupName + "." + name, out JsonElement dotted) ? dotted : null;
	}

	private static JsonObject Ignored(string key, string why) => new() { ["key"] = key, ["why"] = why };

	// The volumes.* state in the api.view reply.
	internal static JsonObject State()
	{
		Lists? lists = _lists;
		return new JsonObject
		{
			["mode"] = Mode,
			["overlay"] = new JsonObject(OverlayKeys.Select(k => new KeyValuePair<string, JsonNode?>(k.Key, (Overlay & k.Mask) != 0))),
			["types"] = new JsonArray(TypeNames.Where((_, i) => (Types & (1 << i)) != 0).Select(t => (JsonNode?)JsonValue.Create(t)).ToArray()),
			["fill"] = Fill,
			["range"] = Range,
			["labels"] = Labels,
			["drawn"] = lists?.Volumes.Length ?? 0,
			["by_type"] = new JsonObject(TypeNames.Select((t, i) => new KeyValuePair<string, JsonNode?>(t, lists?.Volumes.Count(v => (int)v.Type == i) ?? 0))),
			["lines"] = lists?.Lines.Length ?? 0,
			["fill_triangles"] = lists?.Fills.Length ?? 0,
			["build_ms"] = Math.Round(lists?.BuildMs ?? 0, 2),
			["append_ms_max"] = Math.Round(AppendMsMax, 3),
			["append_ms_mean"] = _appends == 0 ? 0 : Math.Round(AppendTimes.Take(Math.Min(_appends, 256)).Average(), 4),
			["append_ms_p95"] = _appends == 0 ? 0 : Math.Round(AppendTimes.Take(Math.Min(_appends, 256)).Order().ElementAt((int)(Math.Min(_appends, 256) * 0.95)), 4),
			["append_samples"] = Math.Min(_appends, 256),
			["sectors_parsed"] = Parsed,
			["sectors_from_cache"] = FromCache,
			["sectors_harvested"] = Harvested.Count,
			["nodes_read"] = Reads.Count,
			["editable"] = GameVolumeEdit.Enabled,
			["selected"] = new JsonObject { ["selected"] = SelectedState.Selected, ["drawn"] = SelectedState.Drawn, ["not_volumes"] = SelectedState.Unknown, ["no_shape"] = SelectedState.NoShape, ["indexed"] = ById.Count },
			["gi_interior"] = GiInterior,
			["interior_source"] = InteriorFeed.Source,
		};
	}

	// check_volumes {"list": metres}: the drawn volumes within that distance, nearest first, with the fields a
	// label shows. Fog and probe fields come from their feeds when those effects have read them.
	internal static JsonObject Request(JsonElement request)
	{
		try
		{
			if (request.ValueKind == JsonValueKind.Object && request.TryGetProperty("pick", out JsonElement pixel))
			{
				return PickPixel(pixel);
			}
			float radius = request.ValueKind == JsonValueKind.Object && request.TryGetProperty("list", out JsonElement r) && r.ValueKind == JsonValueKind.Number ? r.GetSingle() : Range;
			Volume[] volumes = _lists?.Volumes ?? Array.Empty<Volume>();
			return new JsonObject
			{
				["mode"] = Mode,
				["volumes"] = new JsonArray(volumes.Where(v => v.Distance <= radius).Take(100).Select(v => (JsonNode?)Describe(v)).ToArray()),
			};
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "check_volumes not answered", ex);
			return new JsonObject { ["error"] = ex.Message };
		}
	}

	// The volume under a view ray (game space), among the drawn ones: the nearest box face the ray enters, or the far
	// face of a box that holds the ray's origin. Null when none. Each box is tested in its node space against its
	// outline's rectangle and height range, a mesh against its triangles.
	public static (string Id, float Distance)? Pick(Vector3 origin, Vector3 direction)
	{
		Volume[] volumes = _lists?.Volumes ?? Array.Empty<Volume>();
		(string Id, float Distance)? best = null;
		foreach (Volume v in volumes)
		{
			if (!Matrix4x4.Invert(v.Game, out Matrix4x4 inverse))
			{
				continue;
			}
			Vector3 o = Vector3.Transform(origin, inverse);
			Vector3 d = Vector3.TransformNormal(direction, inverse);
			if (v.Shape.Solid is { } solid)
			{
				if (solid.Hit(o, d) is { } at && Vector3.Distance(Vector3.Transform(o + d * at, v.Game), origin) is var far && (best == null || far < best.Value.Distance))
				{
					best = (v.Id, far);
				}
				continue;
			}
			Vector2[] outline = v.Shape.Outline;
			Vector3 lo = new(outline.Min(q => q.X), outline.Min(q => q.Y), v.Shape.Bottom);
			Vector3 hi = new(outline.Max(q => q.X), outline.Max(q => q.Y), v.Shape.Bottom + v.Shape.Height);
			Vector3 inv = new(1f / (MathF.Abs(d.X) > 1e-9f ? d.X : 1e-9f), 1f / (MathF.Abs(d.Y) > 1e-9f ? d.Y : 1e-9f), 1f / (MathF.Abs(d.Z) > 1e-9f ? d.Z : 1e-9f));
			Vector3 t0 = (lo - o) * inv, t1 = (hi - o) * inv;
			Vector3 tn = Vector3.Min(t0, t1), tf = Vector3.Max(t0, t1);
			float enter = MathF.Max(MathF.Max(tn.X, tn.Y), tn.Z), leave = MathF.Min(MathF.Min(tf.X, tf.Y), tf.Z);
			if (leave < MathF.Max(enter, 0f))
			{
				continue;
			}
			float t = enter > 0f ? enter : leave;
			float distance = Vector3.Distance(Vector3.Transform(o + d * t, v.Game), origin);
			if (best == null || distance < best.Value.Distance)
			{
				best = (v.Id, distance);
			}
		}
		return best;
	}

	// check_volumes {"pick": [x, y]}: a pixel of the 3D view as Studio's own picking reads it.
	private static JsonObject PickPixel(JsonElement pixel)
	{
		if (pixel.ValueKind != JsonValueKind.Array || pixel.GetArrayLength() != 2 || D3DRenderer.Current is not { } renderer || renderer.RenderedWorldCamera is not { } frame)
		{
			return new JsonObject { ["error"] = "pick needs [x, y] and a drawn 3D view" };
		}
		var size = new Vector2(renderer.Width, renderer.Height);
		Ray3 ray = ScenePicking.ViewRay(new Vector2(pixel[0].GetSingle(), pixel[1].GetSingle()), size, frame.View, frame.Projection);
		Vector3 origin = Coordinates.ViewToGame(ray.Origin + frame.Origin);
		Vector3 direction = Vector3.Normalize(Coordinates.ViewToGame(ray.Origin + frame.Origin + ray.Direction) - origin);
		return Pick(origin, direction) is { } hit
			? new JsonObject { ["id"] = hit.Id, ["distance"] = MathF.Round(hit.Distance, 2) }
			: new JsonObject { ["id"] = null };
	}

	// Called first in StudioSession.Pick(pixel, viewport, additive, decals),
	// the viewport click. In the volumes mode a box under the click is selected as Studio selects (Select, or
	// ToggleSelect with additive) and its id answered, so Studio's own pick is skipped. Null: Studio picks as usual
	// (outside the mode, or no box under the click). Never throws.
	public static string? ClickPick(StudioSession session, Vector2 pixel, Vector2 viewport, bool additive)
	{
		if (!Mode)
		{
			return null;
		}
		try
		{
			if (session._renderer.RenderedWorldCamera is not { } frame)
			{
				return null;
			}
			Ray3 ray = ScenePicking.ViewRay(pixel, viewport, frame.View, frame.Projection);
			Vector3 origin = Coordinates.ViewToGame(ray.Origin + frame.Origin);
			Vector3 direction = Vector3.Normalize(Coordinates.ViewToGame(ray.Direction));
			if (Pick(origin, direction) is not { } hit)
			{
				return null;
			}
			if (additive)
			{
				session.ToggleSelect(hit.Id);
			}
			else
			{
				session.Select(hit.Id, true);
			}
			return hit.Id;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "a click on a volume was not picked: Studio's own pick runs", ex);
			return null;
		}
	}

	private static JsonObject Describe(Volume v)
	{
		Vector3 position = v.Game.Translation;
		var o = new JsonObject
		{
			["type"] = TypeNames[(int)v.Type],
			["node_type"] = v.NodeType,
			["id"] = v.Id,
			["sector"] = v.SectorPath,
			["node"] = v.Node,
			["distance"] = MathF.Round(v.Distance, 1),
			["position"] = new JsonArray(MathF.Round(position.X, 2), MathF.Round(position.Y, 2), MathF.Round(position.Z, 2)),
			["outline_points"] = v.Shape.Outline.Length,
			["bottom"] = MathF.Round(v.Shape.Bottom, 3),
			["height"] = MathF.Round(v.Shape.Height, 3),
		};
		if (v.Shape.Solid is { } solid)
		{
			o["mesh"] = new JsonObject { ["points"] = solid.Points.Length, ["triangles"] = solid.Triangles.Length / 3, ["edges"] = solid.Edges.Length };
		}
		JsonObject? fields = v.Type switch
		{
			VolumeType.Gi or VolumeType.Env or VolumeType.Performance => Reads.TryGetValue((v.Sector, v.Node), out Read? read) ? (JsonObject)read.Fields.DeepClone() : null,
			VolumeType.Channel => InteriorFeed.TryVolume(v.Sector, v.Node) is { } c ? new JsonObject { ["channels"] = c.Channels, ["names"] = ((Enums.rendLightChannel)c.Channels).ToString() } : null,
			VolumeType.Fog => FogFeed.TryParams(v.Sector, v.Node) is { } f ? new JsonObject { ["density"] = f.DensityFactor, ["absolute"] = f.Absolute, ["density_falloff"] = f.DensityFalloff, ["blend_falloff"] = f.BlendFalloff, ["ambient_scale"] = f.AmbientScale, ["color"] = new JsonArray(f.Color.X, f.Color.Y, f.Color.Z) } : null,
			VolumeType.Probe => ReflectionProbeFeed.TryNode(v.Sector, v.Node) is { } p ? new JsonObject { ["priority"] = p.Priority, ["box_projection"] = p.BoxProjection, ["edge_scale"] = p.EdgeScale, ["hide_sky"] = p.HideSky, ["all_in_shadow"] = p.AllInShadow, ["volume_channels"] = p.VolumeChannels } : null,
			_ => null,
		};
		if (fields != null)
		{
			o["fields"] = fields;
		}
		return o;
	}
}
