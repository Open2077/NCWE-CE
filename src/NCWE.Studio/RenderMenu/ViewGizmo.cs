// SPDX-License-Identifier: GPL-3.0-only
// The view orientation gizmo, at the top right of the 3D view.
// It shows the game's axes as the camera sees them: X east in red, Y north in green, Z up in blue. Its look is a
// preference (StudioPrefs.ViewGizmo): Blender's circles (the default), a view cube over a compass, the axes alone,
// or Unity's cones. A click on an axis, a cone or a part of the cube turns the view to look from that side, and a
// second click on the side already in view turns it to the opposite side. A drag on the gizmo orbits the view as
// a drag in the 3D view does; a drag on the compass ring turns the heading alone. The axes alone only show.
// It is a XAML layer over Studio's swap chain, under the floating toolbar. At each frame Studio draws
// (FramePacer.FrameDrawn, followed only while the gizmo is shown) it reads the camera's Yaw and Pitch (SceneCamera)
// and redraws only when they changed; its shapes are built once per look.
// The camera's basis, from SceneCamera and Coordinates: the eye sits at
// (cos p sin y, -cos p cos y, sin p) from the target in game space, the view's right is (cos y, sin y, 0).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using NCWE.Core;
using Windows.Foundation;
using Windows.UI;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

internal static class ViewGizmo
{
	private const string Part = "gizmo";
	// The gizmo's square and its distance to the view's top right corner, in DIPs.
	private const double Size = 120, Edge = 12;

	// Studio's own orbit speed: ViewportController turns the camera by 0.0035 rad per screen pixel.
	private const float OrbitPerPixel = 0.0035f;

	// The steepest view a click gives, as StudioSession.SetCameraGame allows (89.5°): straight down makes no basis.
	private const float MaxPitch = 89.5f * MathF.PI / 180f;

	private const double TurnSeconds = 0.18, DragStart = 3;

	private static StudioBridge? _studio;

	private static Grid? _area, _layer;

	private static Canvas? _canvas;

	private static Look? _look;


	private static float _yaw = float.NaN, _pitch = float.NaN;

	private static (float Yaw0, float Pitch0, float Yaw1, float Pitch1, long Start, float WroteYaw, float WrotePitch)? _turn;

	private static bool _pressed, _dragging, _over;

	private static Point _press, _last;

	private static Target? _pressTarget;

	private static bool _failed;

	// Called from RenderMenu.Attach once the tool header has split the 3D view's Grid.
	public static void Attach(StudioBridge studio)
	{
		_studio = studio;
		_area = studio.Window.ViewportArea;
		_canvas = new Canvas { Width = Size, Height = Size };
		_layer = new Grid
		{
			Width = Size,
			Height = Size,
			HorizontalAlignment = HorizontalAlignment.Right,
			VerticalAlignment = VerticalAlignment.Top,
			Visibility = Visibility.Collapsed,
			Children = { _canvas },
		};
		// Right under the toolbar's Canvas, so the floating toolbar passes over the gizmo; the swap chain sits deeper
		// than the view's Grid (an element under it would be hidden).
		var toolbarCanvas = studio.Window.ToolbarCanvas;
		int at = toolbarCanvas.Parent == _area ? _area.Children.IndexOf(toolbarCanvas) : _area.Children.Count;
		_area.Children.Insert(at, _layer);
		StudioLog.Info(Part, $"view gizmo layer at {at} of {_area.Children.Count} in ViewportArea (swap chain in {studio.Window.Viewport.Parent?.GetType().Name ?? "nothing"})");
		Grid.SetRow(_layer, _area.RowDefinitions.Count > 1 ? 1 : 0);
		_layer.PointerEntered += (_, e) => Guard("pointer", () => { _over = true; Redraw(); });
		_layer.PointerExited += (_, e) => Guard("pointer", () => { _over = false; if (!_pressed) { SetHover(null); } Redraw(); });
		_layer.PointerPressed += (_, e) => Guard("press", () => Pressed(e));
		_layer.PointerMoved += (_, e) => Guard("move", () => Moved(e));
		_layer.PointerReleased += (_, e) => Guard("release", () => Released(e));
		_layer.PointerCaptureLost += (_, _) => Guard("capture lost", () => { _pressed = _dragging = false; });

		if (studio.Window.FloatingToolbar is FrameworkElement bar)
		{
			bar.SizeChanged += (_, _) => Guard("place", Place);
			bar.RegisterPropertyChangedCallback(Canvas.LeftProperty, (_, _) => Guard("place", Place));
			bar.RegisterPropertyChangedCallback(Canvas.TopProperty, (_, _) => Guard("place", Place));
		}
		_area.SizeChanged += (_, _) => Guard("place", Place);
		ToolHeader.Changed += () => Guard("place", Place);
		StudioPrefs.Changed += name =>
		{
			if (name == nameof(StudioPrefs.ViewGizmo))
			{
				Guard("look", () => SetLook(StudioPrefs.ViewGizmo));
			}
		};
		SetLook(StudioPrefs.ViewGizmo);
		Place();
		Follow(RenderMenu.State.ShowViewGizmo);
		StudioPrefs.Consumes(nameof(StudioPrefs.ViewGizmo));
		StudioLog.Info(Part, $"view gizmo ready: {_look!.Id}, {(RenderMenu.State.ShowViewGizmo ? "shown" : "hidden")}");
		// NCWE_GIZMO_CHECK="<look>[,<side>]": a check by capture. The look shows without being saved; once the
		// 3D view exists, the view turns to look from the side: x, -x, y, -y, z, -z, or corner (south-east, above).
		if (Environment.GetEnvironmentVariable("NCWE_GIZMO_CHECK") is { Length: > 0 } check)
		{
			string[] parts = check.Split(',');
			SetLook(parts[0]);
			RunCheck(parts, 0);
		}
	}

