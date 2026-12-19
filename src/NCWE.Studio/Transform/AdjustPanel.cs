// SPDX-License-Identifier: GPL-3.0-only
// The Adjust panel at the bottom left of the 3D view, where an
// operation's parameters live while it runs, as Blender's panel of the last operation.
// An operation registers its modes with AddMode: a tile each (icon and name), the body shown under the tiles, and
// what Appliquer and Annuler do. Repeat registers Line, Grid, Circle, Path and Zone; the gap fill adds its own.
// The panel owns its header, the tiles, Appliquer and Annuler; Enter and Esc reach the operation through its own
// key handling, F9 folds and unfolds the panel. Open shows it on a mode, Close hides it.
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NCWE.Core;
using NCWE.Render;

namespace NCWE.Studio;

public static class AdjustPanel
{
	private const string Part = "adjust";

	public const double Width = 430;

	private sealed record Mode(string Id, string Glyph, Func<string> Name, Func<FrameworkElement> Body, Action Apply, Action Cancel, Func<bool>? Available, Button Tile)
	{
		// A mode that names its own apply button; SetApplyText from another operation then leaves it alone.
		public Func<string>? ApplyLabel { get; init; }
	}

	private static readonly List<Mode> Modes = new();

	private static readonly Border Root = new()
	{
		Width = Width,
		HorizontalAlignment = HorizontalAlignment.Left,
		VerticalAlignment = VerticalAlignment.Bottom,
		Margin = new Thickness(12, 0, 0, 36),
		CornerRadius = new CornerRadius(6),
		BorderThickness = new Thickness(1),
		Visibility = Visibility.Collapsed,
	};

	private static readonly FontIcon TitleIcon = new() { FontSize = 13 };

	private static readonly TextBlock Title = new() { FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };

