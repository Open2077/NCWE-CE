// SPDX-License-Identifier: GPL-3.0-only
// The holes of the gap fill. Pure maths on System.Numerics,
// compiled by tools/gap-fill-check with GapFillSolver.cs.
// A hole bounded on two axes, a missing tile in a floor grid or a rectangle between four pieces, shows up as several
// gaps that cover the same cells: the pair across it on each axis. MergeHoles replaces every group of such gaps whose
// union is one full rectangle by one gap whose frame holds the whole rectangle: Length along Dir, the second axis in
// AxisU with its interval in RangeU, the thin one in AxisV. MakePlan then fills it with a grid of copies.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace NCWE.Core;

public static class HoleMerge
{
	private const float Overlap = 0.001f;

	private const float ThinTolerance = 0.005f;

	// The gaps with every mergeable group replaced by its region, in the order of their first member.
	public static List<Gap> MergeHoles(IReadOnlyList<Gap> gaps)
	{
		int n = gaps.Count;
		var parent = Enumerable.Range(0, n).ToArray();
		int Find(int x)
		{
			while (parent[x] != x)
			{
				parent[x] = parent[parent[x]];
				x = parent[x];
			}
			return x;
		}
		for (int i = 0; i < n; i++)
		{
			for (int j = i + 1; j < n; j++)
			{
				if (Overlaps(gaps[i], gaps[j]))
				{
					parent[Find(j)] = Find(i);
				}
			}
		}
		var groups = new SortedDictionary<int, List<int>>();
		for (int i = 0; i < n; i++)
		{
			int root = Find(i);
			if (!groups.TryGetValue(root, out List<int>? list))
			{
				groups[root] = list = new List<int>();
			}
			list.Add(i);
		}
		var merged = new Dictionary<int, Gap>();
		foreach (List<int> members in groups.Values.Where(m => m.Count > 1))
		{
			if (Merge(gaps, members) is { } region)
			{
				merged[members[0]] = region;
			}
		}
		var dropped = new HashSet<int>(groups.Values.Where(m => m.Count > 1 && merged.ContainsKey(m[0])).SelectMany(m => m.Skip(1)));
		var result = new List<Gap>();
		for (int i = 0; i < n; i++)
		{
			if (dropped.Contains(i))
			{
				continue;
			}
			result.Add(merged.TryGetValue(i, out Gap? region) ? region : gaps[i]);
		}
		return result;
	}

	// A gap's hole as an interval on each axis of a frame.
	private static (float Lo, float Hi)[]? Intervals(Gap g, Vector3 origin, Vector3[] frame)
	{
		Vector3 centre = g.Anchor + g.Dir * (g.DirLow + g.Length / 2f) + g.AxisU * ((g.RangeU.X + g.RangeU.Y) / 2f) + g.AxisV * ((g.RangeV.X + g.RangeV.Y) / 2f);
		float hd = g.Length / 2f, hu = (g.RangeU.Y - g.RangeU.X) / 2f, hv = (g.RangeV.Y - g.RangeV.X) / 2f;
		var result = new (float, float)[3];
		for (int k = 0; k < 3; k++)
		{
			float dd = MathF.Abs(Vector3.Dot(frame[k], g.Dir)), du = MathF.Abs(Vector3.Dot(frame[k], g.AxisU)), dv = MathF.Abs(Vector3.Dot(frame[k], g.AxisV));
			float half = dd * hd + du * hu + dv * hv;
			float mid = Vector3.Dot(centre - origin, frame[k]);
			result[k] = (mid - half, mid + half);
		}
		return result;
	}

	private static bool Parallel(Gap g, Vector3[] frame)
	{
		bool Matches(Vector3 v) => frame.Any(e => MathF.Abs(Vector3.Dot(e, v)) > GapSolver.SameAxis);
		return Matches(g.Dir) && Matches(g.AxisU) && Matches(g.AxisV);
	}

	private static Vector3[] FrameOf(Gap g) => new[] { g.Dir, g.AxisU, g.AxisV };

	private static bool Framed(Gap g) => g.AxisU.LengthSquared() > 0.5f && g.AxisV.LengthSquared() > 0.5f;

	private static bool Overlaps(Gap a, Gap b)
	{
		if (!Framed(a) || !Framed(b))
		{
			return false;
		}
		Vector3[] frame = FrameOf(a);
		if (!Parallel(b, frame))
		{
			return false;
		}
		var ia = Intervals(a, a.Anchor, frame)!;
		var ib = Intervals(b, a.Anchor, frame)!;
		for (int k = 0; k < 3; k++)
		{
			if (MathF.Min(ia[k].Hi, ib[k].Hi) - MathF.Max(ia[k].Lo, ib[k].Lo) <= Overlap)
			{
				return false;
			}
		}
		return true;
	}

