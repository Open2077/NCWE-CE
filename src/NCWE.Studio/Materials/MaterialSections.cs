// SPDX-License-Identifier: GPL-3.0-only
// The material sheet's Base chain, Values and Layers sections, read only. Data: MaterialValues.cs. A chain level opens in the sheet (Enter or a click), Alt+Left comes back to the
// slot's own material. Values open on "Set here"; each says what it replaces and where; "All" overlays the shader's
// defaults from the bottom up. A texture missing from the project's textures or the game's archives is flagged in
// words, with a glyph, a bar and a colour, so it reads without colour vision.
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using NCWE.Core;
using Windows.UI;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

internal sealed record ShownSheet(SlotFact Fact, SheetFacts Sheet, ChainFacts Chain);

internal static partial class MaterialSheet
{
	private static ShownSheet? _shown;

	// What the sheet shows: a material read from the picker, else the open slot's own.
	private static ShownSheet? Showing => _reading ?? _shown;

	// The chain level the sheet shows: 0 is the slot's own material.
	private static int _level;

	private static bool _allValues;

	private static string _filter = "";

	private static TextBox? _filterBox;

	private static int _missing;

	private static void ShowLevel(StudioSession s, int level)
	{
		if (Showing is not { } shown || level < 0 || level >= shown.Chain.Levels.Count || level == _level)
		{
			return;
		}
		_level = level;
		_filter = "";
		_allValues = level > 0 && shown.Chain.Levels[level].Role == LevelRole.Shader;
		BuildSheet(s);
		StudioLog.Info(Part, $"chain level {level} shown: {shown.Chain.Levels[level].Name}");
	}

	// ---- Base chain ---------------------------------------------------------------------------------

	private static FrameworkElement ChainSection(StudioSession s, ShownSheet shown)
	{
		IReadOnlyList<ChainLevel> levels = shown.Chain.Levels;
		bool shader = levels.Count > 0 && levels[^1].Role == LevelRole.Shader;
		string count = levels.Any(l => l.Error != null) ? L.F("{0} level(s), the chain stops on an error", levels.Count)
			: shader ? L.F("{0} level(s), down to the game shader", levels.Count) : L.F("{0} level(s)", levels.Count);
		var body = new StackPanel { Padding = new Thickness(0, 0, 0, 8) };
		foreach (ChainLevel level in levels)
		{
			body.Children.Add(ChainRow(s, level));
		}
		return Section("chain", Glyphs.Chain, L.T("Base chain"), count, null, body);
	}

