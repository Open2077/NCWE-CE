// SPDX-License-Identifier: GPL-3.0-only
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using NCWE.Core.Fx;
using Windows.Foundation;
using Windows.UI;

namespace NCWE.Studio.Vfx;

// The curve of one module value over the particle's life (or the emitter's cycle), in the manner
// of Unreal's curve editor: one line per channel (X red, Y green, Z blue; colors: their own
// gradient under the lines), keys dragged with the mouse, double-click adds a key, right-click
// or Delete removes the one under the pointer, Shift moves every channel of a key together.
public sealed partial class VfxCurveEditor : Grid
{
    private readonly Canvas _canvas = new() { Background = new SolidColorBrush(Colors.Transparent) };
    private VfxValue? _value;
    private int _channels = 1;
    private bool _color;
    private float _min, _max;
    private int _dragKey = -1, _dragChannel = -1, _hoverKey = -1;
    private const double Margin = 34;

    // A changed copy of the value, given to the workspace (merged into one undo step while dragging).
    internal Action<VfxValue, string>? Changed { get; set; }
    public string Title { get; private set; } = "";

    public VfxCurveEditor()
    {
        Children.Add(_canvas);
        SizeChanged += (_, _) => Redraw();
        _canvas.PointerPressed += OnPressed;
        _canvas.PointerMoved += OnMoved;
        _canvas.PointerReleased += (_, e) => { _dragKey = -1; _canvas.ReleasePointerCapture(e.Pointer); };
        _canvas.DoubleTapped += OnDoubleTapped;
        _canvas.RightTapped += OnRightTapped;
        IsTabStop = true;
        KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Delete && _hoverKey >= 0) { RemoveKey(_hoverKey); e.Handled = true; } };
    }

    // value null: nothing to edit (the panel says how to pick one).
    internal void Show(VfxValue? value, int channels, bool color, string title, bool keepRange = false)
    {
        _value = value?.Clone(); _channels = Math.Clamp(channels, 1, 3); _color = color; Title = title;
        if (!keepRange || _max <= _min) FitRange();
        Redraw();
    }

    public void FitRange()
    {
        _min = 0; _max = 1;
        if (_value is null) return;
        float lo = float.MaxValue, hi = float.MinValue;
        foreach (var k in _value.Keys) for (int c = 0; c < _channels; c++) { lo = MathF.Min(lo, k.Value[c]); hi = MathF.Max(hi, k.Value[c]); }
        if (lo > hi) { lo = 0; hi = 1; }
        lo = MathF.Min(lo, 0); hi = MathF.Max(hi, _color ? 1 : hi);
        if (hi - lo < 1e-3f) hi = lo + 1;
        float pad = (hi - lo) * .12f;
        _min = lo - pad; _max = hi + pad;
        Redraw();
    }

    private double W => Math.Max(10, ActualWidth - Margin * 2);
    private double H => Math.Max(10, ActualHeight - 40);
    private double X(float t) => Margin + t * W;
    private double Y(float v) => 16 + (1 - (v - _min) / (_max - _min)) * H;
    private float T(double x) => (float)Math.Clamp((x - Margin) / W, 0, 1);
    private float V(double y) => _min + (float)(1 - (y - 16) / H) * (_max - _min);

    private static readonly Color[] Channel = [ColorHelper.FromArgb(255, 232, 96, 92), ColorHelper.FromArgb(255, 110, 196, 92), ColorHelper.FromArgb(255, 90, 150, 236)];
    private static readonly SolidColorBrush GridBrush = new(ColorHelper.FromArgb(40, 255, 255, 255)), LabelBrush = new(ColorHelper.FromArgb(255, 120, 124, 132));

    private void Redraw()
    {
        _canvas.Children.Clear();
        if (ActualWidth < 40 || ActualHeight < 40) return;
        if (_value is null)
        {
            Place(new TextBlock { Text = Loc.T("Set a value of the details panel to Curve, then use the curve button beside it to edit it here."), Foreground = LabelBrush, FontSize = 12, TextWrapping = TextWrapping.Wrap, Width = W }, Margin, 20);
            return;
        }
        // Grid: life quarters and four value lines.
        for (int i = 0; i <= 4; i++)
        {
            double x = X(i / 4f);
            Place(new Line { X1 = x, X2 = x, Y1 = 16, Y2 = 16 + H, Stroke = GridBrush, StrokeThickness = 1 }, 0, 0);
            Place(new TextBlock { Text = $"{i * 25}%", FontSize = 10, Foreground = LabelBrush }, x - 10, 18 + H);
            float v = _min + (_max - _min) * i / 4f; double y = Y(v);
            Place(new Line { X1 = Margin, X2 = Margin + W, Y1 = y, Y2 = y, Stroke = GridBrush, StrokeThickness = 1 }, 0, 0);
            Place(new TextBlock { Text = v.ToString(Math.Abs(_max - _min) < 3 ? "0.##" : "0.#", System.Globalization.CultureInfo.InvariantCulture), FontSize = 10, Foreground = LabelBrush }, 2, y - 7);
        }
        // Zero line.
        if (_min < 0 && _max > 0) Place(new Line { X1 = Margin, X2 = Margin + W, Y1 = Y(0), Y2 = Y(0), Stroke = new SolidColorBrush(ColorHelper.FromArgb(90, 255, 255, 255)), StrokeThickness = 1 }, 0, 0);
        var keys = _value.Keys;
        // Colors: the gradient the curve paints, under the lines.
        if (_color && keys.Count > 0)
        {
            var brush = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(1, 0) };
            foreach (var k in keys) brush.GradientStops.Add(new GradientStop { Offset = k.Time, Color = ColorHelper.FromArgb(255, B(k.Value[0]), B(k.Value[1]), B(k.Value[2])) });
            Place(new Rectangle { Width = W, Height = 10, Fill = brush, RadiusX = 2, RadiusY = 2 }, Margin, 2);
        }
        int channels = _value.Uniform ? 1 : _channels;
        for (int c = 0; c < channels; c++)
        {
            var line = new Polyline { Stroke = new SolidColorBrush(channels == 1 ? ColorHelper.FromArgb(255, 230, 230, 235) : Channel[c]), StrokeThickness = 1.8 };
            if (keys.Count > 0) line.Points.Add(new(Margin, Y(keys[0].Value[c])));
            foreach (var k in keys) line.Points.Add(new(X(k.Time), Y(k.Value[c])));
            if (keys.Count > 0) line.Points.Add(new(Margin + W, Y(keys[^1].Value[c])));
            Place(line, 0, 0);
            for (int i = 0; i < keys.Count; i++)
            {
                bool hot = i == _hoverKey;
                var dot = new Ellipse { Width = hot ? 11 : 8, Height = hot ? 11 : 8, Fill = new SolidColorBrush(channels == 1 ? Colors.White : Channel[c]), Stroke = new SolidColorBrush(Colors.Black), StrokeThickness = 1 };
                ToolTipService.SetToolTip(dot, $"{keys[i].Time * 100:0}% → {keys[i].Value[c]:0.###}");
                Place(dot, X(keys[i].Time) - dot.Width / 2, Y(keys[i].Value[c]) - dot.Height / 2);
            }
        }
    }

    private static byte B(float v) => (byte)Math.Clamp(MathF.Pow(Math.Clamp(v, 0, 1), 1 / 2.2f) * 255, 0, 255);
    private void Place(UIElement e, double x, double y) { Canvas.SetLeft(e, x); Canvas.SetTop(e, y); _canvas.Children.Add(e); }

    // The key and channel nearest the pointer (within a few pixels).
    private (int Key, int Channel) Hit(Point p)
    {
        if (_value is null) return (-1, -1);
        int channels = _value.Uniform ? 1 : _channels; double best = 9; (int, int) found = (-1, -1);
        for (int i = 0; i < _value.Keys.Count; i++)
            for (int c = 0; c < channels; c++)
            {
                double d = Math.Sqrt(Math.Pow(X(_value.Keys[i].Time) - p.X, 2) + Math.Pow(Y(_value.Keys[i].Value[c]) - p.Y, 2));
                if (d < best) { best = d; found = (i, c); }
            }
        return found;
    }

    private void OnPressed(object sender, PointerRoutedEventArgs e)
    {
        Focus(FocusState.Pointer);
        var point = e.GetCurrentPoint(_canvas);
        if (!point.Properties.IsLeftButtonPressed) return;
        (_dragKey, _dragChannel) = Hit(point.Position);
        if (_dragKey >= 0) _canvas.CapturePointer(e.Pointer);
    }

    private void OnMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_value is null) return;
        var p = e.GetCurrentPoint(_canvas).Position;
        if (_dragKey < 0)
        {
            int hover = Hit(p).Key;
            if (hover != _hoverKey) { _hoverKey = hover; Redraw(); }
            return;
        }
        var key = _value.Keys[_dragKey];
        // The first and last keys keep their place in time (the curve covers the whole life).
        bool ends = _dragKey == 0 || _dragKey == _value.Keys.Count - 1;
        if (!ends)
        {
            float lo = _value.Keys[_dragKey - 1].Time + .005f, hi = _value.Keys[_dragKey + 1].Time - .005f;
            key.Time = Math.Clamp(T(p.X), lo, MathF.Max(lo, hi));
        }
        float v = V(p.Y);
        if (_color) v = Math.Clamp(v, 0, 1);
        // Shift: every channel of the key moves by as much.
        bool together = (e.KeyModifiers & Windows.System.VirtualKeyModifiers.Shift) != 0;
        if (_value.Uniform) for (int c = 0; c < 4; c++) key.Value[c] = v;
        else if (together) { float shift = v - key.Value[_dragChannel]; for (int c = 0; c < _channels; c++) key.Value[c] = _color ? Math.Clamp(key.Value[c] + shift, 0, 1) : key.Value[c] + shift; }
        else key.Value[_dragChannel] = v;
        Redraw();
        Changed?.Invoke(_value.Clone(), "curve-drag");
    }

    private void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_value is null) return;
        var p = e.GetPosition(_canvas);
        if (Hit(p).Key >= 0) return;
        float t = T(p.X);
        if (_value.Keys.Count >= VfxAsset.MaxKeys) return;
        // The new key sits on the curve where it was asked for; the channel under the pointer takes the pointer's value.
        var fx = _value.ToFx(4).Evaluate(t, new(.5f));
        var key = new VfxKey(t, fx.X, fx.Y, fx.Z, fx.W);
        _value.Keys.Add(key); _value.Keys.Sort((a, b) => a.Time.CompareTo(b.Time));
        Redraw();
        Changed?.Invoke(_value.Clone(), "curve-add");
    }

    private void OnRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        int key = Hit(e.GetPosition(_canvas)).Key;
        if (key >= 0) RemoveKey(key);
    }

    private void RemoveKey(int key)
    {
        if (_value is null || _value.Keys.Count <= 2 || key < 0 || key >= _value.Keys.Count) return;
        _value.Keys.RemoveAt(key); _hoverKey = -1;
        Redraw();
        Changed?.Invoke(_value.Clone(), "curve-remove");
    }
}
