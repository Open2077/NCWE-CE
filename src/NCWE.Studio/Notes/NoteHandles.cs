// SPDX-License-Identifier: GPL-3.0-only
// Studio's notes drawn as one expects, and edited after placing.
// (StudioSession.NoteClick, NoteDrag, Complete; EditorDocument.AddNote): a Box note was two
// clicks, or a drag that showed nothing until the release; its height was the gap between the two surface points hit
// (3 m on flat ground); a placed note could only be resolved or deleted.
// Here:
// - Box tool: the box follows the cursor from the press, on the horizontal plane of the point pressed. The release (or a
//   second click, as before) sets the footprint; then the mouse sets the height live, digits type it in metres, a
//   click or Enter fixes it (Studio's own Complete, so its text dialog follows), Esc cancels.
// - A selected note shows handles: a Box its centre (moves it on its plane; Ctrl, along the vertical) and its six faces
//   (resize along their axis); a Point or a Line each point (Ctrl, vertical). Shift slows a drag. Each release is one
//   undo step: EditorDocument.Execute with the note replaced in ChangeSet.Notes, which save, undo and Live carry.
// - The selected note's card under the Inspector: a Box's centre and size, a Point's position, typed.
// - An Objects note follows its objects: where it is drawn or framed, its points are its objects' current positions
//   (cached per document revision); the stored points stay as written.
// Pointer and keys come from SplineHooks, drawing from ModalHooks.Draw.
// Nothing runs on frames while no note is drawn or selected.
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Numerics;
using ImGuiNET;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;
using NCWE.Studio.Viewport;

namespace NCWE.Studio;

internal static class NoteHandles
{
	internal const string Part = "notes";

	private static readonly uint Cyan = KeyStrip.Colour(0.133f, 0.890f, 0.949f, 1f), CyanFaint = KeyStrip.Colour(0.133f, 0.890f, 0.949f, 0.25f),
		White = KeyStrip.Colour(1f, 1f, 1f, 1f), Shadow = KeyStrip.Colour(0f, 0f, 0f, 0.6f), Amber = KeyStrip.Colour(1f, 0.78f, 0.18f, 1f);

	private enum Stage { None, Footprint, Height }

	private static Stage _stage;

	private static Vector3 _start, _end;

	private static float _height = 3f;

	private static string _typed = "";

	private static bool _pressed;

	private static Vector2 _pressPixel;

	private static CameraFrame _frame;

	private static Vector2 _viewport;

	private static StudioSession? _session;

	private static EditorDocument? _document;

	// ---- The session ----

	private static StudioSession? SessionOf(ViewportController controller) =>
		controller.Session;

	private static EditorDocument? DocumentOf(StudioSession session) =>
		session.Document;

	private static ProjectNote? SelectedNote(StudioSession session) =>
		session.SelectedNoteId is string id
		&& DocumentOf(session)?.Notes.TryGetValue(id, out ProjectNote? note) == true && !note!.Resolved ? note : null;

	private static bool BoxTool(ViewportController controller, StudioSession session) =>
		controller.Tool == EditorTool.Note
		&& session.NoteKindChoice is NoteKind.Box;

	// SplineHooks.Pointer: whether the notes take the 3D view's pointer now.
	internal static bool Wants(ViewportController controller)
	{
		if (_stage != Stage.None || _dragNote != null)
		{
			return true;
		}
		if (SessionOf(controller) is not { } session)
		{
			return false;
		}
		_session = session;
		return BoxTool(controller, session) || SelectedNote(session) is { Kind: not NoteKind.Objects };
	}

	// ---- Pointer (0 press, 1 move, 2 release) ----

	internal static bool Pointer(ViewportController controller, Vector2 pixel, int phase, bool left, bool right)
	{
		if (SessionOf(controller) is not { } session)
		{
			return false;
		}
		_session = session;
		if (_stage != Stage.None || (phase == 0 && left && BoxTool(controller, session) && _dragNote == null && HandleAt(session, pixel) < 0))
		{
			return Draw3(session, pixel, phase, left, right);
		}
		return Handles(session, pixel, phase, left);
	}

