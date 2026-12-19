// SPDX-License-Identifier: GPL-3.0-only
// Cropping a copy of the gap fill instead of stretching it.
// A cropped copy keeps the source's own size and texture density: its vertices past the cut plane slide onto the
// plane (a translation per distinct position, so normals and tangents stay), and the faces they touch get their UVs
// scaled by the factor their shape changed by, which is what Keep texture scale does for a stretch. The edit goes
// through Studio's own mesh edit of the copy, so it is an ordinary project mesh, undone with the fill.
// A copy whose mesh is not loaded yet waits and is edited on a later pass (GapFill.FoldTick, run by TextureScale after a
// local step or a mesh assets change, StudioEvents).
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Numerics;
using NCWE.Core;
using NCWE.Studio.Session;
using NCWE.Core.MeshEditing;

namespace NCWE.Studio;

internal static class GapFillTrim
{
	private const string Part = "gap-fill";

	private const long MaxWaitMs = 10000;

	// More distinct end positions than this is not a straight piece: it is left uncropped.
	private const int MaxPlanes = 16;

	// The crop of one axis: the mesh's view axis, which end stays, and the length kept (in mesh units).
	internal readonly record struct Cut(int Axis, bool KeepMin, float Keep);

	private static readonly Dictionary<string, Cut[]> Pending = new();

	// When each queued copy started waiting for its mesh.
	private static readonly Dictionary<string, long> Tries = new();

	internal static bool IsPending(string id) => Pending.ContainsKey(id);

	internal static void Queue(string id, Cut[] cuts)
	{
		Pending[id] = cuts;
	}

	// UI thread. Crops every queued copy whose mesh is loaded; the others wait.
	internal static void Tick(StudioSession session, EditorDocument document)
	{
		if (Pending.Count == 0)
		{
			return;
		}
		if (session.MeshEditId != null)
		{
			return;
		}
		foreach (string id in Pending.Keys.ToList())
		{
			try
			{
				if (document.TryGetObject(id) is not { Deleted: false, Mesh: not null })
				{
					Drop(id);
					continue;
				}
				Crop(session, id, Pending[id]);
			}
			catch (Exception ex)
			{
				StudioLog.Error(Part, $"{id}: the crop failed", ex);
				Drop(id);
			}
		}
	}

	private static void Drop(string id)
	{
		Pending.Remove(id);
		Tries.Remove(id);
	}

	private static void Crop(StudioSession session, string id, Cut[] cuts)
	{
		if (!session.BeginMeshEditing(id))
		{
			StudioLog.Warn(Part, $"{id}: mesh edit refused ({session.Error}): the copy keeps its full length");
			Drop(id);
			return;
		}
		try
		{
			if (session.MeshEditResult is not EditableMesh mesh)
			{
				long now = Environment.TickCount64;
				if (!Tries.TryGetValue(id, out long since))
				{
					Tries[id] = since = now;
				}
				if (now - since > MaxWaitMs)
				{
					StudioLog.Warn(Part, $"{id}: mesh not loaded after {MaxWaitMs / 1000} s: the copy keeps its full length");
					Drop(id);
				}
				return;
			}
			Drop(id);
			Func<MeshEditOp, string, bool> run = session.MeshEditDo;
			string info = Apply(mesh, cuts, run);
			StudioLog.Info(Part, $"{id}: {info}");
		}
		finally
		{
			session.EndMeshEditing();
		}
	}

	// The crop edits on `mesh`, handed to `run` one op at a time. Returns what was done, for the log.
	internal static string Apply(EditableMesh mesh, Cut[] cuts, Func<MeshEditOp, string, bool> run)
	{
		// Position of every vertex after the cuts, to measure the faces' new shape.
		var after = mesh.Parts.Select(p => p.Positions.ToArray()).ToArray();
		var touched = mesh.Parts.Select(p => new bool[p.Positions.Count]).ToArray();
		int planes = 0;
		var summary = new List<string>();
		foreach (Cut cut in cuts)
		{
			float min = float.MaxValue, max = float.MinValue;
			foreach (Vector3[] part in after)
			{
				foreach (Vector3 v in part)
				{
					float c = Component(v, cut.Axis);
					min = MathF.Min(min, c);
					max = MathF.Max(max, c);
				}
			}
			float plane = cut.KeepMin ? min + cut.Keep : max - cut.Keep;
			if (cut.Keep >= max - min - 1e-4f || cut.Keep <= 1e-4f)
			{
				summary.Add($"axis {cut.Axis}: nothing to crop");
				continue;
			}
			var groups = new SortedDictionary<float, List<(int Part, int Vertex)>>();
			for (int p = 0; p < after.Length; p++)
			{
				for (int v = 0; v < after[p].Length; v++)
				{
					float c = Component(after[p][v], cut.Axis);
					if (cut.KeepMin ? c > plane + 1e-5f : c < plane - 1e-5f)
					{
						float key = MathF.Round(c, 4);
						if (!groups.TryGetValue(key, out List<(int, int)>? list))
						{
							groups[key] = list = new List<(int, int)>();
						}
						list.Add((p, v));
					}
				}
			}
			if (groups.Count == 0 || groups.Count > MaxPlanes)
			{
				summary.Add($"axis {cut.Axis}: {groups.Count} end positions, not cropped");
				continue;
			}
			foreach ((float key, List<(int Part, int Vertex)> list) in groups)
			{
				ImmutableArray<PartIndices> selection = list.GroupBy(x => x.Part).Select(g => new PartIndices(g.Key, g.Select(x => x.Vertex).ToImmutableArray())).ToImmutableArray();
				Vector3 shift = With(Vector3.Zero, cut.Axis, plane - key);
				if (run(new TransformVerticesOp(selection, Matrix4x4.CreateTranslation(shift)), "Trim copy"))
				{
					planes++;
					foreach ((int p, int v) in list)
					{
						after[p][v] = With(after[p][v], cut.Axis, plane);
						touched[p][v] = true;
					}
				}
			}
			summary.Add($"axis {cut.Axis}: {max - min:0.###} to {cut.Keep:0.###}");
		}
		int faces = Uvs(mesh, after, touched, run);
		return $"cropped ({string.Join(", ", summary)}), {planes} plane(s) moved, {faces} face(s) re-scaled in UV";
	}

