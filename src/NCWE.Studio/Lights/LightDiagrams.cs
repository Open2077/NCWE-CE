// SPDX-License-Identifier: GPL-3.0-only
// The live diagrams of the light settings.
// - The shape at scale with its handles: a point or sphere from above (radius, and the source radius in an inset), a
//   spot from the side (outer and inner cone, radius at the tip), a capsule from above (radius, length, tube radius).
// - The falloff curve: the light's share at each distance up to its radius, the other falloff dashed.
// - The temperature strip: 1,000 to 12,000 K on a log scale, its tick draggable, and the result with the colour filter.
// A handle drag reports each step (a draft) and the release (one write); the diagram keeps its scale during a drag and
// rescales after. Keyboard: Tab focuses a diagram, the arrows move its first handle (Shift ×10), the rows are the
// other keyboard path. WinUI shapes on a Canvas: Win2D does not ship with Studio.
using System;
using System.Collections.Generic;
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Path = Microsoft.UI.Xaml.Shapes.Path;
using Windows.Foundation;
using Windows.UI;
using NCWE.Core;
using NCWE.Render;

namespace NCWE.Studio;

// The values a diagram draws.
internal sealed record LightShape(string Type, string AreaShape, double Radius, double Outer, double Inner, double Source, double Length, string Attenuation,
	double Temperature, string Filter, bool Editable);

// A drag step from a diagram: the field, its new value, and whether it is the release.
internal delegate void DiagramEdit(string key, double value, bool final);

internal abstract class Diagram
{
	public readonly ContentControl Host;

	protected readonly Canvas Canvas = new();

	protected readonly DiagramEdit Edit;

	protected LightShape? Shape;

	private Handle? _active;