	private static void RunCheck(string[] parts, int tries)
	{
		RenderMenu.Later(() => Guard("check", () =>
		{
			if (Camera() == null && tries < 120)
			{
				RunCheck(parts, tries + 1);
				return;
			}
			Vector3? side = parts.Length < 2 ? null : parts[1] switch
			{
				"x" => Vector3.UnitX,
				"-x" => -Vector3.UnitX,
				"y" => Vector3.UnitY,
				"-y" => -Vector3.UnitY,
				"z" => Vector3.UnitZ,
				"-z" => -Vector3.UnitZ,
				"corner" => new Vector3(1, -1, 1),
				_ => null,
			};
			if (side != null)
			{
				Turn(side.Value);
			}
			RenderMenu.Later(() => StudioLog.Info(Part, $"gizmo check ready: {string.Join(",", parts)}, yaw {_yaw:0.###}, pitch {_pitch:0.###}"), TimeSpan.FromSeconds(1));
		}), TimeSpan.FromSeconds(tries == 0 ? 3 : 1));
	}

	// The View menu's switch: shows or hides the gizmo.
	public static void Refresh()
	{
		_yaw = float.NaN;
		Follow(RenderMenu.State.ShowViewGizmo);
		if (!RenderMenu.State.ShowViewGizmo && _layer != null)
		{
			_layer.Visibility = Visibility.Collapsed;
		}
	}

	private static bool _following;

	// Listens to Studio's frames only while the gizmo is shown.
	private static void Follow(bool on)
	{
		if (on == _following)
		{
			return;
		}
		_following = on;
		if (on)
		{
			FramePacer.FrameDrawn += OnFrame;
		}
		else
		{
			FramePacer.FrameDrawn -= OnFrame;
		}
	}

	private static void SetLook(string id)
	{
		_look = id switch
		{
			"cube" => new CubeLook(),
			"axes" => new AxesLook(),
			"cones" => new ConesLook(),
			_ => new CirclesLook(),
		};
		_canvas!.Children.Clear();
		_look.Build(_canvas);
		_layer!.IsHitTestVisible = _look.Interactive;
		_pressed = _dragging = false;
		_yaw = float.NaN;
		StudioLog.Info(Part, "view gizmo look: " + _look.Id);
	}

	// Under the floating toolbar when it covers the gizmo's corner; at the corner otherwise.
	private static void Place()
	{
		double top = Edge;
		if (!ToolHeader.Attached && _studio!.Window.FloatingToolbar is FrameworkElement bar && bar.ActualHeight > 0 && bar.Parent != null && _area!.ActualWidth > 0)
		{
			Rect r = bar.TransformToVisual(_area).TransformBounds(new Rect(0, 0, bar.ActualWidth, bar.ActualHeight));
			double left = _area.ActualWidth - Edge - Size, right = _area.ActualWidth - Edge;
			if (r.Right > left && r.Left < right && r.Top < Edge + Size && r.Bottom < _area.ActualHeight / 3)
			{
				top = r.Bottom + 8;
			}
		}
		_layer!.Margin = new Thickness(0, top, Edge, 0);
	}

	// ---- Each frame --------------------------------------------------------------------------------------------

	private static void OnFrame()
	{
		if (_failed)
		{
			return;
		}
		try
		{
			SceneCamera? camera = Camera();
			bool shown = camera != null && RenderMenu.State.ShowViewGizmo;
			Visibility visibility = shown ? Visibility.Visible : Visibility.Collapsed;
			if (_layer!.Visibility != visibility)
			{
				_layer.Visibility = visibility;
				_yaw = float.NaN;
			}
			if (!shown)
			{
				_turn = null;
				return;
			}
			if (_turn != null)
			{
				Step(camera!);
			}
			if (camera!.Yaw != _yaw || camera.Pitch != _pitch)
			{
				_yaw = camera.Yaw;
				_pitch = camera.Pitch;
				Redraw();
			}
		}
		catch (Exception ex)
		{
			// One line, not one per frame: the gizmo stops and the 3D view goes on.
			_failed = true;
			Follow(false);
			if (_layer != null)
			{
				_layer.Visibility = Visibility.Collapsed;
			}
			StudioLog.Error(Part, "view gizmo stopped", ex);
		}
	}

