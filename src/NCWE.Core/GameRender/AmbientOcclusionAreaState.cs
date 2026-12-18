// SPDX-License-Identifier: GPL-3.0-only
// The game's SSAO areas (SSAOAreaSettings of worldTriggerAreaNode), as AmbientOcclusionAreas reads them: the areas,
// the one holding the camera and each setting's value at the hour. The renderer reads them here.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Quaternion = System.Numerics.Quaternion;
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using System.Numerics;

namespace NCWE.Core;

public static class AmbientOcclusionAreaState
{
	// A curve as (hour, value) keys sorted by hour; null when the area leaves the field to the base.
	public sealed record Area(string Name, Vector3 Position, Quaternion Inverse, Vector3 Scale, Vector2[] Outline, float Bottom, float Height,
		int Priority, float HorizontalFade, float VerticalFade, bool Enable, int LevelCap, int DepthCap, (float Hour, float Value)[]? Diffuse,
		(float Hour, float Value)[]? Specular, (float Hour, float Value)[]? LightSpecular);

	public static readonly ConcurrentDictionary<(ulong Sector, int Node), Area> Known = new();

	public static int Count => Known.Count;

	public static bool _on = true;

	// view_settings effects.ao_areas.
	public static bool On
	{
		get => _on;
		set
		{
			if (value != _on)
			{
				_on = value;
				StudioHooks.TouchRenderer?.Invoke();
			}
		}
	}

	// A curve at the hour: linear between keys, wrapping at 24; one key is a constant.
	public static float At((float Hour, float Value)[] keys, float hour)
	{
		if (keys.Length == 1)
		{
			return keys[0].Value;
		}
		hour = ((hour % 24f) + 24f) % 24f;
		int next = Array.FindIndex(keys, k => k.Hour > hour);
		var (h1, v1) = keys[next < 0 ? 0 : next];
		var (h0, v0) = keys[next <= 0 ? keys.Length - 1 : next - 1];
		float span = h1 - h0;
		float since = hour - h0;
		if (span <= 0f)
		{
			span += 24f;
		}
		if (since < 0f)
		{
			since += 24f;
		}
		return v0 + (v1 - v0) * Math.Clamp(since / span, 0f, 1f);
	}

	// The values in force at the camera's game position eye: the area (null for the base) and its weight, 0 to 1.
	public static (Area? Area, float Weight) Current(Vector3 eye)
	{
		if (!On)
		{
			return (null, 0f);
		}
		Area? best = null;
		float weight = 0f;
		foreach (Area area in Known.Values)
		{
			if (best != null && area.Priority <= best.Priority)
			{
				continue;
			}
			float w = Inside(area, eye);
			if (w > 0f)
			{
				best = area;
				weight = w;
			}
		}
		return (best, weight);
	}

	// For the reply: the nearest area kept, whether the camera stands in it.
	public static string Nearest(Vector3 eye)
	{
		Area? near = Known.Values.OrderBy(a => Vector3.Distance(a.Position, eye)).FirstOrDefault();
		return near == null ? "none read" : $"{near.Name} at {Vector3.Distance(near.Position, eye):F0} m, placed at ({near.Position.X:F1}, {near.Position.Y:F1}, {near.Position.Z:F1}), outline bottom {near.Bottom:F1} height {near.Height:F1}, weight {Inside(near, eye):0.##}";
	}

	// 0 outside, 1 inside past the fades, between them within a fade of the outline (horizontally) or of the bottom and top.
	public static float Inside(Area area, Vector3 eye)
	{
		Vector3 local = Vector3.Transform(eye - area.Position, area.Inverse) / area.Scale;
		float below = local.Z - area.Bottom, above = area.Bottom + area.Height - local.Z;
		if (below < 0f || above < 0f)
		{
			return 0f;
		}
		Vector2 q = new(local.X, local.Y);
		Vector2[] p = area.Outline;
		bool inside = false;
		float edge = float.MaxValue;
		for (int i = 0, j = p.Length - 1; i < p.Length; j = i++)
		{
			// Even-odd rule on the outline, in the node's plane.
			if ((p[i].Y > q.Y) != (p[j].Y > q.Y) && q.X < (p[j].X - p[i].X) * (q.Y - p[i].Y) / (p[j].Y - p[i].Y) + p[i].X)
			{
				inside = !inside;
			}
			if (area.HorizontalFade > 0f)
			{
				Vector2 e = p[i] - p[j];
				float t = Math.Clamp(Vector2.Dot(q - p[j], e) / Math.Max(e.LengthSquared(), 1e-6f), 0f, 1f);
				edge = Math.Min(edge, Vector2.Distance(q, p[j] + e * t));
			}
		}
		if (!inside)
		{
			return 0f;
		}
		float w = area.HorizontalFade > 0f ? Math.Min(1f, edge / area.HorizontalFade) : 1f;
		return area.VerticalFade > 0f ? Math.Min(w, Math.Min(1f, Math.Min(below, above) / area.VerticalFade)) : w;
	}
}