	private static FrameworkElement ChainRow(StudioSession s, ChainLevel level)
	{
		bool shown = level.Depth == _level;
		var grid = new Grid { MinHeight = 36, Padding = new Thickness(16, 4, 8, 4), ColumnSpacing = 8, Background = Transparent() };
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(112) });
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });
		string glyph = level.Error != null ? Glyphs.Warning : shown ? Glyphs.Level : level.Role == LevelRole.Shader ? Glyphs.Shader : Glyphs.Document;
		grid.Children.Add(Icon(glyph, 13, level.Error != null ? "DangerBrush" : "TextSecondaryBrush"));
		string label = level.Role switch
		{
			LevelRole.This => L.T("This material"),
			LevelRole.Shader => L.T("Shader"),
			_ => level.Depth == 1 ? L.T("Base") : L.F("Base {0}", level.Depth),
		};
		var labelText = new TextBlock { Text = label, FontSize = 12, Foreground = Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center };
		Grid.SetColumn(labelText, 1);
		grid.Children.Add(labelText);
		var name = new TextBlock { FontSize = 13, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
		name.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = level.Name, FontFamily = Font("MonoFont"), FontWeight = shown ? FontWeights.SemiBold : FontWeights.SemiLight, Foreground = level.Path != null && !shown ? Hex("#74A9E6") : Brush("TextPrimaryBrush") });
		if (level.Error != null)
		{
			name.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = "  " + level.Error, FontSize = 12, Foreground = Hex("#F08C8C") });
		}
		else if (level.Where.Length > 0)
		{
			name.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = "  " + level.Where, FontSize = 12, Foreground = Brush("TextSecondaryBrush") });
		}
		ToolTipService.SetToolTip(name, (level.Path ?? level.Name) + (level.Error != null ? "\n" + level.Error : ""));
		Grid.SetColumn(name, 2);
		grid.Children.Add(name);
		var sets = new TextBlock
		{
			Text = level.Error != null ? "" : level.Role == LevelRole.Shader ? L.F("{0} values", level.Sets.Length) : L.F("sets {0}", level.Sets.Length),
			FontSize = 12,
			Foreground = Brush("TextSecondaryBrush"),
			VerticalAlignment = VerticalAlignment.Center,
		};
		Grid.SetColumn(sets, 3);
		grid.Children.Add(sets);
		bool opens = !shown && level.Error == null;
		if (opens)
		{
			Button open = IconButton(Glyphs.Right, level.Depth == 0 ? L.T("Back to this material (Alt+Left)") : L.F("Show {0} in the sheet", level.Name));
			open.Click += (_, _) => Guard("open level", () => ShowLevel(s, level.Depth));
			Grid.SetColumn(open, 4);
			grid.Children.Add(open);
		}
		Hover(grid, () => false);
		var root = new ContentControl { Content = grid, IsTabStop = true, UseSystemFocusVisuals = true, HorizontalContentAlignment = HorizontalAlignment.Stretch, Tag = level };
		AutomationProperties.SetName(root, label + ": " + level.Name + (level.Error != null ? ", " + level.Error : ""));
		if (opens)
		{
			root.Tapped += (_, e) => Guard("open level", () =>
			{
				if (e.OriginalSource is DependencyObject source && InsideButton(source, root))
				{
					return;
				}
				ShowLevel(s, level.Depth);
			});
		}
		return root;
	}

	// The identity of a chain level opened in the sheet: read only, with the way back.
	private static FrameworkElement LevelIdentity(StudioSession s, ShownSheet shown)
	{
		ChainLevel level = shown.Chain.Levels[_level];
		var panel = new StackPanel { Background = Brush("PaneHeaderBrush"), Padding = new Thickness(16, 12, 16, 14), Spacing = 6 };
		Button back = TextButton("", L.F("Back to {0}", shown.Sheet.Title), L.T("Back to the slot's material (Alt+Left)"));
		back.HorizontalAlignment = HorizontalAlignment.Left;
		back.Margin = new Thickness(-8, 0, 0, 4);
		back.Click += (_, _) => Guard("back", () => ShowLevel(s, 0));
		panel.Children.Add(back);
		var titleLine = new Grid { ColumnSpacing = 4 };
		titleLine.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		titleLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		var title = new TextBlock { Text = level.Name, FontSize = 20, LineHeight = 28, FontWeight = FontWeights.SemiBold, Foreground = Brush("TextPrimaryBrush"), TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis };
		ToolTipService.SetToolTip(title, level.Path ?? level.Name);
		titleLine.Children.Add(title);
		Button copy = CopyButton(s, () => level.Path ?? level.Name, L.F("Copy: {0}", level.Path ?? level.Name));
		Grid.SetColumn(copy, 1);
		titleLine.Children.Add(copy);
		panel.Children.Add(titleLine);
		string kind = level.Role == LevelRole.Shader ? L.F("The game shader at the bottom of {0}'s chain · {1} values", shown.Sheet.Title, level.Sets.Length)
			: L.F("Base {0} of {1} · {2}", level.Depth, shown.Sheet.Title, level.Where);
		panel.Children.Add(Fact(level.Role == LevelRole.Shader ? Glyphs.Shader : Glyphs.Chain, new TextBlock { Text = kind, FontSize = 14, LineHeight = 20, Foreground = Brush("TextPrimaryBrush"), TextWrapping = TextWrapping.Wrap }));
		panel.Children.Add(Fact(Glyphs.Lock, new TextBlock { Text = L.T("Read only: a level of the chain is read here. Create an instance from the slot to change a value."), FontSize = 13, Foreground = Brush("TextSecondaryBrush"), TextWrapping = TextWrapping.Wrap }));
		return panel;
	}

	// ---- Values -------------------------------------------------------------------------------------

	// Made anew with each Values section: an element has one parent, and a rebuild makes a new section.
	private static StackPanel ValueRows = new();

	private static FrameworkElement ValuesSection(StudioSession s, ShownSheet shown)
	{
		List<ValueFact> values = MaterialValues.Values(s, shown.Chain.Levels, _level);
		int setHere = values.Count(v => v.Depth == _level);
		ValueRows = new StackPanel();
		var body = new StackPanel { Padding = new Thickness(0, 0, 0, 8) };
		// Set here and All stay together; the filter goes under them when the section is narrow.
		var bar = new FlowPanel { Margin = new Thickness(16, 0, 8, 8), Spacing = 12, RowSpacing = 8 };
		var choices = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
		Button here = Choice(L.F("Set here {0}", setHere), !_allValues);
		Button all = Choice(L.F("All {0}", values.Count), _allValues);
		choices.Children.Add(here);
		choices.Children.Add(all);
		bar.Children.Add(choices);
		_filterBox = new TextBox { PlaceholderText = L.T("Filter values (Ctrl+F)"), Text = _filter, Height = 28, MinHeight = 28, FontSize = 13, Width = 200, Padding = new Thickness(8, 4, 8, 4), VerticalAlignment = VerticalAlignment.Center };
		AutomationProperties.SetName(_filterBox, L.T("Filter values"));
		TextBox filterBox = _filterBox;
		filterBox.Tag = new FieldKey("filter", () => filterBox.Text = "");
		filterBox.LostFocus += (_, _) => Guard("filter left", () => FieldLeft(s));
		bar.Children.Add(_filterBox);
		body.Children.Add(bar);
		body.Children.Add(ValueRows);
		here.Click += (_, _) => Guard("set here", () => { _allValues = false; Restyle(here, all); FillValues(s, values); });
		all.Click += (_, _) => Guard("all values", () => { _allValues = true; Restyle(here, all); FillValues(s, values); });
		_filterBox.TextChanged += (_, _) => Guard("filter", () => { _filter = _filterBox.Text.Trim(); FillValues(s, values); });
		FillValues(s, values);
		void Restyle(Button a, Button b)
		{
			Chosen(a, !_allValues);
			Chosen(b, _allValues);
		}
		return Section("values", Glyphs.Values, L.T("Values"), L.F("{0} set here · {1} in all", setHere, values.Count), null, body);
	}

	// "Set here / All": the chosen one takes the accent fill with dark text.
	private static Button Choice(string label, bool chosen)
	{
		var b = new Button { Content = label, Height = 28, FontSize = 12, Padding = new Thickness(10, 0, 10, 0), CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(0) };
		Chosen(b, chosen);
		return b;
	}

	private static void Chosen(Button b, bool chosen)
	{
		if (chosen)
		{
			Colors(b, Hex("#5A97DE"), Hex("#4F8BD0"), Hex("#4680C2"), Hex("#0A1220"), Hex("#0A1220"));
			b.FontWeight = FontWeights.SemiBold;
		}
		else
		{
			Colors(b, Hex("#2A2C31"), Hex("#33363C"), Hex("#33363C"), Brush("TextPrimaryBrush"), new SolidColorBrush(Color.FromArgb(255, 255, 255, 255)));
			b.FontWeight = FontWeights.Normal;
		}
	}

	private static void FillValues(StudioSession s, List<ValueFact> values)
	{
		ValueRows.Children.Clear();
		IEnumerable<ValueFact> shown = _allValues ? values : values.Where(v => v.Depth == _level);
		if (_filter.Length > 0)
		{
			shown = shown.Where(v => v.Value.Name.Contains(_filter, StringComparison.OrdinalIgnoreCase) || MaterialValues.FullText(v.Value).Contains(_filter, StringComparison.OrdinalIgnoreCase));
		}
		ValueFact[] list = shown.ToArray();
		foreach (ValueFact v in list)
		{
			ValueRows.Children.Add(ValueRow(s, v));
		}
		int setHere = values.Count(v => v.Depth == _level);
		if (list.Length == 0 && _filter.Length > 0)
		{
			ValueRows.Children.Add(FootLine(L.F("No value named “{0}”.", _filter), L.T("Clear the filter"), () => { _filterBox!.Text = ""; }));
		}
		else if (list.Length == 0 && !_allValues)
		{
			ValueRows.Children.Add(FootLine(L.T("Nothing set here: every value comes from its base."), L.F("Show all {0}", values.Count), () => ShowAll(s, values)));
		}
		else if (!_allValues && values.Count > setHere && _filter.Length == 0)
		{
			ValueRows.Children.Add(FootLine(L.F("The other {0} values come from the base and the shader.", values.Count - setHere), L.F("Show all {0}", values.Count), () => ShowAll(s, values)));
		}
	}

	private static void ShowAll(StudioSession s, List<ValueFact> values)
	{
		_allValues = true;
		BuildSheet(s);
	}

	private static FrameworkElement FootLine(string text, string link, Action action)
	{
		var go = new HyperlinkButton { Content = link, FontSize = 12, Padding = new Thickness(4, 0, 4, 0), Foreground = Hex("#74A9E6") };
		go.Click += (_, _) => Guard("values foot", action);
		// The link goes under the sentence when the section is narrow.
		return new FlowPanel
		{
			Spacing = 4,
			RowSpacing = 2,
			Margin = new Thickness(40, 6, 8, 4),
			Children = { new TextBlock { Text = text, FontSize = 12, Foreground = Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 380 }, go },
		};
	}

	private static FrameworkElement ValueRow(StudioSession s, ValueFact v)
	{
		bool here = v.Depth == _level;
		MaterialParameter p = v.Value;
		var grid = new Grid { MinHeight = 40, Padding = new Thickness(0, 4, 8, 4), ColumnSpacing = 8, Background = Transparent() };
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2) });
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
		var nameColumn = new ColumnDefinition { Width = new GridLength(140) };
		grid.ColumnDefinitions.Add(nameColumn);
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		grid.SizeChanged += (_, e) => nameColumn.Width = new GridLength(e.NewSize.Width < 460 ? 96 : 140);
		if (here || v.Missing)
		{
			grid.Children.Add(new Rectangle { Fill = v.Missing ? Hex("#E06C6C") : Brush("TextPrimaryBrush") });
		}
		FontIcon glyph = Icon(v.Missing ? Glyphs.Warning : MaterialValues.Glyph(p), 13, v.Missing ? "DangerBrush" : "TextSecondaryBrush");
		glyph.HorizontalAlignment = HorizontalAlignment.Right;
		Grid.SetColumn(glyph, 1);
		grid.Children.Add(glyph);
		var name = new TextBlock
		{
			Text = p.Name,
			FontSize = 12,
			FontWeight = here ? FontWeights.SemiBold : FontWeights.Normal,
			Foreground = v.Missing ? Hex("#F08C8C") : Brush(here ? "TextPrimaryBrush" : "TextSecondaryBrush"),
			VerticalAlignment = VerticalAlignment.Center,
			TextTrimming = TextTrimming.CharacterEllipsis,
			Margin = new Thickness(8, 0, 0, 0),
		};
		ToolTipService.SetToolTip(name, p.Name);
		Grid.SetColumn(name, 2);
		grid.Children.Add(name);

		var value = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
		// The swatch, then the value or its editor in the rest of the column.
		var line = new Grid { ColumnSpacing = 8 };
		line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		if (p.Type == MaterialParameterType.Color && !p.Numbers.IsDefault && p.Numbers.Length >= 3)
		{
			line.Children.Add(new Border { Width = 16, Height = 16, CornerRadius = new CornerRadius(2), BorderBrush = Brush("HairlineBrush"), BorderThickness = new Thickness(1), Background = new SolidColorBrush(Color.FromArgb(255, Byte(p.Numbers[0]), Byte(p.Numbers[1]), Byte(p.Numbers[2]))), VerticalAlignment = VerticalAlignment.Center });
		}
		else if (v.Missing)
		{
			line.Children.Add(Checker());
		}
		var text = new TextBlock { Text = MaterialValues.Text(p), FontSize = 13, FontFamily = Font("MonoFont"), FontWeight = FontWeights.SemiLight, Foreground = Brush(here ? "TextPrimaryBrush" : "TextSecondaryBrush"), TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 300, HorizontalAlignment = HorizontalAlignment.Left };
		ToolTipService.SetToolTip(text, MaterialValues.FullText(p));
		bool editable = Showing is { } sheet && Editable(s, sheet);
		var error = new TextBlock { FontSize = 12, Foreground = Hex("#F08C8C"), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
		FrameworkElement shownValue = editable && here ? ValueEditor(s, Showing!, v, error) : text;
		Grid.SetColumn(shownValue, 1);
		line.Children.Add(shownValue);
		value.Children.Add(line);
		value.Children.Add(error);
		if (v.Missing)
		{
			value.Children.Add(new TextBlock { Text = p.File != null ? L.T("Missing from the project's textures: drawn grey.") : L.T("Not in the game's archives: drawn grey."), FontSize = 12, Foreground = Hex("#F08C8C"), TextWrapping = TextWrapping.Wrap });
		}
		if (here)
		{
			string replaces = v.Replaces != null ? L.F("replaces {0} · {1}", MaterialValues.Text(v.Replaces), v.ReplacesWhere) : L.T("replaces none · shader");
			value.Children.Add(new TextBlock { Text = replaces, FontSize = 12, Foreground = Brush("TextSecondaryBrush"), TextTrimming = TextTrimming.CharacterEllipsis });
		}
		Grid.SetColumn(value, 3);
		grid.Children.Add(value);
		var origin = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
		if (editable && !here && p.Type != MaterialParameterType.Resource || editable && !here && p.IsTexture)
		{
			origin.Children.Add(new TextBlock { Text = Capital(v.Origin), FontSize = 12, Foreground = Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center });
			origin.Children.Add(SetHere(s, Showing!, v));
		}
		else
		{
			if (editable && here)
			{
				origin.Children.Add(ResetValue(s, Showing!, v));
			}
			origin.Children.Add(new TextBlock { Text = here ? L.T("Set here") : Capital(v.Origin), FontSize = 12, Foreground = Brush(here ? "TextPrimaryBrush" : "TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center });
		}
		Grid.SetColumn(origin, 4);
		grid.Children.Add(origin);
		Hover(grid, () => false);
		AutomationProperties.SetName(grid, p.Name + ": " + MaterialValues.Text(p) + ", " + v.Origin);
		return grid;
	}

	private static string Capital(string text) => text.Length == 0 ? text : char.ToUpper(text[0], L.Culture) + text[1..];

	private static byte Byte(float channel) => (byte)Math.Clamp(MathF.Round(channel), 0, 255);

	// The swatch of a missing texture: a grey checker, as it is drawn.
	private static FrameworkElement Checker()
	{
		var grid = new Grid { Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center };
		grid.RowDefinitions.Add(new RowDefinition());
		grid.RowDefinitions.Add(new RowDefinition());
		grid.ColumnDefinitions.Add(new ColumnDefinition());
		grid.ColumnDefinitions.Add(new ColumnDefinition());
		for (int i = 0; i < 4; i++)
		{
			var cell = new Rectangle { Fill = Hex(i is 0 or 3 ? "#808590" : "#45484F") };
			Grid.SetRow(cell, i / 2);
			Grid.SetColumn(cell, i % 2);
			grid.Children.Add(cell);
		}
		return grid;
	}

	// ---- Layers -------------------------------------------------------------------------------------

	private static FrameworkElement LayersSection(ShownSheet shown)
	{
		var body = new StackPanel { Padding = new Thickness(0, 0, 0, 8) };
		if (shown.Chain.LayersError != null)
		{
			body.Children.Add(new TextBlock { Text = shown.Chain.LayersError, FontSize = 12, Foreground = Brush("TextSecondaryBrush"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(16, 0, 16, 6) });
		}
		foreach (LayerFact l in shown.Chain.Layers)
		{
			var grid = new Grid { MinHeight = 36, Padding = new Thickness(16, 4, 8, 4), ColumnSpacing = 8, Background = Transparent() };
			grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(128) });
			grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
			grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
			grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
			grid.Children.Add(new TextBlock { Text = l.Number == 1 ? L.T("Layer 1 · base") : L.F("Layer {0}", l.Number), FontSize = 12, Foreground = Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center });
			var swatch = new Border
			{
				Width = 16,
				Height = 16,
				CornerRadius = new CornerRadius(2),
				BorderBrush = Brush("HairlineBrush"),
				BorderThickness = new Thickness(1),
				VerticalAlignment = VerticalAlignment.Center,
				Background = new SolidColorBrush(Color.FromArgb(255, Srgb(l.Color.X), Srgb(l.Color.Y), Srgb(l.Color.Z))),
			};
			Grid.SetColumn(swatch, 1);
			grid.Children.Add(swatch);
			var name = new TextBlock { Text = l.Name, FontSize = 13, FontFamily = Font("MonoFont"), FontWeight = FontWeights.SemiLight, Foreground = Brush("TextPrimaryBrush"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
			ToolTipService.SetToolTip(name, (l.Template ?? l.Name) + (l.ColorScale.Length > 0 ? "\n" + L.F("Colour: {0}", l.ColorScale) : "") + "\n" + L.F("Opacity {0}", l.Opacity.ToString("0.##", L.Culture)));
			Grid.SetColumn(name, 2);
			grid.Children.Add(name);
			var tile = new TextBlock { Text = "× " + l.Tile.ToString("0.#", L.Culture), FontSize = 12, Foreground = Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center };
			ToolTipService.SetToolTip(tile, L.T("Tiling of the layer"));
			Grid.SetColumn(tile, 3);
			grid.Children.Add(tile);
			Hover(grid, () => false);
			AutomationProperties.SetName(grid, L.F("Layer {0}", l.Number) + ": " + l.Name);
			body.Children.Add(grid);
		}
		return Section("layers", Glyphs.Layers, L.T("Layers"), L.F("{0}, from the base up", shown.Chain.Layers.Count), null, body);
	}

	// A layer's colour scale is linear: shown in sRGB, as the eye reads the swatch.
	private static byte Srgb(float linear)
	{
		float c = Math.Clamp(linear, 0f, 1f);
		float s = c <= 0.0031308f ? c * 12.92f : 1.055f * MathF.Pow(c, 1f / 2.4f) - 0.055f;
		return (byte)Math.Round(s * 255f);
	}
}
