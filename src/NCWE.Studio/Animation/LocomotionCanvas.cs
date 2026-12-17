// SPDX-License-Identifier: GPL-3.0-only
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using NCWE.Core.Animation.Locomotion;
using Windows.UI;

namespace NCWE.Studio.Animation;

// A locomotion style's graph as boxes and arrows (Open77 keeps the boxes' places in the graph):
// states (the entry ringed, the one playing in the preview lit), transitions between them (the
// any-state ones from a small star). Drag a box to move it; click a box or an arrow to select it.
public sealed class LocomotionCanvas : Grid
{
    private readonly Canvas _canvas = new() { Background = new SolidColorBrush(Colors.Transparent) };
    private LocomotionGraph? _graph;
    private string? _selected, _playing;
    private (string State, Windows.Foundation.Point Grab, double X, double Y)? _drag;
    private const double W = 150, H = 46;

    public event Action<string>? SelectState;
    public event Action<string>? SelectTransition;
    public event Action<string, double, double>? MoveState;

    public LocomotionCanvas()
    {
        var scroll = new ScrollViewer { HorizontalScrollMode = ScrollMode.Enabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollMode = ScrollMode.Enabled, Content = _canvas };
        Children.Add(scroll);
        _canvas.PointerMoved += OnMoved;
        _canvas.PointerReleased += (_, e) => { if (_drag is { } d && _graph?.States.FirstOrDefault(s => s.Id == d.State) is { } s) MoveState?.Invoke(d.State, d.X, d.Y); _drag = null; _canvas.ReleasePointerCapture(e.Pointer); };
    }

    public void Show(LocomotionGraph graph, string? selected, string? playing)
    {
        _graph = graph; _selected = selected; _playing = playing;
        Redraw();
    }

    public void SetPlaying(string? state) { if (_playing == state) return; _playing = state; Redraw(); }

    private void Redraw()
    {
        _canvas.Children.Clear();
        if (_graph is null) return;
        double maxX = 600, maxY = 200;
        var text = (Brush)Application.Current.Resources["TextPrimaryBrush"];
        var hint = (Brush)Application.Current.Resources["TextSecondaryBrush"];
        var accent = (Brush)Application.Current.Resources["AccentBrush"];
        (double X, double Y) Place(LocomotionState s) => _drag is { } d && d.State == s.Id ? (d.X, d.Y) : (s.X, s.Y);
        var places = _graph.States.ToDictionary(s => s.Id, Place);
        // Arrows first (under the boxes).
        foreach (var t in _graph.Transitions)
        {
            if (!places.TryGetValue(t.To, out var to)) continue;
            (double X, double Y) from = t.From == "*" ? (Math.Max(12, to.X - 70), Math.Max(12, to.Y - 40)) : places.GetValueOrDefault(t.From, (to.X - 120, to.Y));
            double x1 = from.X + (t.From == "*" ? 0 : W / 2), y1 = from.Y + (t.From == "*" ? 0 : H / 2), x2 = to.X + W / 2, y2 = to.Y + H / 2;
            // Two arrows between the same states run side by side.
            double nx = -(y2 - y1), ny = x2 - x1, len = Math.Max(1, Math.Sqrt(nx * nx + ny * ny));
            double off = string.CompareOrdinal(t.From, t.To) < 0 ? 7 : -7;
            x1 += nx / len * off; y1 += ny / len * off; x2 += nx / len * off; y2 += ny / len * off;
            bool selected = _selected == "t:" + t.Id;
            var brush = selected ? accent : new SolidColorBrush(Color.FromArgb(170, 150, 170, 200));
            var line = new Line { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, Stroke = brush, StrokeThickness = selected ? 3 : 2, Tag = "t:" + t.Id };
            line.PointerPressed += (_, e) => { SelectTransition?.Invoke(t.Id); e.Handled = true; };
            ToolTipService.SetToolTip(line, $"{t.Id}: {t.From} → {t.To}" + (t.Conditions.Length > 0 ? "  (" + string.Join(", ", t.Conditions.Select(c => $"{c.Parameter} {c.Operator} {c.Value:0.##}")) + ")" : ""));
            _canvas.Children.Add(line);
            // The head, halfway: the direction.
            double mx = (x1 + x2) / 2, my = (y1 + y2) / 2, dx = (x2 - x1) / len, dy = (y2 - y1) / len;
            var head = new Polygon { Fill = brush, Points = { new(mx + dx * 8, my + dy * 8), new(mx - dx * 6 - dy * 6, my - dy * 6 + dx * 6), new(mx - dx * 6 + dy * 6, my - dy * 6 - dx * 6) } };
            head.PointerPressed += (_, e) => { SelectTransition?.Invoke(t.Id); e.Handled = true; };
            _canvas.Children.Add(head);
            if (t.From == "*")
            {
                var star = new TextBlock { Text = "✱", Foreground = brush, FontSize = 14 };
                Canvas.SetLeft(star, x1 - 6); Canvas.SetTop(star, y1 - 10); _canvas.Children.Add(star);
            }
        }
        foreach (var s in _graph.States)
        {
            var (x, y) = places[s.Id];
            maxX = Math.Max(maxX, x + W + 40); maxY = Math.Max(maxY, y + H + 40);
            bool selected = _selected == "s:" + s.Id, playing = _playing == s.Id, entry = _graph.Entry == s.Id;
            var box = new Border
            {
                Width = W, Height = H, CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 4, 8, 4),
                Background = new SolidColorBrush(playing ? Color.FromArgb(255, 34, 70, 92) : Color.FromArgb(255, 30, 34, 42)),
                BorderBrush = selected ? accent : new SolidColorBrush(entry ? Color.FromArgb(255, 110, 200, 140) : Color.FromArgb(255, 70, 78, 92)),
                BorderThickness = new Thickness(selected || entry ? 2 : 1)
            };
            var stack = new StackPanel();
            stack.Children.Add(new TextBlock { Text = s.Name, Foreground = text, FontSize = 12.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            string motion = s.Motion.Type switch
            {
                "clip" => Loc.F("clip {0}", s.Motion.Clip),
                "blend1d" => Loc.F("blend on {0} ({1})", s.Motion.Parameter, s.Motion.Points.Length),
                "blend2d" => Loc.F("blend on {0}, {1} ({2})", s.Motion.Parameter, s.Motion.ParameterY, s.Motion.Points.Length),
                _ => Loc.T("the game's own movement")
            };
            stack.Children.Add(new TextBlock { Text = motion, Foreground = hint, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis });
            box.Child = stack;
            Canvas.SetLeft(box, x); Canvas.SetTop(box, y);
            string id = s.Id;
            box.PointerPressed += (_, e) =>
            {
                SelectState?.Invoke(id);
                _drag = (id, e.GetCurrentPoint(_canvas).Position, x, y);
                _canvas.CapturePointer(e.Pointer);
                e.Handled = true;
            };
            _canvas.Children.Add(box);
        }
        _canvas.Width = maxX; _canvas.Height = maxY;
    }

    private void OnMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_drag is not { } d || _graph is null) return;
        var p = e.GetCurrentPoint(_canvas).Position;
        var s = _graph.States.First(s => s.Id == d.State);
        double x = Math.Max(0, Math.Round((s.X + p.X - d.Grab.X) / 10) * 10), y = Math.Max(0, Math.Round((s.Y + p.Y - d.Grab.Y) / 10) * 10);
        _drag = (d.State, d.Grab, x, y);
        Redraw();
    }
}
