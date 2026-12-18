// SPDX-License-Identifier: GPL-3.0-only
// The Spline tool, a tool of its own in the tool column, after Road.
// The gestures are the road's:
// - Nothing selected: a click on a surface starts a spline there, and each next click adds a point; Enter, Esc or a
//   right click ends it.
// - A spline selected: its points show. A point dragged follows the surface under the cursor; Ctrl held keeps its
//   height. A click on the curve inserts a point there and drags it. A click on another spline selects it, on empty
//   ground lets go. A starts adding points again from the end (from the start when the first point is selected).
//   Del removes the selected point, or the spline when none is selected or two points are left. C closes or opens
//   it. Each edit is one step of Studio's own undo (a drag is one step, made on the release), so Ctrl+Z and Ctrl+Y
//   are Studio's. Esc lets go, then leaves the tool.
// Splines draw in the 3D view at every frame, faint while another tool is on, so the curve you lay along is seen.
// Each step is guarded: on an error Studio's own handling runs and the log says why.
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Numerics;
using ImGuiNET;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;
using NCWE.Studio.Viewport;

namespace NCWE.Studio;

public static class SplineTool
{
	internal const string Part = "spline";

	internal const string ModeId = "spline";
	private const float PointGrab = 12f, CurveGrab = 8f;


	private static MainWindow? _window;

	private static ToggleButton? _button;

	private static bool _switching;

	public static bool Active { get; private set; }

	public static string? SelectedId { get; private set; }

	public static int? SelectedPoint { get; private set; }

	public static bool Adding { get; private set; }

	// Adding before the first point instead of after the last.
	private static bool _fromStart;

	// The point dragged, where it is now (drawn, not yet an edit), and whether the press was taken (its release is
	// then ours too). The release makes the one undo step.
	private static int? _drag;

	private static Vector3? _dragAt;

	private static bool _taken;

	private static int _stepsSinceSelect;

	// What the last frame drew, in view pixels: the points of the selected spline and every curve's samples.
	// Kept from frame to frame and refilled: the drawing allocates nothing once the buffers have grown.
	private sealed class Drawn
	{
		public string Id = "";

		public readonly List<(Vector2 Pixel, int Segment, Vector3 At)> Curve = new();

		public readonly List<Vector2?> Points = new();
	}

	private static readonly List<Drawn> Pool = new();

	private static int _drawnCount;

	private static Drawn? DrawnOf(string? id)
	{
		for (int i = 0; i < _drawnCount; i++)
		{
			if (Pool[i].Id == id)
			{
				return Pool[i];
			}
		}
		return null;
	}

	private static ViewportController? _controller;

	private static CameraFrame _frame;

	private static Vector2 _viewport;

	private static bool _drawFailed;

	internal static StudioSession? Session => _window?.Session;

	internal static ViewportController? Controller => _controller;

	// ---- The tool's button (SplineHooks.Attach, at the end of MainWindow()) ----

	private static bool _waitedForTree;