	// One region for a group of overlapping gaps, or null when their union is not one full rectangle in a plane.
	private static Gap? Merge(IReadOnlyList<Gap> gaps, List<int> members)
	{
		Gap first = gaps[members[0]];
		Vector3[] frame = FrameOf(first);
		var holes = members.Select(i => Intervals(gaps[i], first.Anchor, frame)!).ToList();
		var axisOf = members.Select(i => AxisIndex(frame, gaps[i].Dir)).ToList();
		var planeAxes = axisOf.Distinct().OrderBy(x => x).ToList();
		if (planeAxes.Count != 2 || planeAxes.Contains(-1))
		{
			return null;
		}
		int thin = Enumerable.Range(0, 3).First(k => !planeAxes.Contains(k));
		if (holes.Max(h => h[thin].Lo) - holes.Min(h => h[thin].Lo) > ThinTolerance || holes.Max(h => h[thin].Hi) - holes.Min(h => h[thin].Hi) > ThinTolerance)
		{
			return null;
		}
		int p = planeAxes[0], q = planeAxes[1];
		if (!Covered(holes, p, q))
		{
			return null;
		}
		// The primary's own direction stays the fill direction, the other plane axis is the second.
		int along = AxisIndex(frame, first.Dir), across = along == p ? q : p;
		// Each plane axis takes its extent from the gaps that run along it: their lengths are exact, the cross
		// sections of the others carry the pieces' overhang.
		var alongHoles = holes.Where((h, i) => axisOf[i] == along).ToList();
		var acrossHoles = holes.Where((h, i) => axisOf[i] == across).ToList();
		float lo0 = alongHoles.Min(h => h[along].Lo), hi0 = alongHoles.Max(h => h[along].Hi);
		float lo1 = acrossHoles.Min(h => h[across].Lo), hi1 = acrossHoles.Max(h => h[across].Hi);
		float loT = holes.Min(h => h[thin].Lo), hiT = holes.Max(h => h[thin].Hi);
		var region = new Gap
		{
			A = first.A, B = first.B, Dir = first.Dir, Length = hi0 - lo0, Lateral = first.Lateral, AngleDegrees = members.Max(i => gaps[i].AngleDegrees),
			ReachA = first.ReachA, ReachB = first.ReachB, Anchor = first.Anchor, DirLow = lo0,
			AxisU = frame[across], RangeU = new Vector2(lo1, hi1), AxisV = frame[thin], RangeV = new Vector2(loT, hiT), Merged = members.Count,
		};
		region.FaceA = region.Anchor + region.Dir * lo0 + region.AxisU * ((lo1 + hi1) / 2f) + region.AxisV * ((loT + hiT) / 2f);
		region.FaceB = region.FaceA + region.Dir * region.Length;
		return region;
	}

	private static int AxisIndex(Vector3[] frame, Vector3 v)
	{
		for (int k = 0; k < 3; k++)
		{
			if (MathF.Abs(Vector3.Dot(frame[k], v)) > GapSolver.SameAxis)
			{
				return k;
			}
		}
		return -1;
	}

	// True when the rectangles' union is the whole of its bounding rectangle.
	private static bool Covered(List<(float Lo, float Hi)[]> holes, int p, int q)
	{
		List<float> xs = Cuts(holes.SelectMany(h => new[] { h[p].Lo, h[p].Hi }));
		List<float> ys = Cuts(holes.SelectMany(h => new[] { h[q].Lo, h[q].Hi }));
		for (int i = 0; i + 1 < xs.Count; i++)
		{
			for (int j = 0; j + 1 < ys.Count; j++)
			{
				if (xs[i + 1] - xs[i] <= GapSolver.Overhang || ys[j + 1] - ys[j] <= GapSolver.Overhang)
				{
					continue;
				}
				float cx = (xs[i] + xs[i + 1]) / 2f, cy = (ys[j] + ys[j + 1]) / 2f;
				if (!holes.Any(h => h[p].Lo <= cx && cx <= h[p].Hi && h[q].Lo <= cy && cy <= h[q].Hi))
				{
					return false;
				}
			}
		}
		return true;
	}

	// The sorted values with those within a millimetre merged.
	private static List<float> Cuts(IEnumerable<float> values)
	{
		var sorted = values.OrderBy(v => v).ToList();
		var cuts = new List<float>();
		foreach (float v in sorted)
		{
			if (cuts.Count == 0 || v - cuts[^1] > Overlap)
			{
				cuts.Add(v);
			}
		}
		return cuts;
	}
}
