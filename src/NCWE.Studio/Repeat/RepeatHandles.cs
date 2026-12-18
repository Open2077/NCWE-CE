// SPDX-License-Identifier: GPL-3.0-only
// The Repeat section's handles in the 3D view.
// While the ghosts show, Studio's overlay window draws (ViewportController.DrawGizmo calls Draw after the light handles):
// - per mode: Line, the gap (first copy) and the end (last copy); Grid, the far corner; Circle, the centre;
//   Path, one handle per point; Zone, the radius (disc) or the corner (box);
// - the + and − keys change the count; the count itself and the keys' hint are in the Adjust panel.
// A left press on a handle starts a drag (Pointer, called first of all by OnPointerPressed, Moved and Released): the
// cursor's ray meets the plane at the selection's height, and the point sets the fields as typing would, so the
// ghosts follow and nothing enters the history until Place. Studio's Snap on: the point snaps to its step (Ctrl
// finer); Shift moves PrecisionFactor as fast from the press.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using ImGuiNET;
using Microsoft.UI.Xaml;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;
using NCWE.Studio.Viewport;

namespace NCWE.Studio;

internal static class RepeatHandles
{
	private const string Part = "repeat";
	private const float GrabPx = 12f;

	private sealed record Spot(string Id, Vector3 At, Vector2 Pixel);

	private static List<Spot> _spots = new();

	// The handles and the copies' middle of the last ghosts (RepeatSection.Rebuild), drawn every frame.
	private static List<(string Id, Vector3 At)> _handles = new();

	private static Vector3? _middle;

	internal static void Recompute(StudioSession session, Vector3 pivot, List<PlacementTransform> copies)
	{
		_handles = Handles(session, pivot);
		_middle = copies.Count == 0 ? pivot : copies.Aggregate(Vector3.Zero, (a, c) => a + c.Position) / copies.Count;
	}


	private static (Vector2 Min, Vector2 Max) _minus, _plus, _chip;

	private static string? _dragging;

	private static Vector3 _dragStart;

	private static bool _taken;

	private static bool _failed;

	// ---- Handles (game space, from the section's fields) ----

	// What a handle sets, as its label says it.
	private static string HandleName(string id) => id switch
	{
		"gap" => L.T("step"),
		"end" => L.T("end"),
		"corner" => L.T("corner"),
		"centre" => L.T("centre"),
		"radius" => L.T("radius"),
		_ when id.StartsWith("point", StringComparison.Ordinal) => L.F("point {0}", id[5..]),
		_ => id,
	};

	private static List<(string Id, Vector3 At)> Handles(StudioSession session, Vector3 pivot)
	{
		var handles = new List<(string, Vector3)>();
		float yaw = RepeatModes.FrameYaw(session);
		switch (RepeatModes.Mode)
		{
			case RepeatModes.Kind.Line:
				// The step along the frame's axes, as RepeatSection.Copies lays the line.
				Vector3 step = RepeatPatterns.Rotate(RepeatSection.Step, yaw);
				handles.Add(("gap", pivot + step));
				handles.Add(("end", pivot + step * RepeatSection.Count));
				break;
			case RepeatModes.Kind.Grid:
				if (RepeatSection.LastCopies is { Count: > 0 } cells)
				{
					handles.Add(("corner", cells[^1].Position));
				}
				break;
			case RepeatModes.Kind.Circle:
				handles.Add(("centre", pivot + RepeatPatterns.Rotate(new Vector3(0, (float)Finite(RepeatModes.Radius.Value, 3), 0), yaw)));
				break;
			case RepeatModes.Kind.Path:
				List<Vector3> points = RepeatModes.Points(pivot);
				for (int i = 1; i < points.Count; i++)
				{
					handles.Add(($"point{i}", points[i]));
				}
				break;
			case RepeatModes.Kind.Zone:
				handles.Add(RepeatModes.ZoneDisc
					? ("radius", pivot + RepeatPatterns.Rotate(new Vector3((float)Finite(RepeatModes.ZoneRadius.Value, 6), 0, 0), yaw))
					: ("corner", pivot + RepeatPatterns.Rotate(new Vector3((float)Finite(RepeatModes.ZoneWidth.Value, 8) / 2, (float)Finite(RepeatModes.ZoneDepth.Value, 8) / 2, 0), yaw)));
				break;
		}
		return handles;
	}

