// SPDX-License-Identifier: GPL-3.0-only
// A stretched mesh keeps its texture scale.
// When the user changes an object's scale, the faces whose texture would stretch get their UVs scaled
// back along the stretch through Studio's own mesh edit (uv-transform, one per group of faces), so the
// exported mod shows the same texels per metre as the piece at its first proportions. Only an object
// whose scale changes while Studio runs: a project opened, the game's objects left untouched and every
// object already stretched stay as they are. Each UV axis is judged on its own: an axis whose UVs leave
// the unit square or cover most of it repeats the texture and is rescaled; an axis whose UVs stay in a small
// band reads one region (an atlas piece, a multilayer mask region, the width of a trim) and is kept. A trim
// stretched along its length thus repeats along it, inside its band. A part with neither axis free is left
// stretched and the status bar says so.
// The deformation of a face along U: |S·dP/du| / (|dP/du| · min(S)), dP/du from its positions and UVs
// in the mesh's own space, S the object's scale. A change from S0 to S1 rescales U by d(S1) / d(S0).
// view_settings effects.keep_texture_scale (bool, default on).
// The UV rescale of one scale change is one labelled block of ops in the object's mesh edit: an empty uv-corners op
// carrying UvMark, then its uv-transform ops, written in one undo step. TextureScaleModes finds these blocks (and
// TextureSlice's) again to restore the original UVs, and keeps the per-object opt-out the pass skips here.
// When it runs: after each local document step (StudioEvents.DocumentChanged with remote = false), and when
// StudioSession stores mesh assets while a change waits for its mesh. Never on a peer's op in Live: ApplyExternal
// hands its op to Absorb, which takes the peer's scales as seen, so the peer's own compensation is not doubled and
// nothing is sent back. The scales of a project are first recorded just before its first local step (LocalEditing).
// The parts drawn by a multilayered template (MaskedChunks) come from MaterialNames' read of the mesh, off the UI thread,
// started ahead when an object is selected or placed. A stretch whose read has not ended waits for it like a mesh not
// loaded yet (Pending, MaxWaitMs); the read's end asks for a pass (StudioEvents.RecheckMeshes). The UI thread never reads.
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Threading.Tasks;
using NCWE.Core;
using NCWE.Core.MeshEditing;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

internal static class TextureScale
{
	private const string Part = "texture-scale";

	private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

	// Below this deformation a stretch is left alone.
	private const float Threshold = 0.05f;

	public static bool On { get; set; } = true;

	// The scale each project object had when last seen, by id.
	private static readonly Dictionary<string, Vector3> Seen = new();

	// Objects whose new scale waits for their mesh to load, with the scale their UVs were made for.
	private static readonly Dictionary<string, Vector3> Pending = new();

	// When each pending object started waiting for its mesh: past MaxWaitMs the stretch is left as it is.
	private static readonly Dictionary<string, long> Tries = new();

	private const long MaxWaitMs = 10000;

	// A pass skipped while a mesh edit or a drag preview was open: the next event runs it.
	private static bool _deferred;

	// For the measurements: passes run since start, by cause.
	public static long LocalPasses { get; private set; }

	public static long RemoteAbsorbs { get; private set; }

	private static long _revision = -1;

	private static Guid _project;

	// A new object that starts with the UVs of an existing one: its first scale change is compensated from the scale
	// the source's UVs were made for (the source's last seen scale, else the one given), not taken as its first sight.
	public static void Inherit(string id, string source, Vector3 sourceScale)
	{
		Seen[id] = Seen.TryGetValue(source, out Vector3 made) ? made : sourceScale;
	}

	// True while the object's new scale waits for its mesh to load.
	internal static bool IsPending(string id) => Pending.ContainsKey(id);

	// The object's texture was set for its current scale elsewhere (TextureScaleModes): nothing waits for it any more.
	internal static void Settle(string id, Vector3 scale)
	{
		Pending.Remove(id);
		Tries.Remove(id);
		Seen[id] = scale;
	}

