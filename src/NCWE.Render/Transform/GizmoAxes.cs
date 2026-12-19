// SPDX-License-Identifier: GPL-3.0-only
// A move held on one axis moves on that axis only.
// Two causes, in Studio 1.0.0:
// - Object snap (on by default) runs after the gizmo, in ViewportController: StudioSession.SnapMove
//   snaps each WORLD component of the move to the faces of nearby boxes. A drag on one gizmo arrow
//   then also moved the other world axes, and a drag along a LOCAL axis of a turned object left
//   that axis: the object never ended aligned.
// - StudioSession.PivotTransforms rebuilds every object as m * inverse(start) * now and decomposes
//   it again. Far from the map's origin (|x| ~ 2000 m) float rounding adds ~0.1 mm on every
//   component and a little rotation, at each move.
// The fix:
// - Track (called by Gizmo.Manipulate) follows a gizmo drag: its basis (world axes,
//   or the pivot's own axes in local mode) and, from the raw gizmo move, which of those axes the
//   handle drives (one arrow, two for a plane handle, three for the centre).
// - Constrain (called first in StudioSession.PreviewPivot) puts the snapped result back on those
//   axes, and keeps the rotation and scale of the start for a move (the position for a turn or a
//   scale).
// - Translated (called first in StudioSession.PivotTransforms) moves each object by the delta alone
//   when start and now differ by a translation, so nothing else drifts. Modal G moves use it too.
using System;
using System.Collections.Generic;
using System.Numerics;
using NCWE.Core;

namespace NCWE.Render;

public static class GizmoAxes
{
	private const string Part = "axes";

	// A drag counts as stale when Track has not seen it for this long (the gizmo left the screen).
	private const long StaleMs = 500;

	private static bool _dragging;

	private static int _operation;

	private static Vector3 _startTranslation;

	private static Vector3[] _basis = { Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ };

	// Bit i set: the handle drives basis axis i. 0 until the move is long enough to tell.
	private static int _mask;

	private static long _seen;

	// The raw gizmo move of the last Track (camera-relative, which a move does not change while
	// the camera stays), world or local mode, and the precision state (Snapping.cs).
	private static Vector3 _lastRaw;

	private static bool _world = true;

	private static bool _precise;

	private static Vector3 _anchorRaw, _anchorOut, _offset, _lastOut;

	// The StudioSession last seen by Translated, for surface placement.
	private static IEditSession? _session;

