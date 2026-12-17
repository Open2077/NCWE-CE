// SPDX-License-Identifier: GPL-3.0-only
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using NCWE.Core.Animation;
using Windows.UI;

namespace NCWE.Studio.Animation;

// The animation's time line: a ruler in seconds and frames, the play head (click or drag to go
// there), and the key poses as diamonds, one row per joint that has keys (the selected joint's
// row first). Dragging a diamond moves that key; a double click on a row adds a key there.
// The ruler, rows and diamonds are drawn when they change; while the animation plays only the
// play head moves (rebuilding the canvas every frame made the studio stutter).
public sealed class AnimTimeline : Grid
{
    private readonly Canvas _canvas = new() { Background = new SolidColorBrush(Colors.Transparent) };
    private readonly Line _head = new() { StrokeThickness = 2, IsHitTestVisible = false };
    private float _duration = 1, _fps = 30, _time;
    private IReadOnlyList<AnimKey> _keys = [];
    private string? _selected;
    private List<string> _rows = [];
    private bool _seeking;
    private (AnimKey Key, double StartX)? _dragging;
    private bool _moved;
    private string _drawn = "";
    private const double Left = 120, RowHeight = 22, Ruler = 26;

    public event Action<float>? Seek;
    public event Action<AnimKey, float>? MoveKey;
    public event Action<string, float>? AddKey;
    public event Action<AnimKey>? SelectKey;
    public event Action? DragEnded;

    public AnimTimeline()
    {
        Children.Add(_canvas);
        SizeChanged += (_, _) => Redraw(force: true);
        _canvas.PointerPressed += OnPressed;
        _canvas.PointerMoved += OnMoved;
        _canvas.PointerReleased += (_, e) =>
        {
            bool dragged = _dragging is not null && _moved;
            _seeking = false; _dragging = null; _moved = false;
            _canvas.ReleasePointerCapture(e.Pointer);
            if (dragged) DragEnded?.Invoke();
        };
        _canvas.DoubleTapped += OnDoubleTapped;
    }

    public void Show(float duration, float fps, IReadOnlyList<AnimKey> keys, string? selected)
    {
        _duration = Math.Max(1e-3f, duration); _fps = fps; _keys = keys; _selected = selected;
        _rows = [.. keys.Select(k => k.Bone).Distinct().OrderBy(b => b == selected ? 0 : 1).ThenBy(b => b, StringComparer.Ordinal)];
        if (selected is not null && !_rows.Contains(selected)) _rows.Insert(0, selected);
        Redraw(force: false);
    }

    // Only the play head moves.
    public void SetTime(float time)
    {
        _time = time;
        PlaceHead();
    }

    private double Width0 => Math.Max(10, ActualWidth - Left - 16);
    private double X(float t) => Left + t / _duration * Width0;
    private float T(double x) => Math.Clamp((float)((x - Left) / Width0 * _duration), 0, _duration);

    private void PlaceHead()
    {
        if (_head.Parent is null) return;
        double x = X(_time);
        if (Math.Abs(_head.X1 - x) < .25 && Math.Abs(_head.Y2 - ActualHeight) < .5) return;
        _head.X1 = _head.X2 = x; _head.Y1 = 0; _head.Y2 = ActualHeight;
    }