	// The Box gesture: footprint, then height.
	private static bool Draw3(StudioSession session, Vector2 pixel, int phase, bool left, bool right)
	{
		if (phase == 0 && right)
		{
			Cancel();
			return true;
		}
		switch (phase)
		{
			case 0 when left:
				if (_stage == Stage.Height)
				{
					Finish(session);
				}
				else if (_stage == Stage.Footprint)
				{
					// The second click of the click-click way.
					_end = OnPlane(pixel, _start.Z) ?? _end;
					BeginHeight();
				}
				else
				{
					_start = (Vector3)session.PlacementPoint(pixel, _viewport)!;
					_end = _start;
					_pressPixel = pixel;
					_pressed = true;
					_stage = Stage.Footprint;
					_typed = "";
					ShowKeys();
				}
				return true;
			case 1:
				if (_stage == Stage.Footprint)
				{
					_end = OnPlane(pixel, _start.Z) ?? _end;
				}
				else if (_stage == Stage.Height && _typed.Length == 0 && HeightAt(pixel) is float h)
				{
					_height = Math.Clamp(h, 0.5f, 500f);
				}
				return _stage != Stage.None;
			case 2:
				if (_stage == Stage.Footprint && _pressed)
				{
					_pressed = false;
					// A drag sets the footprint at once; a click waits for the opposite corner.
					if (Vector2.Distance(pixel, _pressPixel) >= 4f)
					{
						_end = OnPlane(pixel, _start.Z) ?? _end;
						BeginHeight();
					}
				}
				return true;
		}
		return _stage != Stage.None;
	}

	private static void BeginHeight()
	{
		if (MathF.Abs(_end.X - _start.X) < 0.05f && MathF.Abs(_end.Y - _start.Y) < 0.05f)
		{
			Cancel();
			return;
		}
		_stage = Stage.Height;
		_height = 3f;
		ShowKeys();
	}

	private static (Vector3 Min, Vector3 Max) Drawn()
	{
		float h = _typed.Length > 0 && float.TryParse(_typed.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out float typed) ? typed : _height;
		h = Math.Clamp(h, 0.5f, 500f);
		return (new Vector3(MathF.Min(_start.X, _end.X), MathF.Min(_start.Y, _end.Y), _start.Z),
			new Vector3(MathF.Max(_start.X, _end.X), MathF.Max(_start.Y, _end.Y), _start.Z + h));
	}

	private static void Finish(StudioSession session)
	{
		(Vector3 min, Vector3 max) = Drawn();
		float h = max.Z - min.Z;
		Cancel();
		// Studio's own end of a note: its text dialog, then AddNote.
		session.Complete(NoteKind.Box, new[] { min, max }, Array.Empty<string>());
		StudioLog.Info(Part, $"box note drawn: {max.X - min.X:0.##} x {max.Y - min.Y:0.##} x {h:0.##} m");
	}

	private static void Cancel()
	{
		_stage = Stage.None;
		_pressed = false;
		_typed = "";
		if (KeyStrip.Owner == Part)
		{
			KeyStrip.Hide();
		}
	}

	// The height from the cursor: the closest point of the vertical line through the footprint's centre to the ray.
	private static float? HeightAt(Vector2 pixel) =>
		AlongLine(pixel, new Vector3((_start.X + _end.X) / 2, (_start.Y + _end.Y) / 2, _start.Z), Vector3.UnitZ);

	// ---- Handles on the selected note ----

	private static string? _dragNote;

	private static int _dragHandle = -1;

	private static Vector3[] _dragFrom = Array.Empty<Vector3>(), _dragNow = Array.Empty<Vector3>();

	private static Vector3 _grab;

	private static float _grabAlong;

	private static readonly Vector3[] HandleBuffer = new Vector3[7];

	private static readonly Vector3[] Faces = { Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ };

	// The handles of a note, in HandleBuffer; their count. Box: 0 the centre, 1-6 the faces. Point and Line: the points.
	private static int HandlesOf(ProjectNote note, ImmutableArray<Vector3> points)
	{
		if (note.Kind == NoteKind.Box && points.Length == 2)
		{
			Vector3 min = Vector3.Min(points[0], points[1]), max = Vector3.Max(points[0], points[1]), c = (min + max) / 2, half = (max - min) / 2;
			HandleBuffer[0] = c;
			for (int i = 0; i < 6; i++)
			{
				HandleBuffer[i + 1] = c + Faces[i] * half;
			}
			return 7;
		}
		if (note.Kind is NoteKind.Point or NoteKind.Line)
		{
			int n = Math.Min(points.Length, HandleBuffer.Length);
			for (int i = 0; i < n; i++)
			{
				HandleBuffer[i] = points[i];
			}
			return n;
		}
		return 0;
	}