	protected Diagram(DiagramEdit edit, string name)
	{
		Edit = edit;
		Canvas.Background = LightUi.DiagramGround;
		Host = new ContentControl
		{
			Content = new Border { Child = Canvas, CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1), BorderBrush = LightUi.Brush("HairlineBrush") },
			IsTabStop = true, UseSystemFocusVisuals = true, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
		};
		AutomationProperties.SetName(Host, name);
		Canvas.SizeChanged += (_, _) => Redraw();
		Host.KeyDown += OnKey;
		Canvas.PointerMoved += (_, e) =>
		{
			if (_active != null)
			{
				Point p = LightUi.PositionIn(e, Canvas);
				Step(_active, new Vector2((float)p.X, (float)p.Y), final: false);
				e.Handled = true;
			}
		};
		Canvas.PointerReleased += (_, e) => Release(e);
		Canvas.PointerCaptureLost += (_, e) => Release(e);
	}

	private void Release(PointerRoutedEventArgs e)
	{
		if (_active == null)
		{
			return;
		}
		Handle h = _active;
		_active = null;
		h.Dot.Fill = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255));
		Point p = LightUi.PositionIn(e, Canvas);
		Step(h, new Vector2((float)p.X, (float)p.Y), final: true);
		Canvas.ReleasePointerCaptures();
		Redraw();
	}

	public void Show(LightShape shape)
	{
		if (_active != null)
		{
			return;
		}
		Shape = shape;
		Redraw();
	}

	// A value from a row or a 3D handle during its drag: drawn at the diagram's current scale.
	public void Follow(LightShape shape)
	{
		Shape = shape;
		if (_active == null)
		{
			Redraw();
		}
	}

	protected double W => Math.Max(Canvas.ActualWidth, 40);

	protected double H => Math.Max(Canvas.ActualHeight, 40);

	protected abstract void Redraw();

	// A handle's drag to its field's value, from the pointer position in the canvas.
	protected abstract double ValueAt(Handle h, Vector2 p);

	// Arrow keys move the first handle by one unit of its field (Shift ×10).
	protected abstract (string Key, double Step)? KeyHandle { get; }

	private void Step(Handle h, Vector2 p, bool final)
	{
		double v = ValueAt(h, p);
		if (double.IsFinite(v))
		{
			Edit(h.Key, v, final);
		}
	}

	private void OnKey(object sender, KeyRoutedEventArgs e)
	{
		if (Shape is not { Editable: true } || KeyHandle is not { } k)
		{
			return;
		}
		int dir = e.Key switch
		{
			Windows.System.VirtualKey.Right or Windows.System.VirtualKey.Up => 1,
			Windows.System.VirtualKey.Left or Windows.System.VirtualKey.Down => -1,
			_ => 0,
		};
		if (dir == 0)
		{
			return;
		}
		double now = k.Key switch { "radius" => Shape.Radius, "outerAngle" => Shape.Outer, "temperature" => Shape.Temperature, _ => 0 };
		double step = k.Step * (LightUi.KeyDown(Windows.System.VirtualKey.Shift) ? 10 : 1);
		Edit(k.Key, now + dir * step, true);
		e.Handled = true;
	}

	// ---- drawing ----

	protected void Clear() => Canvas.Children.Clear();

	protected Line Line(double x1, double y1, double x2, double y2, Brush stroke, double thickness = 1, bool dashed = false)
	{
		var l = new Line { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, Stroke = stroke, StrokeThickness = thickness };
		if (dashed)
		{
			l.StrokeDashArray = new DoubleCollection { 3, 3 };
		}
		Canvas.Children.Add(l);
		return l;
	}

	protected Ellipse Circle(double cx, double cy, double r, Brush? stroke, Brush? fill = null, bool dashed = false, double thickness = 1)
	{
		var e = new Ellipse { Width = 2 * r, Height = 2 * r, Stroke = stroke, Fill = fill, StrokeThickness = thickness };
		if (dashed)
		{
			e.StrokeDashArray = new DoubleCollection { 3, 3 };
		}
		Canvas.SetLeft(e, cx - r);
		Canvas.SetTop(e, cy - r);
		Canvas.Children.Add(e);
		return e;
	}

	protected TextBlock Text(string text, double x, double y, Brush? brush = null, double size = 11, bool right = false)
	{
		var t = new TextBlock { Text = text, FontSize = size, Foreground = brush ?? LightUi.Brush("TextSecondaryBrush") };
		t.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
		Canvas.SetLeft(t, right ? x - t.DesiredSize.Width : x);
		Canvas.SetTop(t, y);
		Canvas.Children.Add(t);
		return t;
	}

	protected Path PathOf(IReadOnlyList<Point> points, Brush? stroke, double thickness = 1.5, bool dashed = false, Brush? fill = null, bool closed = false)
	{
		var fig = new PathFigure { StartPoint = points[0], IsClosed = closed, IsFilled = fill != null };
		for (int i = 1; i < points.Count; i++)
		{
			fig.Segments.Add(new LineSegment { Point = points[i] });
		}
		var geo = new PathGeometry();
		geo.Figures.Add(fig);
		var p = new Path { Data = geo, Stroke = stroke, StrokeThickness = thickness, Fill = fill };
		if (dashed)
		{
			p.StrokeDashArray = new DoubleCollection { 4, 3 };
		}
		Canvas.Children.Add(p);
		return p;
	}

	// A handle: white core 5.5 epx over a dark halo; grows on hover, accent while dragged.
	protected Handle AddHandle(string key, double x, double y, string tip)
	{
		var halo = Circle(x, y, 7.5, null, new SolidColorBrush(Color.FromArgb(160, 0, 0, 0)));
		var dot = Circle(x, y, 5.5, new SolidColorBrush(Color.FromArgb(255, 0x12, 0x13, 0x15)), new SolidColorBrush(Color.FromArgb(255, 255, 255, 255)));
		var h = new Handle(key, dot, new Vector2((float)x, (float)y));
		if (Shape?.Editable != true)
		{
			dot.Opacity = 0;
			halo.Opacity = 0;
			return h;
		}
		ToolTipService.SetToolTip(dot, tip);
		dot.PointerEntered += (_, _) => { if (_active == null) { dot.Width = dot.Height = 14; Canvas.SetLeft(dot, x - 7); Canvas.SetTop(dot, y - 7); } };
		dot.PointerExited += (_, _) => { if (_active == null) { dot.Width = dot.Height = 11; Canvas.SetLeft(dot, x - 5.5); Canvas.SetTop(dot, y - 5.5); } };
		dot.PointerPressed += (_, e) =>
		{
			_active = h;
			dot.Fill = LightUi.Drag;
			Canvas.CapturePointer(e.Pointer);
			Host.Focus(FocusState.Pointer);
			e.Handled = true;
		};
		return h;
	}

	protected sealed record Handle(string Key, Ellipse Dot, Vector2 At);

	// A round length for the scale bar, about a quarter of the span.
	protected static double NiceLength(double span)
	{
		double raw = Math.Max(span / 4, 0.01);
		double p = Math.Pow(10, Math.Floor(Math.Log10(raw)));
		double m = raw / p;
		return (m >= 5 ? 5 : m >= 2 ? 2 : 1) * p;
	}

	protected static string Metres(double m) => m >= 1 ? m.ToString("0.#", L.Culture) + " m" : (m * 100).ToString("0.#", L.Culture) + " cm";

	protected void ScaleBar(double pxPerM, double span)
	{
		double len = NiceLength(span);
		double px = len * pxPerM;
		double y = H - 10;
		Line(8, y, 8 + px, y, LightUi.Brush("TextSecondaryBrush"));
		Line(8, y - 3, 8, y + 3, LightUi.Brush("TextSecondaryBrush"));
		Line(8 + px, y - 3, 8 + px, y + 3, LightUi.Brush("TextSecondaryBrush"));
		Text(Metres(len), 12 + px, y - 8);
	}
}

