// SPDX-License-Identifier: GPL-3.0-only
// The rows of the light settings.
// A row: the changed bar (3 epx, the value differs from the look), the label, its control (a slider and a typed field
// with its unit, a switch, a segmented choice, a colour, the channels or a resource), and ↺ back to the look.
// A row never writes: it reports to its section, which previews during a drag (LightDraft) and writes once on release.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using NCWE.Core;
using NCWE.Render;

namespace NCWE.Studio;

// What a row shows: the value (null when the lights differ), the range of a mixed number, whether it is changed from
// the look and the look's value, and whether the selection can be edited.
internal sealed record RowState(object? Value, double RangeMin, double RangeMax, bool Changed, object? LookValue, bool Editable, string? Note = null);

// How a row reports an edit: the field, the value, and whether it is final (released, typed) or a drag step.
internal delegate void RowEdit(string key, object value, bool final, bool relative);

internal abstract class LightRow
{
	public readonly LightField Field;

	public readonly Grid Root = new() { ColumnSpacing = 6, MinHeight = 30 };

	protected readonly RowEdit Edit;

	protected readonly Action<string> Reset;

	private readonly Border _bar = new() { Width = 3, CornerRadius = new CornerRadius(1.5), Margin = new Thickness(0, 4, 0, 4) };

	private readonly TextBlock _label;

	private readonly Button _reset;

	protected readonly TextBlock Hint = new() { FontSize = 11, TextWrapping = TextWrapping.WrapWholeWords, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 2) };

	protected readonly Grid Control = new() { ColumnSpacing = 6 };

	protected RowState State = new(null, 0, 0, false, null, true);

	public FrameworkElement Element => Root;

	protected LightRow(LightField field, RowEdit edit, Action<string> reset)
	{
		Field = field;
		// Any edit from the row makes its next Show write again: a refused value must come back on screen.
		Edit = (key, value, final, relative) => { _shown = false; edit(key, value, final, relative); };
		Reset = reset;
		Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
		Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
		Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
		Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		_label = new TextBlock { Text = field.Label, FontSize = 12, TextWrapping = TextWrapping.WrapWholeWords, VerticalAlignment = VerticalAlignment.Center, Foreground = LightUi.Brush("TextSecondaryBrush") };
		// The label wraps in its column, its mark beside it (a horizontal StackPanel would give it no width to wrap in).
		var label = new Grid { ColumnSpacing = 3, VerticalAlignment = VerticalAlignment.Center };
		label.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		label.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		label.Children.Add(_label);
		// The marks: eye-off when the 3D view does not draw the field, "?" when no source explains it.
		if (field.Mark == Mark.NotDrawn)
		{
			var eye = new FontIcon { Glyph = "", FontSize = 11, Foreground = LightUi.Brush("TextTertiaryBrush") };
			ToolTipService.SetToolTip(eye, L.T("Not drawn in the 3D view: judge it in game."));
			Grid.SetColumn(eye, 1);
			label.Children.Add(eye);
		}
		else if (field.Mark == Mark.Unknown)
		{
			var q = new TextBlock { Text = "?", FontSize = 11, FontWeight = FontWeights.Bold, Foreground = LightUi.Amber };
			ToolTipService.SetToolTip(q, L.T("Stored in the node; no source explains how the game uses it. Not drawn."));
			Grid.SetColumn(q, 1);
			label.Children.Add(q);
		}
		if (field.Hint != null)
		{
			ToolTipService.SetToolTip(_label, field.Hint);
		}
		_reset = new Button
		{
			Width = 26, Height = 26, Padding = new Thickness(0), BorderThickness = new Thickness(0), Background = LightUi.Clear,
			Content = new FontIcon { Glyph = "", FontSize = 13 }, Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Center,
		};
		_reset.Click += (_, _) => Reset(Field.Key);
		Grid.SetColumn(_bar, 0);
		Grid.SetColumn(label, 1);
		Grid.SetColumn(Control, 2);
		Grid.SetColumn(_reset, 3);
		Grid.SetRow(Hint, 1);
		Grid.SetColumn(Hint, 2);
		Grid.SetColumnSpan(Hint, 2);
		Root.Children.Add(_bar);
		Root.Children.Add(label);
		Root.Children.Add(Control);
		Root.Children.Add(_reset);
		Root.Children.Add(Hint);
	}

	private bool _shown;

	// A drag showed values the state does not hold: the next Show writes again.
	protected void Invalidate() => _shown = false;

	public void Show(RowState state)
	{
		// The same state again: nothing is written. The section refreshes at each document edit, a move or a turn of an
		// object included, and each property write is native WinUI work.
		if (_shown && state == State)
		{
			return;
		}
		_shown = true;
		State = state;
		// Changed from the look: the bar and the label in primary ink, ↺ shown (shape and brightness, never colour alone).
		_bar.Background = state.Changed ? LightUi.Changed : LightUi.Clear;
		_label.Foreground = LightUi.Brush(state.Changed ? "TextPrimaryBrush" : "TextSecondaryBrush");
		_reset.Visibility = state.Changed && state.Editable ? Visibility.Visible : Visibility.Collapsed;
		if (state.Changed)
		{
			string tip = L.F("Back to the preset: {0}", LightUi.Format(Field, state.LookValue));
			ToolTipService.SetToolTip(_reset, tip);
			AutomationProperties.SetName(_reset, tip);
		}
		Control.IsHitTestVisible = state.Editable;
		Control.Opacity = state.Editable ? 1 : 0.6;
		ShowValue(state);
	}

	protected abstract void ShowValue(RowState state);

	protected void SetHint(string? text)
	{
		Hint.Text = text ?? "";
		Hint.Foreground = LightUi.Brush("TextSecondaryBrush");
		Hint.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
	}

	public static LightRow Create(LightField f, RowEdit edit, Action<string> reset) => f.Kind switch
	{
		FieldKind.Number or FieldKind.Whole => new NumberRow(f, edit, reset),
		FieldKind.Flag => new FlagRow(f, edit, reset),
		FieldKind.Choice => new ChoiceRow(f, edit, reset),
		FieldKind.Colour => new ColourRow(f, edit, reset),
		FieldKind.Channels => new ChannelsRow(f, edit, reset),
		_ => new ResourceRow(f, edit, reset),
	};
}

