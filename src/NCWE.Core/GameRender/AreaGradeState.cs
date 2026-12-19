// SPDX-License-Identifier: GPL-3.0-only
// The game's colour grading areas as AreaGrade reads them, and the one holding the camera.
// The renderer reads them here.
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Numerics;
using Quaternion = System.Numerics.Quaternion;
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;

namespace NCWE.Core;

public static class AreaGradeState
{
	public sealed record Area(Vector3 Position, Quaternion Inverse, Vector3 Scale, Vector2[] Outline, float Bottom, float Height, int Priority,
		string Lut, int InputMapping, int OutputMapping);

	public static readonly ConcurrentDictionary<(ulong Sector, int Node), Area> Known = new();

	public static int Count => Known.Count;

	// The highest-priority area holding the game position eye, or null.
	public static Area? Current(Vector3 eye)
	{
		Area? best = null;
		foreach (Area area in Known.Values)
		{
			if ((best == null || area.Priority > best.Priority) && Inside(area, eye))
			{
				best = area;
			}
		}
		return best;
	}

	// For view_settings: the camera's game position and its position in the nearest area's own space.
	public static string Nearest(Vector3 eye)
	{
		Area? near = Known.Values.OrderBy(a => Vector3.Distance(a.Position, eye)).FirstOrDefault();
		if (near == null)
		{
			return $"eye {eye}, no area";
		}
		Vector3 local = Vector3.Transform(eye - near.Position, near.Inverse) / near.Scale;
		return $"eye {eye}, nearest area at {near.Position} scale {near.Scale}: local {local}, bottom {near.Bottom}, height {near.Height}, inside {Inside(near, eye)}";
	}

	public static bool Inside(Area area, Vector3 eye)
	{
		Vector3 local = Vector3.Transform(eye - area.Position, area.Inverse) / area.Scale;
		if (local.Z < area.Bottom || local.Z > area.Bottom + area.Height)
		{
			return false;
		}
		// Even-odd rule on the outline, in the node's plane.
		bool inside = false;
		Vector2[] p = area.Outline;
		for (int i = 0, j = p.Length - 1; i < p.Length; j = i++)
		{
			if ((p[i].Y > local.Y) != (p[j].Y > local.Y)
				&& local.X < (p[j].X - p[i].X) * (local.Y - p[i].Y) / (p[j].Y - p[i].Y) + p[i].X)
			{
				inside = !inside;
			}
		}
		return inside;
	}
}
