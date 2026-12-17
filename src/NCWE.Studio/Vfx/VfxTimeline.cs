// SPDX-License-Identifier: GPL-3.0-only
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using NCWE.Core.Fx;
using Windows.Foundation;

namespace NCWE.Studio.Vfx;

// The effect's time line, as in Unreal's and Unity's sequencers: a ruler (click or drag to
// scrub), one row per emitter with the span it emits over (drag the bar to move its delay, its
// right end to change how long a cycle lasts; bursts are ticks), rows for lights and sounds, the
// part that loops shaded, and the play head.
public sealed partial class VfxTimeline : Grid
{
    private const double Ruler = 22, RowHeight = 24, Labels = 150;
    private readonly Canvas _canvas = new() { Background = new SolidColorBrush(Colors.Transparent) };
    private readonly ScrollViewer _scroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Disabled };
    private readonly Line _head = new() { Stroke = new SolidColorBrush(ColorHelper.FromArgb(255, 255, 196, 64)), StrokeThickness = 1.5, IsHitTestVisible = false };
    private VfxAsset? _asset;
    private VfxSelection _selection;
    private float _time;
    private enum Drag { None, Scrub, Move, End, Light, LightEnd, Sound }
    private Drag _drag;
    private int _dragIndex;
    private double _dragFrom;
    private float _dragStart, _dragLength;

    // The time line asks; the workspace does (seek the playback, select, edit the asset).
    internal Action<float>? Seek { get; set; }
    internal Action<VfxSelection>? SelectPart { get; set; }
    internal Action<Action<VfxAsset>, string>? EditAsset { get; set; }

    public VfxTimeline()
    {
        _scroll.Content = _canvas;
        Children.Add(_scroll);
        SizeChanged += (_, _) => Redraw();
        _canvas.PointerPressed += OnPressed;
        _canvas.PointerMoved += OnMoved;
        _canvas.PointerReleased += (_, e) => { _drag = Drag.None; _canvas.ReleasePointerCapture(e.Pointer); };
        _canvas.PointerCaptureLost += (_, _) => _drag = Drag.None;
    }

    internal void Show(VfxAsset asset, VfxSelection selection) { _asset = asset; _selection = selection; Redraw(); }

    public void SetTime(float time)
    {
        _time = time;
        if (_asset is null) return;
        double x = X(LoopedTime(time));
        _head.X1 = _head.X2 = x; _head.Y1 = 0; _head.Y2 = Math.Max(_canvas.Height, ActualHeight);
    }

    // The play head shown inside the effect's length (a looping effect wraps).
    private float LoopedTime(float t)
    {
        if (_asset is null) return t;
        if (!_asset.Loop || t <= _asset.Length) return Math.Min(t, Span);
        float start = _asset.LoopStart, end = _asset.LoopEnd > start ? _asset.LoopEnd : _asset.Length;
        return t < end ? t : start + (t - start) % MathF.Max(end - start, .01f);
    }

    private float Span => _asset is null ? 1 : MathF.Max(.5f, _asset.Length * 1.08f);
    private double Width2 => Math.Max(10, ActualWidth - Labels - 16);
    private double X(float t) => Labels + t / Span * Width2;
    private float T(double x) => (float)Math.Clamp((x - Labels) / Width2 * Span, 0, Span);

    private static SolidColorBrush B(byte a, byte r, byte g, byte b) => new(ColorHelper.FromArgb(a, r, g, b));
    private static readonly SolidColorBrush TextBrush = B(255, 200, 203, 210), DimText = B(255, 120, 124, 132), RowBrush = B(255, 30, 32, 36), RowAlt = B(255, 26, 28, 32),
        SelectedRow = B(255, 40, 54, 76), Bar = B(255, 61, 125, 202), BarOff = B(255, 70, 74, 82), LightBar = B(255, 214, 160, 60), Tick = B(255, 255, 220, 140), LoopFill = B(36, 61, 125, 202);

    private void Redraw()
    {
        _canvas.Children.Clear();
        if (_asset is null || ActualWidth < 40) return;
        int rows = _asset.Emitters.Count + _asset.Lights.Count + (_asset.Sounds.Count > 0 ? 1 : 0);
        double height = Ruler + Math.Max(1, rows) * RowHeight + 8;
        _canvas.Width = Math.Max(0, ActualWidth - 4); _canvas.Height = Math.Max(height, ActualHeight - 2);

        // Loop part and the end of the effect.
        if (_asset.Loop)
        {
            float end = _asset.LoopEnd > _asset.LoopStart ? _asset.LoopEnd : _asset.Length;
            Place(new Rectangle { Width = Math.Max(1, X(end) - X(_asset.LoopStart)), Height = _canvas.Height, Fill = LoopFill, IsHitTestVisible = false }, X(_asset.LoopStart), 0);
        }
        Place(new Line { X1 = X(_asset.Length), X2 = X(_asset.Length), Y1 = 0, Y2 = _canvas.Height, Stroke = DimText, StrokeThickness = 1, StrokeDashArray = [3, 3], IsHitTestVisible = false }, 0, 0);

        // Ruler: a tick every step, labelled.
        Place(new Rectangle { Width = _canvas.Width, Height = Ruler, Fill = B(255, 22, 23, 26) }, 0, 0);
        float stepSize = Span <= 2 ? .25f : Span <= 6 ? .5f : Span <= 15 ? 1 : Span <= 40 ? 5 : 10;
        for (float t = 0; t <= Span + 1e-4f; t += stepSize)
        {
            double x = X(t);
            bool major = MathF.Abs(t / (stepSize * 2) - MathF.Round(t / (stepSize * 2))) < 1e-3f;
            Place(new Line { X1 = x, X2 = x, Y1 = major ? 8 : 14, Y2 = Ruler, Stroke = DimText, StrokeThickness = 1, IsHitTestVisible = false }, 0, 0);
            if (major) Place(Text($"{t:0.##} s", 10, DimText), x + 3, 2);
        }

        int row = 0;
        for (int i = 0; i < _asset.Emitters.Count; i++, row++)
        {
            var e = _asset.Emitters[i];
            bool selected = _selection.Emitter == i && _selection.Part is VfxPart.Emitter or VfxPart.Emission or VfxPart.Module or VfxPart.Renderer;
            double y = Ruler + row * RowHeight;
            Place(new Rectangle { Width = _canvas.Width, Height = RowHeight, Fill = selected ? SelectedRow : row % 2 == 0 ? RowBrush : RowAlt, IsHitTestVisible = false }, 0, y);
            Place(Text((e.Solo ? "◉ " : "") + e.Name, 12, e.Enabled ? TextBrush : DimText, Labels - 14), 10, y + 4);
            var (start, endTime) = e.Activity;
            double x0 = X(start), x1 = X(float.IsInfinity(endTime) ? Span : MathF.Min(endTime, Span));
            var bar = new Rectangle { Width = Math.Max(4, x1 - x0), Height = RowHeight - 9, RadiusX = 3, RadiusY = 3, Fill = e.Enabled ? Bar : BarOff, Opacity = float.IsInfinity(endTime) ? .75 : 1 };
            ToolTipService.SetToolTip(bar, Loc.F("{0}: from {1:0.##} s, {2}", e.Name, start, e.Loops <= 0 ? Loc.T("forever") : Loc.F("{0} × {1:0.##} s", e.Loops, e.Duration)));
            Place(bar, x0, y + 4.5);
            // The end handle (finite emitters).
            if (!float.IsInfinity(endTime)) Place(new Rectangle { Width = 5, Height = RowHeight - 9, Fill = B(255, 150, 190, 240), RadiusX = 2, RadiusY = 2, IsHitTestVisible = false }, x1 - 5, y + 4.5);
            // One cycle's bursts.
            int cycles = e.Loops <= 0 ? (int)MathF.Ceiling(MathF.Max(0, Span - start) / MathF.Max(e.Duration, .01f)) : e.Loops;
            for (int c = 0; c < Math.Min(cycles, 64); c++)
                foreach (var burst in e.Bursts)
                {
                    float t = start + c * e.Duration + burst.Time;
                    if (t > Span) continue;
                    Place(new Rectangle { Width = 2, Height = RowHeight - 5, Fill = Tick, IsHitTestVisible = false }, X(t) - 1, y + 2.5);
                }
        }
        for (int i = 0; i < _asset.Lights.Count; i++, row++)
        {
            var l = _asset.Lights[i];
            double y = Ruler + row * RowHeight;
            bool selected = _selection.Part == VfxPart.Light && _selection.Index == i;
            Place(new Rectangle { Width = _canvas.Width, Height = RowHeight, Fill = selected ? SelectedRow : row % 2 == 0 ? RowBrush : RowAlt, IsHitTestVisible = false }, 0, y);
            Place(Text("◆ " + l.Name, 12, l.Enabled ? TextBrush : DimText, Labels - 14), 10, y + 4);
            float end = l.Duration > 0 ? l.Begin + l.Duration : _asset.Length;
            Place(new Rectangle { Width = Math.Max(4, X(end) - X(l.Begin)), Height = RowHeight - 9, RadiusX = 3, RadiusY = 3, Fill = l.Enabled ? LightBar : BarOff }, X(l.Begin), y + 4.5);
        }
        if (_asset.Sounds.Count > 0)
        {
            double y = Ruler + row * RowHeight;
            Place(new Rectangle { Width = _canvas.Width, Height = RowHeight, Fill = row % 2 == 0 ? RowBrush : RowAlt, IsHitTestVisible = false }, 0, y);
            Place(Text(Loc.T("Sounds"), 12, TextBrush, Labels - 14), 10, y + 4);
            for (int i = 0; i < _asset.Sounds.Count; i++)
            {
                var s = _asset.Sounds[i];
                var mark = new Polygon { Points = { new(0, 0), new(10, 0), new(5, 9) }, Fill = _selection.Part == VfxPart.Sound && _selection.Index == i ? Tick : B(255, 120, 200, 140) };
                ToolTipService.SetToolTip(mark, Loc.F("{0} at {1:0.##} s", s.Event, s.Begin));
                Place(mark, X(s.Begin) - 5, y + 7);
            }
        }
        if (rows == 0) Place(Text(Loc.T("Add an emitter to see it on the time line."), 12, DimText), Labels, Ruler + 4);
        _canvas.Children.Add(_head);
        SetTime(_time);
    }

    private static TextBlock Text(string text, double size, Brush brush, double width = double.NaN) =>
        new() { Text = text, FontSize = size, Foreground = brush, Width = width, TextTrimming = TextTrimming.CharacterEllipsis, IsHitTestVisible = false };

    private void Place(UIElement element, double x, double y) { Canvas.SetLeft(element, x); Canvas.SetTop(element, y); _canvas.Children.Add(element); }

    // --- Pointer -------------------------------------------------------------------------------------

    private (string Kind, int Index) Row(double y)
    {
        if (_asset is null || y < Ruler) return ("ruler", -1);
        int row = (int)((y - Ruler) / RowHeight);
        if (row < _asset.Emitters.Count) return ("emitter", row);
        row -= _asset.Emitters.Count;
        if (row < _asset.Lights.Count) return ("light", row);
        return row == 0 && _asset.Sounds.Count > 0 ? ("sound", -1) : ("", -1);
    }

    private void OnPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_asset is null) return;
        var p = e.GetCurrentPoint(_canvas).Position;
        var (kind, index) = Row(p.Y);
        _drag = Drag.None; _dragFrom = p.X;
        switch (kind)
        {
            case "ruler":
                _drag = Drag.Scrub; Seek?.Invoke(T(p.X)); break;
            case "emitter":
            {
                var em = _asset.Emitters[index];
                SelectPart?.Invoke(new(VfxPart.Emitter, index));
                var (start, end) = em.Activity;
                double x0 = X(start), x1 = float.IsInfinity(end) ? double.PositiveInfinity : X(MathF.Min(end, Span));
                _dragIndex = index; _dragStart = em.Delay; _dragLength = em.Duration;
                if (!double.IsInfinity(x1) && Math.Abs(p.X - x1) < 7) _drag = Drag.End;
                else if (p.X >= x0 - 2 && (p.X <= x1 + 2 || double.IsInfinity(x1))) _drag = Drag.Move;
                break;
            }
            case "light":
            {
                var l = _asset.Lights[index];
                SelectPart?.Invoke(new(VfxPart.Light, -1, index));
                _dragIndex = index; _dragStart = l.Begin; _dragLength = l.Duration > 0 ? l.Duration : _asset.Length - l.Begin;
                _drag = Math.Abs(p.X - X(l.Begin + _dragLength)) < 7 ? Drag.LightEnd : Drag.Light;
                break;
            }
            case "sound":
            {
                int nearest = -1; double best = 10;
                for (int i = 0; i < _asset.Sounds.Count; i++) { double d = Math.Abs(X(_asset.Sounds[i].Begin) - p.X); if (d < best) { best = d; nearest = i; } }
                if (nearest >= 0) { SelectPart?.Invoke(new(VfxPart.Sound, -1, nearest)); _drag = Drag.Sound; _dragIndex = nearest; _dragStart = _asset.Sounds[nearest].Begin; }
                break;
            }
        }
        if (_drag != Drag.None) _canvas.CapturePointer(e.Pointer);
    }

    private void OnMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_drag == Drag.None || _asset is null) return;
        var p = e.GetCurrentPoint(_canvas).Position;
        float delta = (float)((p.X - _dragFrom) / Width2 * Span);
        // Shift: no snapping; otherwise to a twentieth of a second.
        bool free = (e.KeyModifiers & Windows.System.VirtualKeyModifiers.Shift) != 0;
        float Snap(float t) => free ? t : MathF.Round(t * 20) / 20;
        int i = _dragIndex; float start = _dragStart, length = _dragLength;
        switch (_drag)
        {
            case Drag.Scrub: Seek?.Invoke(T(p.X)); break;
            case Drag.Move: EditAsset?.Invoke(a => a.Emitters[i].Delay = MathF.Max(0, Snap(start + delta)), "timeline-move-" + i); break;
            case Drag.End:
                EditAsset?.Invoke(a => { var em = a.Emitters[i]; em.Duration = MathF.Max(.05f, Snap(length + delta / Math.Max(1, em.Loops))); }, "timeline-end-" + i); break;
            case Drag.Light: EditAsset?.Invoke(a => a.Lights[i].Begin = MathF.Max(0, Snap(start + delta)), "timeline-light-" + i); break;
            case Drag.LightEnd: EditAsset?.Invoke(a => a.Lights[i].Duration = MathF.Max(.05f, Snap(length + delta)), "timeline-lightend-" + i); break;
            case Drag.Sound: EditAsset?.Invoke(a => a.Sounds[i].Begin = MathF.Max(0, Snap(start + delta)), "timeline-sound-" + i); break;
        }
    }
}