// A number: slider and typed field, one value. The slider previews while it is dragged and writes on release; arrow
// keys on it and a typed value write at once. Values past the slider's range pin its thumb in amber.
internal class NumberRow : LightRow
{
	protected readonly Slider Slider;

	protected readonly NumberBox Box;

	protected readonly TextBlock UnitText;

	private readonly double _lo, _hi;

	private bool _dragging, _setting;

	public Func<double, double>? Readout;

	public NumberRow(LightField f, RowEdit edit, Action<string> reset) : base(f, edit, reset)
	{
		(_lo, _hi) = LightUi.SliderRange(f);
		Slider = new Slider
		{
			Minimum = ToSlider(_lo), Maximum = ToSlider(_hi), StepFrequency = f.Log ? 0.005 : f.Kind == FieldKind.Whole ? 1 : (_hi - _lo) / 200,
			IsThumbToolTipEnabled = false, VerticalAlignment = VerticalAlignment.Center, MinWidth = 60,
		};
		AutomationProperties.SetName(Slider, f.Label);
		Box = new NumberBox
		{
			Minimum = f.Min, Maximum = f.Max, SmallChange = LightUi.Step(f), LargeChange = LightUi.Step(f) * 10,
			SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden,
			ValidationMode = NumberBoxValidationMode.InvalidInputOverwritten,
			Width = 84, FontSize = 12, PlaceholderText = "—",
			NumberFormatter = LightUi.Formatter(f),
		};
		AutomationProperties.SetName(Box, f.Label);
		UnitText = new TextBlock { Text = f.Unit, FontSize = 12, MinWidth = 18, VerticalAlignment = VerticalAlignment.Center, Foreground = LightUi.Brush("TextSecondaryBrush") };
		Control.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		Control.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		Control.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		Grid.SetColumn(Box, 1);
		Grid.SetColumn(UnitText, 2);
		Control.Children.Add(Slider);
		Control.Children.Add(Box);
		Control.Children.Add(UnitText);
		// Narrow (a 300 px sidebar): the typed field keeps its line, the slider takes the full width under it, instead
		// of shrinking to a few pixels beside the field.
		Control.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		Control.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		Root.SizeChanged += (_, e) => Narrow(e.NewSize.Width < NarrowWidth);
		Slider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => _dragging = true), true);
		Slider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => EndDrag()), true);
		Slider.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, _) => EndDrag()), true);
		Slider.ValueChanged += (_, e) =>
		{
			if (_setting)
			{
				return;
			}
			double v = Snap(FromSlider(e.NewValue));
			_setting = true;
			Box.Value = v;
			_setting = false;
			Edit(Field.Key, v, !_dragging, relative: true);
		};
		Box.ValueChanged += (_, e) =>
		{
			if (!_setting && !double.IsNaN(e.NewValue))
			{
				Edit(Field.Key, Math.Clamp(e.NewValue, Field.Min, Field.Max), true, relative: false);
			}
		};
	}

	private const double NarrowWidth = 330;

	private bool _narrow;

	private int _sliderColumn;

	private void Narrow(bool narrow)
	{
		if (narrow == _narrow)
		{
			return;
		}
		_narrow = narrow;
		if (narrow)
		{
			_sliderColumn = Grid.GetColumn(Slider);
			Grid.SetRow(Slider, 1);
			Grid.SetColumn(Slider, 0);
			Grid.SetColumnSpan(Slider, Control.ColumnDefinitions.Count);
		}
		else
		{
			Grid.SetRow(Slider, 0);
			Grid.SetColumn(Slider, _sliderColumn);
			Grid.SetColumnSpan(Slider, 1);
		}
	}

	private void EndDrag()
	{
		if (!_dragging)
		{
			return;
		}
		_dragging = false;
		Edit(Field.Key, Snap(FromSlider(Slider.Value)), true, relative: true);
	}

	// A value shown by a diagram or a 3D handle drag: the slider and the field follow without reporting.
	public void Follow(double v)
	{
		Invalidate();
		_setting = true;
		Box.Value = v;
		Slider.Value = ToSlider(Math.Clamp(v, _lo, _hi));
		_setting = false;
	}

	protected override void ShowValue(RowState s)
	{
		if (_dragging)
		{
			return;
		}
		_setting = true;
		try
		{
			Box.PlaceholderText = "—";
			if (s.Value is double auto && Field.Auto && auto < 0)
			{
				// −1 is "auto" for this field: the field shows the word, the slider rests at its start.
				Box.Value = double.NaN;
				Box.PlaceholderText = L.T("auto");
				Slider.Value = ToSlider(_lo);
				SetHint(s.Note);
			}
			else if (s.Value is double v)
			{
				Box.Value = v;
				Slider.Value = ToSlider(Math.Clamp(v, _lo, _hi));
				bool past = v > _hi || v < _lo;
				Slider.Foreground = past ? LightUi.AmberBrush : null;
				string? note = past ? L.T("Past the slider's range: the typed value applies.") : null;
				if (Readout != null)
				{
					note = Readout(v) is double cd && double.IsFinite(cd) ? L.F("≈ {0} cd (the preview's formula)", cd.ToString("#,0.#", L.Culture)) + (note != null ? " · " + note : "") : note;
				}
				SetHint(Join(note, s.Note));
			}
			else
			{
				Box.Value = double.NaN;
				Slider.Value = ToSlider((s.RangeMin + s.RangeMax) / 2);
				SetHint(Join(L.F("{0} to {1} {2}", LightUi.Number(Field, s.RangeMin), LightUi.Number(Field, s.RangeMax), Field.Unit).TrimEnd(), s.Note));
			}
		}
		finally
		{
			_setting = false;
		}
	}

	private static string? Join(string? a, string? b) => string.IsNullOrEmpty(a) ? b : string.IsNullOrEmpty(b) ? a : a + " · " + b;

	private double Snap(double v) => Field.Kind == FieldKind.Whole ? Math.Round(v) : Math.Round(v, LightUi.Digits(Field) + (Field.Log ? 1 : 0));

	private double ToSlider(double v) => Field.Log ? Math.Log10(Math.Max(v, 1e-4)) : v;

	private double FromSlider(double p) => Field.Log ? Math.Pow(10, p) : p;
}

