// SPDX-License-Identifier: GPL-3.0-only
// A stretched piece whose UVs read one small region keeps its texture by
// slicing its straight body.
// TextureScale leaves such a part stretched (a multilayer kit piece reads a small island of a shared mask, so
// scaling its UVs would leave the island). Here the piece keeps the object's scale and its mesh changes instead,
// with Studio's own mesh edits: the ends (caps, bevels, mouldings) shrink by 1/r so the object's scale gives back
// their real size, and the prismatic body between them is cut into k slices that each read the body's original
// UVs again. Every new UV is the source mesh's UV at a source point, so no island is ever left.
// The block is one marker op (an empty uv-corners op carrying the label), the vertex maps, the slice cuts with the
// ring translations that close them, and one uv-corners op. FindBlock finds it again so that a later rescale
// drops it and builds a new one from the mesh as it was before.
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Numerics;
using NCWE.Core;
using NCWE.Core.MeshEditing;

namespace NCWE.Core;

public static class TextureSlice
{
	private const string Part = "texture-slice";

	// The label of the marker op that opens a block: "<Mark> ops=<count of ops in the block> r=... k=...".
	public const string Mark = "ml-stretch v1";

	// A face whose normal leans more than 5 degrees from the stretch axis is a feature (cap, bevel, moulding).
	private const float FeatureSlope = 0.0872f;

	// Heights closer than this are the same row of vertices.
	private const float RowTolerance = 1e-4f;

	// Half the thickness of the slab a slice cut removes before the two rings are brought together.
	private const float SlabHalf = 1e-4f;

	private const float RingTolerance = 3e-5f;

	private const int MaxSlices = 32;

	// The block's start and length in an op list, when it is there and complete.
	public static (int Start, int Length)? FindBlock(ImmutableArray<MeshEditOp> ops)
	{
		if (ops.IsDefaultOrEmpty)
		{
			return null;
		}
		for (int i = ops.Length - 1; i >= 0; i--)
		{
			if (ops[i] is UvCornersOp { Parts.IsDefaultOrEmpty: true } marker && marker.Label.StartsWith(Mark, StringComparison.Ordinal))
			{
				int at = marker.Label.IndexOf("ops=", StringComparison.Ordinal);
				if (at >= 0)
				{
					string number = new string(marker.Label.Skip(at + 4).TakeWhile(char.IsDigit).ToArray());
					if (int.TryParse(number, out int length) && length > 0 && i + length <= ops.Length)
					{
						return (i, length);
					}
				}
			}
		}
		return null;
	}

	// The slice count a block was built with.
	public static int SliceCount(ImmutableArray<MeshEditOp> block)
	{
		if (!block.IsDefaultOrEmpty && block[0] is UvCornersOp marker)
		{
			int at = marker.Label.IndexOf("k=", StringComparison.Ordinal);
			if (at >= 0 && int.TryParse(new string(marker.Label.Skip(at + 2).TakeWhile(char.IsDigit).ToArray()), out int slices))
			{
				return slices;
			}
		}
		return 0;
	}