	// A handle moved to a game point: the fields it drives, set as typing would (the ghosts follow).
	internal static void Apply(StudioSession session, Vector3 pivot, string id, Vector3 to)
	{
		Vector3 local = to - pivot;
		float yaw = RepeatModes.FrameYaw(session);
		Vector3 inFrame = RepeatPatterns.Rotate(local, -yaw);
		switch (RepeatModes.Mode)
		{
			case RepeatModes.Kind.Line:
				Vector3 step = id == "end" ? inFrame / Math.Max(RepeatSection.Count, 1) : inFrame;
				RepeatSection.SetStepMetres(new Vector3(step.X, step.Y, RepeatSection.Step.Z));
				break;
			case RepeatModes.Kind.Grid:
				RepeatModes.SetSpacing(false);
				if (RepeatModes.Columns.Value > 1)
				{
					RepeatModes.GapX.Value = Math.Round(inFrame.X / (RepeatModes.Columns.Value - 1), 3);
				}
				if (RepeatModes.Rows.Value > 1)
				{
					RepeatModes.GapY.Value = Math.Round(inFrame.Y / (RepeatModes.Rows.Value - 1), 3);
				}
				break;
			case RepeatModes.Kind.Circle:
				RepeatModes.Radius.Value = Math.Round(Math.Max(new Vector2(local.X, local.Y).Length(), 0.01f), 3);
				break;
			case RepeatModes.Kind.Path:
				if (int.TryParse(id.AsSpan("point".Length), out int index))
				{
					SetPoint(index, to);
				}
				break;
			case RepeatModes.Kind.Zone:
				if (RepeatModes.ZoneDisc)
				{
					RepeatModes.ZoneRadius.Value = Math.Round(Math.Max(new Vector2(local.X, local.Y).Length(), 0.1f), 3);
				}
				else
				{
					RepeatModes.ZoneWidth.Value = Math.Round(Math.Max(Math.Abs(inFrame.X) * 2, 0.1f), 3);
					RepeatModes.ZoneDepth.Value = Math.Round(Math.Max(Math.Abs(inFrame.Y) * 2, 0.1f), 3);
				}
				break;
		}
		RepeatSection.Arm();
	}

	private static void SetPoint(int index, Vector3 p)
	{
		List<string> lines = RepeatModes.PathPoints.Text.Split('\r', '\n').Where(l => l.Trim().Length > 0).ToList();
		if (index - 1 < lines.Count)
		{
			lines[index - 1] = string.Create(CultureInfo.InvariantCulture, $"{p.X:0.###} {p.Y:0.###} {p.Z:0.###}");
			RepeatModes.PathPoints.Text = string.Join("\r", lines);
		}
	}

	// The count the chip, the wheel and the + − keys change: the mode's own.
	internal static void Step(int delta)
	{
		Microsoft.UI.Xaml.Controls.NumberBox box = RepeatModes.Mode switch
		{
			RepeatModes.Kind.Grid => RepeatModes.Columns.Box,
			RepeatModes.Kind.Circle => RepeatModes.Items.Box,
			RepeatModes.Kind.Path => RepeatModes.PathCount.Box,
			RepeatModes.Kind.Zone => RepeatModes.ZoneCount.Box,
			_ => RepeatSection.CountBox,
		};
		if (RepeatModes.Mode == RepeatModes.Kind.Path && !RepeatModes.PathByCount)
		{
			RepeatModes.SetPathSpacing(true);
		}
		double now = double.IsFinite(box.Value) ? box.Value : 1;
		box.Value = Math.Clamp(now + delta, RepeatModes.Mode == RepeatModes.Kind.Circle ? 2 : 1, RepeatPatterns.MaxCopies);
		RepeatSection.Arm();
	}

	private static int ChipValue() => RepeatModes.Mode switch
	{
		RepeatModes.Kind.Grid => RepeatModes.Columns.Value,
		RepeatModes.Kind.Circle => RepeatModes.Items.Value,
		RepeatModes.Kind.Path => RepeatModes.PathByCount ? RepeatModes.PathCount.Value : RepeatModes.LastCount,
		RepeatModes.Kind.Zone => RepeatModes.ZoneCount.Value,
		_ => RepeatSection.Count,
	};

	// ---- Drawing (from DrawGizmo, inside Studio's overlay window) ----

