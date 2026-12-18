// SPDX-License-Identifier: GPL-3.0-only
// Object snap with turned boxes.
// Studio's StudioSession.SnapMove snaps a move to the faces of the neighbours' boxes, but those
// boxes are world-aligned bounds of each mesh (StudioSession.Transformed takes the min and max of
// its 8 turned corners). A turned object therefore sits in a box larger than itself, and a turned
// selection stops short of a wall, or a turned wall holds things off by its corners' box.
// Here each box keeps its turn (an oriented box: centre, three axes, half sizes):
// - StudioSession.BeginObjectSnap calls Begin first: it gathers the
//   same neighbours as Studio (drawn meshes near the selection, not over 80 m, at most 4000) as
//   oriented boxes, and the selection's box in the axes of its first object. It answers true, so
//   Studio's own gathering does not run; false (an error) leaves Studio's.
// - SnapMove asks Active first; when true, Move answers instead of Studio's code.
// - Move tries, for each neighbour, the face axes of both boxes: on each axis the selection may
//   touch the neighbour (its face on the neighbour's face) and, when both boxes have a face on
//   that axis, line up with it (flush faces). The two boxes must face each other on every other
//   face axis. The nearest gap under the threshold wins; it is closed along the move's own axes
//   (the gizmo's driven axes, or the view axes the move uses), then the next nearest on the axes
//   left, so a plane drag can sit in a corner.
// - Two unturned boxes give Studio's answer: their face axes are the world's.
// Budget: Begin is one pass over the drawn meshes per drag, like Studio's. Move is at most three
// passes over the neighbours kept (a sphere test first), no allocation; about 0.1 ms for 4000.
// Switch: Studio's own object snap toggle, and snap.objects (Snapping.cs).
using System;
using System.Collections.Generic;
using System.Numerics;
using NCWE.Core;

namespace NCWE.Render;

public static class BoxSnap
{
	private const string Part = "box-snap";

	// Two face axes closer than this (cosine, about 2 degrees) are the same axis.
	private const float SameAxis = 0.9994f;

	// A gap is closed only along a direction of the move within about 70 degrees of its axis.
	private const float LeastReach = 0.12f;

	private const int MaxTargets = 4000;

	private struct Box
	{
		public Vector3 Center;

		public Vector3 A0, A1, A2;

		public Vector3 Half;

		public float Radius;

		public Vector3 Axis(int i) => i == 0 ? A0 : i == 1 ? A1 : A2;

		// Half the box's extent along a unit axis.
		public float Reach(Vector3 n) =>
			Half.X * MathF.Abs(Vector3.Dot(A0, n)) + Half.Y * MathF.Abs(Vector3.Dot(A1, n)) + Half.Z * MathF.Abs(Vector3.Dot(A2, n));
	}

	private static Box[] _targets = Array.Empty<Box>();

	private static int _count;

	private static Box _selection;

	private static bool _active;

	// The last Move's result, for the diagnostics readout.
	public static string LastSnap { get; private set; } = "none";

	public static bool Active() => _active && Snapping.ObjectSnap;

