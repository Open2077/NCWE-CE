// SPDX-License-Identifier: GPL-3.0-only
// Filling the gaps between kit pieces with the same asset.
// This file is the Studio side of GapSolver (GapFillSolver.cs): it reads the pieces' oriented boxes, lists the
// gaps, makes each gap's plan, and applies the plans in one undo step. The copies go through Studio's own
// CapturePrefab and PlacePrefabs, as Repeat does, with a per-copy scale that stretches the source along its box
// axis nearest the gap. A stretched copy is handed to TextureScale so its texture keeps the source's scale.
// The request/answer shape is in GapFillChecks.cs (view_settings {"check_fill": {...}}).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

public static class GapFill
{
	private const string Part = "gap-fill";

	private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

	// Most pieces one request reads: the gap search compares pairs.
	public const int MaxPieces = 200;

	internal sealed class Entry
	{
		public string Id = "";

		public ScenePlacement Item = null!;

		public OBox Box;
	}

	internal sealed class Found
	{
		public Gap Gap = null!;

		public Entry A = null!, B = null!;

		public Entry? Source;

		public FillPlan Plan = new();

		// Set when the gap cannot be applied with the others of the request.
		public string? Skipped;

		public IReadOnlyList<string> Created = Array.Empty<string>();

		public bool Applied;
	}

	internal sealed class Settings
	{
		public FillOptions Options = new();

		// "a", "b", or the id of an object holding the asset.
		public string Source = "a";

		public float MaxGap = 60f;
	}

	// The pieces named by the ids (the selection when none), with their boxes. A piece that is not a mesh or not
	// loaded is left out and said in the notes.
	internal static List<Entry> Collect(StudioSession session, IReadOnlyList<string> ids, List<string> notes)
	{
		var entries = new List<Entry>();
		if (session.Document is not EditorDocument document)
		{
			notes.Add("no document");
			return entries;
		}
		foreach (string id in ids.Distinct())
		{
			if (entries.Count >= MaxPieces)
			{
				notes.Add($"more than {MaxPieces} pieces: the rest is left out");
				break;
			}
			if (document.TryGetObject(id) is not { Deleted: false } item)
			{
				notes.Add($"{id}: no such object");
				continue;
			}
			if (item.Mesh == null)
			{
				notes.Add($"{id}: not a mesh, left out");
				continue;
			}
			if (AnnotateMarks.ObjectCorners(session, id) is not { } corners || OBox.FromCorners(corners) is not { } box)
			{
				notes.Add($"{id}: not loaded, move the camera closer");
				continue;
			}
			entries.Add(new Entry { Id = id, Item = item, Box = box });
		}
		return entries;
	}

	internal static Entry? EntryOf(StudioSession session, string id)
	{
		if (session.Document is not EditorDocument document
			|| document.TryGetObject(id) is not { Deleted: false, Mesh: not null } item
			|| AnnotateMarks.ObjectCorners(session, id) is not { } corners || OBox.FromCorners(corners) is not { } box)
		{
			return null;
		}
		return new Entry { Id = id, Item = item, Box = box };
	}

	// The gaps among the entries, each with its plan. `only` keeps one pair (its two ids).
	internal static List<Found> Analyse(StudioSession session, List<Entry> entries, Settings settings, List<string> notes, (string, string)? only = null)
	{
		var found = new List<Found>();
		var boxes = entries.Select(e => e.Box).ToList();
		List<Gap> gaps = GapSolver.FindGaps(boxes, settings.MaxGap, notes);
		if (settings.Options.Region && settings.Options.Flush != FillFlush.Aim)
		{
			gaps = HoleMerge.MergeHoles(gaps);
		}
		Dictionary<string, Entry> extra = new();
		var families = new Dictionary<(string, int), List<FamilyMember>?>();
		foreach (Gap gap in gaps)
		{
			Entry a = entries[gap.A], b = entries[gap.B];
			if (only is { } pair && !((a.Id == pair.Item1 && b.Id == pair.Item2) || (a.Id == pair.Item2 && b.Id == pair.Item1)))
			{
				continue;
			}
			Entry? source = settings.Source switch
			{
				"a" => a,
				"b" => b,
				var id => extra.TryGetValue(id, out Entry? known) ? known : (extra[id] = entries.FirstOrDefault(e => e.Id == id) ?? EntryOf(session, id)!),
			};
			var item = new Found { Gap = gap, A = a, B = b, Source = source };
			if (source == null)
			{
				item.Plan.Refused = $"source {settings.Source} is not a loaded mesh";
			}
			else
			{
				List<FamilyMember>? family = null;
				if (settings.Options.Style == FillStyle.Family)
				{
					int axis = GapSolver.AxisNear(source.Box, gap.Dir, out _);
					if (!families.TryGetValue((source.Id, axis), out family))
					{
						families[(source.Id, axis)] = family = GapFillKit.Members(session, source, axis);
					}
				}
				item.Plan = GapSolver.MakePlan(gap, a.Box, b.Box, source.Box, settings.Options, family);
			}
			found.Add(item);
		}
		found.Sort((x, y) => x.Gap.A != y.Gap.A ? x.Gap.A.CompareTo(y.Gap.A) : x.Gap.B.CompareTo(y.Gap.B));
		return found;
	}

