// SPDX-License-Identifier: GPL-3.0-only
// The Path and Zone modes of the Repeat section (RepeatModes).
//   surface point under the cursor (a ray from the camera onto the game, StudioSession.RaycastGame); Enter or Esc
//   on its curve from its start (Splines.Along), the first on the start, by step or count, facing Same or Follow.
//   The source stays where it is. The typed points, Add points and Closed hide while a spline is picked.
// - Zone: a Disc (radius) or a Box (width × depth along the frame), a count, a minimum distance between copies and
//   is too full, the tag says how many fitted.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Viewport;
using NCWE.Studio.Session;

namespace NCWE.Studio;

internal static partial class RepeatModes
{
	internal static readonly StackPanel PathPanel = new() { Spacing = 8, Visibility = Visibility.Collapsed };

	internal static readonly StackPanel ZonePanel = new() { Spacing = 8, Visibility = Visibility.Collapsed };

	internal static readonly TextBox PathPoints = new()
	{
		AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, FontSize = 12, MinHeight = 64, MaxHeight = 140,
		FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Cascadia Mono, Consolas"),
	};

	internal static readonly CheckBox PathClosed = new() { MinHeight = 28 };

	internal static readonly NumberBox PathStep = NewBox(0.01, 10000, 0.5, 2);

	internal static readonly CountPair PathCount = new(4, 50);

	internal static readonly NumberBox ZoneRadius = NewBox(0.1, 1000, 0.5, 6);

	internal static readonly NumberBox ZoneWidth = NewBox(0.1, 1000, 0.5, 8);

	internal static readonly NumberBox ZoneDepth = NewBox(0.1, 1000, 0.5, 8);

	internal static readonly CountPair ZoneCount = new(10, 50);

	internal static readonly NumberBox ZoneMinimum = NewBox(0, 100, 0.1, 1.5);

	internal static readonly NumberBox ZoneSeed = NewBox(0, int.MaxValue, 1, 1);

	internal static bool PathByCount { get; private set; }

	internal static bool PathFollow { get; private set; } = true;

	internal static bool ZoneDisc { get; private set; } = true;

	internal static bool AddingPoints { get; private set; }

	// The spline the Path mode follows; null: the typed points.
	internal static string? AlongId { get; private set; }

	internal static readonly ComboBox PathAlong = new() { HorizontalAlignment = HorizontalAlignment.Stretch };

	private static FrameworkElement? _pathPointsRow, _pathTypedRow, _pathClosedRow;

	private static bool _fillingAlong;

	// How many copies the last Path or Zone computation made (the tag and the Place button).
	internal static int LastCount { get; private set; }

	// The Zone's last shortfall: (placed, wanted), or null when everything fitted.
	internal static (int Placed, int Wanted)? NoRoom { get; private set; }

	private static Segments? _pathSpacing, _pathFacing, _zoneShape;

	private static Button? _addPoints;

	private static FrameworkElement? _pathStepRow, _pathCountRow, _zoneRadiusRow, _zoneBoxRow;