// The shape at scale.
internal sealed class ShapeDiagram : Diagram
{
	private double _pxPerM = 1, _insetPxPerM = 1;

	private Vector2 _centre, _insetCentre;

	public ShapeDiagram(DiagramEdit edit) : base(edit, L.T("Shape of the light, at scale")) { }

	protected override (string Key, double Step)? KeyHandle => Shape?.Type == "LT_Spot" ? ("outerAngle", 1) : ("radius", 0.1);

	protected override void Redraw()
	{
		Clear();
		if (Shape is not { } s)
		{
			return;
		}
		Brush line = LightUi.Brush("TextPrimaryBrush");
		Brush radius = LightUi.Changed;
		Brush warm = new SolidColorBrush(Color.FromArgb(70, 0xE0, 0x9A, 0x50));
		bool small = W < 200;
		if (s.Type == "LT_Spot")
		{
			// From the side: the apex at the top, the cone down to the radius.
			_centre = new Vector2((float)(W / 2), 12);
			_pxPerM = (H - 34) / Math.Max(s.Radius, 0.01);
			double len = s.Radius * _pxPerM;
			double ho = Math.Clamp(s.Outer, 1, 179) / 2 * Math.PI / 180, hi = Math.Clamp(s.Inner, 0, 179) / 2 * Math.PI / 180;
			// Wider than the canvas: the cone's half width is capped and the sides shorten.
			double reach = Math.Min(len, (W / 2 - 8) / Math.Max(Math.Sin(ho), 0.01));
			Point apex = new(_centre.X, _centre.Y);
			Point ol = new(apex.X - Math.Sin(ho) * reach, apex.Y + Math.Cos(ho) * reach), or = new(apex.X + Math.Sin(ho) * reach, apex.Y + Math.Cos(ho) * reach);
			Point il = new(apex.X - Math.Sin(hi) * reach * 0.82, apex.Y + Math.Cos(hi) * reach * 0.82), ir = new(apex.X + Math.Sin(hi) * reach * 0.82, apex.Y + Math.Cos(hi) * reach * 0.82);
			PathOf(new[] { apex, ol, or }, line, 1.2, fill: warm, closed: true);
			Line(apex.X, apex.Y, il.X, il.Y, line, 1, dashed: true);
			Line(apex.X, apex.Y, ir.X, ir.Y, line, 1, dashed: true);
			Line(apex.X, apex.Y, apex.X, apex.Y + len, radius, 1, dashed: true);
			Text(s.Outer.ToString("0", L.Culture) + "°", or.X - 2, or.Y - 18, right: true);
			if (!small)
			{
				Text(s.Inner.ToString("0", L.Culture) + "°", apex.X - 4, apex.Y + reach * 0.6, right: true);
			}
			ScaleBar(_pxPerM, s.Radius);
			AddHandle("outerAngle", or.X, or.Y, L.T("Outer angle: drag, Shift fine"));
			AddHandle("innerAngle", ir.X, ir.Y, L.T("Inner angle"));
			AddHandle("radius", apex.X, apex.Y + len, L.T("Radius at the tip"));
			return;
		}
		bool capsule = s.Type == "LT_Area" && s.AreaShape == "ALS_Capsule";
		double half = capsule ? s.Length / 2 : 0;
		_centre = new Vector2((float)(W / 2), (float)(H / 2 - 4));
		_pxPerM = (Math.Min(W - 16, H - 24) / 2) / Math.Max(s.Radius + half, 0.01);
		double r = s.Radius * _pxPerM;
		if (capsule)
		{
			// The reach around the tube: a stadium of the radius around the capsule's axis.
			double hp = half * _pxPerM;
			PathOf(Stadium(_centre, hp, r), radius, 1.2, dashed: true, fill: warm, closed: true);
			Line(_centre.X - hp, _centre.Y, _centre.X + hp, _centre.Y, new SolidColorBrush(Color.FromArgb(255, 0xF0, 0xA0, 0x50)), 2);
			ScaleBar(_pxPerM, s.Radius + half);
			AddHandle("radius", _centre.X + hp + r, _centre.Y, L.T("Radius: drag, Shift fine"));
			// The tube in its own inset, at its own scale: its length and radius would overlap at the reach's scale.
			double tw = Math.Min(96, W * 0.5), th = 46;
			double tx = W - tw - 4, ty = H - th - 4;
			var tube = new Rectangle { Width = tw, Height = th, Fill = LightUi.InsetGround, Stroke = LightUi.Brush("HairlineBrush"), RadiusX = 3, RadiusY = 3 };
			Microsoft.UI.Xaml.Controls.Canvas.SetLeft(tube, tx);
			Microsoft.UI.Xaml.Controls.Canvas.SetTop(tube, ty);
			Canvas.Children.Add(tube);
			_insetCentre = new Vector2((float)(tx + tw / 2), (float)(ty + th / 2 - 5));
			_insetPxPerM = Math.Min((tw - 24) / Math.Max(s.Length + 2 * s.Source, 0.01), 10 / Math.Max(s.Source, 0.005));
			double thp = s.Length / 2 * _insetPxPerM, tr = Math.Max(s.Source * _insetPxPerM, 1.5);
			PathOf(Stadium(_insetCentre, thp, tr), null, 0, fill: new SolidColorBrush(Color.FromArgb(255, 0xF0, 0xA0, 0x50)), closed: true);
			Text(L.F("Length {0}", Metres(s.Length)), tx + 3, ty + th - 15, size: 10);
			AddHandle("capsuleLength", _insetCentre.X + thp, _insetCentre.Y, L.T("Capsule length"));
			AddHandle("sourceRadius", _insetCentre.X, _insetCentre.Y - tr, L.T("Tube radius (source radius)"));
			return;
		}
		Circle(_centre.X, _centre.Y, r, radius, warm, dashed: true, thickness: 1.2);
		Circle(_centre.X, _centre.Y, 2.5, null, new SolidColorBrush(Color.FromArgb(255, 0xF0, 0xA0, 0x50)));
		if (!small)
		{
			Text(L.F("Radius {0}", Metres(s.Radius)), _centre.X - 18, _centre.Y - 18, LightUi.Brush("TextPrimaryBrush"));
		}
		ScaleBar(_pxPerM, s.Radius);
		AddHandle("radius", _centre.X + r, _centre.Y, L.T("Radius: drag, Shift fine"));
		// The source radius in its own inset, at its own scale (a few centimetres would not show at the radius' scale).
		double iw = Math.Min(78, W * 0.4), ih = 46;
		double ix = W - iw - 4, iy = H - ih - 4;
		var inset = new Rectangle { Width = iw, Height = ih, Fill = LightUi.InsetGround, Stroke = LightUi.Brush("HairlineBrush"), RadiusX = 3, RadiusY = 3 };
		Microsoft.UI.Xaml.Controls.Canvas.SetLeft(inset, ix);
		Microsoft.UI.Xaml.Controls.Canvas.SetTop(inset, iy);
		Canvas.Children.Add(inset);
		_insetCentre = new Vector2((float)(ix + iw / 2 - 6), (float)(iy + ih / 2 - 5));
		_insetPxPerM = 12 / Math.Max(s.Source, 0.005);
		double sr = s.Source * _insetPxPerM;
		Circle(_insetCentre.X, _insetCentre.Y, sr, null, new SolidColorBrush(Color.FromArgb(255, 0xF0, 0xA0, 0x50)));
		Text(L.F("source ⌀ {0}", Metres(2 * s.Source)), ix + 3, iy + ih - 15, size: 10);
		AddHandle("sourceRadius", _insetCentre.X + sr, _insetCentre.Y, L.T("Source radius"));
	}

