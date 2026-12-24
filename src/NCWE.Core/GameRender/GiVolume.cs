// SPDX-License-Identifier: GPL-3.0-only
// A volume of baked indirect light as the renderer needs it: a closed surface in game space, whether it holds an interior,
// its group and its priority. The game stores up to four nets of light probes for each block of the city, one a group for the
// open air and one a group for the insides of buildings, and a surface takes its light from the net of the volume it stands in (2.5, the shader
// m_shaderGICalculate: the volume under the pixel picks one of the starting tetrahedra). Outside every volume: the open air's.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace NCWE.Core;

// Corners: three to a triangle. Runtime: the node's own switch. Off, the volume was for the bake alone: the game makes nothing
// of it when its sector streams in (2.5, worldGIShapeNode and worldGISpaceNode).
public sealed record GiVolume(Vector3[] Corners, bool Interior, uint Priority, int Group = 0, bool Runtime = true)
{
	// Read in the game's data: with one group, the interiors' net is the third of the four. That the second and the fourth
	// are GI_Group1's is taken from that order.
	public int Net => (Interior ? 2 : 0) + (Group & 1);

	public Vector3 Min { get; } = Corners.Aggregate(new Vector3(float.PositiveInfinity), Vector3.Min);

	public Vector3 Max { get; } = Corners.Aggregate(new Vector3(float.NegativeInfinity), Vector3.Max);

	// Null when the surface has no triangle or a corner is not a number.
	public static GiVolume? Of(IReadOnlyList<Vector3> points, IReadOnlyList<int> triangles, Matrix4x4 toGame, bool interior, uint priority, int group = 0)
	{
		var corners = triangles.Select(i => Vector3.Transform(points[i], toGame)).ToArray();
		return corners.Length >= 12 && corners.All(c => float.IsFinite(c.X + c.Y + c.Z)) ? new GiVolume(corners, interior, priority, group) : null;
	}

	// An upright shape on an outline that may bend inwards: the sides, and the two ends as fans, which count right for a
	// vertical line however the outline bends (where a fan folds over itself the extra crossings come in pairs).
	public static GiVolume? Upright(IReadOnlyList<Vector2> outline, float bottom, float height, Matrix4x4 toGame, bool interior, uint priority, int group = 0)
	{
		int n = outline.Count;
		if (n < 3)
		{
			return null;
		}
		var points = outline.Select(p => new Vector3(p, bottom)).Concat(outline.Select(p => new Vector3(p, bottom + height))).ToArray();
		var t = new List<int>();
		for (int i = 1; i < n - 1; i++)
		{
			t.AddRange(new[] { 0, i + 1, i, n, n + i, n + i + 1 });
		}
		for (int i = 0; i < n; i++)
		{
			int j = (i + 1) % n;
			t.AddRange(new[] { i, j, n + i, j, n + j, n + i });
		}
		return Of(points, t, toGame, interior, priority, group);
	}

	// A line straight up from the point crosses a closed surface an odd number of times from inside it. The shader
	// (GlobalIllumination.cs, InGiVolume) does the same.
	public bool Holds(Vector3 point)
	{
		if (point.X < Min.X || point.Y < Min.Y || point.Z < Min.Z || point.X > Max.X || point.Y > Max.Y || point.Z > Max.Z)
		{
			return false;
		}
		bool inside = false;
		for (int i = 0; i < Corners.Length; i += 3)
		{
			Vector3 a = Corners[i] - point, b = Corners[i + 1] - point, c = Corners[i + 2] - point;
			float u = b.X * c.Y - b.Y * c.X, v = c.X * a.Y - c.Y * a.X, w = a.X * b.Y - a.Y * b.X, area = u + v + w;
			if ((u >= 0) == (v >= 0) && (v >= 0) == (w >= 0) && area != 0 && (u * a.Z + v * b.Z + w * c.Z) / area > 0)
			{
				inside = !inside;
			}
		}
		return inside;
	}

	// The live volumes near the eye, the one that decides first: highest priority, and an interior before the open air.
	public static GiVolume[] Order(IEnumerable<GiVolume> volumes, Vector3 eye, float reach, int most) => volumes
		.Where(v => v.Runtime && Vector3.Distance(Vector3.Clamp(eye, v.Min, v.Max), eye) <= reach)
		.OrderBy(v => Vector3.Distance(Vector3.Clamp(eye, v.Min, v.Max), eye)).Take(most)
		.OrderByDescending(v => v.Priority).ThenByDescending(v => v.Interior).ToArray();

	// The net a point takes.
	public static int NetAt(GiVolume[] ordered, Vector3 point) => ordered.FirstOrDefault(v => v.Holds(point))?.Net ?? 0;
}