	private static void BuildPathZone(Func<string, FrameworkElement, Grid> row)
	{
		PathPanel.Children.Add(row(L.T("Along a spline"), PathAlong));
		PathAlong.DropDownOpened += (_, _) => Guard("list the splines", FillAlong);
		PathAlong.SelectionChanged += (_, _) => Guard("pick a spline", () =>
		{
			if (!_fillingAlong)
			{
				SetAlong(PathAlong.SelectedItem is ComboBoxItem { Tag: string id } ? id : null);
			}
		});
		SplinePanel.RepeatAlong = id => { SetAlong(id); return OpenAlong(); };
		Splines.Store.Changed += () => Guard("follow the spline", () =>
		{
			if (AlongId != null && Session?.Invoke() is { } s && Splines.Get(s, AlongId) == null)
			{
				SetAlong(null);
			}
			else if (Mode == Kind.Path && AlongId != null)
			{
				_touched?.Invoke();
			}
		});
		_addPoints = new Button { Content = L.T("Add points"), HorizontalAlignment = HorizontalAlignment.Stretch };
		_addPoints.Click += (_, _) => Guard("add points", () => SetAdding(!AddingPoints));
		PathPanel.Children.Add(_pathPointsRow = row(L.T("Points"), _addPoints));
		ToolTipService.SetToolTip(PathPoints, L.T("One point per line: x y z in game metres. The path starts at the selection."));
		PathPanel.Children.Add(_pathTypedRow = row("", PathPoints));
		PathClosed.Content = L.T("Closed");
		PathPanel.Children.Add(_pathClosedRow = row("", PathClosed));
		FillAlong();
		_pathSpacing = new Segments(new[] { L.T("Step"), L.T("Count") }, i => { PathByCount = i == 1; UpdatePathRows(); _touched?.Invoke(); });
		_pathSpacing.Set(0);
		PathPanel.Children.Add(row(L.T("Spacing"), _pathSpacing.Root));
		_pathStepRow = row(L.T("Step (m)"), PathStep);
		_pathCountRow = row(StudioText("Copies"), PathCount.Control());
		PathPanel.Children.Add(_pathStepRow);
		PathPanel.Children.Add(_pathCountRow);
		_pathFacing = new Segments(new[] { L.T("Unchanged"), L.T("Follow") }, i => { PathFollow = i == 1; _touched?.Invoke(); });
		_pathFacing.Set(1);
		PathPanel.Children.Add(row(L.T("Facing"), _pathFacing.Root));
		UpdatePathRows();

		_zoneShape = new Segments(new[] { L.T("Disc"), L.T("Box") }, i => { ZoneDisc = i == 0; UpdateZoneRows(); _touched?.Invoke(); });
		_zoneShape.Set(0);
		ZonePanel.Children.Add(row(L.T("Shape"), _zoneShape.Root));
		_zoneRadiusRow = row(L.T("Radius (m)"), ZoneRadius);
		var box = new Grid { ColumnSpacing = 4 };
		box.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		box.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		Grid.SetColumn(ZoneDepth, 1);
		box.Children.Add(ZoneWidth);
		box.Children.Add(ZoneDepth);
		_zoneBoxRow = row(L.T("Size (m)"), box);
		ZonePanel.Children.Add(_zoneRadiusRow);
		ZonePanel.Children.Add(_zoneBoxRow);
		ZonePanel.Children.Add(row(StudioText("Copies"), ZoneCount.Control()));
		ZonePanel.Children.Add(row(L.T("Minimum distance (m)"), ZoneMinimum));
		var seed = new Grid { ColumnSpacing = 6 };
		seed.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		seed.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		var draw = new Button { Content = L.T("New seed") };
		draw.Click += (_, _) => Guard("new draw", NewDraw);
		Grid.SetColumn(draw, 1);
		seed.Children.Add(ZoneSeed);
		seed.Children.Add(draw);
		ZonePanel.Children.Add(row(L.T("Seed"), seed));
		UpdateZoneRows();

		PathPoints.TextChanged += (_, _) => Guard("points", () => _touched?.Invoke());
		PathClosed.Checked += (_, _) => _touched?.Invoke();
		PathClosed.Unchecked += (_, _) => _touched?.Invoke();
		foreach (CountPair pair in new[] { PathCount, ZoneCount })
		{
			pair.Changed += () => _touched?.Invoke();
		}
		foreach (NumberBox b in new[] { PathStep, ZoneRadius, ZoneWidth, ZoneDepth, ZoneMinimum, ZoneSeed })
		{
			b.ValueChanged += (_, _) => Guard("field", () => _touched?.Invoke());
		}
	}

	private static void UpdatePathRows()
	{
		if (_pathStepRow != null && _pathCountRow != null)
		{
			_pathStepRow.Visibility = PathByCount ? Visibility.Collapsed : Visibility.Visible;
			_pathCountRow.Visibility = PathByCount ? Visibility.Visible : Visibility.Collapsed;
		}
	}