// Intensity: a number in the light's unit, with the unit menu. Choosing a unit converts the number so the light keeps
// its brightness; Alt+choose keeps the number. Lux shows disabled, "for directional lights".
internal sealed class IntensityRow : NumberRow
{
	private readonly DropDownButton _unit;

	private readonly MenuFlyout _menu = new();

	public Func<string, double>? InUnit;

	public IntensityRow(LightField f, RowEdit edit, Action<string> reset) : base(f, edit, reset)
	{
		Control.Children.Remove(UnitText);
		_unit = new DropDownButton { Content = "lm", FontSize = 12, Padding = new Thickness(6, 2, 4, 2), MinWidth = 48, Flyout = _menu };
		AutomationProperties.SetName(_unit, L.T("Unit"));
		Grid.SetColumn(_unit, 2);
		Control.Children.Add(_unit);
		_menu.Opening += (_, _) => BuildMenu();
	}

	public string Unit { get; private set; } = LightStore.Lumen;

	public void ShowUnit(string unit)
	{
		// The formatter is a new WinRT object: made again only when the unit changes, never at each refresh.
		if (unit == Unit && Box.NumberFormatter != null)
		{
			return;
		}
		Unit = unit;
		_unit.Content = LightStore.ChoiceLabel(unit);
		Box.NumberFormatter = LightUi.Formatter(Field, unit == LightStore.Ev100 ? 2 : unit == LightStore.Lumen ? 0 : 2);
	}