	internal static bool Begin(IEditSession session)
	{
		_active = false;
		try
		{
			D3DRenderer renderer = session.Renderer;
			Dictionary<ulong, MeshAsset> assets = session.MeshAssets;
			HashSet<string> selected = session.SelectionSet;
			if (renderer.RenderedWorldCamera is not CameraFrame frame)
			{
				return true;
			}
			IReadOnlyList<DrawnPlacement> drawn = renderer.DrawnPlacements;
			if (!SelectionBox(drawn, assets, selected, frame.Origin))
			{
				return true;
			}
			if (_targets.Length < MaxTargets)
			{
				_targets = new Box[MaxTargets];
			}
			_count = 0;
			float reach = _selection.Radius + 15f;
			foreach (DrawnPlacement item in drawn)
			{
				if (_count == MaxTargets)
				{
					break;
				}
				if (selected.Contains(item.Id) || !assets.TryGetValue(item.MeshHash, out MeshAsset? mesh))
				{
					continue;
				}
				Box box = Oriented(mesh.Bounds, item.RelativeModel, frame.Origin);
				// Terrain and whole buildings, as Studio: a world-aligned size over 80 m.
				if (box.Reach(Vector3.UnitX) > 40f || box.Reach(Vector3.UnitY) > 40f || box.Reach(Vector3.UnitZ) > 40f)
				{
					continue;
				}
				if (Vector3.Distance(box.Center, _selection.Center) > reach + box.Radius)
				{
					continue;
				}
				_targets[_count++] = box;
			}
			_active = true;
			return true;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "snap targets not gathered: Studio's own box snap is used", ex);
			_active = false;
			return false;
		}
	}

	public static void End()
	{
		_active = false;
		_count = 0;
	}

	// The selection's box in the axes of its first drawn object; false when none is drawn.
	private static bool SelectionBox(IReadOnlyList<DrawnPlacement> drawn, Dictionary<ulong, MeshAsset> assets, HashSet<string> selected, Vector3 origin)
	{
		bool found = false;
		Vector3 lo = new(float.PositiveInfinity), hi = new(float.NegativeInfinity);
		Box frame = default;
		foreach (DrawnPlacement item in drawn)
		{
			if (!selected.Contains(item.Id) || !assets.TryGetValue(item.MeshHash, out MeshAsset? mesh))
			{
				continue;
			}
			Box box = Oriented(mesh.Bounds, item.RelativeModel, origin);
			if (!found)
			{
				frame = box;
				found = true;
			}
			// The box's extent on the frame's axes, from its centre and reach.
			Vector3 c = new(Vector3.Dot(box.Center, frame.A0), Vector3.Dot(box.Center, frame.A1), Vector3.Dot(box.Center, frame.A2));
			Vector3 r = new(box.Reach(frame.A0), box.Reach(frame.A1), box.Reach(frame.A2));
			lo = Vector3.Min(lo, c - r);
			hi = Vector3.Max(hi, c + r);
		}
		if (!found)
		{
			return false;
		}
		Vector3 mid = (lo + hi) * 0.5f;
		_selection = frame;
		_selection.Center = frame.A0 * mid.X + frame.A1 * mid.Y + frame.A2 * mid.Z;
		_selection.Half = (hi - lo) * 0.5f;
		_selection.Radius = _selection.Half.Length();
		return true;
	}

	private static Box Oriented(Bounds3 local, Matrix4x4 model, Vector3 origin)
	{
		Vector3 r0 = new(model.M11, model.M12, model.M13), r1 = new(model.M21, model.M22, model.M23), r2 = new(model.M31, model.M32, model.M33);
		Vector3 scale = new(r0.Length(), r1.Length(), r2.Length());
		Vector3 half = (local.Max - local.Min) * 0.5f * scale;
		var box = new Box
		{
			Center = Vector3.Transform((local.Min + local.Max) * 0.5f, model) + origin,
			A0 = scale.X > 1e-6f ? r0 / scale.X : Vector3.UnitX,
			A1 = scale.Y > 1e-6f ? r1 / scale.Y : Vector3.UnitY,
			A2 = scale.Z > 1e-6f ? r2 / scale.Z : Vector3.UnitZ,
			Half = Vector3.Abs(half),
		};
		box.Radius = box.Half.Length();
		return box;
	}

	// Replaces StudioSession.SnapMove(move, threshold) while Active: the move (view space) with its
	// gaps to the neighbours closed.
	public static Vector3 Move(Vector3 move, float threshold)
	{
		try
		{
			// A fixed reach in place of Studio's own, which grows with the camera's distance.
			threshold = Snapping.Reach > 0 ? Snapping.Reach : threshold;
			Span<Vector3> free = stackalloc Vector3[3];
			int freeCount = GizmoAxes.Driven(free, move);
			Vector3 result = move;
			int closed = 0;
			while (freeCount > 0)
			{
				if (Nearest(result, threshold, free[..freeCount]) is not (Vector3 correction, Vector3 along))
				{
					break;
				}
				result += correction;
				closed++;
				freeCount = Without(free, freeCount, along);
			}
			LastSnap = closed == 0 ? "none" : $"{closed} gap(s) closed";
			return result;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "move not snapped", ex);
			return move;
		}
	}

	// The nearest gap under the threshold, as a correction within the free directions and the
	// direction it used; null when none.
	private static (Vector3, Vector3)? Nearest(Vector3 move, float threshold, ReadOnlySpan<Vector3> free)
	{
		Box s = _selection;
		s.Center += move;
		float best = threshold;
		Vector3 bestCorrection = default, bestAlong = default;
		bool any = false;
		Span<Vector3> axes = stackalloc Vector3[6];
		Span<float> gaps = stackalloc float[4];
		for (int t = 0; t < _count; t++)
		{
			ref Box b = ref _targets[t];
			if (Vector3.Distance(s.Center, b.Center) > s.Radius + b.Radius + threshold)
			{
				continue;
			}
			axes[0] = b.A0; axes[1] = b.A1; axes[2] = b.A2; axes[3] = s.A0; axes[4] = s.A1; axes[5] = s.A2;
			for (int k = 0; k < 6; k++)
			{
				Vector3 n = axes[k];
				// The selection's axes repeat the neighbour's when both are turned alike.
				if (k >= 3 && Shares(n, b))
				{
					continue;
				}
				if (!Facing(s, b, axes, k, threshold))
				{
					continue;
				}
				Vector3 p = Project(n, free);
				float reach = Vector3.Dot(p, n);
				if (reach < LeastReach)
				{
					continue;
				}
				float sc = Vector3.Dot(s.Center, n), sr = s.Reach(n), tc = Vector3.Dot(b.Center, n), tr = b.Reach(n);
				float sLo = sc - sr, sHi = sc + sr, tLo = tc - tr, tHi = tc + tr;
				bool flush = k < 3 ? Shares(n, s) : true;
				gaps[0] = tHi - sLo;
				gaps[1] = tLo - sHi;
				gaps[2] = flush ? tLo - sLo : float.NaN;
				gaps[3] = flush ? tHi - sHi : float.NaN;
				foreach (float d in gaps)
				{
					if (MathF.Abs(d) < best)
					{
						best = MathF.Abs(d);
						bestCorrection = p * (d / reach);
						bestAlong = Vector3.Normalize(p);
						any = true;
					}
				}
			}
		}
		return any ? (bestCorrection, bestAlong) : null;
	}

	// The box has a face axis along n.
	private static bool Shares(Vector3 n, in Box box) =>
		MathF.Abs(Vector3.Dot(n, box.A0)) > SameAxis || MathF.Abs(Vector3.Dot(n, box.A1)) > SameAxis || MathF.Abs(Vector3.Dot(n, box.A2)) > SameAxis;

	// The boxes overlap, within the threshold, on every face axis but axis k (and its repeats).
	private static bool Facing(in Box s, in Box b, ReadOnlySpan<Vector3> axes, int k, float threshold)
	{
		Vector3 n = axes[k];
		for (int m = 0; m < 6; m++)
		{
			Vector3 a = axes[m];
			if (m == k || MathF.Abs(Vector3.Dot(a, n)) > SameAxis)
			{
				continue;
			}
			float gap = MathF.Abs(Vector3.Dot(s.Center - b.Center, a)) - s.Reach(a) - b.Reach(a);
			if (gap > threshold)
			{
				return false;
			}
		}
		return true;
	}

	// n's part within the free directions (orthonormal).
	private static Vector3 Project(Vector3 n, ReadOnlySpan<Vector3> free)
	{
		Vector3 p = Vector3.Zero;
		foreach (Vector3 e in free)
		{
			p += e * Vector3.Dot(n, e);
		}
		return p;
	}

	// The free directions with `along` taken out, orthonormal again; their new count.
	private static int Without(Span<Vector3> free, int count, Vector3 along)
	{
		int kept = 0;
		for (int i = 0; i < count; i++)
		{
			Vector3 e = free[i] - along * Vector3.Dot(free[i], along);
			for (int j = 0; j < kept; j++)
			{
				e -= free[j] * Vector3.Dot(e, free[j]);
			}
			if (e.LengthSquared() > 1e-4f)
			{
				free[kept++] = Vector3.Normalize(e);
			}
		}
		return kept;
	}
}