	// Scales an object was given with another piece of its kit in its place (a wall's height): between two of them,
	// undo and redo included, nothing was stretched by hand and the texture stays as the kit draws it.
	private static readonly HashSet<(string Id, Vector3 Scale)> Laid = new();

	internal static void Lay(string id, Vector3 from, Vector3 to)
	{
		Laid.Add((id, from));
		Laid.Add((id, to));
	}

	// Subscribed once, from StudioEvents' static constructor.
	internal static void Listen()
	{
		StudioEvents.LocalEditing += Baseline;
		StudioEvents.RemoteApplied += Absorb;
		StudioEvents.DocumentChanged += remote =>
		{
			if (!remote)
			{
				Run();
			}
		};
		StudioEvents.MeshAssetsChanged += () =>
		{
			if (Pending.Count > 0 || _deferred || GapFill.Folding)
			{
				Run();
			}
		};
		StudioEvents.SelectionChanged += () =>
		{
			PrefetchSelection();
			if (_deferred)
			{
				Run();
			}
		};
	}

	// Studio's session, kept by StudioEvents from FogFeed.Update (never RepeatSection's window: its static WinUI controls
	// must not be created from here); tools/polling-check puts a stand-in here.
	internal static Func<StudioSession?> SessionOf { get; set; } = () => StudioEvents.Session;

	private static void Run()
	{
		if (SessionOf() is { } session && session.Document is EditorDocument document)
		{
			LocalPasses++;
			Tick(session, document);
		}
	}