	private static Point[] Stadium(Vector2 c, double half, double r)
	{
		var pts = new List<Point>();
		for (int i = 0; i <= 16; i++)
		{
			double a = -Math.PI / 2 + Math.PI * i / 16;
			pts.Add(new Point(c.X + half + Math.Cos(a) * r, c.Y + Math.Sin(a) * r));
		}
		for (int i = 0; i <= 16; i++)
		{
			double a = Math.PI / 2 + Math.PI * i / 16;
			pts.Add(new Point(c.X - half + Math.Cos(a) * r, c.Y + Math.Sin(a) * r));
		}
		return pts.ToArray();
	}

	protected override double ValueAt(Handle h, Vector2 p)
	{
		LightShape s = Shape!;
		switch (h.Key)
		{
			case "radius" when s.Type == "LT_Spot":
				return Math.Clamp((p.Y - _centre.Y) / _pxPerM, 0.05, 1000);
			case "radius":
				double half = s.Type == "LT_Area" && s.AreaShape == "ALS_Capsule" ? s.Length / 2 : 0;
				return Math.Clamp((p.X - _centre.X) / _pxPerM - half, 0.05, 1000);
			case "outerAngle":
			case "innerAngle":
				double a = Math.Atan2(Math.Abs(p.X - _centre.X), Math.Max(p.Y - _centre.Y, 0.001)) * 2 * 180 / Math.PI;
				return h.Key == "innerAngle" ? Math.Round(Math.Clamp(a, 0, s.Outer)) : Math.Round(Math.Clamp(a, Math.Max(1, s.Inner), 179));
			case "capsuleLength":
				return Math.Clamp(2 * (p.X - _insetCentre.X) / _insetPxPerM, 0, 200);
			case "sourceRadius" when s.Type == "LT_Area" && s.AreaShape == "ALS_Capsule":
				return Math.Clamp((_insetCentre.Y - p.Y) / _insetPxPerM, 0.01, 10);
			case "sourceRadius":
				return Math.Clamp(Vector2.Distance(p, _insetCentre) / _insetPxPerM, 0.01, 10);
		}
		return double.NaN;
	}
}