	private static int HandleAt(StudioSession session, Vector2 pixel)
	{
		if (SelectedNote(session) is not { } note)
		{
			return -1;
		}
		int n = HandlesOf(note, note.Points);
		int best = -1;
		float bestD = 10f;
		for (int i = 0; i < n; i++)
		{
			if (Project(HandleBuffer[i]) is { } at && Vector2.Distance(at, pixel) < bestD)
			{
				best = i;
				bestD = Vector2.Distance(at, pixel);
			}
		}
		return best;
	}

	private static bool Handles(StudioSession session, Vector2 pixel, int phase, bool left)
	{
		if (phase == 0)
		{
			if (!left || SelectedNote(session) is not { } note || HandleAt(session, pixel) is not (>= 0 and var h))
			{
				return false;
			}
			_dragNote = note.Id;
			_dragHandle = h;
			_dragFrom = note.Points.ToArray();
			_dragNow = note.Points.ToArray();
			HandlesOf(note, note.Points);
			_grab = HandleBuffer[h];
			_grabAlong = 0f;
			ShowKeys();
			return true;
		}
		if (_dragNote == null || SelectedNote(session) is not { } dragged || dragged.Id != _dragNote)
		{
			return false;
		}
		if (phase == 1)
		{
			if (left)
			{
				_dragNow = Moved(dragged, pixel);
			}
			return true;
		}
		// Release: one undo step.
		Vector3[] to = Moved(dragged, pixel);
		_dragNote = null;
		_dragHandle = -1;
		if (KeyStrip.Owner == Part)
		{
			KeyStrip.Hide();
		}
		if (!to.SequenceEqual(dragged.Points))
		{
			Replace(session, dragged, to, "Edit note");
		}
		return true;
	}

	// The note's points with the grabbed handle at the cursor.
	private static Vector3[] Moved(ProjectNote note, Vector2 pixel)
	{
		bool fine = Snapping.ShiftHeld, vertical = Snapping.CtrlHeld;
		float slow = fine ? Snapping.PrecisionFactor : 1f;
		Vector3[] points = (Vector3[])_dragFrom.Clone();
		if (note.Kind == NoteKind.Box && points.Length == 2)
		{
			Vector3 min = Vector3.Min(points[0], points[1]), max = Vector3.Max(points[0], points[1]);
			if (_dragHandle == 0)
			{
				Vector3 delta = Delta(pixel, _grab, vertical) * slow;
				return new[] { min + delta, max + delta };
			}
			Vector3 axis = Faces[_dragHandle - 1];
			if (AlongLine(pixel, _grab, axis) is not float along)
			{
				return points;
			}
			float d = along * slow;
			Vector3 move = axis * d;
			// The face moves; the opposite one stays. 0.1 m at least.
			if (axis.X + axis.Y + axis.Z > 0)
			{
				max = Vector3.Max(max + move, min + new Vector3(0.1f));
			}
			else
			{
				min = Vector3.Min(min + move, max - new Vector3(0.1f));
			}
			return new[] { min, max };
		}
		if (_dragHandle >= 0 && _dragHandle < points.Length)
		{
			points[_dragHandle] += Delta(pixel, _grab, vertical) * slow;
		}
		return points;
	}

	// The cursor's move from the grabbed point: on its horizontal plane, or along the vertical with Ctrl.
	private static Vector3 Delta(Vector2 pixel, Vector3 grab, bool vertical)
	{
		if (vertical)
		{
			return AlongLine(pixel, grab, Vector3.UnitZ) is float z ? new Vector3(0, 0, z) : Vector3.Zero;
		}
		return OnPlane(pixel, grab.Z) is { } at ? new Vector3(at.X - grab.X, at.Y - grab.Y, 0) : Vector3.Zero;
	}