	internal static void Attach(MainWindow window)
	{
		_window = window;
		if (!Splines.Store.Ready)
		{
			StudioLog.Warn(Part, "NCWE.Core has no ChangeSet.Splines: no Spline tool this run");
			return;
		}
		// At some starts the tool column is not in the tree yet at the end of MainWindow's constructor: the button then
		// goes in once, when the Road tool's button is loaded (a one-shot event, no retry).
		if (!_waitedForTree && window.RoadTool is ToggleButton pending && pending.Parent == null)
		{
			_waitedForTree = true;
			RoutedEventHandler? once = null;
			once = (_, _) =>
			{
				pending.Loaded -= once;
				Guard("attach the spline tool", () => Attach(window));
			};
			pending.Loaded += once;
			StudioLog.Info(Part, "the tool column is not in the tree yet: the Spline tool attaches when it is loaded");
			return;
		}
		if (window.RoadTool is not ToggleButton road || road.Parent is not Panel column)
		{
			StudioLog.Warn(Part, "MainWindow.RoadTool or its column not found: no Spline tool button");
			return;
		}
		_button = new ToggleButton { Style = road.Style, Width = road.Width, Height = road.Height, Margin = road.Margin, Padding = road.Padding };
		_button.Content = new FontIcon { Glyph = "", FontSize = road.Content is FontIcon icon ? icon.FontSize : 16 };
		ToolTipService.SetToolTip(_button, L.T("Spline: a curve to lay objects along"));
		_button.Click += (_, _) => Guard("toggle the spline tool", () => SetActive(_button.IsChecked == true));
		column.Children.Insert(column.Children.IndexOf(road) + 1, _button);
		ToggleButton[] studioTools = { window.SelectTool, window.MoveTool, window.RotateTool, window.ScaleTool, window.PlaceTool, window.RoadTool,
			window.ElementTool, window.TrafficTool, window.ElevatorTool, window.TerrainTool, window.MeshEditToolButton };
		foreach (ToggleButton? studioTool in studioTools)
		{
			if (studioTool is ToggleButton tool)
			{
				tool.RegisterPropertyChangedCallback(ToggleButton.IsCheckedProperty, (_, _) =>
				{
					if (!_switching && Active && tool.IsChecked == true)
					{
						Guard("leave the spline tool", () => SetActive(false));
					}
				});
			}
		}
		SplineSync.Register();
		SplinePanel.Register();
		// The JSON and curve code compiles on its first use (about 0.5 s, measured): done here off the UI thread, so the
		// first project with splines opens without that stall.
		System.Threading.Tasks.Task.Run(() => Guard("warm the spline code", () =>
		{
			var probe = new Spline("warm", "warm", ImmutableArray.Create(Vector3.Zero, Vector3.UnitX, Vector3.UnitY), false);
			Splines.Curve(SplineJson.Read(probe.Id, SplineJson.Write(probe)) ?? probe, 0.5f);
		}));
		Splines.Store.Changed += () => Guard("show the spline edit", () =>
		{
			Follow();
			SplinePanel.Update();
		});
		StudioLog.Info(Part, $"spline tool in the tool column, splines kept by the “{Splines.Store.Kind}” store");
	}

	// On: Studio's tool goes to Select (so no Studio tool acts on a click) with its button off.
	internal static void SetActive(bool on)
	{
		if (on == Active)
		{
			if (_button != null)
			{
				_button.IsChecked = on;
			}
			return;
		}
		if (on)
		{
			_switching = true;
			try
			{
				_window?.SetTool(EditorTool.Select);
				if (_window?.SelectTool is ToggleButton select)
				{
					select.IsChecked = false;
				}
			}
			finally
			{
				_switching = false;
			}
			// lays that selection along the spline.
			Active = true;
			Status(L.T("Spline: click a surface to start a spline, or a spline to edit it."));
		}
		else
		{
			EndAdding();
			Select(null);
			Active = false;
			if (KeyStrip.Owner == Part)
			{
				KeyStrip.Hide();
			}
		}
		if (_button != null)
		{
			_button.IsChecked = on;
		}
		ShowKeys();
		StudioLog.Info(Part, on ? "spline tool on" : "spline tool off");
	}

	internal static void LeaveTool()
	{
		SetActive(false);
		_window?.SetTool(EditorTool.Select);
	}

	internal static void Select(string? id, int? point = null)
	{
		if (id != SelectedId)
		{
			_stepsSinceSelect = 0;
			Adding = false;
		}
		SelectedId = id;
		SelectedPoint = point;
		if (id != null && Active)
		{
			SplinePanel.Open();
		}
		else
		{
			SplinePanel.Close();
		}
		ShowKeys();
	}

	// ---- Edits: each one undo step of the spline store ----

	internal static void Edit(string id, string label, Func<Spline, Spline> change)
	{
		if (Session is not { } session)
		{
			return;
		}
		Splines.Change(session, id, label, change);
		_stepsSinceSelect++;
	}

	internal static string NewSpline(Vector3 first)
	{
		StudioSession session = Session ?? throw new InvalidOperationException("no session");
		string id = Splines.Create(session, new[] { first });
		Select(id, 0);
		_stepsSinceSelect = 1;
		Adding = true;
		_fromStart = false;
		Status(L.T("Click the next points; Enter, Esc or a right click ends."));
		ShowKeys();
		return id;
	}

