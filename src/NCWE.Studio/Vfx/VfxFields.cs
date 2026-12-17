// SPDX-License-Identifier: GPL-3.0-only
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using NCWE.Core.Fx;
using Windows.Globalization.NumberFormatting;
using Windows.UI;

namespace NCWE.Studio.Vfx;

// The rows of the details panel: numbers, toggles, colors, choices, and the value editor every
// module parameter uses (constant, random between two values, ramp, curve), as compact as
// Unreal's details rows: a label column, then the fields.
internal static class VfxFields
{
    public const double LabelWidth = 118;
    private static readonly Color[] AxisColors = [ColorHelper.FromArgb(255, 217, 83, 79), ColorHelper.FromArgb(255, 109, 186, 78), ColorHelper.FromArgb(255, 79, 143, 224), ColorHelper.FromArgb(255, 160, 160, 160)];

    public static Style Res(string key) => (Style)Application.Current.Resources[key];
    public static Brush Brush(string key) => (Brush)Application.Current.Resources[key];

    public static INumberFormatter2 Formatter(int digits = 3) => new DecimalFormatter
    {
        FractionDigits = 0, IntegerDigits = 1, IsGrouped = false, IsDecimalPointAlwaysDisplayed = false,
        NumberRounder = new IncrementNumberRounder { Increment = Math.Pow(10, -digits), RoundingAlgorithm = RoundingAlgorithm.RoundHalfAwayFromZero }
    };