	private void BuildMenu()
	{
		_menu.Items.Clear();
		foreach (string u in new[] { LightStore.Lumen, LightStore.Watt, LightStore.Nit, LightStore.Ev100 })
		{
			double n = InUnit?.Invoke(u) ?? double.NaN;
			var item = new ToggleMenuFlyoutItem { Text = LightStore.ChoiceLabel(u) + (double.IsFinite(n) ? "   " + n.ToString(u == LightStore.Ev100 ? "0.00" : "#,0.###", L.Culture) : ""), IsChecked = u == Unit };
			string unit = u;
			item.Click += (_, _) =>
			{
				bool alt = (LightUi.KeyDown(Windows.System.VirtualKey.Menu));
				Edit("unit", unit, true, relative: alt);
			};
			_menu.Items.Add(item);
		}
		_menu.Items.Add(new MenuFlyoutItem { Text = L.T("lux: for directional lights"), IsEnabled = false });
		_menu.Items.Add(new MenuFlyoutSeparator());
		_menu.Items.Add(new MenuFlyoutItem { Text = L.T("Alt+choose keeps the number"), IsEnabled = false });
	}
}

// A switch.
internal sealed class FlagRow : LightRow
{
	private readonly ToggleSwitch _switch = LightUi.Switch();

	private bool _setting;

	public FlagRow(LightField f, RowEdit edit, Action<string> reset) : base(f, edit, reset)
	{
		_switch.HorizontalAlignment = HorizontalAlignment.Left;
		AutomationProperties.SetName(_switch, f.Label);
		Control.Children.Add(_switch);
		_switch.Toggled += (_, _) =>
		{
			if (!_setting)
			{
				Edit(Field.Key, _switch.IsOn, true, false);
			}
		};
	}

	protected override void ShowValue(RowState s)
	{
		_setting = true;
		_switch.IsOn = s.Value is true;
		_setting = false;
		SetHint(s.Value == null ? L.T("Mixed: on for some lights") : s.Note);
	}
}

// A choice: segmented buttons up to four options, a drop-down beyond (or in a narrow sidebar).
internal sealed class ChoiceRow : LightRow
{
	private readonly Segments? _segments;

	private readonly ComboBox? _combo;

	private bool _setting;