	private static SceneCamera? Camera()
	{
		return _studio!.Window.Session?.Camera;
	}

	private static void Redraw()
	{
		if (_look != null && !float.IsNaN(_yaw))
		{
			_look.Draw(Basis.Of(_yaw, _pitch), _over);
		}
	}

	// ---- Turning the view --------------------------------------------------------------------------------------

	// The view that looks from a side: the eye on that side of the target, the heading north for a straight look down.
	private static (float Yaw, float Pitch) ViewFrom(Vector3 side)
	{
		side = Vector3.Normalize(side);
		float pitch = Math.Clamp(MathF.Asin(Math.Clamp(side.Z, -1f, 1f)), -MaxPitch, MaxPitch);
		float yaw = MathF.Abs(side.X) + MathF.Abs(side.Y) < 1e-4f ? 0f : MathF.Atan2(side.X, -side.Y);
		return (yaw, pitch);
	}

	private static void Turn(Vector3 side)
	{
		SceneCamera? camera = Camera();
		if (camera == null)
		{
			return;
		}
		Vector3 to = Vector3.Normalize(side);
		if (Vector3.Dot(Basis.Eye(camera.Yaw, camera.Pitch), to) > 0.9995f)
		{
			to = -to;
		}
		(float yaw, float pitch) = ViewFrom(to);
		yaw = camera.Yaw + Wrap(yaw - camera.Yaw);
		StudioLog.Info(Part, $"view turned to look from {SideName(to)}");
		if (!new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
		{
			camera.Yaw = yaw;
			camera.Pitch = pitch;
			_turn = null;
			return;
		}
		_turn = (camera.Yaw, camera.Pitch, yaw, pitch, Stopwatch.GetTimestamp(), camera.Yaw, camera.Pitch);
	}

	// One step of the turn, eased out; a camera moved by anything else meanwhile ends it there.
	private static void Step(SceneCamera camera)
	{
		var t = _turn!.Value;
		if (camera.Yaw != t.WroteYaw || camera.Pitch != t.WrotePitch)
		{
			_turn = null;
			return;
		}
		double k = Math.Min(1, Stopwatch.GetElapsedTime(t.Start).TotalSeconds / TurnSeconds);
		float e = (float)(1 - Math.Pow(1 - k, 3));
		camera.Yaw = t.Yaw0 + (t.Yaw1 - t.Yaw0) * e;
		camera.Pitch = t.Pitch0 + (t.Pitch1 - t.Pitch0) * e;
		_turn = k >= 1 ? null : t with { WroteYaw = camera.Yaw, WrotePitch = camera.Pitch };
	}

	private static float Wrap(float a) => a - MathF.Round(a / (2 * MathF.PI)) * 2 * MathF.PI;

	private static string SideName(Vector3 d) =>
		$"({d.X.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}, {d.Y.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}, {d.Z.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)})";

	// ---- Pointer -----------------------------------------------------------------------------------------------


	private static Point Local(PointerRoutedEventArgs e)
	{
		Point p = e.GetCurrentPoint(_canvas!).Position;
		return new Point(p.X - Size / 2, p.Y - Size / 2);
	}

	private static bool LeftButton(PointerRoutedEventArgs e) => e.GetCurrentPoint(_layer!).Properties.IsLeftButtonPressed;

	private static void Pressed(PointerRoutedEventArgs e)
	{
		if (!_look!.Interactive || !LeftButton(e))
		{
			return;
		}
		_press = _last = Local(e);
		_pressed = true;
		_dragging = false;
		_pressTarget = _look.Pick(_press);
		_layer!.CapturePointer(e.Pointer);
		e.Handled = true;
	}

	private static void Moved(PointerRoutedEventArgs e)
	{
		Point p = Local(e);
		if (!_pressed)
		{
			SetHover(_look!.Pick(p));
			return;
		}
		if (!_dragging && Math.Abs(p.X - _press.X) + Math.Abs(p.Y - _press.Y) > DragStart)
		{
			_dragging = true;
			_turn = null;
			SetHover(_pressTarget is { Ring: true } ? _pressTarget : null);
		}
		if (_dragging && Camera() is { } camera)
		{
			double scale = _layer!.XamlRoot?.RasterizationScale ?? 1;
			float dx = (float)((p.X - _last.X) * scale), dy = (float)((p.Y - _last.Y) * scale);
			camera.Orbit(-dx * OrbitPerPixel, _pressTarget is { Ring: true } ? 0f : dy * OrbitPerPixel);
		}
		_last = p;
		e.Handled = true;
	}

	private static void Released(PointerRoutedEventArgs e)
	{
		if (!_pressed)
		{
			return;
		}
		Point p = Local(e);
		if (!_dragging && _pressTarget is { Ring: false } target && _look!.Pick(p) is { } now && now.Same(target))
		{
			Turn(target.Side);
		}
		_pressed = _dragging = false;
		_layer!.ReleasePointerCapture(e.Pointer);
		SetHover(_look!.Pick(p));
		e.Handled = true;
	}

	private static void SetHover(Target? target)
	{
		if (_look != null && !Target.Equal(_look.Hover, target))
		{
			_look.Hover = target;
			Redraw();
		}
	}

	private static void Guard(string what, Action action)
	{
		try
		{
			action();
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "view gizmo " + what + " failed", ex);
		}
	}

