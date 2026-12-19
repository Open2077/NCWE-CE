// SPDX-License-Identifier: GPL-3.0-only
// Two more gizmo pivots.
// Studio places the gizmo in StudioSession.GizmoPivot(bool local); every transform of the selection
// follows the gizmo (PivotTransforms), so the pivot is set by that one value. GizmoPivot passes each
// value through Adjust:
// - Median: the mean of the selected objects' origins. The UI sets Median and Studio's Pivot to
//   Center together, so Studio's other paths behave as Center.
// - Bounding box centre of a single object: Studio puts one object's gizmo on its origin whatever the
//   pivot; with Pivot Center and Median off, the gizmo goes to the centre of its bounds.
// Rotation as Studio does it: none, or with local the rotation of the active object.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using NCWE.Core;
using NCWE.Studio.Session;

namespace NCWE.Studio;

internal static class PivotPoint
{
	private const string Part = "pivot";

	public static bool Median { get; set; }

	private static bool _seen;

	// Raised when the pivot GizmoPivot(local: true) gives changes (a selection, a move, a pivot mode), for a part that
	// shows the pivot without polling it (the Assets mode's axes, AssetsOverlay.cs).
	public static event Action? Changed;

	private static Matrix4x4? _lastLocal;

	public static Matrix4x4? Adjust(Matrix4x4? studio, StudioSession session, bool local)
	{
		Matrix4x4? result = AdjustCore(studio, session, local);
		if (local && result != _lastLocal)
		{
			_lastLocal = result;
			Changed?.Invoke();
		}
		return result;
	}

	private static Matrix4x4? AdjustCore(Matrix4x4? studio, StudioSession session, bool local)
	{
		if (studio is not Matrix4x4 lead)
		{
			return studio;
		}
		try
		{
			if (!_seen)
			{
				_seen = true;
				StudioLog.Info(Part, "pivot adjust running on GizmoPivot: median point and single-object bounds centre");
			}
			if (session.Pivot != PivotMode.Center)
			{
				return studio;
			}
			IReadOnlyList<ScenePlacement> all = session.SelectedObjects();
			ScenePlacement[] selected = all.Where(o => !o.Deleted).ToArray();
			if (selected.Length == 0)
			{
				StudioLog.Warn(Part, "empty selection: Studio's pivot kept");
				return studio;
			}
			Matrix4x4 rotation = Matrix4x4.Identity;
			if (local && Matrix4x4.Decompose(lead, out _, out Quaternion turn, out _))
			{
				rotation = Matrix4x4.CreateFromQuaternion(turn);
			}
			if (Median)
			{
				Vector3 sum = selected.Aggregate(Vector3.Zero, (s, o) => s + o.Transform.ViewMatrix.Translation);
				return rotation * Matrix4x4.CreateTranslation(sum / selected.Length);
			}
			if (selected.Length != 1)
			{
				return studio;
			}
			if (session.GroupBounds(new[] { selected[0].Id }) is not Bounds3 bounds)
			{
				StudioLog.Warn(Part, $"{selected[0].Name}: no bounds yet: Studio's pivot kept");
				return studio;
			}
			Vector3 a = Coordinates.GameToView(bounds.Min);
			Vector3 b = Coordinates.GameToView(bounds.Max);
			return rotation * Matrix4x4.CreateTranslation((Vector3.Min(a, b) + Vector3.Max(a, b)) * 0.5f);
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "pivot not adjusted, Studio's kept", ex);
			return studio;
		}
	}
}