	public ChoiceRow(LightField f, RowEdit edit, Action<string> reset) : base(f, edit, reset)
	{
		string[] choices = f.Choices ?? Array.Empty<string>();
		if (choices.Length <= 5 && f.Key != "unit")
		{
			_segments = new Segments(choices, v => Edit(Field.Key, v, true, false));
			Control.Children.Add(_segments.Panel);
		}
		else
		{
			_combo = new ComboBox { FontSize = 12, MinWidth = 120, ItemsSource = choices.Select(LightStore.ChoiceLabel).ToList() };
			AutomationProperties.SetName(_combo, f.Label);
			_combo.SelectionChanged += (_, _) =>
			{
				if (!_setting && _combo.SelectedIndex >= 0)
				{
					Edit(Field.Key, choices[_combo.SelectedIndex], true, false);
				}
			};
			Control.Children.Add(_combo);
		}
	}

	protected override void ShowValue(RowState s)
	{
		_setting = true;
		_segments?.Select(s.Value as string);
		if (_combo != null)
		{
			_combo.SelectedIndex = Array.IndexOf(Field.Choices ?? Array.Empty<string>(), s.Value as string);
		}
		_setting = false;
		SetHint(s.Value == null ? L.T("Mixed") : s.Note);
	}
}

// Exclusive buttons side by side: the selected one on the accent's soft ground, its label bold.
internal sealed class Segments
{
	// A flow, not a row: in a narrow sidebar the buttons go to a second line instead of being cut at the edge.
	public readonly FlowPanel Panel = new() { Spacing = 0, RowSpacing = 2 };

	private readonly List<(ToggleButton Button, string Value)> _items = new();

	// glyph: an icon before each label (the light types), or none.
	public Segments(IEnumerable<string> values, Action<string> chosen, Func<string, string>? label = null, Func<string, string>? glyph = null)
	{
		foreach (string v in values)
		{
			string text = (label ?? LightStore.ChoiceLabel)(v);
			object content = glyph == null ? text : new StackPanel
			{
				Orientation = Orientation.Horizontal, Spacing = 6,
				Children = { new FontIcon { Glyph = glyph(v), FontSize = 12 }, new TextBlock { Text = text } },
			};
			var b = new ToggleButton { Content = content, FontSize = 12, CornerRadius = new CornerRadius(0), Padding = new Thickness(9, 3, 9, 4), MinWidth = 0 };
			AutomationProperties.SetName(b, text);
			string value = v;
			b.Click += (_, _) => { Select(value); chosen(value); };
			_items.Add((b, v));
			Panel.Children.Add(b);
		}
		if (_items.Count > 0)
		{
			_items[0].Button.CornerRadius = new CornerRadius(4, 0, 0, 4);
			_items[^1].Button.CornerRadius = new CornerRadius(_items.Count == 1 ? 4 : 0, 4, 4, _items.Count == 1 ? 4 : 0);
		}
	}

	public void Select(string? value)
	{
		foreach (var (b, v) in _items)
		{
			bool on = string.Equals(v, value, StringComparison.OrdinalIgnoreCase);
			b.IsChecked = on;
			b.FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
		}
	}
}

// The colour filter: a swatch that opens a colour picker, and its hex.
internal sealed class ColourRow : LightRow
{
	private readonly Border _swatch = new() { Width = 40, Height = 22, CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(1) };

	private readonly TextBox _hex = new() { FontSize = 12, Width = 84, MaxLength = 7 };

	private readonly ColorPicker _picker = new() { IsAlphaEnabled = false, IsMoreButtonVisible = false, IsColorSliderVisible = true, IsHexInputVisible = true };

	private bool _setting;