	// ---- Geometry ----------------------------------------------------------------------------------------------

	// What a click aims at: the side to look from, or the compass ring.
	private sealed record Target(Vector3 Side, bool Ring = false)
	{
		public bool Same(Target other) => Ring == other.Ring && Vector3.DistanceSquared(Side, other.Side) < 1e-6f;

		public static bool Equal(Target? a, Target? b) => a == null ? b == null : b != null && a.Same(b);
	}

	private readonly record struct Basis(Vector3 Right, Vector3 Up, Vector3 Forward)
	{
		public static Vector3 Eye(float yaw, float pitch) =>
			new(MathF.Cos(pitch) * MathF.Sin(yaw), -MathF.Cos(pitch) * MathF.Cos(yaw), MathF.Sin(pitch));

		public static Basis Of(float yaw, float pitch)
		{
			Vector3 forward = -Eye(yaw, pitch);
			var right = new Vector3(MathF.Cos(yaw), MathF.Sin(yaw), 0f);
			return new Basis(right, Vector3.Cross(right, forward), forward);
		}

		// A game direction on screen from the gizmo's centre, in DIPs, y down.
		public Point At(Vector3 game, double scale) => new(Vector3.Dot(game, Right) * scale, -Vector3.Dot(game, Up) * scale);

		// Larger is farther from the eye.
		public float Depth(Vector3 game) => Vector3.Dot(game, Forward);
	}

	private static readonly Vector3[] Axes = { Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ };

	private static readonly Color[] AxisColours = { Rgb(0xE5484D), Rgb(0x46A758), Rgb(0x3E86E5) };