	// Called after each native manipulate (Gizmo.Manipulate). input/output: the model matrix
	// before and after, camera-relative; world: the gizmo's world mode (else local).
	public static void Track(Matrix4x4 input, Matrix4x4 output, int operation, bool world)
	{
		try
		{
			bool usingNow = Gizmo.IsUsing() != 0;
			_seen = Environment.TickCount64;
			if (!usingNow)
			{
				if (_ownSnap)
				{
					_ownSnap = false;
					BoxSnap.End();
				}
				if (_dragging && KeyStrip.Owner == StripOwner)
				{
					KeyStrip.Hide();
				}
				_stripState = -1;
				_dragging = false;
				_mask = 0;
				return;
			}
			if (!_dragging)
			{
				_dragging = true;
				_operation = operation;
				_startTranslation = input.Translation;
				_mask = 0;
				_basis = world ? new[] { Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ } : Axes(input);
				// Local mode on an object whose axes are the world's (not turned, or by whole quarter turns):
				// the world grid applies as in world mode.
				_world = world || AlignedWithWorld(_basis);
				_precise = false;
				_offset = Vector3.Zero;
				_turn = new TurnState();
			}
			Vector3 raw = output.Translation - _startTranslation;
			_lastRaw = raw;
			ShowStrip();
			if (_mask == 0 && _operation == 0 && raw.Length() > 1e-3f)
			{
				float floor = raw.Length() * 0.02f;
				_mask = (MathF.Abs(Vector3.Dot(raw, _basis[0])) > floor ? 1 : 0)
					| (MathF.Abs(Vector3.Dot(raw, _basis[1])) > floor ? 2 : 0)
					| (MathF.Abs(Vector3.Dot(raw, _basis[2])) > floor ? 4 : 0);
			}
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "gizmo drag not followed", ex);
		}
	}

	// Called first in StudioSession.PreviewPivot(start, now): the "now" the preview is built from.
	public static Matrix4x4 Constrain(Matrix4x4 start, Matrix4x4 now)
	{
		try
		{
			if (!_dragging || Environment.TickCount64 - _seen > StaleMs)
			{
				return ModalOnAxis(start, now);
			}
			Matrix4x4 result = start;
			if (_operation != 0)
			{
				// A turn or a scale about the pivot: the pivot stays where it was; Shift slows it, as a move.
				result = PreciseTurnOrScale(start, now);
				result.Translation = start.Translation;
				return result;
			}
			if (_mask == 0)
			{
				return now;
			}
			if (Snapping.Surface && Surface(null) is Vector3 onSurface)
			{
				result.Translation = start.Translation + OnDriven(onSurface - start.Translation);
				return result;
			}
			// Studio's box snap, or the raw gizmo move when object snap is off; then precision.
			Vector3 snapped = Snapping.ObjectSnap ? OwnSnap(now.Translation - start.Translation) : _lastRaw;
			_onFace = Snapping.ObjectSnap && Vector3.DistanceSquared(snapped, now.Translation - start.Translation) > 1e-8f;
			Vector3 move = Precise(snapped);
			Vector3 kept = Keep(move, 0) + Keep(move, 1) + Keep(move, 2);
			result.Translation = OnGrid(start.Translation, kept);
			return result;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "move not constrained", ex);
			return now;
		}
	}

	// A keyboard move (G, then X, Y or Z) held on an axis or a plane: the snapped move put back on it.
	// Studio's box snap already keeps to the moved axes, but when it is not active (no rendered
	// frame yet, a selection without a mesh box) Studio's own SnapMove snaps every world component.
	private static Matrix4x4 ModalOnAxis(Matrix4x4 start, Matrix4x4 now)
	{
		if (StudioHooks.ViewportModal?.Invoke() is not ModalTransform modal
			|| modal.Kind != ModalKind.Move || modal.Start != start)
		{
			return now;
		}
		// Place on surfaces, G: the point under the modal's pointer, kept on its axis or plane; a typed
		// amount wins.
		if (Snapping.Surface && !modal.TypedValue.HasValue && Surface(modal.Pointer) is Vector3 hit)
		{
			Vector3 rel = hit - start.Translation;
			if (modal.Axis >= 0)
			{
				Vector3 n = Vector3.Normalize(modal.Direction(modal.Axis));
				rel = modal.Plane ? rel - n * Vector3.Dot(rel, n) : n * Vector3.Dot(rel, n);
			}
			Matrix4x4 landed = now;
			landed.Translation = start.Translation + rel;
			return landed;
		}
		if (modal.Axis < 0)
		{
			return now;
		}
		Vector3 d = Vector3.Normalize(modal.Direction(modal.Axis));
		Vector3 move = now.Translation - start.Translation;
		Vector3 kept = modal.Plane ? move - d * Vector3.Dot(move, d) : d * Vector3.Dot(move, d);
		if (Vector3.DistanceSquared(kept, move) < 1e-10f)
		{
			return now;
		}
		Matrix4x4 result = now;
		result.Translation = start.Translation + kept;
		return result;
	}

	// The directions a move may take (BoxSnap.cs), orthonormal: the gizmo handle's driven
	// axes during a drag, else the view axes the move uses (a modal G move). Their count.
	internal static int Driven(Span<Vector3> into, Vector3 move)
	{
		int count = 0;
		bool gizmo = _dragging && _operation == 0 && _mask != 0 && Environment.TickCount64 - _seen <= StaleMs;
		for (int axis = 0; axis < 3; axis++)
		{
			Vector3 e = gizmo ? _basis[axis] : axis == 0 ? Vector3.UnitX : axis == 1 ? Vector3.UnitY : Vector3.UnitZ;
			bool used = gizmo ? (_mask & (1 << axis)) != 0 : MathF.Abs(Vector3.Dot(move, e)) > 1e-4f;
			if (!used)
			{
				continue;
			}
			for (int j = 0; j < count; j++)
			{
				e -= into[j] * Vector3.Dot(e, into[j]);
			}
			if (e.LengthSquared() > 1e-4f)
			{
				into[count++] = Vector3.Normalize(e);
			}
		}
		return count;
	}

	// object snap took the move to a face. Shown again only when one of these changes.
	private const string StripOwner = "snap";

	private static int _stripState = -1;

	private static bool _onFace;

	private static void ShowStrip()
	{
		bool steps = Snapping.StudioSnapOn;
		int state = _operation | (steps ? 4 : 0) | (_onFace ? 8 : 0) | (Snapping.Grid ? 16 : 0);
		if (state == _stripState)
		{
			return;
		}
		_stripState = state;
		string mode = _operation switch { 1 => L.T("Turn"), 2 => L.T("Scale"), _ => L.T("Move") };
		string detail = steps ? L.F("step {0}", Snapping.StepText(_operation, Snapping.Step(_operation))) : L.T("no steps");
		if (_operation == 0 && _onFace)
		{
			detail += " · " + L.T("snapped to a face");
		}
		KeyStrip.Show(mode, detail, new[] { ("Ctrl", steps ? L.T("no steps") : L.T("steps")), ("Shift", L.T("finer")) },
			KeyStrip.Colour(0.133f, 0.890f, 0.949f, 1f), StripOwner);
	}

	// Shift held on a turn or a scale, as on a move: from where Shift went down the change goes PrecisionFactor
	// as fast (the turn's angle, each axis' scale ratio as a power); when it comes up the drag carries on from there.
	// The change is taken in the pivot's own frame: now = start's scale and turn, then the delta.
	private sealed class TurnState
	{
		public Quaternion AnchorRaw = Quaternion.Identity, AnchorOut = Quaternion.Identity, Offset = Quaternion.Identity, Out = Quaternion.Identity;

		public Vector3 ScaleAnchorRaw = Vector3.One, ScaleAnchorOut = Vector3.One, ScaleOffset = Vector3.One, ScaleOut = Vector3.One;

		public bool Precise;
	}

	private static TurnState _turn = new();

	private static Matrix4x4 PreciseTurnOrScale(Matrix4x4 start, Matrix4x4 now) => PreciseTurnOrScale(start, now, Snapping.ShiftHeld, Snapping.PrecisionFactor, _turn);

	private static Matrix4x4 PreciseTurnOrScale(Matrix4x4 start, Matrix4x4 now, bool held, float f, TurnState st)
	{
		if (!Matrix4x4.Decompose(start, out Vector3 s0, out Quaternion r0, out _) || !Matrix4x4.Decompose(now, out Vector3 s1, out Quaternion r1, out _)
			|| MathF.Abs(s0.X * s0.Y * s0.Z) < 1e-12f)
		{
			return now;
		}
		// The raw change since the drag began: a turn (r1 = rawTurn after r0) and a scale ratio per axis.
		Quaternion rawTurn = Quaternion.Normalize(r1 * Quaternion.Inverse(r0));
		var rawScale = new Vector3(s1.X / s0.X, s1.Y / s0.Y, s1.Z / s0.Z);
		if (held && !st.Precise)
		{
			st.Precise = true;
			st.AnchorRaw = rawTurn;
			st.AnchorOut = st.Offset * rawTurn;
			st.ScaleAnchorRaw = rawScale;
			st.ScaleAnchorOut = st.ScaleOffset * rawScale;
		}
		else if (!held && st.Precise)
		{
			st.Precise = false;
			st.Offset = st.Out * Quaternion.Inverse(rawTurn);
			st.ScaleOffset = new Vector3(st.ScaleOut.X / rawScale.X, st.ScaleOut.Y / rawScale.Y, st.ScaleOut.Z / rawScale.Z);
		}
		if (st.Precise)
		{
			Quaternion since = rawTurn * Quaternion.Inverse(st.AnchorRaw);
			st.Out = Quaternion.Normalize(Quaternion.Slerp(Quaternion.Identity, since, f) * st.AnchorOut);
			st.ScaleOut = st.ScaleAnchorOut * new Vector3(Power(rawScale.X / st.ScaleAnchorRaw.X, f), Power(rawScale.Y / st.ScaleAnchorRaw.Y, f), Power(rawScale.Z / st.ScaleAnchorRaw.Z, f));
		}
		else
		{
			st.Out = Quaternion.Normalize(st.Offset * rawTurn);
			st.ScaleOut = st.ScaleOffset * rawScale;
		}
		if (st.Offset == Quaternion.Identity && st.ScaleOffset == Vector3.One && !st.Precise)
		{
			return now;
		}
		return Matrix4x4.CreateScale(s0 * st.ScaleOut) * Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(st.Out * r0)) * Matrix4x4.CreateTranslation(now.Translation);
	}

	// NCWE_GIZMO_PRECISION_CHECK=1: once, a drag computed without the gizmo (a turn about Z and a scale on X,
	// Shift down then up, factor 0.1), logged as the angles and scales it gives.
	private static bool _selfTested;

	internal static void SelfTest()
	{
		if (_selfTested || Environment.GetEnvironmentVariable("NCWE_GIZMO_PRECISION_CHECK") != "1")
		{
			return;
		}
		_selfTested = true;
		var st = new TurnState();
		Matrix4x4 start = Matrix4x4.CreateRotationZ(0.3f) * Matrix4x4.CreateTranslation(10, 20, 30);
		Matrix4x4 At(float degrees, float sx) => Matrix4x4.CreateScale(sx, 1, 1) * Matrix4x4.CreateRotationZ(0.3f + degrees * MathF.PI / 180f) * Matrix4x4.CreateTranslation(10, 20, 30);
		var lines = new List<string>();
		foreach ((float deg, float sx, bool held) in new[] { (30f, 1.5f, false), (30f, 1.5f, true), (50f, 2.5f, true), (50f, 2.5f, false), (60f, 3.0f, false) })
		{
			Matrix4x4 m = PreciseTurnOrScale(start, At(deg, sx), held, 0.1f, st);
			Matrix4x4.Decompose(m, out Vector3 sc, out Quaternion q, out _);
			float angle = MathF.Atan2(2f * (q.W * q.Z + q.X * q.Y), 1f - 2f * (q.Y * q.Y + q.Z * q.Z)) * 180f / MathF.PI - 0.3f * 180f / MathF.PI;
			lines.Add($"raw {deg:0}° x{sx:0.0}{(held ? " Shift" : "")} -> {angle:0.0}° x{sc.X:0.00}");
		}
		StudioLog.Info(Part, "precision check (expected 30° x1.50, 30° x1.50, 32° x1.58, 32° x1.58, 42° x1.89): " + string.Join("; ", lines));
	}

	private static float Power(float ratio, float f) => ratio > 0 ? MathF.Pow(ratio, f) : 1f + (ratio - 1f) * f;

	// Shift held: the move goes PrecisionFactor as fast from where Shift went down; when it
	// comes up the move carries on from there, without a jump.
	private static Vector3 Precise(Vector3 raw)
	{
		bool held = Snapping.ShiftHeld;
		if (held && !_precise)
		{
			_precise = true;
			_anchorRaw = raw;
			_anchorOut = raw + _offset;
		}
		else if (!held && _precise)
		{
			_precise = false;
			_offset = _lastOut - raw;
		}
		_lastOut = _precise ? _anchorOut + (raw - _anchorRaw) * Snapping.PrecisionFactor : raw + _offset;
		return _lastOut;
	}

	// Snap on (Studio's toggle) with the world grid: each driven axis on the absolute grid (world
	// mode), or the move along it in whole steps (local mode).
	private static Vector3 OnGrid(Vector3 start, Vector3 kept)
	{
		if (!Snapping.StudioSnapOn || !Snapping.Grid)
		{
			return start + kept;
		}
		float step = Snapping.Step(0);
		if (_world)
		{
			// Each driven axis is a world axis (or its opposite): its world coordinate onto the grid.
			Vector3 p = start + kept;
			for (int axis = 0; axis < 3; axis++)
			{
				if ((_mask & (1 << axis)) != 0)
				{
					float along = Vector3.Dot(p, _basis[axis]);
					p += _basis[axis] * (Snapping.OnGrid(along, step) - along);
				}
			}
			return p;
		}
		return start + Steps(kept, 0, step) + Steps(kept, 1, step) + Steps(kept, 2, step);
	}

	// True when each axis of the basis is a world axis or its opposite (within 0.01 degree or so).
	private static bool AlignedWithWorld(Vector3[] basis) =>
		Array.TrueForAll(basis, b => MathF.Max(MathF.Abs(b.X), MathF.Max(MathF.Abs(b.Y), MathF.Abs(b.Z))) > 0.99999f);

	private static Vector3 Steps(Vector3 kept, int axis, float step)
	{
		return (_mask & (1 << axis)) != 0 ? _basis[axis] * Snapping.OnGrid(Vector3.Dot(kept, _basis[axis]), step) : Vector3.Zero;
	}

	// Where the cursor's ray first meets a drawn object that is not selected (absolute view space):
	// the cursor from ImGui (the viewport's own coordinates), the camera of the last drawn frame,
	// Studio's own picking (StudioSession.NearestDrawn, the same as a click). Null when nothing is hit.
	private static Vector3? Surface(Vector2? at)
	{
		if (_session == null || D3DRenderer.Current?.RenderedWorldCamera is not CameraFrame frame)
		{
			SurfaceNote(_session == null ? "no session seen yet" : "no rendered camera");
			return null;
		}
		// The pointer as Studio feeds ImGui (viewport pixels), over the scene's pixel size (the size
		// Studio's own picking passes as the viewport).
		Vector2 pixel = at ?? ImGuiNET.ImGui.GetIO().MousePos;
		Vector2 viewport = new(Math.Max(1, D3DRenderer.Current.SceneWidth), Math.Max(1, D3DRenderer.Current.SceneHeight));
		Ray3 ray = ScenePicking.ViewRay(pixel, viewport, frame.View, frame.Projection);
		HashSet<string> selected = _session.SelectionSet;
		Func<DrawnPlacement, bool> accept = item => !selected.Contains(item.Id);
		(DrawnPlacement Item, float Distance)? hit = _session.NearestDrawn(ray, frame, accept, false);
		// Nothing hit, or only far away (the ray left the loaded world): the move stays a plain move.
		if (hit is not { } found || found.Item2 > SurfaceReach)
		{
			SurfaceNote(hit == null ? $"nothing under the pointer {pixel.X:F0},{pixel.Y:F0}" : $"hit beyond {SurfaceReach} m");
			return null;
		}
		Vector3 point = frame.Origin + ray.Origin + ray.Direction * found.Item2;
		if (Environment.TickCount64 - _surfaceLogged > 1000)
		{
			_surfaceLogged = Environment.TickCount64;
			StudioLog.Debug(Part, $"surface: pointer {pixel.X:F0},{pixel.Y:F0} of {viewport.X:F0}x{viewport.Y:F0}, ray origin {ray.Origin.X:F2},{ray.Origin.Y:F2},{ray.Origin.Z:F2} dir {ray.Direction.X:F2},{ray.Direction.Y:F2},{ray.Direction.Z:F2}, hit {found.Item1.Id} at {found.Item2:F2} m, point {point.X:F2},{point.Y:F2},{point.Z:F2}, camera origin {frame.Origin.X:F1},{frame.Origin.Y:F1},{frame.Origin.Z:F1}");
		}
		return point;
	}

	private static long _surfaceLogged;

	// A surface further than this from the camera is not taken (metres).
	private const float SurfaceReach = 200f;

	// Why a surface move did not happen, once a second at most.
	private static void SurfaceNote(string why)
	{
		if (Environment.TickCount64 - _surfaceLogged > 1000)
		{
			_surfaceLogged = Environment.TickCount64;
			StudioLog.Debug(Part, "surface: " + why);
		}
	}

	// A surface point's offset kept on the axes the handle drives: all three for the centre.
	private static Vector3 OnDriven(Vector3 offset) =>
		_mask == 7 ? offset : Keep(offset, 0) + Keep(offset, 1) + Keep(offset, 2);

	// Studio snaps a gizmo move to neighbours only with the Move tool. Another tool's move gizmo (the Element
	// tool's) gets the oriented box snap (BoxSnap) here, begun on the drag's first frame and ended with it; Alt held
	// turns it off, as for Studio's.
	private static bool _ownSnap;

	private static Vector3 OwnSnap(Vector3 move)
	{
		if (_session == null || NativeAltHeld()
			|| StudioHooks.ViewportTool?.Invoke() is not (int tool, bool snapObjects))
		{
			return move;
		}
		if (tool == 1 || !snapObjects)
		{
			return move;
		}
		if (!_ownSnap)
		{
			_ownSnap = BoxSnap.Begin(_session);
		}
		return _ownSnap ? BoxSnap.Move(move, Snapping.Reach) : move;
	}

	[System.Runtime.InteropServices.DllImport("user32.dll")]
	private static extern short GetAsyncKeyState(int key);

	private static bool NativeAltHeld() => (GetAsyncKeyState(0x12) & 0x8000) != 0;

	private static Vector3 Keep(Vector3 move, int axis)
	{
		return (_mask & (1 << axis)) != 0 ? _basis[axis] * Vector3.Dot(move, _basis[axis]) : Vector3.Zero;
	}

	// Called first in StudioSession.PivotTransforms(start, now, individual): when now is start moved
	// (same rotation and scale), each selected object moves by the delta alone. Null: not a pure
	// move, Studio's own code runs.
	internal static Dictionary<string, PlacementTransform>? Translated(IEditSession session, Matrix4x4 start, Matrix4x4 now)
	{
		_session = session;
		try
		{
			if (!SameLinear(start, now))
			{
				return null;
			}
			Vector3 delta = PlacementTransform.FromViewMatrix(Matrix4x4.CreateTranslation(now.Translation - start.Translation)).Position;
			var result = new Dictionary<string, PlacementTransform>();
			foreach (ScenePlacement item in session.SelectedObjects())
			{
				if (item.CanEdit && !item.Deleted && !session.IsLocked(item.Id))
				{
					result[item.Id] = item.Transform with { Position = item.Transform.Position + delta };
				}
			}
			return result;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "move not applied as a translation", ex);
			return null;
		}
	}

	private static bool SameLinear(Matrix4x4 a, Matrix4x4 b)
	{
		return a.M11 == b.M11 && a.M12 == b.M12 && a.M13 == b.M13
			&& a.M21 == b.M21 && a.M22 == b.M22 && a.M23 == b.M23
			&& a.M31 == b.M31 && a.M32 == b.M32 && a.M33 == b.M33;
	}

	// The model's own axes (rows of its 3x3 in System.Numerics' row-vector convention), unit length.
	private static Vector3[] Axes(Matrix4x4 m)
	{
		return new[]
		{
			Unit(new Vector3(m.M11, m.M12, m.M13), Vector3.UnitX),
			Unit(new Vector3(m.M21, m.M22, m.M23), Vector3.UnitY),
			Unit(new Vector3(m.M31, m.M32, m.M33), Vector3.UnitZ)
		};
	}

	private static Vector3 Unit(Vector3 v, Vector3 fallback)
	{
		return v.LengthSquared() > 1e-12f ? Vector3.Normalize(v) : fallback;
	}
}