	// The block that keeps the texture of `mesh` when the object's scale relative to its smallest axis is
	// `ratio`, or default with the reason in `info` when the piece has no straight body to slice.
	public static ImmutableArray<MeshEditOp> Build(EditableMesh mesh, Vector3 ratio, float threshold, out string info)
	{
		try
		{
			return Slice(mesh, ratio, threshold, out info);
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "slicing the body failed", ex);
			info = ex.Message;
			return default;
		}
	}

	private static ImmutableArray<MeshEditOp> Slice(EditableMesh mesh, Vector3 ratio, float threshold, out string info)
	{
		int axis = -1;
		for (int i = 0; i < 3; i++)
		{
			if (Get(ratio, i) > 1f + threshold)
			{
				if (axis >= 0)
				{
					info = "two stretched axes";
					return default;
				}
				axis = i;
			}
		}
		if (axis < 0)
		{
			info = "no stretched axis";
			return default;
		}
		float r = Get(ratio, axis);

		// The extent along the axis and the feature faces' intervals.
		float low = float.MaxValue, high = float.MinValue;
		var features = new List<(float Lo, float Hi)>();
		foreach (EditablePart part in mesh.Parts)
		{
			for (int f = 0; f < part.TriangleCount; f++)
			{
				var (a, b, c) = part.Triangle(f);
				float ha = Get(part.Positions[a], axis), hb = Get(part.Positions[b], axis), hc = Get(part.Positions[c], axis);
				float lo = MathF.Min(ha, MathF.Min(hb, hc)), hi = MathF.Max(ha, MathF.Max(hb, hc));
				low = MathF.Min(low, lo);
				high = MathF.Max(high, hi);
				if (Leans(part.FaceCross(f), axis))
				{
					features.Add((lo, hi));
				}
			}
		}
		float height = high - low;
		if (!(height > 1e-3f))
		{
			info = "empty mesh";
			return default;
		}

		// The longest gap between the merged feature intervals is the prismatic body.
		features.Sort((x, y) => x.Lo.CompareTo(y.Lo));
		var merged = new List<(float Lo, float Hi)>();
		foreach (var interval in features)
		{
			if (merged.Count > 0 && interval.Lo <= merged[^1].Hi + RowTolerance)
			{
				merged[^1] = (merged[^1].Lo, MathF.Max(merged[^1].Hi, interval.Hi));
			}
			else
			{
				merged.Add(interval);
			}
		}
		float bodyLo = 0f, bodyHi = 0f;
		float cursor = low;
		foreach (var interval in merged)
		{
			if (interval.Lo - cursor > bodyHi - bodyLo)
			{
				(bodyLo, bodyHi) = (cursor, interval.Lo);
			}
			cursor = MathF.Max(cursor, interval.Hi);
		}
		if (high - cursor > bodyHi - bodyLo)
		{
			(bodyLo, bodyHi) = (cursor, high);
		}
		float loop = bodyHi - bodyLo;
		if (loop < 0.2f * height || loop < 0.02f)
		{
			info = $"no straight body along axis {axis} (longest {loop:0.###} of {height:0.###})";
			return default;
		}

		// World length of the loop region and the slice count with the least residual stretch.
		float world = r * height - (height - loop);
		int slices = Math.Max(1, (int)MathF.Floor(world / loop));
		float lowerLog = MathF.Abs(MathF.Log(world / (slices * loop))), upperLog = MathF.Abs(MathF.Log(world / ((slices + 1) * loop)));
		if (upperLog < lowerLog)
		{
			slices++;
		}
		slices = Math.Min(slices, MaxSlices);
		float residual = world / (slices * loop);

		float loopLength = world / r;
		float sliceLength = loopLength / slices;
		float startLow = low + (bodyLo - low) / r;
		float startHigh = startLow + loopLength;

		EditableMesh work = mesh.Clone();
		var ops = new List<MeshEditOp>();
		void Do(MeshEditOp op)
		{
			MeshEditor.Apply(work, op);
			ops.Add(op);
		}

		// The ends shrink about the mesh's outer planes, the body stretches to the loop region's length.
		ImmutableArray<PartIndices> lowEnd = Vertices(work, axis, h => h <= bodyLo + RowTolerance);
		ImmutableArray<PartIndices> middle = Vertices(work, axis, h => h > bodyLo + RowTolerance && h < bodyHi - RowTolerance);
		ImmutableArray<PartIndices> highEnd = Vertices(work, axis, h => h >= bodyHi - RowTolerance);
		Move(lowEnd, AxisMap(axis, 1f / r, low * (1f - 1f / r)));
		Move(middle, AxisMap(axis, loopLength / loop, startLow - bodyLo * loopLength / loop));
		Move(highEnd, AxisMap(axis, 1f / r, startHigh - bodyHi / r));
		void Move(ImmutableArray<PartIndices> selection, Matrix4x4 map)
		{
			if (!selection.IsDefaultOrEmpty)
			{
				Do(new TransformVerticesOp(selection, map));
			}
		}
		void Ring(Func<float, bool> pick, float shift) => Move(Vertices(work, axis, pick), AxisMap(axis, 1f, shift));

		// Each slice border: a thin slab is cut out, then its two rings meet.
		for (int j = 1; j < slices; j++)
		{
			float plane = startLow + j * sliceLength;
			Bounds3 bounds = work.Bounds;
			Vector3 center = (bounds.Min + bounds.Max) / 2f;
			Vector3 half = (bounds.Max - bounds.Min) / 2f + new Vector3(1f);
			Vector3 slabCenter = With(center, axis, plane), slabHalf = With(half, axis, SlabHalf);
			Do(new CutBoxOp(slabCenter, Quaternion.Identity, slabHalf, false));
			Ring(h => MathF.Abs(h - (plane + SlabHalf)) <= RingTolerance, -SlabHalf);
			Ring(h => MathF.Abs(h - (plane - SlabHalf)) <= RingTolerance, SlabHalf);
		}

		// The UVs: each face of the loop region reads the body's source face under its wrapped position.
		var sourceFaces = new List<List<SourceFace>>();
		foreach (EditablePart part in mesh.Parts)
		{
			sourceFaces.Add(BodyFaces(part, axis, bodyLo, bodyHi));
		}
		ImmutableArray<UvFaceCorners> uv0 = Corners(work, mesh, sourceFaces, axis, 0, bodyLo, loop, startLow, startHigh, sliceLength, slices, out string failure);
		if (uv0.IsDefault)
		{
			info = string.Create(CultureInfo.InvariantCulture, $"{failure} [axis {axis}, body {bodyLo}..{bodyHi}, mesh {low}..{high}, k {slices}]");
			return default;
		}
		var uvOps = new List<MeshEditOp>();
		if (uv0.Length > 0)
		{
			uvOps.Add(new UvCornersOp(uv0, 0, "Texture slices"));
		}
		if (mesh.Parts.Any(p => p.Uv1 != null && p.Uv1.Any(v => v.LengthSquared() > 1e-12f)))
		{
			ImmutableArray<UvFaceCorners> uv1 = Corners(work, mesh, sourceFaces, axis, 1, bodyLo, loop, startLow, startHigh, sliceLength, slices, out failure);
			if (uv1.IsDefault)
			{
				info = string.Create(CultureInfo.InvariantCulture, $"{failure} [axis {axis}, body {bodyLo}..{bodyHi}, mesh {low}..{high}, k {slices}]");
				return default;
			}
			if (uv1.Length > 0)
			{
				uvOps.Add(new UvCornersOp(uv1, 1, "Texture slices (UV1)"));
			}
		}
		foreach (MeshEditOp op in uvOps)
		{
			Do(op);
		}
		if (uv0.Length == 0)
		{
			info = "no face reads the body";
			return default;
		}

		// Checks on the result: the UVs stay inside the source's, and the surface has no new open edge.
		if (!UvsInside(mesh, work, out string outside))
		{
			info = outside;
			return default;
		}
		int openBefore = OpenEdges(mesh), openAfter = OpenEdges(work);
		if (openAfter != openBefore)
		{
			info = $"open edges {openBefore} -> {openAfter}";
			return default;
		}

		string label = string.Create(CultureInfo.InvariantCulture, $"{Mark} ops={ops.Count + 1} axis={axis} r={r:0.###} k={slices}");
		ops.Insert(0, new UvCornersOp(ImmutableArray<UvFaceCorners>.Empty, 0, label));
		info = string.Create(CultureInfo.InvariantCulture, $"axis {axis}, r {r:0.###}, body {bodyLo:0.###}..{bodyHi:0.###} of {low:0.###}..{high:0.###}, {slices} slice(s), residual stretch {residual:0.###}, {ops.Count} ops, triangles {mesh.TriangleCount} -> {work.TriangleCount}");
		return ops.ToImmutableArray();
	}

	private readonly record struct SourceFace(int Part, int Face, Vector3 A, Vector3 B, Vector3 C, Vector3 Normal);

	// The faces parallel to the axis whose heights lie inside the body.
	private static List<SourceFace> BodyFaces(EditablePart part, int axis, float lo, float hi)
	{
		var list = new List<SourceFace>();
		for (int f = 0; f < part.TriangleCount; f++)
		{
			var (a, b, c) = part.Triangle(f);
			Vector3 cross = part.FaceCross(f);
			if (cross.Length() < 1e-12f || Leans(cross, axis))
			{
				continue;
			}
			Vector3 pa = part.Positions[a], pb = part.Positions[b], pc = part.Positions[c];
			float h0 = Get(pa, axis), h1 = Get(pb, axis), h2 = Get(pc, axis);
			if (MathF.Min(h0, MathF.Min(h1, h2)) < lo - 1e-3f || MathF.Max(h0, MathF.Max(h1, h2)) > hi + 1e-3f)
			{
				continue;
			}
			list.Add(new SourceFace(0, f, pa, pb, pc, Vector3.Normalize(cross)));
		}
		return list;
	}

	// The new corner UVs of the work mesh's faces inside the loop region on one channel; default on failure.
	private static ImmutableArray<UvFaceCorners> Corners(EditableMesh work, EditableMesh source, List<List<SourceFace>> sourceFaces, int axis, int channel,
		float bodyLo, float loop, float startLow, float startHigh, float sliceLength, int slices, out string failure)
	{
		failure = "";
		var parts = new List<UvFaceCorners>();
		const float margin = 1e-3f;
		for (int p = 0; p < work.Parts.Count; p++)
		{
			EditablePart part = work.Parts[p], origin = source.Parts[p];
			List<Vector2>? uvs = channel == 0 ? origin.Uv0 : origin.Uv1;
			if (uvs == null || uvs.Count == 0 || sourceFaces[p].Count == 0)
			{
				continue;
			}
			var faces = new List<int>();
			var corners = new List<Vector2>();
			for (int f = 0; f < part.TriangleCount; f++)
			{
				var (a, b, c) = part.Triangle(f);
				Vector3[] corner = { part.Positions[a], part.Positions[b], part.Positions[c] };
				Vector3 cross = part.FaceCross(f);
				if (cross.Length() < 1e-12f || Leans(cross, axis))
				{
					continue;
				}
				float[] h = { Get(corner[0], axis), Get(corner[1], axis), Get(corner[2], axis) };
				if (h.Min() < startLow - margin || h.Max() > startHigh + margin)
				{
					continue;
				}
				int slice = Math.Clamp((int)MathF.Floor((h.Average() - startLow) / sliceLength), 0, slices - 1);
				var wrapped = new Vector3[3];
				for (int i = 0; i < 3; i++)
				{
					float s = Math.Clamp((h[i] - startLow - slice * sliceLength) / sliceLength, 0f, 1f);
					wrapped[i] = With(corner[i], axis, bodyLo + s * loop);
				}
				Vector3 middle = (wrapped[0] + wrapped[1] + wrapped[2]) / 3f;
				Vector3 normal = Vector3.Normalize(cross);
				SourceFace? best = null;
				float bestInside = float.MinValue;
				foreach (SourceFace candidate in sourceFaces[p])
				{
					if (MathF.Abs(Vector3.Dot(candidate.Normal, middle - candidate.A)) > 2e-3f || Vector3.Dot(candidate.Normal, normal) < 0.99f)
					{
						continue;
					}
					if (Barycentric(candidate, middle) is not Vector3 weights)
					{
						continue;
					}
					float inside = MathF.Min(weights.X, MathF.Min(weights.Y, weights.Z));
					if (inside > bestInside)
					{
						bestInside = inside;
						best = candidate;
					}
				}
				if (best is not SourceFace found || bestInside < -5e-3f)
				{
					failure = string.Create(CultureInfo.InvariantCulture, $"part {p} face {f}: no body face under its position in a slice (heights {h[0]:0.####} {h[1]:0.####} {h[2]:0.####}, slice {slice}, wrapped {wrapped[0]} {wrapped[1]} {wrapped[2]}, normal {normal}, {sourceFaces[p].Count} body faces, best inside {bestInside})");
					return default;
				}
				var (ia, ib, ic) = origin.Triangle(found.Face);
				faces.Add(f);
				for (int i = 0; i < 3; i++)
				{
					Vector3 w = Barycentric(found, wrapped[i]) ?? new Vector3(1f, 0f, 0f);
					corners.Add(uvs[ia] * w.X + uvs[ib] * w.Y + uvs[ic] * w.Z);
				}
			}
			if (faces.Count > 0)
			{
				parts.Add(new UvFaceCorners(p, faces.ToImmutableArray(), corners.ToImmutableArray()));
			}
		}
		return parts.ToImmutableArray();
	}

	private static Vector3? Barycentric(SourceFace face, Vector3 q)
	{
		Vector3 v0 = face.B - face.A, v1 = face.C - face.A, v2 = q - face.A;
		float d00 = Vector3.Dot(v0, v0), d01 = Vector3.Dot(v0, v1), d11 = Vector3.Dot(v1, v1);
		float d20 = Vector3.Dot(v2, v0), d21 = Vector3.Dot(v2, v1);
		float den = d00 * d11 - d01 * d01;
		if (MathF.Abs(den) < 1e-12f)
		{
			return null;
		}
		float v = (d11 * d20 - d01 * d21) / den, w = (d00 * d21 - d01 * d20) / den;
		return new Vector3(1f - v - w, v, w);
	}

	// Every UV of the work mesh lies inside the bounds of the source's UVs.
	private static bool UvsInside(EditableMesh source, EditableMesh work, out string outside)
	{
		outside = "";
		Vector2 min = new(float.MaxValue), max = new(float.MinValue);
		foreach (EditablePart part in source.Parts)
		{
			foreach (int index in part.Indices)
			{
				min = Vector2.Min(min, part.Uv0[index]);
				max = Vector2.Max(max, part.Uv0[index]);
			}
		}
		const float slack = 1e-4f;
		foreach (EditablePart part in work.Parts)
		{
			foreach (int index in part.Indices)
			{
				Vector2 uv = part.Uv0[index];
				if (uv.X < min.X - slack || uv.Y < min.Y - slack || uv.X > max.X + slack || uv.Y > max.Y + slack)
				{
					outside = $"UV {uv} outside the source island {min}..{max}";
					return false;
				}
			}
		}
		return true;
	}

	// Edges used by one face only, with vertices closer than 0.1 mm taken as one.
	private static int OpenEdges(EditableMesh mesh)
	{
		const float weld = 1e-4f;
		var cells = new Dictionary<(long, long, long), List<(Vector3 Position, int Id)>>();
		int count = 0;
		int Id(Vector3 p)
		{
			var cell = ((long)MathF.Floor(p.X / (weld * 4)), (long)MathF.Floor(p.Y / (weld * 4)), (long)MathF.Floor(p.Z / (weld * 4)));
			for (long dx = -1; dx <= 1; dx++)
			{
				for (long dy = -1; dy <= 1; dy++)
				{
					for (long dz = -1; dz <= 1; dz++)
					{
						if (cells.TryGetValue((cell.Item1 + dx, cell.Item2 + dy, cell.Item3 + dz), out var near))
						{
							foreach (var (position, id) in near)
							{
								if (Vector3.DistanceSquared(position, p) <= weld * weld)
								{
									return id;
								}
							}
						}
					}
				}
			}
			if (!cells.TryGetValue(cell, out var list))
			{
				cells[cell] = list = new List<(Vector3, int)>();
			}
			list.Add((p, count));
			return count++;
		}
		var uses = new Dictionary<(int, int), int>();
		foreach (EditablePart part in mesh.Parts)
		{
			var ids = new int[part.VertexCount];
			Array.Fill(ids, -1);
			foreach (int v in part.Indices.Distinct())
			{
				ids[v] = Id(part.Positions[v]);
			}
			for (int f = 0; f < part.TriangleCount; f++)
			{
				var (a, b, c) = part.Triangle(f);
				int[] ring = { ids[a], ids[b], ids[c] };
				for (int i = 0; i < 3; i++)
				{
					int ka = ring[i], kb = ring[(i + 1) % 3];
					if (ka == kb)
					{
						continue;
					}
					var key = ka < kb ? (ka, kb) : (kb, ka);
					uses[key] = uses.GetValueOrDefault(key) + 1;
				}
			}
		}
		return uses.Values.Count(n => n == 1);
	}

	// The vertices used by a part's faces whose height on the axis passes `pick`.
	private static ImmutableArray<PartIndices> Vertices(EditableMesh mesh, int axis, Func<float, bool> pick)
	{
		var list = new List<PartIndices>();
		for (int p = 0; p < mesh.Parts.Count; p++)
		{
			EditablePart part = mesh.Parts[p];
			var chosen = part.Indices.Distinct().Where(v => pick(Get(part.Positions[v], axis))).OrderBy(v => v).ToImmutableArray();
			if (chosen.Length > 0)
			{
				list.Add(new PartIndices(p, chosen));
			}
		}
		return list.ToImmutableArray();
	}

	// x' = scale * x + offset on one axis.
	private static Matrix4x4 AxisMap(int axis, float scale, float offset)
	{
		Matrix4x4 m = Matrix4x4.Identity;
		switch (axis)
		{
			case 0:
				m.M11 = scale;
				m.M41 = offset;
				break;
			case 1:
				m.M22 = scale;
				m.M42 = offset;
				break;
			default:
				m.M33 = scale;
				m.M43 = offset;
				break;
		}
		return m;
	}

	// True when the face normal leans more than 5 degrees away from being perpendicular to the axis.
	private static bool Leans(Vector3 cross, int axis)
	{
		float length = cross.Length();
		return length > 1e-12f && MathF.Abs(Get(cross, axis)) / length > FeatureSlope;
	}

	private static float Get(Vector3 v, int axis) => axis == 0 ? v.X : axis == 1 ? v.Y : v.Z;

	private static Vector3 With(Vector3 v, int axis, float value) => axis == 0 ? new Vector3(value, v.Y, v.Z) : axis == 1 ? new Vector3(v.X, value, v.Z) : new Vector3(v.X, v.Y, value);
}