	internal static void AddPoint(Vector3 p)
	{
		if (SelectedId is not { } id)
		{
			return;
		}
		Edit(id, L.T("Add a spline point"), s => s with { Points = _fromStart ? s.Points.Insert(0, p) : s.Points.Add(p) });
		if (Session is { } session && Splines.Get(session, id) is { } now)
		{
			SelectedPoint = _fromStart ? 0 : now.Points.Length - 1;
		}
	}

	internal static void StartAdding()
	{
		if (Session is not { } session || Splines.Get(session, SelectedId) is not { } s)
		{
			return;
		}
		Adding = true;
		_fromStart = SelectedPoint == 0 && s.Points.Length > 1;
		Status(L.T("Click the next points; Enter, Esc or a right click ends."));
		ShowKeys();
	}

	// A spline left with one point is not a curve: it goes.
	internal static void EndAdding()
	{
		if (!Adding)
		{
			return;
		}
		Adding = false;
		if (Session is { } session && Splines.Get(session, SelectedId) is { Points.Length: < 2 } lone)
		{
			Splines.Delete(session, lone.Id);
			Select(null);
			Status(L.T("A spline needs two points: none made."));
		}
		ShowKeys();
	}

	internal static void DeleteSelected()
	{
		if (Session is not { } session || Splines.Get(session, SelectedId) is not { } s)
		{
			return;
		}
		if (SelectedPoint is int i && i < s.Points.Length && s.Points.Length > 2)
		{
			Edit(s.Id, L.T("Delete a spline point"), x => x with { Points = x.Points.RemoveAt(i) });
			SelectedPoint = Math.Min(i, s.Points.Length - 2);
			return;
		}
		Splines.Delete(session, s.Id);
		Select(null);
		Status(L.F("“{0}” deleted.", s.Name));
	}

	internal static void ToggleClosed()
	{
		if (SelectedId is { } id)
		{
			Edit(id, L.T("Close or open a spline"), s => s with { Closed = !s.Closed });
		}
	}

	internal static void CancelEdits()
	{
		if (Session is { } session)
		{
			for (; _stepsSinceSelect > 0 && Splines.Undo(session); _stepsSinceSelect--)
			{
			}
		}
		_stepsSinceSelect = 0;
		Select(null);
	}

	// After Studio's undo, redo or a Live peer's edit: a selection that no longer exists goes.
	internal static void Follow()
	{
		if (Session is not { } session || SelectedId == null)
		{
			return;
		}
		if (Splines.Get(session, SelectedId) is not { } s)
		{
			Select(null);
		}
		else if (SelectedPoint is int i && i >= s.Points.Length)
		{
			SelectedPoint = s.Points.Length - 1;
		}
	}

	// ---- Pointer (SplineHooks.Pointer: pressed 0, moved 1, released 2) ----

	internal static bool Pointer(ViewportController controller, Vector2 pixel, int phase, bool left, bool right)
	{
		_controller = controller;
		if (phase == 2)
		{
			bool taken = _taken;
			_taken = false;
			EndDrag();
			return taken;
		}
		if (phase == 1)
		{
			if (_drag is int i && SelectedId is { } id && Session is { } session && Splines.Get(session, id) is { } s && i < s.Points.Length)
			{
				if (!left)
				{
					EndDrag();
					return false;
				}
				if (DragTarget(controller, pixel, s.Points[i]) is { } to)
				{
					_dragAt = to;
				}
				return true;
			}
			return false;
		}
		if (right)
		{
			if (Adding)
			{
				EndAdding();
				_taken = true;
				return true;
			}
			return false;
		}
		if (!left)
		{
			return false;
		}
		_taken = true;
		Press(controller, pixel);
		return true;
	}