	// Synchronous, at the head of EditorDocument.Execute: a project not seen yet gets its scales recorded as they
	// are before its first local step, so that step is compensated.
	private static void Baseline(EditorDocument document)
	{
		try
		{
			if (document.Project.Id != _project)
			{
				Record(document);
			}
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "project scales not recorded", ex);
		}
	}

	private static void Record(EditorDocument document)
	{
		_project = document.Project.Id;
		Seen.Clear();
		Laid.Clear();
		Pending.Clear();
		Tries.Clear();
		ChangeSet changes = document.Project.Changes;
		foreach (string id in changes.Added.Keys.Concat(changes.Modified.Keys))
		{
			if (document.TryGetObject(id) is { Deleted: false, Mesh: not null } placed)
			{
				Seen[id] = placed.Transform.Scale;
			}
		}
		_revision = document.Revision;
	}

	// Synchronous, inside EditorDocument.ApplyExternal after the peer's op is applied: the objects it touched take
	// their new scale as seen, and nothing waits for them any more. The peer compensated its own stretch.
	private static void Absorb(EditorDocument document, ProjectDelta delta)
	{
		try
		{
			RemoteAbsorbs++;
			if (document.Project.Id != _project)
			{
				Record(document);
				return;
			}
			foreach (string id in delta.Added.Keys.Concat(delta.Modified.Keys))
			{
				Pending.Remove(id);
				Tries.Remove(id);
				if (document.TryGetObject(id) is { Deleted: false, Mesh: not null } placed)
				{
					Seen[id] = placed.Transform.Scale;
				}
				else
				{
					Seen.Remove(id);
				}
			}
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "a peer's op not taken as seen: its scales may be compensated here", ex);
		}
	}

	// UI thread: after a local step (Run), or called directly by GapFill so its texture edits join the fill's step.
	public static void Tick(StudioSession session, EditorDocument document)
	{
		try
		{
			GapFill.FoldTick(session, document);
			if (document.Project.Id != _project)
			{
				Record(document);
				return;
			}
			if (session.MeshEditId != null
				|| session.Previews != null)
			{
				_deferred = true;
				return;
			}
			_deferred = false;
			if (document.Revision == _revision && Pending.Count == 0)
			{
				return;
			}
			bool first = _revision < 0;
			_revision = document.Revision;
			ChangeSet changes = document.Project.Changes;
			var fresh = new List<string>();
			foreach (string id in changes.Added.Keys.Concat(changes.Modified.Keys))
			{
				if (document.TryGetObject(id) is not { Deleted: false, Mesh: not null } placed)
				{
					continue;
				}
				Vector3 scale = placed.Transform.Scale;
				if (!Seen.TryGetValue(id, out Vector3 before) || first)
				{
					if (!first && !Seen.ContainsKey(id))
					{
						fresh.Add(id);
					}
					Seen[id] = scale;
					continue;
				}
				if (Vector3.Distance(scale, before) < 1e-4f && !Pending.ContainsKey(id))
				{
					continue;
				}
				Vector3 madeFor = Pending.TryGetValue(id, out Vector3 waiting) ? waiting : before;
				Seen[id] = scale;
				if (!On || Laid.Contains((id, madeFor)) && Laid.Contains((id, scale)) || TextureScaleModes.Stretches(changes, id))
				{
					Pending.Remove(id);
					continue;
				}
				Apply(session, document, id, madeFor, scale);
			}
			if (fresh.Count > 0)
			{
				TextureScaleModes.InheritInPlace(document, fresh);
				Prefetch(session, document, fresh);
			}
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "texture scale pass failed", ex);
		}
	}

	// The label that opens a block of UV rescale ops: "<UvMark> ops=<count of uv-transform ops after it>".
	public const string UvMark = "texture-scale v1";

	// The object's scale (game axes) as the relative stretch the mesh sees (view axes, the smallest axis 1), or One
	// below the threshold. Game Y is mesh Z and game Z is mesh Y.
	internal static Vector3 KeptOf(Vector3 s)
	{
		var v = new Vector3(s.X, s.Z, s.Y);
		return Deformation(v) <= Threshold ? Vector3.One : v / MathF.Max(1e-6f, MathF.Min(v.X, MathF.Min(v.Y, v.Z)));
	}

	private static void Apply(StudioSession session, EditorDocument document, string id, Vector3 from, Vector3 to)
	{
		Vector3 fromK = KeptOf(from), toK = KeptOf(to);
		if (Vector3.Distance(fromK, toK) < 1e-3f)
		{
			Pending.Remove(id);
			return;
		}
		long started = Stopwatch.GetTimestamp();
		LastMaskedMs = 0;
		try
		{
			ApplyKnown(session, document, id, from, to, fromK, toK);
		}
		finally
		{
			LastApplyMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
			StudioLog.Debug(Part, $"{id}: compensation pass {LastApplyMs:F2} ms on the UI thread, material lookup {LastMaskedMs:F2} ms");
		}
	}

	private static void ApplyKnown(StudioSession session, EditorDocument document, string id, Vector3 from, Vector3 to, Vector3 fromK, Vector3 toK)
	{
		// The parts a mask-driven material draws, read off the UI thread: until they are known the change waits.
		ISet<int>? masked = document.TryGetObject(id)?.Mesh is { Hash: not 0 } source ? MaskedChunks(session, source.Hash) : NoChunks;
		if (masked == null)
		{
			KeepWaiting(id, from, "chunk materials not read");
			return;
		}
		if (session.BeginMeshEditing(id) is not true)
		{
			StudioLog.Warn(Part, $"{id}: mesh edit refused ({session.Error}): texture left stretched");
			Pending.Remove(id);
			return;
		}
		try
		{
			string edited = session.MeshEditId ?? id;
			if (session.MeshEditResult is not EditableMesh mesh)
			{
				// Not loaded yet: the pass after the next mesh assets change tries again with the same starting scale.
				if (!KeepWaiting(edited, from, "mesh not loaded"))
				{
					return;
				}
				if (edited != id)
				{
					Seen[edited] = to;
				}
				return;
			}
			Pending.Remove(id);
			Pending.Remove(edited);
			Tries.Remove(edited);
			Seen[edited] = to;
			if (Slices(session, document, edited, ref mesh, toK, from, to, masked))
			{
				return;
			}
			var flat = new List<string>();
			ImmutableArray<MeshEditOp> block = UvBlock(mesh, fromK, toK, masked, out int done, out int groups, flat);
			if (!block.IsEmpty
				&& !(document.Project.Changes.Added.TryGetValue(edited, out AuthoredPlacement? placed) && placed.MeshEdit is { } definition
					&& SetOps(session, document, edited, definition, (definition.Ops.IsDefault ? ImmutableArray<MeshEditOp>.Empty : definition.Ops).AddRange(block), "Keep texture scale")))
			{
				StudioLog.Warn(Part, $"{edited}: the UV rescale was not written: texture left stretched");
				done = 0;
			}
			string message = UvMessage(done, flat);
			if (message.Length > 0)
			{
				session.Status = message;
			}
			StudioLog.Info(Part, $"{edited}: scale {from} -> {to}: {done} face(s) rescaled in {groups} group(s)" + (flat.Count > 0 ? $", not tiling: {string.Join(", ", flat)}" : ""));
		}
		finally
		{
			session.EndMeshEditing();
		}
	}

	// Route B (TextureSlice): a mesh whose parts all read one small region of their UVs keeps its texture by
	// slicing its straight body. An earlier block is dropped first and the new one is built from the mesh as it was
	// before it. True when nothing is left to do for this change; false leaves `mesh` (without any block) to the
	// UV rescale, which then only reports the parts it cannot rescale.
	private static bool Slices(StudioSession session, EditorDocument document, string edited, ref EditableMesh mesh, Vector3 toK, Vector3 from, Vector3 to, ISet<int> masked)
	{
		if (!document.Project.Changes.Added.TryGetValue(edited, out AuthoredPlacement? placed) || placed.MeshEdit is not { } definition)
		{
			return false;
		}
		ImmutableArray<MeshEditOp> ops = definition.Ops.IsDefault ? ImmutableArray<MeshEditOp>.Empty : definition.Ops;
		bool dropped = false;
		if (TextureSlice.FindBlock(ops) is { } found)
		{
			if (found.Start + found.Length != ops.Length)
			{
				session.Status = L.T("Texture slices left as they are: the mesh was edited after them");
				StudioLog.Warn(Part, $"{edited}: edits follow the slice block, it is left as it is");
				return true;
			}
			if (session.EditedSource(edited) is not { } source
				|| source.Mesh is not EditableMesh sourceMesh)
			{
				StudioLog.Warn(Part, $"{edited}: source mesh not available, the slice block is left as it is");
				return true;
			}
			ops = ops.RemoveRange(found.Start, found.Length);
			mesh = MeshEditor.Apply(sourceMesh, ops);
			if (!SetOps(session, document, edited, definition, ops, "Keep texture scale (slices removed)"))
			{
				return true;
			}
			dropped = true;
		}
		List<EditablePart> reading = mesh.Parts.Where(part => part.Uv0.Count > 0).ToList();
		if (reading.Count == 0 || reading.Any(part => Tiles(part, masked) != (false, false)))
		{
			return false;
		}
		if (toK == Vector3.One)
		{
			if (dropped)
			{
				session.Status = L.T("Texture slices removed");
				StudioLog.Info(Part, $"{edited}: scale {from} -> {to}: slice block removed");
			}
			return dropped;
		}
		ImmutableArray<MeshEditOp> block = TextureSlice.Build(mesh, toK, Threshold, out string info);
		if (!block.IsDefault && SetOps(session, document, edited, definition, ops.AddRange(block), "Keep texture scale (slices)"))
		{
			session.Status = L.T("Texture kept by repeating the straight body {0} times").Replace("{0}", TextureSlice.SliceCount(block).ToString());
			StudioLog.Info(Part, $"{edited}: scale {from} -> {to}: {info}");
			return true;
		}
		StudioLog.Info(Part, $"{edited}: no slicing ({info}): texture left stretched");
		return false;
	}

	// Replaces the object's whole op list in one undo step, through the session so that it redraws.
	internal static bool SetOps(StudioSession session, EditorDocument document, string id, MeshEditDefinition definition, ImmutableArray<MeshEditOp> ops, string name)
	{
		try
		{
			return session.Apply(() => document.SetMeshEdit(id, definition with { Ops = ops }, name));
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, $"{id}: setting the mesh edit failed", ex);
			return false;
		}
	}

	// The block that rescales the UVs of `mesh` from the relative stretch fromK to toK: the marker op, then one uv-transform
	// per group of faces with the same U and V factors. Empty when no face moves. `flat` gets the parts left stretched.
	internal static ImmutableArray<MeshEditOp> UvBlock(EditableMesh mesh, Vector3 fromK, Vector3 toK, ISet<int> masked, out int done, out int groupCount, List<string> flat)
	{
		var groups = new Dictionary<(float U, float V), List<(int Part, int Face)>>();
		for (int p = 0; p < mesh.Parts.Count; p++)
		{
			EditablePart part = mesh.Parts[p];
			if (part.Uv0.Count == 0)
			{
				continue;
			}
			(bool tilesU, bool tilesV) = Tiles(part, masked);
			if (!tilesU && !tilesV)
			{
				flat.Add(string.IsNullOrEmpty(part.Name) ? $"part {p}" : part.Name);
				continue;
			}
			for (int f = 0; f < part.TriangleCount; f++)
			{
				if (Gradients(part, f) is not (Vector3 du, Vector3 dv))
				{
					continue;
				}
				float ku = tilesU ? Along(du, toK) / Along(du, fromK) : 1f;
				float kv = tilesV ? Along(dv, toK) / Along(dv, fromK) : 1f;
				if (MathF.Abs(ku - 1f) < 0.005f && MathF.Abs(kv - 1f) < 0.005f)
				{
					continue;
				}
				var key = (MathF.Round(ku, 3), MathF.Round(kv, 3));
				if (!groups.TryGetValue(key, out var faces))
				{
					groups[key] = faces = new List<(int, int)>();
				}
				faces.Add((p, f));
			}
		}
		done = groups.Values.Sum(g => g.Count);
		groupCount = groups.Count;
		if (groups.Count == 0)
		{
			return ImmutableArray<MeshEditOp>.Empty;
		}
		ImmutableArray<MeshEditOp>.Builder block = ImmutableArray.CreateBuilder<MeshEditOp>(groups.Count + 1);
		block.Add(new UvCornersOp(ImmutableArray<UvFaceCorners>.Empty, 0, $"{UvMark} ops={groups.Count}"));
		foreach (var ((ku, kv), faces) in groups)
		{
			ImmutableArray<PartIndices> selection = faces.GroupBy(x => x.Part)
				.Select(g => new PartIndices(g.Key, g.Select(x => x.Face).ToImmutableArray())).ToImmutableArray();
			block.Add(new UvTransformOp(selection, Matrix3x2.CreateScale(ku, kv)));
		}
		return block.MoveToImmutable();
	}

	// The ops that keep the texture of `mesh` (a mesh without any texture-scale ops) at the relative stretch toK, from
	// the proportions its UVs were made for (One): a slice block when every part reads one small region, else a UV
	// block. Empty when nothing changes; `message` says what was done for the status bar.
	internal static ImmutableArray<MeshEditOp> KeepOps(EditableMesh mesh, Vector3 toK, ISet<int> masked, out string message)
	{
		message = "";
		if (toK == Vector3.One)
		{
			return ImmutableArray<MeshEditOp>.Empty;
		}
		List<EditablePart> reading = mesh.Parts.Where(part => part.Uv0.Count > 0).ToList();
		if (reading.Count > 0 && reading.All(part => Tiles(part, masked) == (false, false)))
		{
			ImmutableArray<MeshEditOp> slices = TextureSlice.Build(mesh, toK, Threshold, out string info);
			if (!slices.IsDefaultOrEmpty)
			{
				message = L.T("Texture kept by repeating the straight body {0} times").Replace("{0}", TextureSlice.SliceCount(slices).ToString());
				return slices;
			}
			StudioLog.Info(Part, $"no slicing ({info}): texture left stretched");
		}
		var flat = new List<string>();
		ImmutableArray<MeshEditOp> block = UvBlock(mesh, Vector3.One, toK, masked, out int done, out _, flat);
		message = UvMessage(done, flat);
		return block;
	}

	private static string UvMessage(int done, List<string> flat)
	{
		string message = done > 0 ? L.T("Texture scale kept on {0} faces").Replace("{0}", done.ToString()) : "";
		if (flat.Count > 0)
		{
			message += (message.Length > 0 ? " · " : "") + L.T("Not a tiling texture, left stretched: {0}").Replace("{0}", string.Join(", ", flat));
		}
		return message;
	}

	// The chunks of a game mesh drawn by a mask-driven material (a multilayered template) in any of its appearances, by
	// mesh hash. Read off the UI thread by MaterialNames: one read of the mesh (its slots and each appearance's chunk
	// slots) and of each external .mi once. Kept only once read: while the read runs, or after it failed, the stretch
	// waits (Apply) and a failed read is tried again at most every RetryMs. UI thread only.
	private static readonly Dictionary<ulong, HashSet<int>> Masked = new();

	// When each failed mesh was last read again.
	private static readonly Dictionary<ulong, long> Retried = new();

	// The reads a pass already waits for: each asks for one pass when it ends.
	private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Task<IReadOnlyList<MaterialName>>, object> Watched = new();

	private static readonly HashSet<int> NoChunks = new();

	private const long RetryMs = 2000;

	// At most this many selected or new objects have their materials read ahead.
	private const int PrefetchMax = 64;

	private static bool _noIndexLogged;

	// For the measurements: the UI-thread time of the last compensation pass of one object, and of its material lookup.
	public static double LastApplyMs { get; private set; }

	public static double LastMaskedMs { get; private set; }

	private static NCWE.Formats.GameArchiveIndex? IndexOf(StudioSession session) => session.Index;

	// The masked chunks once the mesh's materials are read, else null (the read is started or waited for).
	internal static ISet<int>? MaskedChunks(StudioSession session, ulong mesh)
	{
		if (Masked.TryGetValue(mesh, out HashSet<int>? known))
		{
			return known;
		}
		long started = Stopwatch.GetTimestamp();
		try
		{
			if (IndexOf(session) is not { } index)
			{
				if (!_noIndexLogged)
				{
					_noIndexLogged = true;
					StudioLog.Warn(Part, "no archive index: chunk materials not read, every part is judged by its UVs");
				}
				return NoChunks;
			}
			if (MaterialNames.TryGet(index, mesh) is { } slots && MaterialNames.ChunkSlotsOf(mesh) is { } appearances)
			{
				HashSet<int> set = MaskedOf(slots, appearances);
				Masked[mesh] = set;
				Retried.Remove(mesh);
				return set;
			}
			Task<IReadOnlyList<MaterialName>> read = MaterialNames.Of(index, mesh);
			if (read.IsCompleted)
			{
				// Ended without the chunk slots: a failed read, never taken as "no masked chunks".
				long now = Environment.TickCount64;
				if (Retried.TryGetValue(mesh, out long at) && now - at < RetryMs)
				{
					return null;
				}
				Retried[mesh] = now;
				StudioLog.Warn(Part, $"{mesh:x16}: chunk materials not read: read again, the stretch waits for them");
				read = MaterialNames.Retry(index, mesh);
				Task.Delay((int)RetryMs).ContinueWith(_ => StudioEvents.RecheckMeshes(), TaskScheduler.Default);
			}
			if (!Watched.TryGetValue(read, out _))
			{
				Watched.Add(read, NoChunks);
				read.ContinueWith(_ => StudioEvents.RecheckMeshes(), TaskScheduler.Default);
			}
			return null;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, $"{mesh:x16}: chunk materials not read: the stretch waits for the next pass", ex);
			return null;
		}
		finally
		{
			LastMaskedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
		}
	}

	// The chunks whose slot, in any appearance, ends its material chain on a multilayered template.
	public static HashSet<int> MaskedOf(IReadOnlyList<MaterialName> slots, IReadOnlyList<string[]> appearances)
	{
		var masked = new HashSet<int>();
		foreach (string[] chunks in appearances)
		{
			for (int i = 0; i < chunks.Length; i++)
			{
				if (MaterialNames.Find(slots, chunks[i]) is { } slot && (slot.Template ?? slot.Base) is { } template
					&& template.Contains("multilayer", StringComparison.OrdinalIgnoreCase))
				{
					masked.Add(i);
				}
			}
		}
		return masked;
	}

	// Starts the material reads of these objects' meshes off the UI thread, so a later stretch finds them read.
	internal static void Prefetch(StudioSession session, EditorDocument document, IEnumerable<string> ids)
	{
		try
		{
			if (IndexOf(session) is not { } index)
			{
				return;
			}
			foreach (string id in ids.Take(PrefetchMax))
			{
				if (document.TryGetObject(id)?.Mesh is { Hash: not 0 } mesh && !Masked.ContainsKey(mesh.Hash))
				{
					MaterialNames.Of(index, mesh.Hash);
				}
			}
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "chunk materials not read ahead: a stretch reads them then", ex);
		}
	}

	// The selection's materials, read ahead (SelectionChanged).
	private static void PrefetchSelection()
	{
		if (SessionOf() is { } session && session.Document is EditorDocument document
			&& session.SelectedIds is IEnumerable<string> ids)
		{
			Prefetch(session, document, ids);
		}
	}

	// Keeps a change waiting for the next pass, at most MaxWaitMs from its first try; false (and logged) once that is past.
	private static bool KeepWaiting(string key, Vector3 from, string what)
	{
		long now = Environment.TickCount64;
		if (!Tries.TryGetValue(key, out long since))
		{
			Tries[key] = since = now;
		}
		if (now - since > MaxWaitMs)
		{
			StudioLog.Warn(Part, $"{key}: {what} after {MaxWaitMs / 1000} s: texture left stretched");
			Pending.Remove(key);
			Tries.Remove(key);
			return false;
		}
		Pending[key] = from;
		return true;
	}

	// How far the scale is from uniform: max / min - 1.
	private static float Deformation(Vector3 s)
	{
		float min = MathF.Min(s.X, MathF.Min(s.Y, s.Z)), max = MathF.Max(s.X, MathF.Max(s.Y, s.Z));
		return min <= 1e-6f ? 0f : max / min - 1f;
	}

	// How much a mesh-space direction lengthens under the relative scale k.
	private static float Along(Vector3 direction, Vector3 k) => (direction * k).Length() / MathF.Max(1e-9f, direction.Length());

	// dP/du and dP/dv of a triangle, in the mesh's own space; null for a degenerate UV triangle.
	private static (Vector3, Vector3)? Gradients(EditablePart part, int face)
	{
		var (a, b, c) = part.Triangle(face);
		Vector3 e1 = part.Positions[b] - part.Positions[a], e2 = part.Positions[c] - part.Positions[a];
		Vector2 d1 = part.Uv0[b] - part.Uv0[a], d2 = part.Uv0[c] - part.Uv0[a];
		float det = d1.X * d2.Y - d2.X * d1.Y;
		if (MathF.Abs(det) < 1e-10f)
		{
			return null;
		}
		return ((e1 * d2.Y - e2 * d1.Y) / det, (e2 * d1.X - e1 * d2.X) / det);
	}

	// Per UV axis: true when the part's UVs leave the unit square on it or cover most of it. A part drawn by a
	// mask-driven material never tiles: the game's multilayered shader reads its mask and its layers at frac(UV0),
	// so its UVs past 1 wrap the mask on purpose, and a rescale would read other regions of the mask.
	private static (bool U, bool V) Tiles(EditablePart part, ISet<int> masked)
	{
		if (masked.Contains(part.Chunk))
		{
			return (false, false);
		}
		Vector2 min = new(float.MaxValue), max = new(float.MinValue);
		foreach (Vector2 uv in part.Uv0)
		{
			min = Vector2.Min(min, uv);
			max = Vector2.Max(max, uv);
		}
		bool Free(float low, float high) => low < -0.02f || high > 1.02f || high - low >= 0.9f;
		return (Free(min.X, max.X), Free(min.Y, max.Y));
	}
}