	public ColourRow(LightField f, RowEdit edit, Action<string> reset) : base(f, edit, reset)
	{
		_swatch.BorderBrush = LightUi.Brush("HairlineBrush");
		var flyout = new Flyout { Content = _picker };
		var button = new Button { Padding = new Thickness(2), Content = _swatch, Flyout = flyout };
		AutomationProperties.SetName(button, f.Label);
		flyout.Closed += (_, _) =>
		{
			Color c = _picker.Color;
			Edit(Field.Key, $"#{c.R:X2}{c.G:X2}{c.B:X2}", true, false);
		};
		_hex.LostFocus += (_, _) => CommitHex();
		_hex.KeyDown += (_, e) =>
		{
			if (e.Key == Windows.System.VirtualKey.Enter)
			{
				CommitHex();
			}
		};
		Control.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { button, _hex } });
	}

	private void CommitHex()
	{
		if (!_setting && LightStore.ParseHex(_hex.Text) is { } v)
		{
			Edit(Field.Key, LightStore.Hex(v), true, false);
		}
	}

	protected override void ShowValue(RowState s)
	{
		_setting = true;
		string hex = s.Value as string ?? "";
		_hex.Text = s.Value == null ? "—" : hex;
		if (LightStore.ParseHex(hex) is { } c)
		{
			Color color = Color.FromArgb(255, (byte)Math.Round(c.X * 255), (byte)Math.Round(c.Y * 255), (byte)Math.Round(c.Z * 255));
			_swatch.Background = new SolidColorBrush(color);
			_picker.Color = color;
		}
		_setting = false;
		SetHint(s.Note);
	}
}

// Light channels: World, 1 to 8, Character, Player (rendLightChannel; LC_Automated is kept as the light has it).
internal sealed class ChannelsRow : LightRow
{
	private static readonly (string Label, int Bit)[] Bits =
		Enumerable.Range(0, 8).Select(i => ((i + 1).ToString(CultureInfo.InvariantCulture), 1 << i)).Prepend(("World", 0x100)).Concat(new[] { ("Character", 0x200), ("Player", 0x400) }).ToArray();

	private readonly List<(ToggleButton Button, int Bit)> _buttons = new();

	private int _mask;

	public ChannelsRow(LightField f, RowEdit edit, Action<string> reset) : base(f, edit, reset)
	{
		// One flow for World, 1 to 8, Characters and Player: it wraps where the row is narrow.
		var panel = new FlowPanel { Spacing = 2, RowSpacing = 2 };
		foreach (var (label, bit) in Bits)
		{
			string text = label switch { "World" => L.T("World"), "Character" => L.T("Characters"), "Player" => L.T("Player"), _ => label };
			var b = new ToggleButton { Content = text, FontSize = 11, Padding = new Thickness(6, 2, 6, 3), MinWidth = 26 };
			ToolTipService.SetToolTip(b, label.Length == 1 ? L.F("Channel {0}", label) : text);
			int value = bit;
			b.Click += (_, _) =>
			{
				_mask = b.IsChecked == true ? _mask | value : _mask & ~value;
				Edit(Field.Key, (double)_mask, true, false);
			};
			_buttons.Add((b, bit));
			panel.Children.Add(b);
		}
		Control.Children.Add(panel);
	}

	protected override void ShowValue(RowState s)
	{
		_mask = s.Value is double d ? (int)d : 0;
		foreach (var (b, bit) in _buttons)
		{
			b.IsChecked = (_mask & bit) != 0;
		}
		SetHint(s.Value == null ? L.T("Mixed: each light keeps its own until you click") : s.Note);
	}
}

// A resource path (IES profile): typed, applied on Enter or when the field loses focus.
internal sealed class ResourceRow : LightRow
{
	private readonly TextBox _text = new() { FontSize = 12, PlaceholderText = L.T("none") };

	public ResourceRow(LightField f, RowEdit edit, Action<string> reset) : base(f, edit, reset)
	{
		AutomationProperties.SetName(_text, f.Label);
		_text.LostFocus += (_, _) => Edit(Field.Key, _text.Text.Trim(), true, false);
		_text.KeyDown += (_, e) =>
		{
			if (e.Key == Windows.System.VirtualKey.Enter)
			{
				Edit(Field.Key, _text.Text.Trim(), true, false);
			}
		};
		Control.Children.Add(_text);
	}

	protected override void ShowValue(RowState s)
	{
		if (!object.ReferenceEquals(FocusManager.GetFocusedElement(_text.XamlRoot), _text))
		{
			_text.Text = s.Value as string ?? "";
		}
		SetHint(s.Note);
	}
}

// Shared look of the light settings: Studio's own brushes, and a few added colours.
internal static class LightUi
{
	public static readonly SolidColorBrush Clear = new(Color.FromArgb(0, 0, 0, 0));