	private static readonly TextBlock Tag = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };

	private static readonly TextBlock Hint = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };

	private static readonly FontIcon Chevron = new() { Glyph = "", FontSize = 10 };

	private static readonly Grid Tiles = new() { ColumnSpacing = 2 };

	private static readonly ContentControl BodyHost = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };

	private static readonly ScrollViewer Scroll = new() { Content = BodyHost, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Disabled };

	private static readonly StackPanel Folding = new() { Spacing = 10, Padding = new Thickness(10, 0, 10, 10) };

	private static readonly Button ApplyButton = new() { HorizontalAlignment = HorizontalAlignment.Stretch };

	private static readonly TextBlock ApplyText = new() { FontSize = 12 };

	private static Mode? _current;

	private static FrameworkElement? _area;

	private static bool _folded;

	public static bool IsOpen => Root.Visibility == Visibility.Visible;

	public static string? Current => _current?.Id;

	public static bool Folded => _folded;

	// Raised when a tile changes the mode, with the new mode's id.
	public static event Action<string>? ModeChanged;

	// One tile of the panel. body is asked for each time the mode opens; available, when given, hides the tile while
	// it answers false.
	public static void AddMode(string id, string glyph, Func<string> name, Func<FrameworkElement> body, Action apply, Action cancel, Func<bool>? available = null,
		Func<string>? applyLabel = null)
	{
		if (Modes.Any(m => m.Id == id))
		{
			throw new ArgumentException($"adjust mode “{id}” added twice");
		}
		var tile = new Button { HorizontalAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(2, 6, 2, 6), BorderThickness = new Thickness(0) };
		var content = new StackPanel { Spacing = 3, HorizontalAlignment = HorizontalAlignment.Center };
		content.Children.Add(new FontIcon { Glyph = glyph, FontSize = 16 });
		var label = new TextBlock { FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
		content.Children.Add(label);
		tile.Content = content;
		var mode = new Mode(id, glyph, name, body, apply, cancel, available, tile) { ApplyLabel = applyLabel };
		tile.Click += (_, _) => Guard("choose " + id, () =>
		{
			Show(mode);
			ModeChanged?.Invoke(id);
		});
		tile.Tag = label;
		Modes.Add(mode);
		LayoutTiles();
	}

	// The panel on that mode, unfolded unless the user folded it.
	public static void Open(string id)
	{
		Mode mode = Modes.FirstOrDefault(m => m.Id == id) ?? throw new ArgumentException($"no adjust mode “{id}”");
		Show(mode);
	}

	public static void Close()
	{
		Root.Visibility = Visibility.Collapsed;
		_current = null;
	}

	// The header's text beside the title, e.g. the number of copies.
	public static void SetTag(string text) => Tag.Text = text;

	public static void SetApplyText(string text)
	{
		if (_current?.ApplyLabel == null)
		{
			ApplyText.Text = text;
		}
	}

	// The header's title follows the mode's name, which may change with its fields.
	public static void Refresh()
	{
		if (_current != null)
		{
			Title.Text = _current.Name();
			LayoutTiles();
		}
	}

	public static void Fold(bool folded)
	{
		_folded = folded;
		Folding.Visibility = folded ? Visibility.Collapsed : Visibility.Visible;
		Chevron.Glyph = folded ? "" : "";
	}

	// From the operation's key handling: F9 folds or unfolds an open panel. True when taken.
	public static bool Key(Windows.System.VirtualKey key)
	{
		if (key != Windows.System.VirtualKey.F9 || !IsOpen)
		{
			return false;
		}
		Fold(!_folded);
		return true;
	}

	// From RepeatSection.Attach: the panel goes on top of the 3D view, in the view's row of ViewportArea.
	internal static void Attach(MainWindow window)
	{
		Grid area = window.ViewportArea
			?? throw new MissingFieldException(window.GetType().FullName, "ViewportArea");
		_area = area;
		Root.Background = Brush("FlyoutPresenterBackground", "PaneBrush", "SolidBackgroundFillColorBaseBrush");
		Root.BorderBrush = Brush("HairlineBrush", "CardStrokeColorDefaultBrush");
		Tag.Foreground = Brush("AccentTextFillColorPrimaryBrush", "TextSecondaryBrush");
		Hint.Foreground = Brush("TextSecondaryBrush", "TextFillColorSecondaryBrush");
		Hint.Text = L.T("F9 · ↵ apply · Esc cancel");

		var fold = new Button { Content = Chevron, Padding = new Thickness(6, 4, 6, 4), Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)), BorderThickness = new Thickness(0) };
		ToolTipService.SetToolTip(fold, L.T("Fold or unfold the panel (F9)"));
		fold.Click += (_, _) => Guard("fold", () => Fold(!_folded));
		var head = new Grid { Padding = new Thickness(4, 6, 10, 6), ColumnSpacing = 6 };
		head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
		title.Children.Add(TitleIcon);
		title.Children.Add(Title);
		Grid.SetColumn(title, 1);
		Grid.SetColumn(Tag, 2);
		Grid.SetColumn(Hint, 4);
		head.Children.Add(fold);
		head.Children.Add(title);
		head.Children.Add(Tag);
		head.Children.Add(Hint);

		if (Application.Current.Resources.TryGetValue("AccentButtonStyle", out object? accent) && accent is Style style)
		{
			ApplyButton.Style = style;
		}
		var applyContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
		applyContent.Children.Add(new FontIcon { Glyph = "", FontSize = 12 });
		applyContent.Children.Add(ApplyText);
		ApplyText.Text = L.T("Apply");
		ApplyButton.Content = applyContent;
		ApplyButton.Click += (_, _) => Guard("apply", () => _current?.Apply());
		var cancel = new Button { Content = L.T("Cancel") };
		cancel.Click += (_, _) => Guard("cancel", () => _current?.Cancel());
		var buttons = new Grid { ColumnSpacing = 6 };
		buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		Grid.SetColumn(cancel, 1);
		buttons.Children.Add(ApplyButton);
		buttons.Children.Add(cancel);

		Folding.Children.Add(Tiles);
		Folding.Children.Add(Scroll);
		Folding.Children.Add(buttons);
		var all = new StackPanel();
		all.Children.Add(head);
		all.Children.Add(Folding);
		Root.Child = all;
		// The view's row: the last one, below the tool header's row when ui/ToolHeader added it.
		Grid.SetRow(Root, Math.Max(0, area.RowDefinitions.Count - 1));
		// Above the 3D view and the floating toolbar, under Studio's radial menu (100).
		Canvas.SetZIndex(Root, 90);
		area.Children.Add(Root);
		area.SizeChanged += (_, e) => Scroll.MaxHeight = Math.Max(160, e.NewSize.Height - 220);
		StudioLog.Info(Part, "adjust panel attached at the bottom left of the 3D view");
	}

	private static void Show(Mode mode)
	{
		_current = mode;
		Title.Text = mode.Name();
		if (mode.ApplyLabel != null)
		{
			ApplyText.Text = mode.ApplyLabel();
		}
		TitleIcon.Glyph = mode.Glyph;
		BodyHost.Content = mode.Body();
		LayoutTiles();
		Fold(_folded);
		if (_area != null)
		{
			Grid.SetRow(Root, Math.Max(0, (_area as Grid)!.RowDefinitions.Count - 1));
		}
		Root.Visibility = Visibility.Visible;
		// Once laid out: where the panel landed, for the log.
		EventHandler<object>? laid = null;
		laid = (_, _) => Guard("report", () =>
		{
			Root.LayoutUpdated -= laid;
			Grid? area = _area as Grid;
			StudioLog.Info(Part, $"open on {mode.Id}: {Root.ActualWidth:0}×{Root.ActualHeight:0} at row {Grid.GetRow(Root)} of {area?.RowDefinitions.Count}, "
				+ $"child {area?.Children.IndexOf(Root)} of {area?.Children.Count}, area {area?.ActualWidth:0}×{area?.ActualHeight:0}");
		});
		Root.LayoutUpdated += laid;
	}

	// The tiles of the available modes, the current one filled and underlined.
	private static void LayoutTiles()
	{
		Tiles.Children.Clear();
		Tiles.ColumnDefinitions.Clear();
		Brush on = Brush("AccentFillColorDefaultBrush", "AccentButtonBackground");
		Brush onText = Brush("TextOnAccentFillColorPrimaryBrush", "AccentButtonForeground");
		Brush off = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
		Brush offText = Brush("TextSecondaryBrush", "TextFillColorSecondaryBrush");
		// The tiles of the current operation only: a mode's operation is its id up to the first dot ("repeat.line").
		string group = Group(_current?.Id);
		foreach (Mode m in Modes.Where(m => Group(m.Id) == group && m.Available?.Invoke() != false))
		{
			bool current = m == _current;
			((TextBlock)m.Tile.Tag).Text = ShortName(m);
			m.Tile.Background = current ? on : off;
			m.Tile.Foreground = current ? onText : offText;
			Tiles.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
			Grid.SetColumn(m.Tile, Tiles.ColumnDefinitions.Count - 1);
			Tiles.Children.Add(m.Tile);
		}
		// A lone tile chooses nothing.
		Tiles.Visibility = Tiles.Children.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
	}

	private static string Group(string? id) => id == null ? "" : id.IndexOf('.') is int dot and > 0 ? id[..dot] : id;

	private static string ShortName(Mode m)
	{
		string name = m.Name();
		int dot = name.LastIndexOf(" · ", StringComparison.Ordinal);
		return dot < 0 ? name : name[(dot + 3)..];
	}

	// A label dragged sideways changes its number, as in Blender: a step of the box's SmallChange every 6 pixels,
	// Shift a tenth of it.
	public static void Scrub(FrameworkElement label, NumberBox box)
	{
		double? startX = null, startValue = null;
		uint pointer = 0;
		label.PointerPressed += (_, e) => Guard("scrub start", () =>
		{
			startX = X(e);
			startValue = double.IsFinite(box.Value) ? box.Value : 0;
			pointer = e.Pointer.PointerId;
			label.CapturePointer(e.Pointer);
			e.Handled = true;
		});
		label.PointerMoved += (_, e) => Guard("scrub", () =>
		{
			if (startX is not { } x0 || startValue is not { } v0 || e.Pointer.PointerId != pointer)
			{
				return;
			}
			double steps = Math.Round((X(e) - x0) / 6);
			double fine = e.KeyModifiers.HasFlag(Windows.System.VirtualKeyModifiers.Shift) ? 0.1 : 1;
			box.Value = Math.Clamp(v0 + steps * box.SmallChange * fine, box.Minimum, box.Maximum);
			e.Handled = true;
		});
		void End()
		{
			startX = null;
			startValue = null;
		}
		label.PointerReleased += (_, _) => End();
		label.PointerCaptureLost += (_, _) => End();
		ToolTipService.SetToolTip(label, L.T("Drag sideways to change the number. Shift: finer"));
	}

	private static double X(Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e) => e.GetCurrentPoint(null).Position.X;

	// The first of the keys that the resources hold, transparent when none: a missing theme key never breaks the panel.
	private static Brush Brush(params string[] keys)
	{
		foreach (string key in keys)
		{
			if (Application.Current.Resources.TryGetValue(key, out object? b) && b is Brush brush)
			{
				return brush;
			}
		}
		StudioLog.Warn(Part, $"no brush among {string.Join(", ", keys)}: transparent");
		return new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
	}

	private static void Guard(string what, Action action)
	{
		try
		{
			action();
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, $"{what} failed", ex);
		}
	}
}