	private static void UpdateZoneRows()
	{
		if (_zoneRadiusRow != null && _zoneBoxRow != null)
		{
			_zoneRadiusRow.Visibility = ZoneDisc ? Visibility.Visible : Visibility.Collapsed;
			_zoneBoxRow.Visibility = ZoneDisc ? Visibility.Collapsed : Visibility.Visible;
		}
		AlignedPanel.Visibility = Mode is Kind.Grid or Kind.Circle || (Mode == Kind.Zone && !ZoneDisc) ? Visibility.Visible : Visibility.Collapsed;
	}

	// The spline the Path mode follows (null: the typed points); the typed rows hide while one is picked.
	internal static void SetAlong(string? id)
	{
		AlongId = id;
		if (id != null && AddingPoints)
		{
			SetAdding(false);
		}
		FillAlong();
		Visibility typed = id == null ? Visibility.Visible : Visibility.Collapsed;
		foreach (FrameworkElement? r in new[] { _pathPointsRow, _pathTypedRow, _pathClosedRow })
		{
			if (r != null)
			{
				r.Visibility = typed;
			}
		}
		_touched?.Invoke();
	}

	// nothing selected, the status says what to do next. True when Repeat is set on the spline.
	private static bool OpenAlong()
	{
		if (Session?.Invoke() is not { } session)
		{
			return false;
		}
		SetMode(Kind.Path);
		if (session.SelectedId is not string)
		{
			session.Status = L.F("Select the objects to repeat along “{0}”, then open Repeat.", Splines.Get(session, AlongId)?.Name ?? "");
			return true;
		}
		RepeatSection.Arm();
		return true;
	}

	private static void FillAlong()
	{
		_fillingAlong = true;
		try
		{
			PathAlong.Items.Clear();
			PathAlong.Items.Add(new ComboBoxItem { Content = L.T("None (typed points)") });
			PathAlong.SelectedIndex = 0;
			if (Session?.Invoke() is not { } session)
			{
				return;
			}
			foreach (Spline spline in Splines.Store.All(session))
			{
				var item = new ComboBoxItem { Content = spline.Name, Tag = spline.Id };
				PathAlong.Items.Add(item);
				if (spline.Id == AlongId)
				{
					PathAlong.SelectedItem = item;
				}
			}
		}
		finally
		{
			_fillingAlong = false;
		}
	}

	internal static void SetPathSpacing(bool byCount)
	{
		PathByCount = byCount;
		_pathSpacing?.Set(byCount ? 1 : 0);
		UpdatePathRows();
	}

	internal static void SetPathFacing(bool follow)
	{
		PathFollow = follow;
		_pathFacing?.Set(follow ? 1 : 0);
	}

	internal static void SetZoneShape(bool disc)
	{
		ZoneDisc = disc;
		_zoneShape?.Set(disc ? 0 : 1);
		UpdateZoneRows();
	}

	internal static void NewDraw() => ZoneSeed.Value = (double.IsFinite(ZoneSeed.Value) ? ZoneSeed.Value : 0) + 1;

	internal static void SetAdding(bool on)
	{
		AddingPoints = on;
		if (on && !RepeatSection.Armed)
		{
			RepeatSection.Arm();
		}
		if (_addPoints != null)
		{
			_addPoints.Content = on ? L.T("Stop adding (Enter)") : L.T("Add points");
		}
		if (on && Session?.Invoke() is { } session)
		{
			session.Status = L.T("Click the surfaces where the path goes; Enter or Esc ends.");
		}
	}