	private static void Press(ViewportController controller, Vector2 pixel)
	{
		StudioSession? session = Session;
		if (session == null)
		{
			return;
		}
		if (Adding)
		{
			if ((RepeatModes.SurfaceAt(controller, pixel) ?? OnPlane(pixel, LastZ(session))) is { } at)
			{
				AddPoint(at);
			}
			return;
		}
		Drawn? selected = DrawnOf(SelectedId);
		if (selected != null)
		{
			int best = -1;
			float bestD = PointGrab;
			for (int i = 0; i < selected.Points.Count; i++)
			{
				if (selected.Points[i] is { } p && Vector2.Distance(p, pixel) <= bestD)
				{
					best = i;
					bestD = Vector2.Distance(p, pixel);
				}
			}
			if (best >= 0)
			{
				SelectedPoint = best;
				StartDrag(best);
				ShowKeys();
				return;
			}
		}
		(Drawn Spline, int Segment, Vector3 At)? hit = null;
		float hitD = CurveGrab;
		for (int di = 0; di < _drawnCount; di++)
		{
			Drawn d = Pool[di];
			for (int i = 1; i < d.Curve.Count; i++)
			{
				float dist = ToSegment(pixel, d.Curve[i - 1].Pixel, d.Curve[i].Pixel, out float t);
				if (dist <= hitD && (d.Curve[i].Pixel - d.Curve[i - 1].Pixel).LengthSquared() < 4e4f)
				{
					hitD = dist;
					hit = (d, d.Curve[i].Segment, Vector3.Lerp(d.Curve[i - 1].At, d.Curve[i].At, t));
				}
			}
		}
		if (hit is { } h)
		{
			if (h.Spline.Id == SelectedId)
			{
				int at = h.Segment + 1;
				Edit(h.Spline.Id, L.T("Insert a spline point"), s => s with { Points = s.Points.Insert(Math.Min(at, s.Points.Length), h.At) });
				SelectedPoint = at;
				StartDrag(at);
			}
			else
			{
				Select(h.Spline.Id);
				Status(L.F("“{0}”: drag a point, click the curve to add one.", Splines.Get(session, h.Spline.Id)?.Name ?? ""));
			}
			return;
		}
		if (SelectedId != null)
		{
			Select(null);
			Status(L.T("Spline: click a surface to start a spline, or a spline to edit it."));
			return;
		}
		if (RepeatModes.SurfaceAt(controller, pixel) is { } start)
		{
			NewSpline(start);
		}
		else
		{
			Status(L.T("No surface under the cursor: aim at the ground or an object."));
		}
	}

	private static void StartDrag(int index)
	{
		_drag = index;
		_dragAt = null;
	}

	// The drag's one undo step, where the point ended.
	private static void EndDrag()
	{
		if (_drag is int i && _dragAt is { } to && SelectedId is { } id)
		{
			Edit(id, L.T("Move a spline point"), x => i < x.Points.Length ? x with { Points = x.Points.SetItem(i, to) } : x);
		}
		_drag = null;
		_dragAt = null;
	}

	// The spline as drawn: the dragged point where the pointer holds it.
	private static Spline Shown(Spline s) =>
		s.Id == SelectedId && _drag is int i && _dragAt is { } at && i < s.Points.Length ? s with { Points = s.Points.SetItem(i, at) } : s;

	// The surface under the cursor; Ctrl held, or no surface, the point's own height.
	private static Vector3? DragTarget(ViewportController controller, Vector2 pixel, Vector3 from)
	{
		Vector3? to = Snapping.CtrlHeld ? OnPlane(pixel, from.Z) : RepeatModes.SurfaceAt(controller, pixel) ?? OnPlane(pixel, from.Z);
		if (to is { } p && Snapping.StudioSnapOn)
		{
			float step = Snapping.Step(0);
			to = new Vector3(Snapping.OnGrid(p.X, step), Snapping.OnGrid(p.Y, step), p.Z);
		}
		return to;
	}

	private static float LastZ(StudioSession session) => Splines.Get(session, SelectedId) is { Points.Length: > 0 } s ? s.Points[_fromStart ? 0 : ^1].Z : 0f;

	// ---- Keys (SplineHooks.Key, when no text field has the focus) ----

	internal static bool Key(Windows.System.VirtualKey key)
	{
		if (!Active)
		{
			return false;
		}
		bool ctrl = Snapping.CtrlHeld;
		switch (key)
		{
			case Windows.System.VirtualKey.Enter:
				if (Adding)
				{
					EndAdding();
				}
				else if (SelectedId != null)
				{
					Select(null);
				}
				return true;
			case Windows.System.VirtualKey.Escape:
				if (Adding)
				{
					EndAdding();
				}
				else if (SelectedId != null)
				{
					Select(null);
				}
				else
				{
					LeaveTool();
				}
				return true;
			case Windows.System.VirtualKey.Delete:
			case Windows.System.VirtualKey.Back:
				if (SelectedId == null)
				{
					return false;
				}
				DeleteSelected();
				return true;
			case Windows.System.VirtualKey.A when !ctrl && SelectedId != null:
				if (Adding)
				{
					EndAdding();
				}
				else
				{
					StartAdding();
				}
				return true;
			case Windows.System.VirtualKey.C when !ctrl && SelectedId != null:
				ToggleClosed();
				return true;
			case Windows.System.VirtualKey.F9:
				return AdjustPanel.Key(key);
		}
		return false;
	}