    private void Redraw(bool force)
    {
        // Nothing to redraw when the same keys, rows, length and size are shown.
        string what = string.Join("|", _duration, _fps, _selected, ActualWidth, ActualHeight, string.Join(";", _keys.Select(k => $"{k.Bone}@{k.Time}")));
        if (!force && what == _drawn) return;
        _drawn = what;
        _canvas.Children.Clear();
        if (ActualWidth < 40) return;
        var text = (Brush)Application.Current.Resources["TextSecondaryBrush"];
        var hair = (Brush)Application.Current.Resources["HairlineBrush"];
        // Ruler: a tick every second (or tenth), labels in seconds and frames.
        double step = _duration > 20 ? 5 : _duration > 6 ? 1 : _duration > 2 ? .5 : .1;
        for (double t = 0; t <= _duration + 1e-6; t += step)
        {
            double x = X((float)t);
            _canvas.Children.Add(new Line { X1 = x, X2 = x, Y1 = Ruler - 8, Y2 = ActualHeight, Stroke = hair, StrokeThickness = 1 });
            var label = new TextBlock { Text = $"{t:0.##} s · {Math.Round(t * _fps)}", FontSize = 10.5, Foreground = text };
            Canvas.SetLeft(label, x + 3); Canvas.SetTop(label, 2); _canvas.Children.Add(label);
        }
        // Rows of keys.
        for (int r = 0; r < _rows.Count; r++)
        {
            double y = Ruler + 6 + r * RowHeight;
            bool selected = _rows[r] == _selected;
            var name = new TextBlock { Text = _rows[r], FontSize = 11.5, Foreground = selected ? (Brush)Application.Current.Resources["AccentBrush"] : text, Width = Left - 10, TextTrimming = TextTrimming.CharacterEllipsis };
            Canvas.SetLeft(name, 8); Canvas.SetTop(name, y + 2); _canvas.Children.Add(name);
            _canvas.Children.Add(new Line { X1 = Left, X2 = Left + Width0, Y1 = y + RowHeight / 2, Y2 = y + RowHeight / 2, Stroke = hair, StrokeThickness = selected ? 1.5 : 1 });
            foreach (var key in _keys.Where(k => k.Bone == _rows[r]))
            {
                var diamond = new Rectangle { Width = 9, Height = 9, Fill = new SolidColorBrush(selected ? Color.FromArgb(255, 255, 158, 51) : Color.FromArgb(200, 140, 200, 255)), RenderTransformOrigin = new(.5, .5), RenderTransform = new RotateTransform { Angle = 45 }, Tag = key };
                ToolTipService.SetToolTip(diamond, Loc.F("{0} at {1:0.###} s", key.Bone, key.Time));
                Canvas.SetLeft(diamond, X(key.Time) - 4.5); Canvas.SetTop(diamond, y + RowHeight / 2 - 4.5);
                _canvas.Children.Add(diamond);
            }
        }
        if (_rows.Count == 0)
        {
            var hint = new TextBlock { Text = Loc.T("Click a joint on the character, then add key poses in the details (or double-click a row here)."), FontSize = 11.5, Foreground = text };
            Canvas.SetLeft(hint, Left); Canvas.SetTop(hint, Ruler + 10); _canvas.Children.Add(hint);
        }
        // The play head, on top; moved, not rebuilt.
        _head.Stroke = (Brush)Application.Current.Resources["AccentBrush"];
        _canvas.Children.Add(_head);
        _head.X1 = -1;
        PlaceHead();
    }

    private AnimKey? KeyAt(Windows.Foundation.Point p)
    {
        int r = (int)((p.Y - Ruler - 6) / RowHeight);
        if (r < 0 || r >= _rows.Count) return null;
        return _keys.Where(k => k.Bone == _rows[r]).OrderBy(k => Math.Abs(X(k.Time) - p.X)).FirstOrDefault(k => Math.Abs(X(k.Time) - p.X) < 7);
    }

    private void OnPressed(object sender, PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(_canvas).Position;
        _canvas.CapturePointer(e.Pointer);
        if (KeyAt(p) is { } key) { _dragging = (key, p.X); SelectKey?.Invoke(key); return; }
        if (p.X >= Left - 4) { _seeking = true; Seek?.Invoke(T(p.X)); }
    }

    private void OnMoved(object sender, PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(_canvas).Position;
        if (_seeking) Seek?.Invoke(T(p.X));
        else if (_dragging is { } d && Math.Abs(p.X - d.StartX) > 2)
        {
            // Keys land on frames.
            float t = MathF.Round(T(p.X) * _fps) / _fps;
            if (MathF.Abs(t - d.Key.Time) > 1e-4f) { MoveKey?.Invoke(d.Key, t); _dragging = (d.Key with { Time = t }, p.X); _moved = true; }
        }
    }

    private void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        var p = e.GetPosition(_canvas);
        int r = (int)((p.Y - Ruler - 6) / RowHeight);
        if (r >= 0 && r < _rows.Count && p.X >= Left) AddKey?.Invoke(_rows[r], MathF.Round(T(p.X) * _fps) / _fps);
    }
}
