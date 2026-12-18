// SPDX-License-Identifier: GPL-3.0-only
// The ghosts of the Repeat section.
// A ghost is each object's own turned box, carried by a copy: dashed cyan outlines appended to Studio's
// OverlayLines (no depth, as selection boxes) and a translucent fill in OverlayFills (depth-tested).
// They are overlay lists, never instances: nothing to pick, nothing in the document.
// - Build (UI thread, on a change of a field, the selection or the document) computes the lists once.
// - Overlays (StudioSession.BuildOverlays, every Tick) only appends the cached lists.
// Budget: 2,000 boxes (above 4 objects, one box for the whole selection per copy), dashes while there are
// 600 boxes or fewer, solid edges above. A rebuild asks for a frame (D3DRenderer.Touch, the still view).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using NCWE.Core;

namespace NCWE.Render;

public static class RepeatGhosts
{
	private const string Part = "repeat";

	private const int MaxBoxes = 2000;

	private const int DashedUpTo = 600;

	private const int ObjectsBoxedAlone = 4;

	private static readonly Vector4 LineColor = new(0.133f, 0.890f, 0.949f, 1f);

	private static readonly Vector4 FillColor = new(0.133f, 0.890f, 0.949f, 0.16f);

	// The 12 edges and the 6 faces of a box whose corner i has X max when bit 0 is set, Y max bit 1, Z max bit 2.
	private static readonly int[] Edges = { 0, 1, 2, 3, 4, 5, 6, 7, 0, 2, 1, 3, 4, 6, 5, 7, 0, 4, 1, 5, 2, 6, 3, 7 };

	private static readonly int[] Faces = { 0, 2, 6, 4, 1, 3, 7, 5, 0, 1, 5, 4, 2, 3, 7, 6, 0, 1, 3, 2, 4, 5, 7, 6 };

	private sealed record Cache(DebugLine[] Lines, DebugTriangle[] Fills);

	private static Cache? _cache;

	private static readonly Stopwatch AppendClock = new();

	public static int Boxes { get; private set; }

	public static bool Dashed { get; private set; }

	public static double RebuildMs { get; private set; }

	public static double AppendMsMax { get; private set; }

	public static int LineCount => _cache?.Lines.Length ?? 0;

	public static int FillCount => _cache?.Fills.Length ?? 0;

	// boxes: each selected object's 8 game-space corners (AnnotateMarks.ObjectCorners), null when not loaded.
	public static void Build(Vector3 pivot, IReadOnlyList<Vector3[]> boxes, IReadOnlyList<PlacementTransform> copies)
	{
		long start = Stopwatch.GetTimestamp();
		var shapes = new List<Vector3[]>(boxes);
		if (shapes.Count > ObjectsBoxedAlone || shapes.Count * copies.Count > MaxBoxes)
		{
			shapes = new List<Vector3[]> { Union(boxes) };
		}
		int copiesShown = Math.Min(copies.Count, MaxBoxes / Math.Max(1, shapes.Count));
		int count = shapes.Count * copiesShown;
		bool dashed = count <= DashedUpTo;
		var lines = new DebugLine[count * (dashed ? 36 : 12)];
		var fills = new DebugTriangle[count * 12];
		int l = 0, f = 0;
		Span<Vector3> v = stackalloc Vector3[8];
		for (int k = 0; k < copiesShown; k++)
		{
			foreach (Vector3[] corners in shapes)
			{
				for (int i = 0; i < 8; i++)
				{
					v[i] = Coordinates.GameToView(RepeatPatterns.Carry(copies[k], pivot, corners[i]));
				}
				for (int e = 0; e < Edges.Length; e += 2)
				{
					Vector3 a = v[Edges[e]], b = v[Edges[e + 1]];
					if (dashed)
					{
						// Three dashes, two gaps, of a fifth of the edge each.
						for (int d = 0; d < 5; d += 2)
						{
							lines[l++] = new DebugLine(Vector3.Lerp(a, b, d / 5f), Vector3.Lerp(a, b, (d + 1) / 5f), LineColor);
						}
					}
					else
					{
						lines[l++] = new DebugLine(a, b, LineColor);
					}
				}
				for (int q = 0; q < Faces.Length; q += 4)
				{
					fills[f++] = new DebugTriangle(v[Faces[q]], v[Faces[q + 1]], v[Faces[q + 2]], FillColor);
					fills[f++] = new DebugTriangle(v[Faces[q]], v[Faces[q + 2]], v[Faces[q + 3]], FillColor);
				}
			}
		}
		_cache = new Cache(lines, fills);
		Boxes = count;
		Dashed = dashed;
		RebuildMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
		if (RebuildMs > 8)
		{
			StudioLog.Warn(Part, $"ghosts rebuilt in {RebuildMs:F1} ms ({count} boxes): over the 8 ms budget");
		}
		D3DRenderer.Touch();
	}

	public static void Clear()
	{
		if (_cache != null)
		{
			_cache = null;
			Boxes = 0;
			D3DRenderer.Touch();
		}
	}

	// Called at every return of StudioSession.BuildOverlays, after Studio refilled its lists.
	internal static void Overlays(IEditSession session)
	{
		if (_cache is not { } cache)
		{
			return;
		}
		try
		{
			AppendClock.Restart();
			D3DRenderer renderer = session.Renderer;
			renderer.OverlayLines.AddRange(cache.Lines);
			renderer.OverlayFills.AddRange(cache.Fills);
			double ms = AppendClock.Elapsed.TotalMilliseconds;
			AppendMsMax = Math.Max(AppendMsMax, ms);
			if (ms > 1)
			{
				StudioLog.Warn(Part, $"ghosts appended in {ms:F2} ms ({cache.Lines.Length} lines): over the 1 ms budget");
			}
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "ghosts not drawn, cleared", ex);
			_cache = null;
		}
	}

	public static void ResetStats() => AppendMsMax = 0;

	// One box around every corner of the selection, in game space (axis-aligned).
	private static Vector3[] Union(IReadOnlyList<Vector3[]> boxes)
	{
		Vector3 lo = new(float.PositiveInfinity), hi = new(float.NegativeInfinity);
		foreach (Vector3[] corners in boxes)
		{
			foreach (Vector3 c in corners)
			{
				lo = Vector3.Min(lo, c);
				hi = Vector3.Max(hi, c);
			}
		}
		var result = new Vector3[8];
		for (int i = 0; i < 8; i++)
		{
			result[i] = new Vector3((i & 1) == 0 ? lo.X : hi.X, (i & 2) == 0 ? lo.Y : hi.Y, (i & 4) == 0 ? lo.Z : hi.Z);
		}
		return result;
	}
}