	private static void ShowKeys()
	{
		if (!Active)
		{
			return;
		}
		uint accent = KeyStrip.Colour(0.133f, 0.890f, 0.949f, 1f);
		if (Adding)
		{
			KeyStrip.Show(L.T("Spline"), L.T("adding points"), new[] { (L.T("Click"), L.T("add a point")), ("Enter", L.T("end")), ("Esc", L.T("end")) }, accent, Part);
		}
		else if (SelectedId != null)
		{
			KeyStrip.Show(L.T("Spline"), Session is { } s ? Splines.Get(s, SelectedId)?.Name ?? "" : "", new[]
			{
				(L.T("Drag"), L.T("move a point")), ("Ctrl", L.T("keep its height")), (L.T("Click"), L.T("on the curve: insert a point")),
				("A", L.T("add points")), ("C", L.T("close")), ("Del", L.T("delete")), ("Esc", L.T("let go")),
			}, accent, Part);
		}
		else
		{
			KeyStrip.Show(L.T("Spline"), L.T("no spline selected"), new[] { (L.T("Click"), L.T("start a spline, or edit one")), ("Esc", L.T("leave")) }, accent, Part);
		}
	}

	private static void Status(string text)
	{
		if (Session is { } session)
		{
			session.Status = text;
		}
	}

	// ---- Drawing (ModalHooks.Draw, every frame inside Studio's overlay window) ----

	internal static void Draw(ViewportController controller, ImDrawListPtr dl, CameraFrame frame, Vector2 viewport, Func<Vector3, Vector2?> project)
	{
		if (_drawFailed)
		{
			return;
		}
		try
		{
			long started = System.Diagnostics.Stopwatch.GetTimestamp();
			_controller = controller;
			_frame = frame;
			_viewport = viewport;
			_drawnCount = 0;
			if (Session is not { } session)
			{
				return;
			}
			ImmutableList<Spline> all = Splines.Store.All(session);
			if (all.Count == 0)
			{
				return;
			}
			uint faint = Active ? Faint : Fainter;
			int samples = 0;
			foreach (Spline stored in all)
			{
				Spline s = Shown(stored);
				bool selected = s.Id == SelectedId && Active;
				if (Pool.Count == _drawnCount)
				{
					Pool.Add(new Drawn());
				}
				Drawn d = Pool[_drawnCount++];
				d.Id = s.Id;
				d.Curve.Clear();
				d.Points.Clear();
				List<(int Segment, Vector3 Point)> curve = Splines.Curve(s, Splines.StepFor(s, 600, 0.5f));
				Vector2? previous = null;
				for (int i = 0; i < curve.Count; i++)
				{
					Vector2? px = project(curve[i].Point);
					if (px is { } b)
					{
						d.Curve.Add((b, curve[i].Segment, curve[i].Point));
						if (previous is { } a)
						{
							if (selected)
							{
								dl.AddLine(a, b, Shadow, 5f);
							}
							dl.AddLine(a, b, selected ? Cyan : faint, selected ? 3f : 2f);
						}
					}
					previous = px;
				}
				samples += curve.Count;
				Vector2? first = null;
				for (int i = 0; i < s.Points.Length; i++)
				{
					Vector2? px = project(s.Points[i]);
					d.Points.Add(px);
					first ??= px;
					if (px is not { } at)
					{
						continue;
					}
					if (selected)
					{
						bool on = i == SelectedPoint;
						dl.AddCircleFilled(at, on ? 9f : 7f, Shadow);
						dl.AddCircleFilled(at, on ? 7f : 5.5f, on ? Amber : White);
						dl.AddCircle(at, on ? 7f : 5.5f, Cyan, 0, 2f);
					}
					else if (Active)
					{
						dl.AddCircleFilled(at, 3.5f, faint);
					}
				}
				if (selected && Adding && d.Points.Count > 0 && d.Points[_fromStart ? 0 : d.Points.Count - 1] is { } end)
				{
					dl.AddLine(end, ImGui.GetIO().MousePos, faint, 1.5f);
				}
				if (Active && first is { } label)
				{
					Vector2 size = ImGui.CalcTextSize(s.Name);
					Vector2 at = label + new Vector2(12f, -size.Y - 10f);
					dl.AddRectFilled(at - new Vector2(5, 2), at + size + new Vector2(5, 2), Shadow, 4f);
					dl.AddText(at, selected ? White : Label, s.Name);
				}
			}
			Time(System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds, samples);
		}
		catch (Exception ex)
		{
			_drawFailed = true;
			StudioLog.Error(Part, "splines not drawn for this run", ex);
		}
	}

