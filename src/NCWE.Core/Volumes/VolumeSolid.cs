// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Numerics;

namespace NCWE.Core;

// A volume whose node carries a triangle mesh instead of an outline and a height (worldGIShapeNode's GeometryShape):
// an L around a courtyard, a whole building, a box with a sloping top. Points and triangles as the node has them, in
// node space; Edges are the lines that show the shape: where the surface folds or ends, not where a flat face was cut
// into triangles.
public sealed class VolumeSolid
{
	// Points this close are one: the node may repeat a corner for each face.
	private const float Weld = .001f;

	// Two triangles count as one flat face up to this angle between them (1 degree). Only the drawing depends on it.
	private static readonly float Flat = MathF.Cos(MathF.PI / 180);

	public Vector3[] Points { get; }

	// Three indices into Points a triangle.
	public int[] Triangles { get; }

	public (int A, int B)[] Edges { get; }

	private VolumeSolid(Vector3[] points, int[] triangles, (int, int)[] edges) => (Points, Triangles, Edges) = (points, triangles, edges);

	// Null when the points and indices make no surface.
	public static VolumeSolid? Of(IReadOnlyList<Vector3> vertices, IReadOnlyList<int> indices)
	{
		var points = new List<Vector3>(vertices.Count);
		var known = new Dictionary<(long, long, long), int>(vertices.Count);
		var map = new int[vertices.Count];
		for (int i = 0; i < map.Length; i++)
		{
			Vector3 v = vertices[i];
			if (!float.IsFinite(v.X + v.Y + v.Z))
			{
				map[i] = -1;
				continue;
			}
			var key = ((long)MathF.Round(v.X / Weld), (long)MathF.Round(v.Y / Weld), (long)MathF.Round(v.Z / Weld));
			if (!known.TryGetValue(key, out map[i]))
			{
				known[key] = map[i] = points.Count;
				points.Add(v);
			}
		}
		var triangles = new List<int>(indices.Count);
		// Each edge with the triangles on it: the triangle's normal and its third corner.
		var sides = new Dictionary<(int, int), List<(Vector3 Normal, int Other)>>(indices.Count);
		for (int i = 0; i + 2 < indices.Count; i += 3)
		{
			int a = At(indices[i]), b = At(indices[i + 1]), c = At(indices[i + 2]);
			if (a < 0 || b < 0 || c < 0 || a == b || b == c || c == a)
			{
				continue;
			}
			Vector3 normal = Vector3.Cross(points[b] - points[a], points[c] - points[a]);
			if (normal.Length() is not > 1e-9f)
			{
				continue;
			}
			normal = Vector3.Normalize(normal);
			triangles.AddRange([a, b, c]);
			Side(a, b, c, normal);
			Side(b, c, a, normal);
			Side(c, a, b, normal);
		}
		if (triangles.Count == 0)
		{
			return null;
		}
		var edges = new List<(int, int)>();
		foreach (var (edge, on) in sides)
		{
			if (on.Count != 2 || Folds(edge, on[0], on[1]))
			{
				edges.Add(edge);
			}
		}
		return new VolumeSolid(points.ToArray(), triangles.ToArray(), edges.ToArray());

		int At(int index) => index >= 0 && index < map.Length ? map[index] : -1;

		void Side(int a, int b, int other, Vector3 normal)
		{
			var key = a < b ? (a, b) : (b, a);
			if (!sides.TryGetValue(key, out var list))
			{
				sides[key] = list = new(2);
			}
			list.Add((normal, other));
		}

		// Flat needs the two triangles in one plane and on opposite sides of the edge; which way each winds does not count.
		bool Folds((int A, int B) edge, (Vector3 Normal, int Other) one, (Vector3 Normal, int Other) two)
		{
			if (MathF.Abs(Vector3.Dot(one.Normal, two.Normal)) < Flat)
			{
				return true;
			}
			Vector3 across = Vector3.Cross(one.Normal, points[edge.B] - points[edge.A]);
			return Vector3.Dot(across, points[one.Other] - points[edge.A]) * Vector3.Dot(across, points[two.Other] - points[edge.A]) > 0;
		}
	}

	// Where a ray meets the surface, nearest first of the hits ahead; null when it misses. The distance is in lengths of
	// direction, so it stays right when the ray was brought into node space.
	public float? Hit(Vector3 origin, Vector3 direction)
	{
		float best = float.PositiveInfinity;
		for (int i = 0; i < Triangles.Length; i += 3)
		{
			Vector3 a = Points[Triangles[i]], ab = Points[Triangles[i + 1]] - a, ac = Points[Triangles[i + 2]] - a;
			Vector3 p = Vector3.Cross(direction, ac);
			float det = Vector3.Dot(ab, p);
			if (MathF.Abs(det) < 1e-12f)
			{
				continue;
			}
			Vector3 from = origin - a, q = Vector3.Cross(from, ab);
			float u = Vector3.Dot(from, p) / det, v = Vector3.Dot(direction, q) / det, t = Vector3.Dot(ac, q) / det;
			if (u >= 0 && v >= 0 && u + v <= 1 && t >= 0 && t < best)
			{
				best = t;
			}
		}
		return float.IsPositiveInfinity(best) ? null : best;
	}
}