// The falloff: the light's share at each distance, relative to its value at 1 m, up to 300 %. The selected falloff in
// orange, the other dashed. The inverse square takes a smooth window to zero at the radius (inferred: the game's own
// window is not documented; the curve shows the trend).
internal sealed class FalloffDiagram : Diagram
{
	private double _x0, _x1;

	public FalloffDiagram(DiagramEdit edit) : base(edit, L.T("Falloff curve")) { }

	protected override (string Key, double Step)? KeyHandle => ("radius", 0.1);

	public static double Share(double d, double radius, bool linear)
	{
		double t = Math.Clamp(d / Math.Max(radius, 0.01), 0, 1);
		if (linear)
		{
			return Math.Min(3, 1 - t);
		}
		double window = Math.Pow(Math.Max(0, 1 - Math.Pow(t, 4)), 2);
		return Math.Min(3, window / Math.Max(d * d, 1d / 3));
	}

	protected override void Redraw()
	{
		Clear();
		if (Shape is not { } s)
		{
			return;
		}
		_x0 = 30;
		_x1 = W - 10;
		double top = 10, bottom = H - 22;
		Brush axis = LightUi.Brush("StrongHairlineBrush");
		Line(_x0, top, _x0, bottom, axis);
		Line(_x0, bottom, _x1, bottom, axis);
		double y100 = bottom - (bottom - top) / 3;
		Line(_x0, y100, _x1, y100, axis, dashed: true);
		Text("300%", _x0 - 3, top - 6, size: 10, right: true);
		Text("100%", _x0 - 3, y100 - 7, size: 10, right: true);
		Text("0", _x0, bottom + 3, size: 10);
		Text(L.F("Radius {0}", Metres(s.Radius)), _x1, bottom + 3, size: 10, right: true);
		bool linear = s.Attenuation == "LA_Linear";
		foreach (bool curveLinear in new[] { !linear, linear })
		{
			var pts = new List<Point>();
			for (int i = 0; i <= 48; i++)
			{
				double d = s.Radius * i / 48;
				pts.Add(new Point(_x0 + (_x1 - _x0) * i / 48, bottom - (bottom - top) * Share(d, s.Radius, curveLinear) / 3));
			}
			bool selected = curveLinear == linear;
			PathOf(pts, selected ? new SolidColorBrush(Color.FromArgb(255, 0xF0, 0x9A, 0x40)) : LightUi.Brush("TextTertiaryBrush"), selected ? 1.6 : 1, dashed: !selected);
		}
		Text(linear ? L.T("-- Inverse square") : L.T("-- Linear"), _x1, top - 4, size: 10, right: true);
		AddHandle("radius", _x1, bottom, L.T("Radius: drag, Shift fine"));
	}