	// Segoe Fluent Icons' search glyph.
	public const string Search = "";

	public static readonly SolidColorBrush Changed = new(Color.FromArgb(255, 0x5A, 0x97, 0xDE));

	public static readonly SolidColorBrush Drag = new(Color.FromArgb(255, 0x74, 0xA9, 0xE6));

	public static readonly SolidColorBrush Amber = new(Color.FromArgb(255, 0xE8, 0xB8, 0x60));

	public static readonly SolidColorBrush AmberBrush = Amber;

	public static readonly SolidColorBrush DiagramGround = new(Color.FromArgb(255, 0x17, 0x18, 0x1B));

	public static readonly SolidColorBrush InsetGround = new(Color.FromArgb(255, 0x12, 0x13, 0x15));

	public static Brush Brush(string key) => (Brush)Application.Current.Resources[key];

	public static ToggleSwitch Switch()
	{
		var s = new ToggleSwitch { OnContent = "", OffContent = "", MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
		s.Resources["ToggleSwitchThemeMinWidth"] = 0.0;
		s.Resources["ToggleSwitchPreContentMargin"] = 0.0;
		s.Resources["ToggleSwitchPostContentMargin"] = 0.0;
		return s;
	}

	// Win32 key state: InputKeyboardSource and PointerPoint live in a projection NCWE.Render does not reference.
	public static bool KeyDown(Windows.System.VirtualKey key) => (GetKeyState((int)key) & 0x8000) != 0;

	[System.Runtime.InteropServices.DllImport("user32.dll")]
	private static extern short GetKeyState(int key);

	// PointerRoutedEventArgs.GetCurrentPoint(relativeTo).Position.
	public static Windows.Foundation.Point PositionIn(PointerRoutedEventArgs e, UIElement relativeTo) => e.GetCurrentPoint(relativeTo).Position;

	// The slider's range: the field's, narrowed where the field allows far more than a light uses.
	public static (double, double) SliderRange(LightField f) => f.Key switch
	{
		"intensity" => (1, 100000),
		"radius" => (0.1, 100),
		"temperature" => (1000, 12000),
		"shadowFadeDistance" or "shadowFadeRange" => (0, 100),
		"autoHideDistance" => (-1, 500),
		"rtxdiShadowStartingDistance" => (-1, 200),
		"sourceRadius" => (0.01, 2),
		"capsuleLength" => (0, 20),
		_ => (f.Min, f.Max),
	};

	public static double Step(LightField f) => f.Kind == FieldKind.Whole ? 1 : f.Max - f.Min > 100 ? 1 : f.Max - f.Min > 5 ? 0.1 : 0.01;

	public static int Digits(LightField f) => f.Kind == FieldKind.Whole || f.Unit is "°" or "K" or "%" ? 0 : f.Key is "intensity" ? 0 : f.Max - f.Min > 100 ? 1 : 2;

	public static Windows.Globalization.NumberFormatting.DecimalFormatter Formatter(LightField f, int? digits = null)
	{
		int d = digits ?? Digits(f);
		return new Windows.Globalization.NumberFormatting.DecimalFormatter
		{
			FractionDigits = d, IntegerDigits = 1, IsGrouped = true,
			NumberRounder = new Windows.Globalization.NumberFormatting.IncrementNumberRounder { Increment = d == 0 ? 1 : Math.Pow(10, -d) },
		};
	}

	public static string Number(LightField f, double v) => v.ToString(Digits(f) == 0 ? "#,0" : Digits(f) == 1 ? "#,0.0" : "#,0.00", L.Culture);

	public static string Format(LightField f, object? v) => v switch
	{
		double d when f.Auto && d < 0 => L.T("auto"),
		double d when f.Key == "temperature" && d <= 0 => L.T("off"),
		double d => (Number(f, d) + " " + f.Unit).TrimEnd(),
		bool b => b ? L.T("on") : L.T("off"),
		string s when f.Kind == FieldKind.Choice => LightStore.ChoiceLabel(s),
		string s => s.Length == 0 ? L.T("none") : s,
		_ => "—",
	};
}