	private static Color Rgb(uint rgb, byte a = 255) => Color.FromArgb(a, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

	private static readonly Dictionary<Color, SolidColorBrush> Brushes = new();

	// One brush per colour, shared: never change a brush this gives.
	private static SolidColorBrush Brush(Color c) => Brushes.TryGetValue(c, out SolidColorBrush? b) ? b : Brushes[c] = new SolidColorBrush(c);

	private static Color Alpha(Color c, double a) => Color.FromArgb((byte)Math.Round(255 * a), c.R, c.G, c.B);

	// Nearer the eye draws above: a z order from a depth in -1..1.
	private static int Z(float depth, int bias = 0) => (int)Math.Round((1 - depth) * 100) * 4 + bias;

	private static Point Add(Point a, double x, double y) => new(a.X + x, a.Y + y);

	private static double Distance(Point a, Point b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

	private static bool Inside(IReadOnlyList<Point> polygon, Point p)
	{
		bool inside = false;
		for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
		{
			if ((polygon[i].Y > p.Y) != (polygon[j].Y > p.Y)
				&& p.X < (polygon[j].X - polygon[i].X) * (p.Y - polygon[i].Y) / (polygon[j].Y - polygon[i].Y) + polygon[i].X)
			{
				inside = !inside;
			}
		}
		return inside;
	}

	private static double SegmentDistance(Point p, Point a, Point b)
	{
		double dx = b.X - a.X, dy = b.Y - a.Y, l = dx * dx + dy * dy;
		double t = l <= 0 ? 0 : Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / l, 0, 1);
		return Distance(p, new Point(a.X + t * dx, a.Y + t * dy));
	}

	private static PointCollection Points(IEnumerable<Point> points)
	{
		var c = new PointCollection();
		foreach (Point p in points)
		{
			c.Add(Add(p, Size / 2, Size / 2));
		}
		return c;
	}

	private static void Put(FrameworkElement e, Point centre, double width, double height)
	{
		Canvas.SetLeft(e, Size / 2 + centre.X - width / 2);
		Canvas.SetTop(e, Size / 2 + centre.Y - height / 2);
	}

	private static TextBlock Label(double size, Color colour, bool bold = true) => new()
	{
		FontSize = size,
		FontWeight = bold ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Normal,
		Foreground = Brush(colour),
		TextAlignment = TextAlignment.Center,
		Width = 30,
		Height = 16,
		IsHitTestVisible = false,
	};

	// The disc that takes the pointer, shown faintly, brighter under the pointer.
	private static Ellipse Disc(double radius) => new() { Width = radius * 2, Height = radius * 2, Fill = new SolidColorBrush(Rgb(0xFFFFFF, 0)) };

	private static void ShowDisc(Ellipse disc, double resting, bool over) =>
		((SolidColorBrush)disc.Fill).Color = Rgb(0xFFFFFF, (byte)Math.Round(255 * (over ? resting + 0.07 : resting)));

	// ---- The looks ---------------------------------------------------------------------------------------------

	private abstract class Look
	{
		public abstract string Id { get; }

		public virtual bool Interactive => true;

		public Target? Hover { get; set; }

		public abstract void Build(Canvas canvas);

		public abstract void Draw(Basis b, bool over);

		// The target under a point given from the gizmo's centre; null over nothing that turns the view.
		public abstract Target? Pick(Point p);
	}

	// Blender: a ball per axis end, the positive ones joined to the centre and lettered; the negative ones paler,
	// lettered under the pointer.
	private sealed class CirclesLook : Look
	{
		private const double Reach = 42, Big = 9, Small = 7;

		private readonly Ellipse _disc = Disc(56);

		private readonly Ellipse[] _balls = new Ellipse[6];

		private readonly Line[] _lines = new Line[3];

		private readonly TextBlock[] _labels = new TextBlock[6];

		private readonly Point[] _at = new Point[6];

		private readonly float[] _depth = new float[6];

		public override string Id => "circles";

		private static Vector3 Side(int i) => Axes[i % 3] * (i < 3 ? 1 : -1);

		public override void Build(Canvas canvas)
		{
			Put(_disc, new Point(), 112, 112);
			Canvas.SetZIndex(_disc, -1);
			canvas.Children.Add(_disc);
			for (int i = 0; i < 6; i++)
			{
				Color c = AxisColours[i % 3];
				bool positive = i < 3;
				double r = positive ? Big : Small;
				_balls[i] = new Ellipse
				{
					Width = r * 2,
					Height = r * 2,
					Fill = Brush(positive ? c : Alpha(c, 0.35)),
					Stroke = Brush(c),
					StrokeThickness = 1.5,
					IsHitTestVisible = false,
				};
				_labels[i] = Label(positive ? 11 : 9, Rgb(0x111111));
				_labels[i].Text = (positive ? "" : "-") + "XYZ"[i % 3];
				canvas.Children.Add(_balls[i]);
				canvas.Children.Add(_labels[i]);
				if (positive)
				{
					_lines[i] = new Line { Stroke = Brush(c), StrokeThickness = 2.5, IsHitTestVisible = false, X1 = Size / 2, Y1 = Size / 2 };
					canvas.Children.Add(_lines[i]);
				}
			}
		}

		public override void Draw(Basis b, bool over)
		{
			ShowDisc(_disc, 0.07, over);
			for (int i = 0; i < 6; i++)
			{
				bool positive = i < 3, hover = Hover != null && Hover.Side == Side(i);
				_at[i] = b.At(Side(i), Reach);
				_depth[i] = b.Depth(Side(i));
				double r = positive ? Big : Small;
				Put(_balls[i], _at[i], r * 2, r * 2);
				int z = Z(_depth[i]);
				Canvas.SetZIndex(_balls[i], z);
				_balls[i].Stroke = Brush(hover ? Rgb(0xFFFFFF) : AxisColours[i % 3]);
				_balls[i].StrokeThickness = hover ? 2 : 1.5;
				Put(_labels[i], Add(_at[i], 0, 1), 30, 16);
				Canvas.SetZIndex(_labels[i], z + 1);
				_labels[i].Visibility = positive || hover ? Visibility.Visible : Visibility.Collapsed;
				if (positive)
				{
					_lines[i].X2 = Size / 2 + _at[i].X;
					_lines[i].Y2 = Size / 2 + _at[i].Y;
					Canvas.SetZIndex(_lines[i], z - 1);
				}
			}
		}

		public override Target? Pick(Point p)
		{
			foreach (int i in Enumerable.Range(0, 6).OrderBy(i => _depth[i]))
			{
				if (Distance(p, _at[i]) <= (i < 3 ? Big : Small) + 2)
				{
					return new Target(Side(i));
				}
			}
			return null;
		}
	}

	// A view cube over a compass ring. Each visible face is cut in nine cells: the middle looks from the face, a
	// border cell from the edge, a corner cell from the corner. The ring turns the heading.
	private sealed class CubeLook : Look
	{
		private const double Half = 26, Ring = 1.6, Letters = 1.95, Border = 0.62;

		private static readonly Vector3 Light = Vector3.Normalize(new Vector3(-0.35f, -0.55f, 0.76f));

		private readonly Ellipse _disc = Disc(58);

		private readonly Polygon[] _cells = new Polygon[54];

		private readonly Point[][] _cellPoints = new Point[54][];

		private readonly Vector3[] _cellSide = new Vector3[54];

		private readonly bool[] _visible = new bool[6];

		private readonly Polygon[] _outlines = new Polygon[6];

		private readonly TextBlock[] _faceLabels = new TextBlock[6];

		private readonly Polyline _back = new(), _front = new();

		private readonly TextBlock[] _compass = new TextBlock[4];

		private readonly List<Point> _ring = new();

		public override string Id => "cube";

		// Face f: normal Axes[f % 3] * (f < 3 ? 1 : -1); its two tangent axes are the other two.
		private static Vector3 Normal(int f) => Axes[f % 3] * (f < 3 ? 1 : -1);

		private static (Vector3 U, Vector3 V) Tangents(int f) => (Axes[(f + 1) % 3], Axes[(f + 2) % 3]);

		public override void Build(Canvas canvas)
		{
			Put(_disc, new Point(), 116, 116);
			Canvas.SetZIndex(_disc, -1);
			canvas.Children.Add(_disc);
			foreach (Polyline arc in new[] { _back, _front })
			{
				arc.Stroke = Brush(Rgb(0x8A8A8A));
				arc.StrokeThickness = 2;
				arc.IsHitTestVisible = false;
				canvas.Children.Add(arc);
			}
			Canvas.SetZIndex(_back, 100);
			Canvas.SetZIndex(_front, 900);
			string[] letters = { L.T("N"), L.T("E"), L.T("S"), L.T("W") };
			for (int i = 0; i < 4; i++)
			{
				_compass[i] = Label(10, Rgb(0xCFCFCF), bold: false);
				_compass[i].Text = letters[i];
				canvas.Children.Add(_compass[i]);
			}
			string[] names = { L.T("East"), L.T("North"), L.T("Top"), L.T("West"), L.T("South"), L.T("Bottom") };
			for (int f = 0; f < 6; f++)
			{
				for (int c = 0; c < 9; c++)
				{
					_cells[f * 9 + c] = new Polygon { StrokeThickness = 0.6, IsHitTestVisible = false };
					Canvas.SetZIndex(_cells[f * 9 + c], 500);
					canvas.Children.Add(_cells[f * 9 + c]);
				}
				_outlines[f] = new Polygon { Stroke = Brush(Rgb(0x59606A)), StrokeThickness = 1, IsHitTestVisible = false };
				Canvas.SetZIndex(_outlines[f], 501);
				canvas.Children.Add(_outlines[f]);
				_faceLabels[f] = Label(9, Rgb(0x222222));
				_faceLabels[f].Width = 52;
				_faceLabels[f].Text = names[f].ToUpper(System.Globalization.CultureInfo.CurrentCulture);
				Canvas.SetZIndex(_faceLabels[f], 502);
				canvas.Children.Add(_faceLabels[f]);
			}
		}

		private static Color Shade(Vector3 normal)
		{
			double t = 0.5 + 0.5 * Vector3.Dot(normal, Light);
			Color dark = Rgb(0x6E7682), light = Rgb(0xD6DCE4);
			return Color.FromArgb(255, (byte)(dark.R + (light.R - dark.R) * t), (byte)(dark.G + (light.G - dark.G) * t), (byte)(dark.B + (light.B - dark.B) * t));
		}

		public override void Draw(Basis b, bool over)
		{
			ShowDisc(_disc, 0, over);
			double[] cuts = { -1, -Border, Border, 1 };
			for (int f = 0; f < 6; f++)
			{
				Vector3 n = Normal(f);
				(Vector3 u, Vector3 v) = Tangents(f);
				float facing = b.Depth(n);
				_visible[f] = facing < -0.02f;
				Visibility shown = _visible[f] ? Visibility.Visible : Visibility.Collapsed;
				Color ground = Shade(n);
				for (int i = 0; i < 3; i++)
				{
					for (int j = 0; j < 3; j++)
					{
						int k = f * 9 + i * 3 + j;
						Polygon cell = _cells[k];
						cell.Visibility = shown;
						_cellSide[k] = Vector3.Normalize(n + u * (i - 1) + v * (j - 1));
						if (!_visible[f])
						{
							continue;
						}
						Point[] corners =
						{
							b.At(n + u * (float)cuts[i] + v * (float)cuts[j], Half),
							b.At(n + u * (float)cuts[i + 1] + v * (float)cuts[j], Half),
							b.At(n + u * (float)cuts[i + 1] + v * (float)cuts[j + 1], Half),
							b.At(n + u * (float)cuts[i] + v * (float)cuts[j + 1], Half),
						};
						_cellPoints[k] = corners;
						cell.Points = Points(corners);
						Color fill = Hover != null && !Hover.Ring && Hover.Side == _cellSide[k] ? Rgb(0x3E86E5) : ground;
						cell.Fill = Brush(fill);
						cell.Stroke = Brush(fill);
					}
				}
				_outlines[f].Visibility = shown;
				_faceLabels[f].Visibility = shown;
				if (_visible[f])
				{
					_outlines[f].Points = Points(new[] { b.At(n - u - v, Half), b.At(n + u - v, Half), b.At(n + u + v, Half), b.At(n - u + v, Half) });
					Put(_faceLabels[f], Add(b.At(n, Half), 0, 1), 52, 16);
					_faceLabels[f].Opacity = Math.Clamp((-facing - 0.35) / 0.3, 0, 1);
				}
			}
			// The ring under the cube, its far half behind the cube and its near half in front.
			_ring.Clear();
			var back = new List<Point>();
			var front = new List<Point>();
			const int steps = 64;
			var depths = new float[steps];
			for (int s = 0; s < steps; s++)
			{
				double a = s * 2 * Math.PI / steps;
				var p = new Vector3((float)(Math.Cos(a) * Ring), (float)(Math.Sin(a) * Ring), -1f);
				_ring.Add(b.At(p, Half));
				depths[s] = b.Depth(p with { Z = 0 });
			}
			// The near arc runs from its first point to the first far point, the far arc from there back to the start.
			int first = Enumerable.Range(0, steps).FirstOrDefault(s => depths[s] <= 0 && depths[(s + steps - 1) % steps] > 0);
			int at = first;
			do
			{
				front.Add(_ring[at]);
				at = (at + 1) % steps;
			}
			while (at != first && depths[at] <= 0);
			front.Add(_ring[at]);
			if (at != first)
			{
				do
				{
					back.Add(_ring[at]);
					at = (at + 1) % steps;
				}
				while (at != first);
				back.Add(_ring[first]);
			}
			_front.Points = Points(front);
			_back.Points = Points(back);
			bool ringHover = Hover is { Ring: true };
			_front.Stroke = _back.Stroke = Brush(ringHover ? Rgb(0xCFD6DF) : Rgb(0x8A8A8A));
			Vector3[] dirs = { Vector3.UnitY, Vector3.UnitX, -Vector3.UnitY, -Vector3.UnitX };
			for (int i = 0; i < 4; i++)
			{
				Vector3 p = dirs[i] * (float)Letters - Vector3.UnitZ;
				Put(_compass[i], Add(b.At(p, Half), 0, 1), 30, 16);
				Canvas.SetZIndex(_compass[i], b.Depth(dirs[i]) > 0 ? 150 : 950);
			}
		}

		public override Target? Pick(Point p)
		{
			for (int k = 0; k < 54; k++)
			{
				if (_visible[k / 9] && _cellPoints[k] != null && Inside(_cellPoints[k], p))
				{
					return new Target(_cellSide[k]);
				}
			}
			for (int s = 0; s < _ring.Count; s++)
			{
				if (SegmentDistance(p, _ring[s], _ring[(s + 1) % _ring.Count]) < 6)
				{
					return new Target(Vector3.Zero, Ring: true);
				}
			}
			return null;
		}
	}

	// Unreal's axis indicator: the three positive axes, lettered; it only shows.
	private sealed class AxesLook : Look
	{
		private const double Reach = 34;

		private readonly Line[] _lines = new Line[3];

		private readonly TextBlock[] _labels = new TextBlock[3];

		public override string Id => "axes";

		public override bool Interactive => false;

		public override void Build(Canvas canvas)
		{
			for (int i = 0; i < 3; i++)
			{
				_lines[i] = new Line { Stroke = Brush(AxisColours[i]), StrokeThickness = 3, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, X1 = Size / 2, Y1 = Size / 2 };
				_labels[i] = Label(12, AxisColours[i]);
				_labels[i].Text = "XYZ"[i].ToString();
				canvas.Children.Add(_lines[i]);
				canvas.Children.Add(_labels[i]);
			}
		}

		public override void Draw(Basis b, bool over)
		{
			for (int i = 0; i < 3; i++)
			{
				Point at = b.At(Axes[i], Reach);
				_lines[i].X2 = Size / 2 + at.X;
				_lines[i].Y2 = Size / 2 + at.Y;
				Point label = b.At(Axes[i], Reach + 10);
				Put(_labels[i], Add(label, 0, 1), 30, 16);
				int z = Z(b.Depth(Axes[i]));
				Canvas.SetZIndex(_lines[i], z);
				Canvas.SetZIndex(_labels[i], z + 1);
			}
		}

		public override Target? Pick(Point p) => null;
	}

	// Unity: a cone per axis end, the positive ones coloured and lettered, the negative ones grey, round a small
	// grey cube. The cube does not switch to an orthographic view: Studio's camera has none.
	private sealed class ConesLook : Look
	{
		private const double Reach = 46, Base = 0.42, ConeRadius = 0.17;

		private readonly Ellipse _disc = Disc(58);

		private readonly Polygon[] _cones = new Polygon[6];

		private readonly Point[][] _hulls = new Point[6][];

		private readonly float[] _depth = new float[6];

		private readonly TextBlock[] _labels = new TextBlock[3];

		private readonly Polygon[] _core = new Polygon[6];

		public override string Id => "cones";

		private static Vector3 Side(int i) => Axes[i % 3] * (i < 3 ? 1 : -1);

		public override void Build(Canvas canvas)
		{
			Put(_disc, new Point(), 116, 116);
			Canvas.SetZIndex(_disc, -1);
			canvas.Children.Add(_disc);
			for (int i = 0; i < 6; i++)
			{
				_cones[i] = new Polygon { Fill = Brush(i < 3 ? AxisColours[i] : Rgb(0x9A9A9A)), Stroke = Brush(Rgb(0x111111, 102)), StrokeThickness = 1, IsHitTestVisible = false };
				canvas.Children.Add(_cones[i]);
				_core[i] = new Polygon { Stroke = Brush(Rgb(0x59606A)), StrokeThickness = 0.8, IsHitTestVisible = false };
				Canvas.SetZIndex(_core[i], Z(0));
				canvas.Children.Add(_core[i]);
			}
			for (int i = 0; i < 3; i++)
			{
				_labels[i] = Label(11, Rgb(0xDDDDDD), bold: false);
				_labels[i].Text = "xyz"[i].ToString();
				canvas.Children.Add(_labels[i]);
			}
		}

		public override void Draw(Basis b, bool over)
		{
			ShowDisc(_disc, 0, over);
			for (int i = 0; i < 6; i++)
			{
				Vector3 axis = Side(i);
				Vector3 u = Axes[(i + 1) % 3], v = Axes[(i + 2) % 3];
				var outline = new List<Point> { b.At(axis, Reach) };
				for (int s = 0; s < 16; s++)
				{
					double a = s * Math.PI / 8;
					outline.Add(b.At(axis * (float)Base + (u * (float)Math.Cos(a) + v * (float)Math.Sin(a)) * (float)ConeRadius, Reach));
				}
				_hulls[i] = Hull(outline);
				_cones[i].Points = Points(_hulls[i]);
				_depth[i] = b.Depth(axis);
				Canvas.SetZIndex(_cones[i], Z(_depth[i]));
				bool hover = Hover != null && Hover.Side == axis;
				_cones[i].Stroke = Brush(hover ? Rgb(0xFFFFFF) : Rgb(0x111111, 102));
				_cones[i].StrokeThickness = hover ? 1.8 : 1;
				if (i < 3)
				{
					Point tip = b.At(axis, Reach);
					double l = Math.Sqrt(tip.X * tip.X + tip.Y * tip.Y);
					_labels[i].Visibility = l > 10 ? Visibility.Visible : Visibility.Collapsed;
					if (l > 10)
					{
						Put(_labels[i], Add(tip, tip.X / l * 11, tip.Y / l * 11 + 1), 30, 16);
					}
					Canvas.SetZIndex(_labels[i], Z(_depth[i], 1));
				}
				// The small cube in the middle, face by face.
				Vector3 n = axis, cu = u * (float)ConeRadius * 0.8f, cv = v * (float)ConeRadius * 0.8f, cn = n * (float)ConeRadius * 0.8f;
				bool seen = b.Depth(n) < -0.02f;
				_core[i].Visibility = seen ? Visibility.Visible : Visibility.Collapsed;
				if (seen)
				{
					_core[i].Points = Points(new[] { b.At(cn - cu - cv, Reach), b.At(cn + cu - cv, Reach), b.At(cn + cu + cv, Reach), b.At(cn - cu + cv, Reach) });
					_core[i].Fill = Brush(i == 2 ? Rgb(0xD8D8D8) : i == 5 ? Rgb(0x8A8A8A) : i < 3 ? Rgb(0xB8B8B8) : Rgb(0xA4A4A4));
				}
			}
		}

		public override Target? Pick(Point p)
		{
			foreach (int i in Enumerable.Range(0, 6).OrderBy(i => _depth[i]))
			{
				if (_hulls[i] != null && Inside(_hulls[i], p))
				{
					return new Target(Side(i));
				}
			}
			return null;
		}

		// Andrew's monotone chain: the outline of a cone seen from anywhere is the hull of its tip and its base.
		private static Point[] Hull(List<Point> points)
		{
			var p = points.OrderBy(q => q.X).ThenBy(q => q.Y).ToList();
			var hull = new List<Point>();
			for (int pass = 0; pass < 2; pass++)
			{
				int start = hull.Count;
				foreach (Point q in p)
				{
					while (hull.Count >= start + 2 && Cross(hull[^2], hull[^1], q) <= 0)
					{
						hull.RemoveAt(hull.Count - 1);
					}
					hull.Add(q);
				}
				hull.RemoveAt(hull.Count - 1);
				p.Reverse();
			}
			return hull.ToArray();
		}

		private static double Cross(Point o, Point a, Point b) => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);
	}
}

public static partial class RenderMenu
{
	// A gizmo that cannot be built leaves the 3D view as it was.
	private static void AttachViewGizmo()
	{
		try
		{
			ViewGizmo.Attach(_studio!);
		}
		catch (Exception ex)
		{
			StudioLog.Error("gizmo", "view gizmo not built", ex);
		}
	}
}