	protected override double ValueAt(Handle h, Vector2 p)
	{
		double frac = (p.X - _x0) / Math.Max(_x1 - _x0, 1);
		return Math.Clamp(Shape!.Radius * frac, 0.05, 1000);
	}
}

// The temperature strip: 1,000 to 12,000 K on a log scale, the tick on the light's value, and the result swatch: the
// blackbody colour times the colour filter, as the game multiplies them (LightUnits.cs B2).
internal sealed class TemperatureStrip : Diagram
{
	private const double Lo = 1000, Hi = 12000;

	private double _x0, _x1;

	public TemperatureStrip(DiagramEdit edit) : base(edit, L.T("Temperature")) { Canvas.Background = LightUi.Clear; }

	protected override (string Key, double Step)? KeyHandle => ("temperature", 50);

	private double X(double k) => _x0 + (_x1 - _x0) * Math.Log(Math.Clamp(k, Lo, Hi) / Lo) / Math.Log(Hi / Lo);

	protected override void Redraw()
	{
		Clear();
		if (Shape is not { } s)
		{
			return;
		}
		_x0 = 2;
		_x1 = W - 2;
		bool on = s.Temperature > 0;
		Text(on ? L.F("Temperature · {0} K", s.Temperature.ToString("#,0", L.Culture)) : L.T("Temperature off: the colour filter alone"), 0, 0, LightUi.Brush("TextPrimaryBrush"));
		// The result: blackbody × filter.
		Vector3 filter = LightStore.ParseHex(s.Filter) ?? Vector3.One;
		Vector3 result = (on ? Kelvin(s.Temperature) : Vector3.One) * filter;
		var swatch = new Rectangle { Width = 14, Height = 10, Fill = new SolidColorBrush(ToColor(result)), Stroke = LightUi.Brush("HairlineBrush") };
		Microsoft.UI.Xaml.Controls.Canvas.SetLeft(swatch, W - 16);
		Microsoft.UI.Xaml.Controls.Canvas.SetTop(swatch, 3);
		Canvas.Children.Add(swatch);
		Text(L.T("result"), W - 20, 0, right: true, size: 10);
		var stops = new GradientStopCollection();
		for (int i = 0; i <= 12; i++)
		{
			double k = Lo * Math.Pow(Hi / Lo, i / 12.0);
			stops.Add(new GradientStop { Color = ToColor(Kelvin(k)), Offset = i / 12.0 });
		}
		var strip = new Rectangle
		{
			Width = _x1 - _x0, Height = 8, RadiusX = 2, RadiusY = 2, Opacity = on ? 1 : 0.35,
			Fill = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0), GradientStops = stops },
		};
		Microsoft.UI.Xaml.Controls.Canvas.SetLeft(strip, _x0);
		Microsoft.UI.Xaml.Controls.Canvas.SetTop(strip, 24);
		Canvas.Children.Add(strip);
		foreach (double k in new[] { 2000d, 4000d })
		{
			Text(k.ToString("#,0", L.Culture), X(k) - 12, 34, size: 10);
		}
		Text("12,000 K".Replace(",", L.Culture.NumberFormat.NumberGroupSeparator), _x1, 34, size: 10, right: true);
		if (on)
		{
			double x = X(s.Temperature);
			PathOf(new[] { new Point(x - 5, 15), new Point(x + 5, 15), new Point(x, 22) }, LightUi.Brush("TextPrimaryBrush"), 1, fill: LightUi.Brush("TextPrimaryBrush"), closed: true);
			AddHandle("temperature", x, 28, L.T("Temperature: drag along the strip"));
		}
	}

	protected override double ValueAt(Handle h, Vector2 p)
	{
		double t = Math.Clamp((p.X - _x0) / Math.Max(_x1 - _x0, 1), 0, 1);
		return Math.Round(Lo * Math.Pow(Hi / Lo, t) / 50) * 50;
	}

	private static Color ToColor(Vector3 c) => Color.FromArgb(255, (byte)Math.Round(Math.Clamp(c.X, 0, 1) * 255), (byte)Math.Round(Math.Clamp(c.Y, 0, 1) * 255), (byte)Math.Round(Math.Clamp(c.Z, 0, 1) * 255));

	// Studio's blackbody approximation (Tanner Helland, NCWE-CE Elements.cs Kelvin), as LightUnits.cs uses it.
	public static Vector3 Kelvin(double kelvin)
	{
		double t = Math.Clamp(kelvin, 1000, 40000) / 100;
		double r = t <= 66 ? 255 : 329.698727446 * Math.Pow(t - 60, -0.1332047592);
		double g = t <= 66 ? 99.4708025861 * Math.Log(t) - 161.1195681661 : 288.1221695283 * Math.Pow(t - 60, -0.0755148492);
		double b = t >= 66 ? 255 : t <= 19 ? 0 : 138.5177312231 * Math.Log(t - 10) - 305.0447927307;
		return Vector3.Clamp(new Vector3((float)r, (float)g, (float)b) / 255f, Vector3.Zero, Vector3.One);
	}
}