	public static void Draw(ViewportController controller)
	{
		_spots = new List<Spot>();
		_chip = _minus = _plus = default;
		if (_failed || !RepeatSection.Armed || RepeatSection.Session is not { } session || Pivot(session) is not { } pivot)
		{
			return;
		}
		try
		{
			if (Frame(controller) is not { } view)
			{
				return;
			}
			ImDrawListPtr dl = ImGui.GetWindowDrawList();
			uint cyan = ImGui.ColorConvertFloat4ToU32(new Vector4(0.133f, 0.890f, 0.949f, 1f));
			uint white = ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 1f));
			uint panel = ImGui.ColorConvertFloat4ToU32(new Vector4(0.106f, 0.110f, 0.122f, 0.95f));
			// Each handle: a guide from the pivot (Line, Circle, Zone), a dark ring under it so it reads on any
			// ground, and its name beside it, full only under the pointer or while dragged.
			uint shadow = ImGui.ColorConvertFloat4ToU32(new Vector4(0f, 0f, 0f, 0.6f));
			uint guide = ImGui.ColorConvertFloat4ToU32(new Vector4(0.133f, 0.890f, 0.949f, 0.45f));
			Vector2 mouse = ImGui.GetIO().MousePos;
			Vector2? origin = RepeatModes.Mode == RepeatModes.Kind.Path ? null : Project(pivot, view.Frame, view.Viewport);
			foreach ((string id, Vector3 at) in _handles)
			{
				if (Project(at, view.Frame, view.Viewport) is not { } px)
				{
					continue;
				}
				bool hot = id == _dragging || Vector2.Distance(px, mouse) < 14f;
				bool main = id is "end" or "corner" or "radius" or "centre";
				float r = hot ? 10f : 8f;
				if (origin is { } o && id != "gap")
				{
					dl.AddLine(o, px, guide, 1.5f);
				}
				dl.AddCircleFilled(px, r + 2.5f, shadow);
				dl.AddCircleFilled(px, r, main ? cyan : white);
				dl.AddCircle(px, r, main ? white : cyan, 0, 2.5f);
				string name = HandleName(id);
				Vector2 size = ImGui.CalcTextSize(name);
				var at2 = px + new Vector2(r + 8f, -size.Y / 2);
				dl.AddRectFilled(at2 - new Vector2(5, 2), at2 + size + new Vector2(5, 2), hot ? panel : shadow, 4f);
				dl.AddText(at2, hot ? white : ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 0.7f)), name);
				_spots.Add(new Spot(id, at, px));
			}
			// No count chip and no hint line in the view: the Adjust panel holds the count and the keys.
		}
		catch (Exception ex)
		{
			// Once: a failure here would otherwise log at every frame.
			_failed = true;
			StudioLog.Error(Part, "repeat handles off for this run", ex);
		}
	}

	// ---- Input (from OnPointerPressed 0, Moved 1, Released 2; OnPointerWheel) ----

	public static bool Pointer(ViewportController controller, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs args, int phase)
	{
		try
		{
			if (phase == 2 && _taken)
			{
				_taken = false;
				_dragging = null;
				return true;
			}
			if (phase == 1 && _dragging == null)
			{
				return false;
			}
			// A drag whose button came up elsewhere ends here.
			if (phase == 1 && !LeftPressed(controller, args))
			{
				_dragging = null;
				_taken = false;
				return false;
			}
			// Studio first: the AI's lock and a G/R/S modal take every press (ViewportController.OnPointerPressed).
			if (phase == 0 && RepeatSection.ControllerBusy(controller))
			{
				return false;
			}
			if (!RepeatSection.Armed || RepeatSection.Session is not { } session || Pivot(session) is not { } pivot
				|| Point(controller, args) is not { } at || (phase == 0 && !LeftPressed(controller, args)))
			{
				return false;
			}
			if (phase == 0)
			{
				if (Inside(at, _minus))
				{
					Step(-1);
					_taken = Capture(controller, args);
					return true;
				}
				if (Inside(at, _plus))
				{
					Step(1);
					_taken = Capture(controller, args);
					return true;
				}
				Spot? spot = _spots.OrderBy(s => Vector2.Distance(s.Pixel, at)).FirstOrDefault(s => Vector2.Distance(s.Pixel, at) <= GrabPx);
				if (spot == null)
				{
					return false;
				}
				_dragging = spot.Id;
				_dragStart = spot.At;
				_taken = Capture(controller, args);
				return true;
			}
			if (phase == 1 && _dragging != null && OnPlane(controller, at, pivot.Z) is { } hit)
			{
				Apply(session, pivot, _dragging, Shape(hit, pivot));
				return true;
			}
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "repeat handle drag failed", ex);
			_dragging = null;
		}
		return false;
	}

	public static bool Wheel(ViewportController controller, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs args)
	{
		try
		{
			if (!RepeatSection.Armed || _chip.Max == default || RepeatSection.ControllerBusy(controller) || Point(controller, args) is not { } at || !Inside(at, _chip)
				|| Panel(controller) is not UIElement panel)
			{
				return false;
			}
			int delta = args.GetCurrentPoint(panel).Properties.MouseWheelDelta;
			Step(Math.Sign(delta));
			args.Handled = true;
			return true;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "repeat count wheel failed", ex);
			return false;
		}
	}

	// Snap and precision on the dragged point: Studio's Snap step (Ctrl finer), Shift slower from the press.
	private static Vector3 Shape(Vector3 hit, Vector3 pivot)
	{
		if (Snapping.ShiftHeld)
		{
			hit = _dragStart + (hit - _dragStart) * Snapping.PrecisionFactor;
		}
		if (Snapping.StudioSnapOn)
		{
			float step = Snapping.Step(0);
			hit = new Vector3(pivot.X + Snapping.OnGrid(hit.X - pivot.X, step), pivot.Y + Snapping.OnGrid(hit.Y - pivot.Y, step), hit.Z);
		}
		return hit;
	}

	private static UIElement? _capturing;

	// A taken press captures the pointer, as Studio's own press does, so its release comes back to the 3D view; a
	// lost capture (released over another control, Alt+Tab) drops every pending drag or pick. Always true.
	internal static bool Capture(ViewportController controller, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs args)
	{
		if (Panel(controller) is UIElement panel && args.Pointer is Microsoft.UI.Xaml.Input.Pointer pointer)
		{
			if (!ReferenceEquals(_capturing, panel))
			{
				_capturing = panel;
				panel.PointerCaptureLost += (_, _) =>
				{
					_dragging = null;
					_taken = false;
					ViewportMenus.ResetPick();
				};
			}
			panel.CapturePointer(pointer);
		}
		return true;
	}

	// ---- Checks ----

	internal static List<(string Id, Vector3 At, Vector2 Pixel)> Describe() => _spots.Select(s => (s.Id, s.At, s.Pixel)).ToList();

	internal static bool DragTo(string id, Vector3 to)
	{
		if (RepeatSection.Session is not { } session || Pivot(session) is not { } pivot)
		{
			return false;
		}
		Apply(session, pivot, id, to);
		return true;
	}

	// ---- Helpers ----

	// The pivot of the last ghosts (RepeatSection.Rebuild), not a selection read per frame.
	private static Vector3? Pivot(StudioSession session) => RepeatSection.Armed && RepeatSection.LastCopies.Count > 0 ? RepeatSection.LastPivot : null;

	private static UIElement? Panel(ViewportController controller) => controller._panel;

	// The pointer in view pixels, as Studio's own pick takes it (ViewportController.ToPixels).
	private static Vector2? Point(ViewportController controller, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs args)
	{
		if (Panel(controller) is not UIElement panel)
		{
			return null;
		}
		return controller.ToPixels(args.GetCurrentPoint(panel).Position);
	}

	private static bool LeftPressed(ViewportController controller, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs args) =>
		Panel(controller) is UIElement panel && args.GetCurrentPoint(panel).Properties.IsLeftButtonPressed;

	private static bool Inside(Vector2 p, (Vector2 Min, Vector2 Max) r) => r.Max != default && p.X >= r.Min.X && p.X <= r.Max.X && p.Y >= r.Min.Y && p.Y <= r.Max.Y;

	private static (CameraFrame Frame, Vector2 Viewport)? Frame(ViewportController controller)
	{
		Vector2 viewport = controller.ViewportPixels;
		if (viewport.X <= 0)
		{
			return null;
		}
		bool relative = controller.Renderer.CameraRelative;
		CameraFrame frame = controller.Session.Camera.GetFrame(viewport.X / viewport.Y, relative);
		return (frame, viewport);
	}

	// The cursor's ray met with the horizontal plane at height z, in game space.
	private static Vector3? OnPlane(ViewportController controller, Vector2 pixel, float z)
	{
		if (Frame(controller) is not { } view)
		{
			return null;
		}
		Ray3 ray = ScenePicking.ViewRay(pixel, view.Viewport, view.Frame.View, view.Frame.Projection);
		Vector3 origin = Coordinates.ViewToGame(ray.Origin + view.Frame.Origin);
		Vector3 direction = Vector3.Normalize(Coordinates.ViewToGame(ray.Direction));
		if (MathF.Abs(direction.Z) < 1e-4f)
		{
			return null;
		}
		float t = (z - origin.Z) / direction.Z;
		return t > 0 ? origin + direction * t : null;
	}

	// Studio's projection (StudioSession.Project, 1.0.0): game point to viewport pixels, null behind the camera.
	private static Vector2? Project(Vector3 game, CameraFrame frame, Vector2 viewport)
	{
		Vector4 v = Vector4.Transform(new Vector4(Coordinates.GameToView(game) - frame.Origin, 1f), frame.ViewProjection);
		if (v.W <= 0.0001f)
		{
			return null;
		}
		return new Vector2((v.X / v.W * 0.5f + 0.5f) * viewport.X, (0.5f - v.Y / v.W * 0.5f) * viewport.Y);
	}

	private static double Finite(double v, double fallback) => double.IsFinite(v) ? v : fallback;
}