	// The UV scale of every touched face: how much its dP/du and dP/dv changed, so the texture keeps its density.
	private static int Uvs(EditableMesh mesh, Vector3[][] after, bool[][] touched, Func<MeshEditOp, string, bool> run)
	{
		var groups = new Dictionary<(float U, float V), List<(int Part, int Face)>>();
		for (int p = 0; p < mesh.Parts.Count; p++)
		{
			EditablePart part = mesh.Parts[p];
			if (part.Uv0.Count == 0)
			{
				continue;
			}
			(bool tilesU, bool tilesV) = Tiles(part);
			if (!tilesU && !tilesV)
			{
				continue;
			}
			for (int f = 0; f < part.TriangleCount; f++)
			{
				var (a, b, c) = part.Triangle(f);
				if (!touched[p][a] && !touched[p][b] && !touched[p][c])
				{
					continue;
				}
				if (Gradients(part.Positions, part, f) is not (Vector3 du0, Vector3 dv0) || Gradients(after[p], part, f) is not (Vector3 du1, Vector3 dv1))
				{
					continue;
				}
				float ku = tilesU && du0.Length() > 1e-9f ? du1.Length() / du0.Length() : 1f;
				float kv = tilesV && dv0.Length() > 1e-9f ? dv1.Length() / dv0.Length() : 1f;
				if (MathF.Abs(ku - 1f) < 0.005f && MathF.Abs(kv - 1f) < 0.005f)
				{
					continue;
				}
				var key = (MathF.Round(ku, 3), MathF.Round(kv, 3));
				if (!groups.TryGetValue(key, out List<(int, int)>? faces))
				{
					groups[key] = faces = new List<(int, int)>();
				}
				faces.Add((p, f));
			}
		}
		int done = 0;
		foreach (((float ku, float kv), List<(int Part, int Face)> faces) in groups)
		{
			ImmutableArray<PartIndices> selection = faces.GroupBy(x => x.Part).Select(g => new PartIndices(g.Key, g.Select(x => x.Face).ToImmutableArray())).ToImmutableArray();
			if (run(new UvTransformOp(selection, Matrix3x2.CreateScale(ku, kv)), "Keep texture scale"))
			{
				done += faces.Count;
			}
		}
		return done;
	}

	private static float Component(Vector3 v, int axis) => axis == 0 ? v.X : axis == 1 ? v.Y : v.Z;

	private static Vector3 With(Vector3 v, int axis, float value) => axis == 0 ? new Vector3(value, v.Y, v.Z) : axis == 1 ? new Vector3(v.X, value, v.Z) : new Vector3(v.X, v.Y, value);

	// dP/du and dP/dv of a triangle from the given positions and the part's UVs; null for a degenerate UV triangle.
	private static (Vector3, Vector3)? Gradients(IReadOnlyList<Vector3> positions, EditablePart part, int face)
	{
		var (a, b, c) = part.Triangle(face);
		Vector3 e1 = positions[b] - positions[a], e2 = positions[c] - positions[a];
		Vector2 d1 = part.Uv0[b] - part.Uv0[a], d2 = part.Uv0[c] - part.Uv0[a];
		float det = d1.X * d2.Y - d2.X * d1.Y;
		if (MathF.Abs(det) < 1e-10f)
		{
			return null;
		}
		return ((e1 * d2.Y - e2 * d1.Y) / det, (e2 * d1.X - e1 * d2.X) / det);
	}

	// Per UV axis: true when the part's UVs leave the unit square on it or cover most of it (the texture repeats).
	private static (bool U, bool V) Tiles(EditablePart part)
	{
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