    public static Grid Row(string label, UIElement field, string hint = "")
    {
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(LabelWidth) }); grid.ColumnDefinitions.Add(new());
        var text = new TextBlock { Text = label, Style = Res("PropLabelStyle"), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        if (hint.Length > 0) ToolTipService.SetToolTip(text, hint);
        grid.Children.Add(text);
        Grid.SetColumn((FrameworkElement)field, 1); grid.Children.Add(field);
        return grid;
    }

    public static TextBlock Section(string title)
        => new() { Text = title.ToUpperInvariant(), Style = Res("SectionHeaderStyle"), Margin = new Thickness(0, 8, 0, 0) };

    public static TextBlock Hint(string text) => new() { Text = text, Style = Res("HintStyle"), TextWrapping = TextWrapping.Wrap };

    public static NumberBox Number(double value, Action<double> changed, double min = -1e5, double max = 1e5, double step = .1, int digits = 3, double width = double.NaN)
    {
        var box = new NumberBox
        {
            Value = Math.Round(value, digits), Minimum = min, Maximum = max, SmallChange = step, LargeChange = step * 10, Width = width, MinWidth = 54,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden, NumberFormatter = Formatter(digits), ValidationMode = NumberBoxValidationMode.InvalidInputOverwritten
        };
        box.ValueChanged += (_, e) => { if (!double.IsNaN(e.NewValue) && Math.Abs(e.NewValue - e.OldValue) > 1e-9) changed(e.NewValue); };
        return box;
    }

    public static Grid Numbers(float[] values, int count, Action<int, double> changed, double min = -1e5, double max = 1e5, double step = .1, bool axisTags = true)
    {
        var grid = new Grid { ColumnSpacing = 4 };
        for (int i = 0; i < count; i++)
        {
            grid.ColumnDefinitions.Add(new());
            int channel = i;
            var box = Number(i < values.Length ? values[i] : 0, v => changed(channel, v), min, max, step);
            if (axisTags && count > 1) box.BorderBrush = new SolidColorBrush(AxisColors[i]);
            if (axisTags && count > 1) box.BorderThickness = new Thickness(0, 0, 0, 2);
            Grid.SetColumn(box, i); grid.Children.Add(box);
        }
        return grid;
    }

    public static ToggleSwitch Toggle(bool on, Action<bool> changed)
    {
        var toggle = new ToggleSwitch { IsOn = on, OnContent = "", OffContent = "", MinWidth = 0 };
        toggle.Toggled += (_, _) => changed(toggle.IsOn);
        return toggle;
    }

    public static CheckBox Check(string label, bool on, Action<bool> changed, string hint = "")
    {
        var box = new CheckBox { Content = label, IsChecked = on, MinWidth = 0 };
        if (hint.Length > 0) ToolTipService.SetToolTip(box, hint);
        box.Click += (_, _) => changed(box.IsChecked == true);
        return box;
    }

    public static TextBox Text(string value, Action<string> committed, string placeholder = "")
    {
        var box = new TextBox { Text = value, PlaceholderText = placeholder };
        box.LostFocus += (_, _) => { if (box.Text != value) { value = box.Text; committed(box.Text); } };
        box.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter && box.Text != value) { value = box.Text; committed(box.Text); e.Handled = true; } };
        return box;
    }

    public static ComboBox Choice(IReadOnlyList<string> labels, int selected, Action<int> changed)
    {
        var box = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var label in labels) box.Items.Add(label);
        box.SelectedIndex = Math.Clamp(selected, -1, labels.Count - 1);
        box.SelectionChanged += (_, _) => { if (box.SelectedIndex >= 0) changed(box.SelectedIndex); };
        return box;
    }

    public static Color ToColor(float r, float g, float b, float a = 1) => ColorHelper.FromArgb((byte)Math.Clamp(a * 255, 0, 255), (byte)Math.Clamp(r * 255, 0, 255), (byte)Math.Clamp(g * 255, 0, 255), (byte)Math.Clamp(b * 255, 0, 255));

    // A swatch that opens a color picker; values 0..1 (as the game's particle files hold them).
    public static Button ColorButton(float[] rgba, Action<float[]> changed, bool alpha = false)
    {
        var swatch = new Border { Height = 22, MinWidth = 70, CornerRadius = new CornerRadius(3), Background = new SolidColorBrush(ToColor(rgba[0], rgba[1], rgba[2])), BorderBrush = Brush("StrongHairlineBrush"), BorderThickness = new Thickness(1) };
        var picker = new ColorPicker { Color = ToColor(rgba[0], rgba[1], rgba[2], rgba.Length > 3 ? rgba[3] : 1), IsAlphaEnabled = alpha, IsMoreButtonVisible = true, ColorSpectrumShape = ColorSpectrumShape.Ring };
        picker.ColorChanged += (_, e) =>
        {
            var c = e.NewColor; swatch.Background = new SolidColorBrush(ColorHelper.FromArgb(255, c.R, c.G, c.B));
            changed([c.R / 255f, c.G / 255f, c.B / 255f, alpha ? c.A / 255f : (rgba.Length > 3 ? rgba[3] : 1)]);
        };
        return new Button { Content = swatch, Padding = new Thickness(2), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Flyout = new Flyout { Content = picker } };
    }

    public static Button IconButton(string glyph, string tip, Action click, double size = 12)
    {
        var button = new Button { Content = new FontIcon { Glyph = glyph, FontSize = size }, Style = Res("IconButtonStyle"), Padding = new Thickness(5, 3, 5, 3), MinWidth = 0, MinHeight = 0 };
        ToolTipService.SetToolTip(button, tip);
        button.Click += (_, _) => click();
        return button;
    }

    // --- The value editor ------------------------------------------------------------------------------

    // label; value; channels (1 number, 3 vector, color); changed: the new value and a merge key
    // (typing or dragging one field joins one undo step); editCurve: opens the curve editor on it.
    public static StackPanel Value(string label, VfxValue value, int channels, bool color, string unit, string hint, Action<VfxValue, string> changed, Action editCurve)
    {
        var panel = new StackPanel { Spacing = 4 };
        var head = new Grid { ColumnSpacing = 6 };
        head.ColumnDefinitions.Add(new() { Width = new GridLength(LabelWidth) }); head.ColumnDefinitions.Add(new()); head.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var title = new TextBlock { Text = unit.Length > 0 ? $"{label} ({Loc.T(unit)})" : label, Style = Res("PropLabelStyle"), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        if (hint.Length > 0) ToolTipService.SetToolTip(title, hint);
        head.Children.Add(title);
        string[] modes = [Loc.T("Constant"), Loc.T("Random"), Loc.T("Ramp (start → end)"), Loc.T("Curve")];
        var mode = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, FontSize = 12, MinHeight = 28, Padding = new Thickness(8, 2, 4, 2) };
        foreach (var m in modes) mode.Items.Add(m);
        mode.SelectedIndex = (int)value.Mode;
        ToolTipService.SetToolTip(mode, Loc.T("Constant: one value. Random: drawn between two values for each particle. Ramp: from a start to an end over the life. Curve: keys over the life."));
        Grid.SetColumn(mode, 1); head.Children.Add(mode);
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        if (channels > 1 && !color)
        {
            var uniform = new ToggleButton { IsChecked = value.Uniform, Content = new FontIcon { Glyph = "", FontSize = 12 }, Padding = new Thickness(5, 3, 5, 3), MinWidth = 0, MinHeight = 0 };
            ToolTipService.SetToolTip(uniform, Loc.T("One number for every axis (a uniform size)"));
            uniform.Click += (_, _) => { var v = value.Clone(); v.Uniform = uniform.IsChecked == true; if (v.Uniform) { v.A = [v.A[0], v.A[0], v.A[0], v.A[0]]; v.B = [v.B[0], v.B[0], v.B[0], v.B[0]]; foreach (var k in v.Keys) k.Value = [k.Value[0], k.Value[0], k.Value[0], k.Value[0]]; } changed(v, ""); };
            tools.Children.Add(uniform);
        }
        if (value.Mode == FxValue.Mode.Curve) tools.Children.Add(IconButton("", Loc.T("Edit the curve below"), editCurve));
        Grid.SetColumn(tools, 2); head.Children.Add(tools);
        panel.Children.Add(head);
        mode.SelectionChanged += (_, _) =>
        {
            if (mode.SelectedIndex < 0 || mode.SelectedIndex == (int)value.Mode) return;
            var v = value.Clone(); var next = (FxValue.Mode)mode.SelectedIndex;
            // Switching keeps what it can: a constant becomes a range around itself, a ramp's ends become keys.
            if (next == FxValue.Mode.Random && value.Mode == FxValue.Mode.Constant) { v.A = v.A.Select(x => x * .8f).ToArray(); v.B = value.A.Select(x => x * 1.2f).ToArray(); }
            if (next == FxValue.Mode.StartEnd && value.Mode == FxValue.Mode.Constant) v.B = (float[])value.A.Clone();
            if (next == FxValue.Mode.Curve) v.Keys = value.Mode == FxValue.Mode.Constant ? [new(0, v.A[0], v.A[1], v.A[2], v.A[3]), new(1, v.A[0], v.A[1], v.A[2], v.A[3])] : [new(0, v.A[0], v.A[1], v.A[2], v.A[3]), new(1, v.B[0], v.B[1], v.B[2], v.B[3])];
            if (value.Mode == FxValue.Mode.Curve && value.Keys.Count > 0) { v.A = (float[])value.Keys[0].Value.Clone(); v.B = (float[])value.Keys[^1].Value.Clone(); }
            v.Mode = next;
            changed(v, "");
            if (next == FxValue.Mode.Curve) editCurve();
        };
        int shown = value.Uniform ? 1 : channels;
        UIElement Fields(float[] source, bool second, string tag)
        {
            if (color) return ColorButton(source, rgba => { var v = value.Clone(); var target = second ? v.B : v.A; for (int c = 0; c < 3; c++) target[c] = rgba[c]; changed(v, label + tag); });
            return Numbers(source, shown, (c, x) =>
            {
                var v = value.Clone(); var target = second ? v.B : v.A;
                if (v.Uniform) for (int k = 0; k < 4; k++) target[k] = (float)x; else target[c] = (float)x;
                changed(v, label + tag + c);
            });
        }
        switch (value.Mode)
        {
            case FxValue.Mode.Constant: panel.Children.Add(Indent(Fields(value.A, false, "a"))); break;
            case FxValue.Mode.Random:
                panel.Children.Add(Row(Loc.T("  min"), Fields(value.A, false, "a")));
                panel.Children.Add(Row(Loc.T("  max"), Fields(value.B, true, "b")));
                if (color) panel.Children.Add(Indent(Check(Loc.T("Each channel drawn apart"), value.PerChannel, on => { var v = value.Clone(); v.PerChannel = on; changed(v, ""); })));
                break;
            case FxValue.Mode.StartEnd:
                panel.Children.Add(Row(Loc.T("  start"), Fields(value.A, false, "a")));
                panel.Children.Add(Row(Loc.T("  end"), Fields(value.B, true, "b")));
                break;
            default:
                panel.Children.Add(Indent(CurveStrip(value, shown, color, editCurve)));
                break;
        }
        return panel;
    }

    private static FrameworkElement Indent(UIElement e) { var b = new Border { Child = e, Margin = new Thickness(LabelWidth + 8, 0, 0, 0) }; return b; }

    // A little picture of the curve; clicking it opens the curve editor.
    private static Button CurveStrip(VfxValue value, int channels, bool color, Action open)
    {
        var grid = new Grid { Height = 30, Background = Brush("FieldBackgroundBrush") };
        if (color && value.Keys.Count > 0)
        {
            var brush = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(1, 0) };
            foreach (var k in value.Keys) brush.GradientStops.Add(new GradientStop { Offset = k.Time, Color = ToColor(MathF.Pow(Math.Clamp(k.Value[0], 0, 1), 1 / 2.2f), MathF.Pow(Math.Clamp(k.Value[1], 0, 1), 1 / 2.2f), MathF.Pow(Math.Clamp(k.Value[2], 0, 1), 1 / 2.2f)) });
            grid.Children.Add(new Microsoft.UI.Xaml.Shapes.Rectangle { Fill = brush });
        }
        else
        {
            float lo = float.MaxValue, hi = float.MinValue;
            foreach (var k in value.Keys) for (int c = 0; c < channels; c++) { lo = MathF.Min(lo, k.Value[c]); hi = MathF.Max(hi, k.Value[c]); }
            if (hi - lo < 1e-4f) hi = lo + 1;
            var box = new Viewbox { Stretch = Stretch.Fill };
            var inner = new Canvas { Width = 100, Height = 30 };
            for (int c = 0; c < channels; c++)
            {
                var line = new Microsoft.UI.Xaml.Shapes.Polyline { Stroke = new SolidColorBrush(channels == 1 ? Colors.White : AxisColors[c]), StrokeThickness = 1.5 };
                foreach (var k in value.Keys) line.Points.Add(new(k.Time * 100, 27 - (k.Value[c] - lo) / (hi - lo) * 24));
                inner.Children.Add(line);
            }
            box.Child = inner; grid.Children.Add(box);
        }
        grid.Children.Add(new TextBlock { Text = Loc.F("{0} keys · edit", value.Keys.Count), FontSize = 10.5, Foreground = Brush("TextSecondaryBrush"), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 4, 1) });
        var button = new Button { Content = grid, Padding = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
        ToolTipService.SetToolTip(button, Loc.T("Edit the curve below"));
        button.Click += (_, _) => open();
        return button;
    }

    // One short line for a value in the stack (what it is set to).
    public static string Summary(VfxValue v, int channels, string unit = "")
    {
        string F(float x) => x.ToString(Math.Abs(x) >= 100 ? "0" : Math.Abs(x) >= 10 ? "0.#" : "0.##", System.Globalization.CultureInfo.InvariantCulture);
        string Vec(float[] a) => v.Uniform || channels == 1 ? F(a[0]) : string.Join(" ", a.Take(Math.Min(channels, 3)).Select(F));
        string u = unit.Length > 0 && unit != "turns" ? " " + unit : "";
        return v.Mode switch
        {
            FxValue.Mode.Random => $"{Vec(v.A)} – {Vec(v.B)}{u}",
            FxValue.Mode.StartEnd => $"{Vec(v.A)} → {Vec(v.B)}{u}",
            FxValue.Mode.Curve => Loc.F("curve, {0} keys", v.Keys.Count),
            _ => Vec(v.A) + u
        };
    }

    public static Windows.UI.Text.FontWeight SemiBold => FontWeights.SemiBold;
}