	// The note replaced in ChangeSet.Notes: one step of Studio's undo.
	private static void Replace(StudioSession session, ProjectNote note, Vector3[] points, string label)
	{
		// Only a refusal of the edit itself goes to the status bar, as Studio reports its own.
		bool executing = false;
		try
		{
			if (DocumentOf(session) is not { } document)
			{
				return;
			}
			ProjectNote changed = note with { Points = ImmutableArray.Create(points) };
			executing = true;
			document.Execute(label, document.Project.Changes with { Notes = document.Notes.SetItem(note.Id, changed) }, false);
			executing = false;
			StudioLog.Info(Part, $"note {note.Id} edited: {string.Join(" ", points.Select(SplineTool.Format))}");
			Card(session);
		}
		catch (Exception ex) when (executing && ex is InvalidOperationException or ArgumentException)
		{
			session.Error = ex.Message;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "note not edited", ex);
		}
	}

	// ---- Keys ----

	internal static bool Key(Windows.System.VirtualKey key)
	{
		if (_stage == Stage.None)
		{
			return false;
		}
		switch (key)
		{
			case Windows.System.VirtualKey.Escape:
				Cancel();
				return true;
			case Windows.System.VirtualKey.Enter when _stage == Stage.Height && _session != null:
				Finish(_session);
				return true;
			case Windows.System.VirtualKey.Back when _typed.Length > 0:
				_typed = _typed[..^1];
				ShowKeys();
				return true;
			case >= Windows.System.VirtualKey.Number0 and <= Windows.System.VirtualKey.Number9 when _stage == Stage.Height:
				_typed += (char)('0' + (key - Windows.System.VirtualKey.Number0));
				ShowKeys();
				return true;
			case >= Windows.System.VirtualKey.NumberPad0 and <= Windows.System.VirtualKey.NumberPad9 when _stage == Stage.Height:
				_typed += (char)('0' + (key - Windows.System.VirtualKey.NumberPad0));
				ShowKeys();
				return true;
			case Windows.System.VirtualKey.Decimal or (Windows.System.VirtualKey)190 or (Windows.System.VirtualKey)188 when _stage == Stage.Height && !_typed.Contains('.'):
				_typed += ".";
				ShowKeys();
				return true;
		}
		return false;
	}

	private static void ShowKeys()
	{
		if (_stage == Stage.Footprint)
		{
			KeyStrip.Show(L.T("Box note"), L.T("drag the footprint, or click two corners"), new[] { (L.T("Esc"), L.T("cancel")) }, Cyan, Part);
		}
		else if (_stage == Stage.Height)
		{
			KeyStrip.Show(L.T("Box note"), _typed.Length > 0 ? L.F("height {0} m", _typed) : L.T("move the mouse for the height"),
				new[] { (L.T("click"), L.T("fix")), ("0-9", L.T("height in metres")), (L.T("Enter"), L.T("fix")), (L.T("Esc"), L.T("cancel")) }, Cyan, Part);
		}
		else if (_dragNote != null)
		{
			KeyStrip.Show(L.T("Note"), _dragHandle == 0 ? L.T("move") : L.T("resize"),
				new[] { ("Shift", L.T("finer")), ("Ctrl", L.T("vertical")) }, Cyan, Part);
		}
	}

	// ---- Drawing (ModalHooks.Draw, every frame: returns at once with nothing drawn or selected) ----

	internal static void Draw(ViewportController controller, ImDrawListPtr dl, CameraFrame frame, Vector2 viewport)
	{
		_frame = frame;
		_viewport = viewport;
		if (_stage != Stage.None)
		{
			float top = _stage == Stage.Height ? _start.Z + (_typed.Length > 0 && float.TryParse(_typed, NumberStyles.Float, CultureInfo.InvariantCulture, out float t) ? t : _height) : _start.Z;
			DrawBox(dl, new Vector3(MathF.Min(_start.X, _end.X), MathF.Min(_start.Y, _end.Y), _start.Z),
				new Vector3(MathF.Max(_start.X, _end.X), MathF.Max(_start.Y, _end.Y), top), Cyan);
			if (Project((_start + _end) / 2 + new Vector3(0, 0, top - _start.Z)) is { } label)
			{
				string size = string.Create(L.Culture, $"{MathF.Abs(_end.X - _start.X):0.0} × {MathF.Abs(_end.Y - _start.Y):0.0} × {top - _start.Z:0.0} m");
				dl.AddRectFilled(label - new Vector2(4, 2), label + ImGui.CalcTextSize(size) + new Vector2(4, 2), Shadow, 4f);
				dl.AddText(label, White, size);
			}
			return;
		}
		if (_session == null || SelectedNote(_session) is not { Kind: not NoteKind.Objects } note)
		{
			return;
		}
		if (_dragNote == note.Id && note.Kind == NoteKind.Box && _dragNow.Length == 2)
		{
			DrawBox(dl, Vector3.Min(_dragNow[0], _dragNow[1]), Vector3.Max(_dragNow[0], _dragNow[1]), Cyan);
		}
		else if (_dragNote == note.Id)
		{
			for (int i = 1; i < _dragNow.Length; i++)
			{
				if (Project(_dragNow[i - 1]) is { } a && Project(_dragNow[i]) is { } b)
				{
					dl.AddLine(a, b, Cyan, 2f);
				}
			}
		}
		int n = HandlesOf(note, _dragNote == note.Id ? ImmutableArray.Create(_dragNow) : note.Points);
		for (int i = 0; i < n; i++)
		{
			if (Project(HandleBuffer[i]) is { } at)
			{
				float r = note.Kind == NoteKind.Box && i == 0 ? 7f : 5.5f;
				dl.AddRectFilled(at - new Vector2(r + 1.5f), at + new Vector2(r + 1.5f), Shadow, 2f);
				dl.AddRectFilled(at - new Vector2(r), at + new Vector2(r), i == _dragHandle && _dragNote == note.Id ? Cyan : (note.Kind == NoteKind.Box && i == 0 ? White : Amber), 2f);
			}
		}
	}

	private static void DrawBox(ImDrawListPtr dl, Vector3 min, Vector3 max, uint colour)
	{
		for (int i = 0; i < 12; i++)
		{
			(int a, int b) = Edges[i];
			if (Project(Corner(min, max, a)) is { } p && Project(Corner(min, max, b)) is { } q)
			{
				dl.AddLine(p, q, Shadow, 4f);
				dl.AddLine(p, q, colour, 2f);
			}
		}
		if (Project(Corner(min, max, 0)) is { } c0 && Project(Corner(min, max, 1)) is { } c1 && Project(Corner(min, max, 3)) is { } c3 && Project(Corner(min, max, 2)) is { } c2)
		{
			dl.AddQuadFilled(c0, c1, c3, c2, CyanFaint);
		}
	}

	private static readonly (int, int)[] Edges = { (0, 1), (1, 3), (3, 2), (2, 0), (4, 5), (5, 7), (7, 6), (6, 4), (0, 4), (1, 5), (2, 6), (3, 7) };

	private static Vector3 Corner(Vector3 min, Vector3 max, int i) => new((i & 1) == 0 ? min.X : max.X, (i & 2) == 0 ? min.Y : max.Y, (i & 4) == 0 ? min.Z : max.Z);

	// ---- Rays ----

	private static (Vector3 Origin, Vector3 Direction)? Ray(Vector2 pixel)
	{
		if (_viewport.X <= 0)
		{
			return null;
		}
		Ray3 ray = ScenePicking.ViewRay(pixel, _viewport, _frame.View, _frame.Projection);
		return (Coordinates.ViewToGame(ray.Origin + _frame.Origin), Vector3.Normalize(Coordinates.ViewToGame(ray.Direction)));
	}

	private static Vector3? OnPlane(Vector2 pixel, float z)
	{
		if (Ray(pixel) is not var (o, d) || MathF.Abs(d.Z) < 1e-4f)
		{
			return null;
		}
		float t = (z - o.Z) / d.Z;
		return t > 0 ? o + d * t : null;
	}

	// How far along the line (point, axis) the point closest to the cursor's ray lies.
	private static float? AlongLine(Vector2 pixel, Vector3 point, Vector3 axis)
	{
		if (Ray(pixel) is not var (o, d))
		{
			return null;
		}
		Vector3 w = point - o;
		float b = Vector3.Dot(axis, d), denom = 1f - b * b;
		if (denom < 1e-5f)
		{
			return null;
		}
		return (b * Vector3.Dot(d, w) - Vector3.Dot(axis, w)) / denom;
	}

	private static Vector2? Project(Vector3 game)
	{
		Vector4 v = Vector4.Transform(new Vector4(Coordinates.GameToView(game) - _frame.Origin, 1f), _frame.ViewProjection);
		return v.W <= 0.0001f ? null : new Vector2((v.X / v.W * 0.5f + 0.5f) * _viewport.X, (0.5f - v.Y / v.W * 0.5f) * _viewport.Y);
	}

	// ---- Objects notes follow their objects ----

	private static readonly Dictionary<string, (ProjectNote Note, long Revision, ImmutableArray<Vector3> Points)> Followed = new();

	public static ImmutableArray<Vector3> PointsOf(ProjectNote note)
	{
		if (note.Kind != NoteKind.Objects || note.ObjectIds.IsDefaultOrEmpty || _document is not { } document)
		{
			return note.Points;
		}
		if (Followed.TryGetValue(note.Id, out var cached) && ReferenceEquals(cached.Note, note) && cached.Revision == document.Revision)
		{
			return cached.Points;
		}
		var points = ImmutableArray.CreateBuilder<Vector3>(note.ObjectIds.Length);
		for (int i = 0; i < note.ObjectIds.Length; i++)
		{
			points.Add(document.TryGetObject(note.ObjectIds[i]) is { Deleted: false } o ? o.Transform.Position : i < note.Points.Length ? note.Points[i] : Vector3.Zero);
		}
		ImmutableArray<Vector3> now = points.MoveToImmutable();
		Followed[note.Id] = (note, document.Revision, now);
		return now;
	}

	// ---- The card (at the return of SelectNote; and after an edit) ----

	private static StackPanel? _card;

	private static TextBlock? _cardTitle;

	private static readonly NumberBox[] CardBoxes = new NumberBox[6];

	private static Grid? _sizeRow;

	private static bool _filling;

	private static StackPanel? _empty;

	internal static void Attach(MainWindow window)
	{
		if (window.InspectorEmpty is not StackPanel empty || empty.Parent is not Panel parent)
		{
			StudioLog.Warn(Part, "MainWindow.InspectorEmpty not found: no note card");
			return;
		}
		_cardTitle = new TextBlock { FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
		Grid Row(string label, int first)
		{
			var g = new Grid { ColumnSpacing = 4 };
			g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });
			for (int i = 0; i < 3; i++)
			{
				g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
			}
			var t = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
			g.Children.Add(t);
			for (int i = 0; i < 3; i++)
			{
				int index = first + i;
				var box = new NumberBox { SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden, FontSize = 12 };
				box.NumberFormatter = new Windows.Globalization.NumberFormatting.DecimalFormatter { FractionDigits = 2, IntegerDigits = 1 };
				box.ValueChanged += (_, _) => Typed(index);
				Grid.SetColumn(box, i + 1);
				g.Children.Add(box);
				CardBoxes[index] = box;
			}
			return g;
		}
		Grid centre = Row(L.T("Centre"), 0);
		_sizeRow = Row(L.T("Size"), 3);
		_card = new StackPanel { Spacing = 6, Margin = new Thickness(12, 8, 12, 8), Visibility = Visibility.Collapsed, Children = { _cardTitle, centre, _sizeRow } };
		parent.Children.Insert(parent.Children.IndexOf(empty) + 1, _card);
		// The card shows only where Studio shows its empty Inspector (no object selected).
		_empty = empty;
		empty.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => { if (_session != null) { Card(_session); } });
		StudioLog.Info(Part, "note handles and card attached");
	}

	public static void Selected(StudioSession session)
	{
		_session = session;
		if (DocumentOf(session) is { } document && !ReferenceEquals(document, _document))
		{
			_document = document;
			Followed.Clear();
			document.Edited += (_, _, _) => { if (_card?.Visibility == Visibility.Visible && _session != null) { Card(_session); } };
		}
		Card(session);
	}

	private static void Card(StudioSession session)
	{
		if (_card == null)
		{
			return;
		}
		ProjectNote? note = SelectedNote(session);
		bool show = note is { Kind: NoteKind.Box or NoteKind.Point } && _empty?.Visibility != Visibility.Collapsed;
		_card.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
		if (!show)
		{
			return;
		}
		_filling = true;
		try
		{
			_cardTitle!.Text = L.F("Note {0} · {1}", note!.Number, note.Text);
			Vector3 centre, size = Vector3.Zero;
			if (note.Kind == NoteKind.Box && note.Points.Length == 2)
			{
				Vector3 min = Vector3.Min(note.Points[0], note.Points[1]), max = Vector3.Max(note.Points[0], note.Points[1]);
				centre = (min + max) / 2;
				size = max - min;
			}
			else
			{
				centre = note.Points.Length > 0 ? note.Points[0] : Vector3.Zero;
			}
			_sizeRow!.Visibility = note.Kind == NoteKind.Box ? Visibility.Visible : Visibility.Collapsed;
			for (int i = 0; i < 3; i++)
			{
				CardBoxes[i].Value = Math.Round(centre[i], 3);
				CardBoxes[i + 3].Value = Math.Round(size[i], 3);
			}
		}
		finally
		{
			_filling = false;
		}
	}

	private static void Typed(int index)
	{
		if (_filling || _session == null || SelectedNote(_session) is not { } note || double.IsNaN(CardBoxes[index].Value))
		{
			return;
		}
		var centre = new Vector3((float)CardBoxes[0].Value, (float)CardBoxes[1].Value, (float)CardBoxes[2].Value);
		Vector3[] points;
		if (note.Kind == NoteKind.Box)
		{
			Vector3 half = Vector3.Max(new Vector3((float)CardBoxes[3].Value, (float)CardBoxes[4].Value, (float)CardBoxes[5].Value), new Vector3(0.1f)) / 2;
			points = new[] { centre - half, centre + half };
		}
		else
		{
			points = new[] { centre };
		}
		if (!points.SequenceEqual(note.Points))
		{
			Replace(_session, note, points, "Edit note");
		}
	}

	// Checks (SplineChecks "notes"): see SplineChecks.
	internal static string State(StudioSession session) =>
		SelectedNote(session) is { } note ? $"{note.Id} {note.Kind} {string.Join(" | ", note.Points.Select(SplineTool.Format))}" : "no note selected";

	// The box the gesture would hand to Studio, added without Studio's text dialog; selected.
	internal static string? CheckDraw(StudioSession session, Vector3 start, Vector3 end, float height)
	{
		_start = start;
		_end = end;
		_typed = height.ToString(CultureInfo.InvariantCulture);
		(Vector3 min, Vector3 max) = Drawn();
		Cancel();
		ProjectNote? added = DocumentOf(session)?.AddNote(NoteKind.Box, "check", new[] { min, max });
		session.SelectNote(added?.Id);
		return added?.Id;
	}

	internal static void CheckDrag(StudioSession session, int handle, Vector3 delta)
	{
		if (SelectedNote(session) is not { } note)
		{
			return;
		}
		Vector3[] points = note.Points.ToArray();
		if (note.Kind == NoteKind.Box && points.Length == 2)
		{
			Vector3 min = Vector3.Min(points[0], points[1]), max = Vector3.Max(points[0], points[1]);
			if (handle == 0)
			{
				points = new[] { min + delta, max + delta };
			}
			else
			{
				Vector3 axis = Faces[handle - 1];
				Vector3 move = axis * Vector3.Dot(delta, axis);
				points = axis.X + axis.Y + axis.Z > 0 ? new[] { min, Vector3.Max(max + move, min + new Vector3(0.1f)) } : new[] { Vector3.Min(min + move, max - new Vector3(0.1f)), max };
			}
		}
		else if (handle < points.Length)
		{
			points[handle] += delta;
		}
		Replace(session, note, points, "Edit note");
	}

	internal static void CheckCard(int index, double value) => CardBoxes[index].Value = value;

	// An Objects note on the selected objects, then the primary one moved 3 m east: the stored and the drawn points.
	internal static string CheckFollow(StudioSession session)
	{
		if (DocumentOf(session) is not { } document || session.SelectedIds is not IReadOnlyList<string> { Count: > 0 } ids
			|| session.Selected is not ScenePlacement primary)
		{
			return "select an object first";
		}
		ProjectNote note = document.AddNote(NoteKind.Objects, "check follow", ids.Select(id => document.TryGetObject(id)?.Transform.Position ?? Vector3.Zero), ids);
		_document = document;
		session.SetTransform(primary.Transform with { Position = primary.Transform.Position + new Vector3(3, 0, 0) });
		ProjectNote stored = document.Notes[note.Id];
		return $"stored {SplineTool.Format(stored.Points[0])}, drawn {SplineTool.Format(PointsOf(stored)[0])}, object {SplineTool.Format(document.TryGetObject(primary.Id)!.Transform.Position)}";
	}
}