	private static readonly uint Cyan = KeyStrip.Colour(0.133f, 0.890f, 0.949f, 1f), Faint = KeyStrip.Colour(0.133f, 0.890f, 0.949f, 0.6f),
		Fainter = KeyStrip.Colour(0.133f, 0.890f, 0.949f, 0.35f), Shadow = KeyStrip.Colour(0f, 0f, 0f, 0.55f), White = KeyStrip.Colour(1f, 1f, 1f, 1f),
		Amber = KeyStrip.Colour(0.91f, 0.72f, 0.38f, 1f), Label = KeyStrip.Colour(1f, 1f, 1f, 0.75f);

	// ---- Cost (SplineChecks "stats") ----

	internal static double LastDrawMs { get; private set; }

	internal static double MaxDrawMs { get; private set; }

	internal static int LastSamples { get; private set; }

	private static long _warnedAt;

	private static void Time(double ms, int samples)
	{
		LastDrawMs = ms;
		LastSamples = samples;
		MaxDrawMs = Math.Max(MaxDrawMs, ms);
		if (ms > 1.0 && Environment.TickCount64 - _warnedAt > 10_000)
		{
			_warnedAt = Environment.TickCount64;
			StudioLog.Warn(Part, $"splines drawn in {ms:F2} ms ({samples} samples): over the 1 ms budget");
		}
	}

	internal static void ResetStats() => MaxDrawMs = 0;

	// ---- Helpers ----

	// The cursor's ray met with the horizontal plane at height z, in game space, from the last frame drawn.
	internal static Vector3? OnPlane(Vector2 pixel, float z)
	{
		if (_viewport.X <= 0)
		{
			return null;
		}
		Ray3 ray = ScenePicking.ViewRay(pixel, _viewport, _frame.View, _frame.Projection);
		Vector3 origin = Coordinates.ViewToGame(ray.Origin + _frame.Origin);
		Vector3 direction = Vector3.Normalize(Coordinates.ViewToGame(ray.Direction));
		if (MathF.Abs(direction.Z) < 1e-4f)
		{
			return null;
		}
		float t = (z - origin.Z) / direction.Z;
		return t > 0 ? origin + direction * t : null;
	}

	// Studio's projection of a game point to view pixels, from the last frame drawn; null behind the camera.
	internal static Vector2? Project(Vector3 game)
	{
		Vector4 v = Vector4.Transform(new Vector4(Coordinates.GameToView(game) - _frame.Origin, 1f), _frame.ViewProjection);
		return v.W <= 0.0001f ? null : new Vector2((v.X / v.W * 0.5f + 0.5f) * _viewport.X, (0.5f - v.Y / v.W * 0.5f) * _viewport.Y);
	}

	private static float ToSegment(Vector2 p, Vector2 a, Vector2 b, out float t)
	{
		Vector2 ab = b - a;
		float len = ab.LengthSquared();
		t = len < 1e-6f ? 0f : Math.Clamp(Vector2.Dot(p - a, ab) / len, 0f, 1f);
		return Vector2.Distance(p, a + ab * t);
	}

	internal static void Guard(string what, Action action)
	{
		try
		{
			action();
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, what + " failed", ex);
		}
	}

	internal static string Format(Vector3 p) => string.Create(CultureInfo.InvariantCulture, $"{p.X:0.###} {p.Y:0.###} {p.Z:0.###}");
}