	// The scale component of the object that stretches its box axis `f`: the local game axis the box axis comes from.
	internal static int ScaleComponent(Entry source, int f)
	{
		Vector3 u = source.Box.Axis(f);
		int best = 0;
		float bestDot = -1;
		for (int j = 0; j < 3; j++)
		{
			float dot = MathF.Abs(Vector3.Dot(Vector3.Transform(j == 0 ? Vector3.UnitX : j == 1 ? Vector3.UnitY : Vector3.UnitZ, source.Item.Transform.Rotation), u));
			if (dot > bestDot)
			{
				bestDot = dot;
				best = j;
			}
		}
		return best;
	}

	// The placement of copy `piece` of a fill plan: what PlacePrefabs takes (the captured source sits at its own
	// origin, so position, rotation and scale factors replace the source's).
	internal static PlacementTransform CopyTransform(Entry source, FillPlan plan, FillPiece piece)
	{
		OBox box = plan.Members != null && piece.Member > 0 ? plan.Members[piece.Member].Box : source.Box;
		Vector3 origin = GapSolver.Origin(box, source.Item.Transform.Position, plan.FillAxis, piece.K, plan.SecondAxis, piece.K2, plan.Turn, piece.Place);
		Vector3 factors = Vector3.One;
		factors = WithComponent(factors, ScaleComponent(source, plan.FillAxis), piece.K);
		if (plan.SecondAxis >= 0)
		{
			factors = WithComponent(factors, ScaleComponent(source, plan.SecondAxis), piece.K2);
		}
		return new PlacementTransform(origin, plan.Turn, factors);
	}

	private static Vector3 WithComponent(Vector3 v, int component, float value) =>
		component == 0 ? new Vector3(value, v.Y, v.Z) : component == 1 ? new Vector3(v.X, value, v.Z) : new Vector3(v.X, v.Y, value);

	// The mesh the piece is made of: the source's own, or a sibling length of its kit.
	private static GapFillKit.Tagged? MemberOf(FillPlan plan, FillPiece piece) =>
		plan.Members != null && piece.Member > 0 ? plan.Members[piece.Member].Tag as GapFillKit.Tagged : null;

