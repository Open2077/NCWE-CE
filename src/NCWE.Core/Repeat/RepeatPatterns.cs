// SPDX-License-Identifier: GPL-3.0-only
// The copies of the Repeat section, pure math.
// Each mode returns the copies' placements in game space, about the selection's pivot (mean X, mean Y,
// min Z, as Studio's StudioSession.GroupPivot). The section hands them to StudioSession.PlacePrefabs,
// which puts object o of copy k at C_k.P + R_k·(o.P − pivot) with rotation R_k·o.R
// (PlacementTransform.Apply). The ghosts use the same formula, so a ghost and its copy never differ.
using System;
using System.Collections.Generic;
using System.Numerics;
using NCWE.Core;

namespace NCWE.Core;

public static class RepeatPatterns
{
	public const int MaxCopies = 500;

	// Line: copy i (1..count) at pivot + step·i, turned by turn·i degrees about Z around the pivot.
	public static List<PlacementTransform> Line(Vector3 pivot, int count, Vector3 step, float turnDegrees)
	{
		int n = Math.Clamp(count, 1, MaxCopies);
		var places = new List<PlacementTransform>(n);
		for (int i = 1; i <= n; i++)
		{
			places.Add(new PlacementTransform(pivot + step * i, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, turnDegrees * i * MathF.PI / 180f), Vector3.One));
		}
		return places;
	}

	// Studio's pivot of a selection: mean X, mean Y, lowest Z of the objects' positions.
	public static Vector3 Pivot(IReadOnlyList<Vector3> positions)
	{
		if (positions.Count == 0)
		{
			return Vector3.Zero;
		}
		Vector3 sum = Vector3.Zero;
		float low = float.PositiveInfinity;
		foreach (Vector3 p in positions)
		{
			sum += p;
			low = MathF.Min(low, p.Z);
		}
		return new Vector3(sum.X / positions.Count, sum.Y / positions.Count, low);
	}

	// Grid: columns × rows cells along the frame's axes (frameYaw about Z), the source in cell (0, 0); copies keep
	// the source's rotation.
	public static List<PlacementTransform> Grid(Vector3 pivot, int columns, int rows, float stepX, float stepY, float frameYaw)
	{
		int c = Math.Clamp(columns, 1, MaxCopies), r = Math.Clamp(rows, 1, MaxCopies);
		var places = new List<PlacementTransform>();
		for (int j = 0; j < r && places.Count < MaxCopies; j++)
		{
			for (int i = 0; i < c && places.Count < MaxCopies; i++)
			{
				if (i == 0 && j == 0)
				{
					continue;
				}
				places.Add(new PlacementTransform(pivot + Rotate(new Vector3(i * stepX, j * stepY, 0), frameYaw), Quaternion.Identity, Vector3.One));
			}
		}
		return places;
	}

	public enum Facing
	{
		Same,
		Follow,
		ToCentre,
	}

	// Circle: items on the ring, the source included, so items − 1 copies. The centre lies at the radius along the
	// frame's +Y from the pivot; the source is the ring's first item. A full sweep (360°) spaces items 360/items
	// apart, an arc sweep/(items − 1). Facing: Same keeps the rotation, Follow turns with the ring, ToCentre turns
	// the primary object to face the centre.
	public static List<PlacementTransform> Circle(Vector3 pivot, int items, float radius, float sweep, float frameYaw, Facing facing, Vector3 primary, float primaryYaw)
	{
		int n = Math.Clamp(items, 2, MaxCopies + 1);
		float step = MathF.Abs(sweep) >= 360f ? 360f / n : sweep / (n - 1);
		Vector3 centre = pivot + Rotate(new Vector3(0, radius, 0), frameYaw);
		var places = new List<PlacementTransform>(n - 1);
		for (int k = 1; k < n; k++)
		{
			float angle = k * step;
			Quaternion turn = facing switch
			{
				Facing.Follow => Rz(angle),
				Facing.ToCentre => Rz(YawToward(centre - (centre + Rotate(primary - centre, angle))) - primaryYaw),
				_ => Quaternion.Identity,
			};
			// The pivot lands on the ring; the selection turns about the pivot by the copy's rotation.
			places.Add(new PlacementTransform(centre + Rotate(pivot - centre, angle), turn, Vector3.One));
		}
		return places;
	}

	// Path: points[0] is the pivot. Step: a copy every `amount` metres along the path. Count: `amount` copies
	// spread evenly, the last on the end (open) or short of the start (closed). Follow turns each copy by its
	// segment's heading minus the first segment's.
	public static List<PlacementTransform> Path(IReadOnlyList<Vector3> points, bool closed, bool byCount, float amount, bool follow)
	{
		var places = new List<PlacementTransform>();
		var pts = new List<Vector3>(points);
		if (closed && pts.Count > 2)
		{
			pts.Add(pts[0]);
		}
		if (pts.Count < 2)
		{
			return places;
		}
		var lengths = new float[pts.Count - 1];
		float total = 0;
		for (int i = 0; i < lengths.Length; i++)
		{
			lengths[i] = Vector3.Distance(pts[i], pts[i + 1]);
			total += lengths[i];
		}
		if (total < 1e-4f)
		{
			return places;
		}
		int n;
		float step;
		if (byCount)
		{
			n = Math.Clamp((int)amount, 1, MaxCopies);
			step = closed && points.Count > 2 ? total / (n + 1) : total / n;
		}
		else
		{
			step = MathF.Max(amount, 0.01f);
			n = Math.Min((int)MathF.Floor(total / step + 1e-4f), MaxCopies);
			if (closed && points.Count > 2 && n * step >= total - 1e-4f)
			{
				n--;
			}
		}
		float first = Heading(pts[0], pts[1]);
		int segment = 0;
		float start = 0;
		for (int k = 1; k <= n; k++)
		{
			float d = step * k;
			while (segment < lengths.Length - 1 && d > start + lengths[segment] + 1e-4f)
			{
				start += lengths[segment];
				segment++;
			}
			float t = lengths[segment] > 0 ? Math.Clamp((d - start) / lengths[segment], 0, 1) : 0;
			Vector3 at = Vector3.Lerp(pts[segment], pts[segment + 1], t);
			Quaternion turn = follow ? Rz(Heading(pts[segment], pts[segment + 1]) - first) : Quaternion.Identity;
			places.Add(new PlacementTransform(at, turn, Vector3.One));
		}
		return places;
	}

	private static float Heading(Vector3 a, Vector3 b) => YawToward(b - a);

	// Zone: `count` points drawn in a disc (radius) or a box (width × depth along the frame), at least `minimum`
	// metres from each other and from the pivot, seeded, so the same seed gives the same draw. A hash grid of
	// cell = minimum keeps each test local. Attempts stop at count × 60; Placed says how many fitted.
	public static (List<PlacementTransform> Places, int Placed) Zone(Vector3 pivot, bool disc, float radius, float width, float depth, float frameYaw,
		int count, float minimum, int seed)
	{
		var places = new List<PlacementTransform>();
		int wanted = Math.Clamp(count, 1, MaxCopies);
		var random = new Random(seed);
		float cell = MathF.Max(minimum, 0.01f);
		var taken = new Dictionary<(int, int), List<Vector2>>();
		(int, int) Key(Vector2 p) => ((int)MathF.Floor(p.X / cell), (int)MathF.Floor(p.Y / cell));
		void Take(Vector2 p)
		{
			if (!taken.TryGetValue(Key(p), out List<Vector2>? list))
			{
				taken[Key(p)] = list = new List<Vector2>();
			}
			list.Add(p);
		}
		bool Free(Vector2 p)
		{
			(int cx, int cy) = Key(p);
			for (int dx = -1; dx <= 1; dx++)
			{
				for (int dy = -1; dy <= 1; dy++)
				{
					if (taken.TryGetValue((cx + dx, cy + dy), out List<Vector2>? list) && list.Exists(q => Vector2.DistanceSquared(p, q) < minimum * minimum))
					{
						return false;
					}
				}
			}
			return true;
		}
		Take(new Vector2(pivot.X, pivot.Y));
		for (int attempt = 0; attempt < wanted * 60 && places.Count < wanted; attempt++)
		{
			Vector3 local;
			if (disc)
			{
				double r = radius * Math.Sqrt(random.NextDouble()), a = random.NextDouble() * Math.PI * 2;
				local = new Vector3((float)(r * Math.Cos(a)), (float)(r * Math.Sin(a)), 0);
			}
			else
			{
				local = Rotate(new Vector3((float)((random.NextDouble() - 0.5) * width), (float)((random.NextDouble() - 0.5) * depth), 0), frameYaw);
			}
			Vector3 at = pivot + local;
			var flat = new Vector2(at.X, at.Y);
			if (minimum > 0 && !Free(flat))
			{
				continue;
			}
			Take(flat);
			places.Add(new PlacementTransform(at, Quaternion.Identity, Vector3.One));
		}
		return (places, places.Count);
	}

	public static Quaternion Rz(float degrees) => Quaternion.CreateFromAxisAngle(Vector3.UnitZ, degrees * MathF.PI / 180f);

	public static Vector3 Rotate(Vector3 v, float degrees) => Vector3.Transform(v, Rz(degrees));

	// Yaw in degrees about +Z, 0 facing +Y, counter-clockwise (NCWE's convention).
	public static float YawOf(Quaternion q)
	{
		Vector3 forward = Vector3.Transform(Vector3.UnitY, q);
		return MathF.Atan2(-forward.X, forward.Y) * 180f / MathF.PI;
	}

	public static float YawToward(Vector3 direction) => MathF.Atan2(-direction.X, direction.Y) * 180f / MathF.PI;

	// A game-space point of the selection, carried by a copy: C.P + R·(point − pivot).
	public static Vector3 Carry(PlacementTransform copy, Vector3 pivot, Vector3 point) =>
		copy.Position + Vector3.Transform(point - pivot, copy.Rotation);
}