	// The typed points, the pivot first.
	internal static List<Vector3> Points(Vector3 pivot)
	{
		var points = new List<Vector3> { pivot };
		foreach (string line in PathPoints.Text.Split('\r', '\n'))
		{
			string[] parts = line.Split(new[] { ' ', '\t', ';', ',' }, StringSplitOptions.RemoveEmptyEntries);
			if (parts.Length >= 2
				&& float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x)
				&& float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float y))
			{
				float z = parts.Length >= 3 && float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float zz) ? zz : pivot.Z;
				points.Add(new Vector3(x, y, z));
			}
		}
		return points;
	}

	internal static void AddPoint(Vector3 p)
	{
		string line = string.Create(CultureInfo.InvariantCulture, $"{p.X:0.###} {p.Y:0.###} {p.Z:0.###}");
		PathPoints.Text = PathPoints.Text.Length == 0 || PathPoints.Text.EndsWith('\n') || PathPoints.Text.EndsWith('\r') ? PathPoints.Text + line : PathPoints.Text + "\r" + line;
	}

	internal static bool AddPointFrom(ViewportController controller, Windows.Foundation.Point at)
	{
		if (!AddingPoints)
		{
			return false;
		}
		// Studio's own conversion of a pointer position to view pixels (ViewportController.ToPixels).
		if (controller.ToPixels(at) is Vector2 pixel
			&& SurfaceAt(controller, pixel) is { } point)
		{
			AddPoint(point);
		}
		return true;
	}

	// The game surface under a pixel of the 3D view, as Studio's own pick casts its ray.
	internal static Vector3? SurfaceAt(ViewportController controller, Vector2 pixel)
	{
		StudioSession s = controller.Session;
		Vector2 viewport = controller.ViewportPixels;
		bool relative = controller.Renderer.CameraRelative;
		CameraFrame frame = s.Camera.GetFrame(viewport.X / viewport.Y, relative);
		Ray3 ray = ScenePicking.ViewRay(pixel, viewport, frame.View, frame.Projection);
		Vector3 origin = Coordinates.ViewToGame(ray.Origin + frame.Origin);
		Vector3 direction = Coordinates.ViewToGame(ray.Direction);
		(float Distance, string Id)? hit = s.RaycastGame(origin, direction, 5000f, null, false);
		return hit is { } h ? origin + Vector3.Normalize(direction) * h.Distance : null;
	}

	private static List<PlacementTransform> PathCopies(Vector3 pivot)
	{
		if (AlongId != null && Session?.Invoke() is { } session && Splines.Get(session, AlongId) is { } spline)
		{
			List<(Vector3 At, float Heading)> along = Splines.Along(spline, PathByCount, PathByCount ? PathCount.Value : (float)Finite(PathStep.Value, 2), RepeatPatterns.MaxCopies);
			float first = along.Count > 0 ? along[0].Heading : 0f;
			List<PlacementTransform> onCurve = along.Select(a => new PlacementTransform(a.At, PathFollow ? RepeatPatterns.Rz(a.Heading - first) : Quaternion.Identity, Vector3.One)).ToList();
			LastCount = onCurve.Count;
			NoRoom = null;
			return onCurve;
		}
		List<PlacementTransform> places = RepeatPatterns.Path(Points(pivot), PathClosed.IsChecked == true, PathByCount,
			PathByCount ? PathCount.Value : (float)Finite(PathStep.Value, 2), PathFollow);
		LastCount = places.Count;
		NoRoom = null;
		return places;
	}

	private static List<PlacementTransform> ZoneCopies(Vector3 pivot, float yaw)
	{
		(List<PlacementTransform> places, int placed) = RepeatPatterns.Zone(pivot, ZoneDisc, (float)Finite(ZoneRadius.Value, 6),
			(float)Finite(ZoneWidth.Value, 8), (float)Finite(ZoneDepth.Value, 8), yaw, ZoneCount.Value, (float)Finite(ZoneMinimum.Value, 0),
			(int)Math.Clamp(Finite(ZoneSeed.Value, 1), 0, int.MaxValue));
		LastCount = placed;
		NoRoom = placed < ZoneCount.Value ? (placed, ZoneCount.Value) : null;
		return places;
	}

	private static string StudioText(string english) => RepeatSection.StudioText(english);
}