	// Applies the chosen gaps in one undo step. Fills are grouped by source object, one PlacePrefabs each; a move of
	// B closer is a Transform. A gap that touches a piece another chosen gap moves is skipped.
	internal static int Apply(StudioSession session, EditorDocument document, List<Found> chosen)
	{
		Type type = session.GetType();
		int depth = LinkedGroups.UndoDepth(document);
		var moved = new HashSet<string>(chosen.Where(f => f.Plan.Action == "move_b").Select(f => f.B.Id));
		foreach (Found f in chosen.Where(f => f.Plan.Action == "fill" && (moved.Contains(f.A.Id) || moved.Contains(f.B.Id))))
		{
			f.Skipped = "touches a piece that another gap moves closer: apply it on its own after";
		}
		int steps = 0;
		string? before = document.DefaultFolder;
		var outliner = session.Outliner;
		try
		{
			foreach (var group in chosen.Where(f => f.Plan.Action == "fill" && f.Skipped == null && f.Source != null).GroupBy(f => f.Source!.Id))
			{
				Entry source = group.First().Source!;
				// The copies by the mesh they are made of: the source's own, or a sibling length of its kit.
				var byMesh = new Dictionary<string, List<(Found Found, FillPiece Piece)>>();
				foreach (Found f in group)
				{
					foreach (FillPiece piece in f.Plan.Pieces)
					{
						string key = MemberOf(f.Plan, piece)?.Path ?? "";
						if (!byMesh.TryGetValue(key, out List<(Found, FillPiece)>? list))
						{
							byMesh[key] = list = new List<(Found, FillPiece)>();
						}
						list.Add((f, piece));
					}
				}
				int copies = byMesh.Values.Sum(l => l.Count);
				string folder = $"{source.Item.Name} fill";
				string undo = L.F("Fill gap ×{0}", copies);
				string? sourceFolder = outliner?.FolderOf(source.Id);
				if (outliner != null && LinkedGroups.OuterGroup(outliner, sourceFolder) is { } linked)
				{
					sourceFolder = outliner.Folders.TryGetValue(linked, out OutlinerFolder? g) ? g.Parent : null;
				}
				StudioSession.Prefab source0 = session.CapturePrefab(new List<string> { source.Id }, "Fill", source.Item.Transform.Position).Prefab;
				document.DefaultFolder = sourceFolder;
				foreach ((string key, List<(Found Found, FillPiece Piece)> owners) in byMesh)
				{
					var places = owners.Select(o => CopyTransform(source, o.Found.Plan, o.Piece)).ToList();
					StudioSession.Prefab prefab = key.Length == 0 ? source0 : SwapMesh(source0, MemberOf(owners[0].Found.Plan, owners[0].Piece)!);
					PrefabGroup.ArmGroup(folder);
					IReadOnlyList<string>? created;
					try
					{
						created = session.PlacePrefabs(prefab, places, undo, true);
					}
					finally
					{
						PrefabGroup.ArmGroup(null);
						PrefabGroup.End();
					}
					if (created == null || created.Count != places.Count)
					{
						StudioLog.Warn(Part, $"{source.Id}: {places.Count} copies asked, {created?.Count ?? 0} placed");
						foreach (Found f in owners.Select(o => o.Found).Distinct())
						{
							f.Skipped = "the copies were not placed";
						}
						continue;
					}
					steps++;
					var perGap = new Dictionary<Found, List<string>>();
					for (int i = 0; i < created.Count; i++)
					{
						(Found f, FillPiece piece) = owners[i];
						if (!perGap.TryGetValue(f, out List<string>? list))
						{
							perGap[f] = list = new List<string>();
						}
						list.Add(created[i]);
						if (MathF.Abs(piece.K - 1f) > 1e-4f || MathF.Abs(piece.K2 - 1f) > 1e-4f)
						{
							TextureScale.Inherit(created[i], source.Id, source.Item.Transform.Scale);
						}
						if (CutsOf(source, f, piece) is { Length: > 0 } cuts)
						{
							GapFillTrim.Queue(created[i], cuts);
						}
					}
					foreach ((Found f, List<string> ids) in perGap)
					{
						f.Created = f.Created.Concat(ids).ToList();
						f.Applied = true;
					}
					StudioLog.Info(Part, $"{places.Count} copies of {(key.Length == 0 ? source.Id : key)} placed in “{folder}”");
				}
			}
			GapFillTrim.Tick(session, document);
			// The crops above and the texture edits of the stretched copies now, so that they join the fill's undo step.
			TextureScale.Tick(session, document);
			foreach (Found f in chosen.Where(f => f.Plan.Action == "move_b"))
			{
				ScenePlacement item = f.B.Item;
				if (!item.CanEdit)
				{
					f.Skipped = "B cannot be edited";
					continue;
				}
				PlacementTransform t = item.Transform;
				var to = new PlacementTransform(t.Position + f.Plan.MoveB, t.Rotation, t.Scale);
				Action move = () => document.Transform(f.B.Id, to);
				session.Apply(move);
				f.Applied = true;
				steps++;
				StudioLog.Info(Part, $"{f.B.Id} moved by {f.Plan.MoveB} to close a {f.Gap.Length * 1000f:0.#} mm gap");
			}
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "gap fill failed", ex);
			throw;
		}
		finally
		{
			document.DefaultFolder = before;
		}
		// The copies, their texture edits and the moves are one step: Undo takes the whole fill back.
		MergeAbove(document, depth);
		var late = chosen.SelectMany(f => f.Created).Where(id => TextureScale.IsPending(id) || GapFillTrim.IsPending(id)).ToList();
		if (late.Count > 0)
		{
			_fold = new Fold { Document = document, Depth = depth, Ids = late };
		}
		return steps;
	}

	// Stretches one piece to `to` (position and scale) as one undo step: the transform, its texture edit and the
	// later ones of a mesh not loaded yet are folded together.
	internal static void ApplyStretch(StudioSession session, EditorDocument document, Entry piece, PlacementTransform to)
	{
		Type type = session.GetType();
		int depth = LinkedGroups.UndoDepth(document);
		try
		{
			Action move = () => document.Transform(piece.Id, to);
			session.Apply(move);
			TextureScale.Tick(session, document);
			MergeAbove(document, depth);
			if (TextureScale.IsPending(piece.Id))
			{
				_fold = new Fold { Document = document, Depth = depth, Ids = new List<string> { piece.Id } };
			}
			StudioLog.Info(Part, $"{piece.Id} stretched to scale {to.Scale}");
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "stretch failed", ex);
			throw;
		}
	}

	// The crops a piece asks for: along the fill axis and the second axis, from the end that meets the neighbour.
	private static GapFillTrim.Cut[] CutsOf(Entry source, Found f, FillPiece piece)
	{
		var cuts = new List<GapFillTrim.Cut>();
		FillPlan plan = f.Plan;
		OBox box = plan.Members != null && piece.Member > 0 ? plan.Members[piece.Member].Box : source.Box;
		Vector3 scale = source.Item.Transform.Scale;
		if (piece.Trim)
		{
			cuts.Add(new GapFillTrim.Cut(plan.FillAxis, Vector3.Dot(box.Axis(plan.FillAxis), f.Gap.Dir) > 0f, piece.Length / GapFillKit.ViewScale(scale, plan.FillAxis)));
		}
		if (piece.TrimG && plan.SecondAxis >= 0)
		{
			cuts.Add(new GapFillTrim.Cut(plan.SecondAxis, Vector3.Dot(box.Axis(plan.SecondAxis), plan.SecondDir) > 0f, piece.LengthG / GapFillKit.ViewScale(scale, plan.SecondAxis)));
		}
		return cuts.ToArray();
	}

	// The prefab with its mesh replaced by another length of the kit.
	private static StudioSession.Prefab SwapMesh(StudioSession.Prefab prefab, GapFillKit.Tagged member)
	{
		var reference = new MeshReference(member.Hash, member.Path, member.Appearance);
		StudioSession.PrefabItem item = prefab.Items.First() with
		{
			Mesh = reference,
			Name = System.IO.Path.GetFileNameWithoutExtension(member.Path.Replace('/', '\\')),
		};
		return prefab with { Items = System.Collections.Immutable.ImmutableArray.Create(item) };
	}

	private sealed class Fold
	{
		public EditorDocument Document = null!;

		public int Depth;

		public List<string> Ids = new();

		public long Since = Environment.TickCount64;
	}

	// The copies whose mesh was not loaded when they were placed: their texture edits come on later passes (after
	// a mesh assets change, StudioEvents) and are folded into the fill's undo step once done.
	private static Fold? _fold;

	// Past this the texture edits keep their own undo steps (checked at the next pass).
	private const long FoldMs = 20000;

	// True while a fill waits for the texture edits of its copies.
	internal static bool Folding => _fold != null;

	private static readonly string[] FoldNames = { "Edit mesh", "Keep texture scale", "Trim copy", "Selection" };

	// UI thread, at the start of every TextureScale.Tick, with its session.
	internal static void FoldTick(StudioSession session, EditorDocument document)
	{
		if (_fold is not { } fold)
		{
			return;
		}
		GapFillTrim.Tick(session, document);
		try
		{
			if (fold.Document != document || Environment.TickCount64 - fold.Since > FoldMs)
			{
				StudioLog.Warn(Part, "the texture edits of the fill did not finish in time: they keep their own undo steps");
				_fold = null;
				return;
			}
			if (fold.Ids.Any(TextureScale.IsPending))
			{
				return;
			}
			_fold = null;
			int extra = LinkedGroups.UndoDepth(document) - (fold.Depth + 1);
			if (extra <= 0)
			{
				return;
			}
			if (UndoNames(document, extra).Any(n => !FoldNames.Any(n.StartsWith)))
			{
				StudioLog.Warn(Part, "another edit followed the fill: its texture steps keep their own undo steps");
				return;
			}
			MergeAbove(document, fold.Depth);
		}
		catch (Exception ex)
		{
			_fold = null;
			StudioLog.Error(Part, "folding the texture steps failed", ex);
		}
	}

	private static void MergeAbove(EditorDocument document, int depth)
	{
		for (int guard = 0; LinkedGroups.UndoDepth(document) > depth + 1 && guard < 4096; guard++)
		{
			if (!LinkedGroups.MergeLastTwo(document))
			{
				StudioLog.Warn(Part, "the undo steps of the fill could not be merged");
				return;
			}
		}
	}

	// The names of the newest undo steps, newest first.
	internal static List<string> UndoNames(EditorDocument document, int count)
	{
		return document._undo.Take(count).Select(c => c.Name ?? "?").ToList();
	}
}
