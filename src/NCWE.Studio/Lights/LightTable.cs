// SPDX-License-Identifier: GPL-3.0-only
// The light table, a tab of the bottom dock.
// One row per project light: name, look, type, colour, intensity, radius, cone, shadows, channels and how many values
// it changes from its look; grouped by look or flat, sorted by any column, filtered by name or look. Its selection is
// Studio's: a click selects the light in Studio (Ctrl adds, Shift a range), and Studio's selection shows here.
// Bulk edit: click a cell of a selected row and type; every selected row takes it, in one undo step.
// 400 sets, *1.5 and /2 scale, +50 and -10 add, =-2 sets a negative value; a temperature cell takes a number (K) or
// a #hex colour; a cone cell takes the outer angle, or "inner/outer". "Compare in lm" shows every intensity in lumen.
// Host: a tab of the bottom dock (LibraryDock.AddTab); Ctrl+Shift+L opens
// the tab. Not yet: the game's lights in view.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using NCWE.Core;
using Windows.System;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

internal static class LightTable
{
	private const string Part = "lights";

	private const string TabId = "lights";

	private static readonly (string Key, string Title, double Width, bool Right)[] Columns =
	{
		("name", "Name", 230, false), ("look", "Look", 130, false), ("type", "Type", 110, false), ("colour", "Colour", 100, true),
		("intensity", "Intensity", 120, true), ("radius", "Radius", 80, true), ("cone", "Cone", 90, true), ("shadows", "Shadows", 70, false),
		("channels", "Channels", 90, false), ("changed", "Changed", 70, true),
	};

	private static StudioBridge? _studio;

	private static readonly Grid Root = new() { Padding = new Thickness(10, 6, 10, 6) };

	private static readonly StackPanel Body = new();

	private static readonly Grid Header = new() { Height = 26 };

	private static readonly TextBlock Count = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };

	private static readonly TextBlock Footer = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.WrapWholeWords };

	private static readonly TextBox Filter = new() { FontSize = 12, Width = 200, PlaceholderText = L.T("Filter by name or preset") };

	private static Segments? _grouping, _compare;

	private static bool _byLook = true, _inLumen;

	private static string _sort = "name";

	private static bool _descending;

	// The table is built again only when the view changed (filter, grouping, sort, unit, width: each sets _dirty),
	// the document changed, or the selection did. The tick compares these without building anything.
	private static bool _dirty = true;

	// A view change: built again at the next queued refresh.
	private static void Invalidate()
	{
		_dirty = true;
		LightEvents.Queue();
	}

	private static long _seenRevision;

	private static string[] _seenIds = Array.Empty<string>();

	private static List<string> _order = new();

	private static string? _editing;

	private static string? _anchor;

	public static void Attach(StudioBridge studio, Window window)
	{
		try
		{
			_studio = studio;
			Build();
			LibraryDock.AddTab(TabId, "", L.T("Lights"), L.T("The project's lights in a table: compare, sort, edit several at once (Ctrl+Shift+L)"), Root);
			if (window.Content is UIElement content)
			{
				content.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(OnKey), true);
			}
			// No poll: the table looks again on the change events (LightEvents) and when its tab comes into view.
			LightEvents.Attach();
			LightEvents.Changed += () => Guard("refresh", Refresh);
			Root.EffectiveViewportChanged += (_, _) => Guard("refresh", Refresh);
			StudioLog.Info(Part, "light table attached as a tab of the bottom dock (Ctrl+Shift+L)");
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "light table not attached", ex);
		}
	}

	private static StudioSession? Session => _studio?.Window.Session;

	// The table's tab is in view: read at each change event and each layout of its tab.
	private static bool Shown => LibraryDock.TabShown(TabId);

	private static void OnKey(object sender, KeyRoutedEventArgs e)
	{
		// Not while typing: a text field keeps its own keys (as the dock's keys do).
		object? focused = sender is UIElement u && u.XamlRoot != null ? FocusManager.GetFocusedElement(u.XamlRoot) : null;
		if (focused is TextBox or PasswordBox or RichEditBox or AutoSuggestBox || (focused as FrameworkElement)?.Parent is NumberBox)
		{
			return;
		}
		if (e.Key == VirtualKey.L && LightUi.KeyDown(VirtualKey.Control) && LightUi.KeyDown(VirtualKey.Shift) && !LightUi.KeyDown(VirtualKey.Menu))
		{
			Guard("key", () => LibraryDock.ShowTab(TabId));
			e.Handled = true;
		}
	}

	// ---- Building ----

	private static void Build()
	{
		Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
		Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		_grouping = new Segments(new[] { "look", "flat" }, v => Guard("group", () => { _byLook = v == "look"; Invalidate(); }), v => v == "look" ? L.T("By preset") : L.T("Flat"));
		_grouping.Select("look");
		Filter.TextChanged += (_, _) => Invalidate();
		var saveLook = new Button { FontSize = 12, Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { new FontIcon { Glyph = "", FontSize = 12 }, new TextBlock { Text = L.T("Save as preset") } } } };
		ToolTipService.SetToolTip(saveLook, L.T("A preset from the first selected light, followed by every selected light"));
		saveLook.Click += (_, _) => Guard("save look", AskLookName(saveLook));
		// The tool row flows by group, the most used first: the filter and its count, then the grouping, then Save as look.
		var bar = new FlowPanel { Spacing = 10, RowSpacing = 6, Margin = new Thickness(0, 0, 0, 6), Children = { new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { new FontIcon { Glyph = LightUi.Search, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Foreground = LightUi.Brush("TextSecondaryBrush") }, Filter, Count } }, _grouping.Panel, saveLook } };
		Root.Children.Add(bar);
		for (int i = 0; i < Columns.Length; i++)
		{
			Header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Columns[i].Width) });
			string key = Columns[i].Key;
			var title = new Button
			{
				Content = new TextBlock { Text = Title(key), FontSize = 11, Foreground = LightUi.Brush("TextSecondaryBrush") }, Padding = new Thickness(6, 2, 6, 2),
				Background = LightUi.Clear, BorderThickness = new Thickness(0), HorizontalAlignment = Columns[i].Right ? HorizontalAlignment.Right : HorizontalAlignment.Left,
			};
			title.Click += (_, _) => Guard("sort", () => { _descending = _sort == key && !_descending; _sort = key; Invalidate(); });
			Grid.SetColumn(title, i);
			Header.Children.Add(title);
		}
		Grid.SetRow(Header, 1);
		Root.Children.Add(Header);
		var scroll = new ScrollViewer { Content = Body, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Auto };
		Grid.SetRow(scroll, 2);
		Root.Children.Add(scroll);
		_compare = new Segments(new[] { "own", "lm" }, v => Guard("compare", () => { _inLumen = v == "lm"; Invalidate(); }), v => v == "own" ? L.T("own unit") : "lm");
		_compare.Select("own");
		// The footer flows: the selection line first (it wraps in a narrow dock), the unit switch after it.
		var foot = new FlowPanel { Margin = new Thickness(0, 6, 0, 0), Spacing = 12, RowSpacing = 4 };
		Footer.Foreground = LightUi.Brush("TextSecondaryBrush");
		var compareText = new TextBlock { Text = L.T("Intensity in"), FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Foreground = LightUi.Brush("TextSecondaryBrush") };
		foot.Children.Add(Footer);
		foot.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { compareText, _compare.Panel } });
		Grid.SetRow(foot, 3);
		Root.Children.Add(foot);
		// Narrow (a side dock): one row per light on two lines, without the column headers.
		Root.SizeChanged += (_, e) =>
		{
			bool compact = e.NewSize.Width < CompactWidth;
			if (compact != _compact)
			{
				_compact = compact;
				Header.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
				Invalidate();
			}
		};
	}

	private const double CompactWidth = 720;

	private static bool _compact;

	private static string Title(string key) => key switch
	{
		"name" => L.T("Name"), "look" => L.T("Preset"), "type" => L.T("Type"), "colour" => L.T("Colour"), "intensity" => L.T("Intensity"),
		"radius" => L.T("Radius"), "cone" => L.T("Cone"), "shadows" => L.T("Shadows"), "channels" => L.T("Channels"), _ => L.T("Changed"),
	};

	// ---- Rows ----

	private sealed record Row(AuthoredElement E, LightCarrier C, LightLook? Look, int Changed);

	private static bool SameIds(IReadOnlyList<string> ids)
	{
		if (ids.Count != _seenIds.Length)
		{
			return false;
		}
		for (int i = 0; i < ids.Count; i++)
		{
			if (!string.Equals(ids[i], _seenIds[i], StringComparison.Ordinal))
			{
				return false;
			}
		}
		return true;
	}

	private static void Refresh()
	{
		if (!Shown || Session is not { } s || _editing != null)
		{
			return;
		}
		EditorDocument doc = MaterialStudio.Document(s);
		IReadOnlyList<string> selected = MaterialStudio.SelectedIds(s);
		if (!_dirty && doc.Revision == _seenRevision && SameIds(selected))
		{
			return;
		}
		_dirty = false;
		_seenRevision = doc.Revision;
		_seenIds = selected.ToArray();
		var rows = doc.Project.Changes.Elements.Values
			.Where(e => e.Properties.Kind == ElementKind.Light)
			.Select(e => new Row(e, LightStore.Peek(e.Properties), LightStore.LookOf(e.Properties), LightStore.Changed(e.Properties).Count))
			.ToList();
		int total = rows.Count;
		string filter = Filter.Text.Trim();
		if (filter.Length > 0)
		{
			rows = rows.Where(r => r.E.Name.Contains(filter, StringComparison.CurrentCultureIgnoreCase) || (r.Look?.Name.Contains(filter, StringComparison.CurrentCultureIgnoreCase) ?? false)).ToList();
		}
		rows = Sorted(rows);
		var sel = new HashSet<string>(selected, StringComparer.Ordinal);
		Body.Children.Clear();
		_order = new List<string>();
		if (rows.Count == 0)
		{
			Body.Children.Add(new TextBlock
			{
				Text = total == 0 ? L.T("No light in this project yet. Add one with Add ▸ Lights, then tune it here or in the Inspector.") : L.T("No light matches the filter."),
				FontSize = 12, Margin = new Thickness(8, 12, 8, 12), Foreground = LightUi.Brush("TextSecondaryBrush"), TextWrapping = TextWrapping.WrapWholeWords,
			});
		}
		else if (_byLook)
		{
			foreach (var group in rows.GroupBy(r => r.Look?.Id ?? "").OrderBy(g => g.Key.Length == 0 ? 1 : 0).ThenBy(g => g.First().Look?.Name, StringComparer.CurrentCultureIgnoreCase))
			{
				LightLook? look = group.First().Look;
				Body.Children.Add(GroupRow(look, group.Select(r => r.E.Id).ToList(), s));
				foreach (Row r in group)
				{
					Body.Children.Add(RowOf(r, sel.Contains(r.E.Id), s));
					_order.Add(r.E.Id);
				}
			}
		}
		else
		{
			foreach (Row r in rows)
			{
				Body.Children.Add(RowOf(r, sel.Contains(r.E.Id), s));
				_order.Add(r.E.Id);
			}
		}
		Count.Text = L.F("Project {0}", total);
		int n = rows.Count(r => sel.Contains(r.E.Id));
		Footer.Text = _compact
			? L.F("{0} selected · Widen the dock to type in the cells, or edit the selection in the Inspector", n)
			: L.F("{0} selected · Type in a cell: every selected row takes it · *1.5 /2 +50 -10 scale and add, =-2 sets a negative value", n);
	}

	private static List<Row> Sorted(List<Row> rows)
	{
		Func<Row, object> key = _sort switch
		{
			"look" => r => r.Look?.Name ?? "",
			"type" => r => LightStore.Text(r.E.Properties, r.C, "type"),
			"colour" => r => (double)r.E.Properties.Temperature,
			"intensity" => r => _inLumen ? r.E.Properties.Intensity : LightStore.Number(r.E.Properties, r.C, "intensity"),
			"radius" => r => (double)r.E.Properties.Radius,
			"cone" => r => (double)r.E.Properties.OuterAngle,
			"shadows" => r => r.E.Properties.Shadows ? 1 : 0,
			"channels" => r => LightStore.Number(r.E.Properties, r.C, "lightChannel"),
			"changed" => r => r.Changed,
			_ => r => r.E.Name,
		};
		var ordered = _descending ? rows.OrderByDescending(key, Comparer<object>.Default) : rows.OrderBy(key, Comparer<object>.Default);
		return ordered.ThenBy(r => r.E.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
	}

	private static Grid NewRow(bool selected)
	{
		var g = new Grid { Height = 26, Background = selected ? new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x26, 0x2B, 0x33)) : LightUi.Clear };
		foreach (var c in Columns)
		{
			g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(c.Width) });
		}
		return g;
	}

	private static FrameworkElement GroupRow(LightLook? look, List<string> ids, StudioSession s)
	{
		Grid g = NewRow(false);
		if (_compact)
		{
			g.ColumnDefinitions.Clear();
		}
		var text = new TextBlock
		{
			Text = look == null ? L.F("No preset · {0}", ids.Count) : L.F("{0} · {1}", look.Name, ids.Count), FontSize = 12, FontWeight = FontWeights.SemiBold,
			VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), Foreground = LightUi.Brush("TextPrimaryBrush"),
		};
		Grid.SetColumnSpan(text, 3);
		g.Children.Add(text);
		g.Tapped += (_, _) => Guard("select look", () => Select(s, ids, LightUi.KeyDown(VirtualKey.Control)));
		ToolTipService.SetToolTip(g, L.T("Select the lights of this preset"));
		return g;
	}

	private static FrameworkElement RowOf(Row r, bool selected, StudioSession s)
	{
		ElementProperties p = r.E.Properties;
		Grid g = NewRow(selected);
		if (selected)
		{
			g.Children.Add(new Border { Width = 3, HorizontalAlignment = HorizontalAlignment.Left, Background = LightUi.Changed });
		}
		var changed = LightStore.Changed(p).ToHashSet(StringComparer.Ordinal);
		string unit = LightStore.Text(p, r.C, "unit");
		string intensity = _inLumen || unit == LightStore.Lumen
			? p.Intensity.ToString("#,0", L.Culture) + " lm"
			: LightStore.Number(p, r.C, "intensity").ToString(unit == LightStore.Ev100 ? "0.00" : "#,0.##", L.Culture) + " " + LightStore.ChoiceLabel(unit);
		string type = LightStore.ChoiceLabel(LightStore.Text(p, r.C, "type")) + (p.LightType == LightKind.Area ? " · " + LightStore.ChoiceLabel(LightStore.Text(p, r.C, "areaShape")).ToLowerInvariant() : "");
		string colour = p.Temperature > 0 ? p.Temperature.ToString("#,0", L.Culture) + " K" : LightStore.Hex(p.Color);
		string cone = p.LightType == LightKind.Spot ? $"{p.InnerAngle:0}/{p.OuterAngle:0}°" : "—";
		int mask = (int)LightStore.Number(p, r.C, "lightChannel");
		string channels = (mask & 0x100) != 0 ? L.T("World") : string.Join(" ", Enumerable.Range(0, 8).Where(i => (mask & (1 << i)) != 0).Select(i => (i + 1).ToString(CultureInfo.InvariantCulture)));
		var cells = new (string Key, string Text, bool Changed)[]
		{
			("name", r.E.Name, false), ("look", r.Look?.Name ?? "", false), ("type", type, changed.Contains("type")),
			("colour", colour, changed.Contains("temperature") || changed.Contains("color")), ("intensity", intensity, changed.Contains("intensity") || changed.Contains("unit")),
			("radius", p.Radius.ToString("0.00", L.Culture), changed.Contains("radius")), ("cone", cone, changed.Contains("outerAngle") || changed.Contains("innerAngle")),
			("shadows", p.Shadows ? L.T("On") : L.T("Off"), changed.Contains("enableLocalShadows")), ("channels", channels, changed.Contains("lightChannel")),
			("changed", r.Changed > 0 ? r.Changed.ToString(CultureInfo.InvariantCulture) : "", false),
		};
		if (_compact)
		{
			// Narrow: the name on its line with the look, the values on the line under it; a click still selects.
			var compact = new Grid { Padding = new Thickness(8, 4, 8, 4), RowSpacing = 1, Background = g.Background };
			compact.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
			compact.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
			compact.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
			compact.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
			var name = new TextBlock { Text = r.E.Name, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = LightUi.Brush("TextPrimaryBrush") };
			var lookName = new TextBlock { Text = r.Look?.Name ?? "", FontSize = 11, Margin = new Thickness(8, 0, 0, 0), Foreground = LightUi.Brush("TextSecondaryBrush") };
			string values = string.Join(" · ", new[] { type, colour, intensity, p.Radius.ToString("0.00", L.Culture) + " m", p.LightType == LightKind.Spot ? cone : "", r.Changed > 0 ? L.F("{0} changed", r.Changed) : "" }.Where(v => v.Length > 0));
			var line = new TextBlock { Text = values, FontSize = 11, TextWrapping = TextWrapping.WrapWholeWords, Foreground = LightUi.Brush("TextSecondaryBrush") };
			Grid.SetColumn(lookName, 1);
			Grid.SetRow(line, 1);
			Grid.SetColumnSpan(line, 2);
			compact.Children.Add(name);
			compact.Children.Add(lookName);
			compact.Children.Add(line);
			if (selected)
			{
				compact.Children.Add(new Border { Width = 3, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(-8, -4, 0, -4), Background = LightUi.Changed });
				Grid.SetRowSpan(compact.Children[^1] as FrameworkElement, 2);
			}
			ToolTipService.SetToolTip(compact, r.E.Name);
			compact.Tapped += (_, _) => Guard("select", () => Click(s, r.E.Id));
			compact.DoubleTapped += (_, _) => Guard("frame", () => s.FrameSelection());
			return compact;
		}
		for (int i = 0; i < cells.Length; i++)
		{
			var (key, text, isChanged) = cells[i];
			bool mono = key is not ("name" or "look" or "type" or "shadows" or "channels");
			var t = new TextBlock
			{
				Text = text, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
				HorizontalAlignment = Columns[i].Right ? HorizontalAlignment.Right : HorizontalAlignment.Left, Margin = new Thickness(8, 0, 8, 0),
				Foreground = LightUi.Brush(key is "look" ? "TextSecondaryBrush" : "TextPrimaryBrush"),
			};
			if (mono && Application.Current.Resources.TryGetValue("MonoFont", out object? font) && font is FontFamily ff)
			{
				t.FontFamily = ff;
			}
			ToolTipService.SetToolTip(t, text);
			var cell = new Grid { Background = LightUi.Clear };
			cell.Children.Add(t);
			if (isChanged)
			{
				cell.Children.Add(new Border { Width = 2, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(2, 5, 0, 5), Background = LightUi.Changed });
			}
			Grid.SetColumn(cell, i);
			g.Children.Add(cell);
			string id = r.E.Id;
			if (key is "colour" or "intensity" or "radius" or "cone" or "shadows")
			{
				cell.Tapped += (_, e) =>
				{
					if (selected && !LightUi.KeyDown(VirtualKey.Control) && !LightUi.KeyDown(VirtualKey.Shift))
					{
						Guard("edit cell", () => EditCell(s, cell, t, key, id));
						e.Handled = true;
					}
				};
			}
		}
		g.Tapped += (_, _) => Guard("select", () => Click(s, r.E.Id));
		g.DoubleTapped += (_, _) => Guard("frame", () => s.FrameSelection());
		return g;
	}

	private static void Click(StudioSession s, string id)
	{
		bool ctrl = LightUi.KeyDown(VirtualKey.Control), shift = LightUi.KeyDown(VirtualKey.Shift);
		if (shift && _anchor != null && _order.Contains(_anchor))
		{
			int a = _order.IndexOf(_anchor), b = _order.IndexOf(id);
			Select(s, _order.Skip(Math.Min(a, b)).Take(Math.Abs(a - b) + 1).ToList(), ctrl);
			return;
		}
		_anchor = id;
		if (ctrl)
		{
			s.ToggleSelect(id);
		}
		else
		{
			Select(s, new List<string> { id }, false);
		}
		Invalidate();
	}

	private static void Select(StudioSession s, List<string> ids, bool add)
	{
		IEnumerable<string> all = add ? MaterialStudio.SelectedIds(s).Concat(ids).Distinct() : ids;
		s.SelectMany(all.ToList(), true);
		Invalidate();
	}

	// ---- Bulk edit ----

	private static void EditCell(StudioSession s, Grid cell, TextBlock text, string key, string id)
	{
		var box = new TextBox { Text = "", PlaceholderText = text.Text, FontSize = 12, MinHeight = 0, Padding = new Thickness(6, 2, 6, 2), VerticalAlignment = VerticalAlignment.Center };
		text.Visibility = Visibility.Collapsed;
		cell.Children.Add(box);
		_editing = id;
		box.Focus(FocusState.Programmatic);
		bool done = false;
		void End(bool apply)
		{
			if (done)
			{
				return;
			}
			done = true;
			_editing = null;
			cell.Children.Remove(box);
			text.Visibility = Visibility.Visible;
			if (apply && box.Text.Trim().Length > 0)
			{
				Apply(s, key, box.Text.Trim());
			}
			Invalidate();
		}
		box.KeyDown += (_, e) =>
		{
			if (e.Key == VirtualKey.Enter)
			{
				Guard("bulk", () => End(true));
				e.Handled = true;
			}
			else if (e.Key == VirtualKey.Escape)
			{
				End(false);
				e.Handled = true;
			}
		};
		box.LostFocus += (_, _) => Guard("bulk", () => End(true));
	}

	// The typed text on every selected project light, one undo step; a value a light refuses stops all (Studio's
	// validation names it in the status bar).
	private static void Apply(StudioSession s, string key, string typed)
	{
		EditorDocument doc = MaterialStudio.Document(s);
		var next = new Dictionary<string, ElementProperties>(StringComparer.Ordinal);
		foreach (string id in MaterialStudio.SelectedIds(s))
		{
			if (!doc.Project.Changes.Elements.TryGetValue(id, out AuthoredElement? e) || e.Properties.Kind != ElementKind.Light)
			{
				continue;
			}
			ElementProperties? p = ApplyTo(e.Properties, key, typed);
			if (p == null)
			{
				LightEdit.Status(s, L.F("Not a value for this column: {0}", typed));
				return;
			}
			next[id] = p;
		}
		int n = LightEdit.CommitMany(s, next, L.F("Lights: {0} {1}", Title(key), typed));
		if (n > 0)
		{
			LightEdit.Status(s, L.F("{0} {1} on {2} lights (one undo step)", Title(key), typed, n));
		}
	}

	internal static ElementProperties? ApplyTo(ElementProperties p, string key, string typed)
	{
		switch (key)
		{
			case "shadows":
				string t = typed.ToLowerInvariant();
				bool? on = t is "on" or "1" or "yes" or "oui" or "true" ? true : t is "off" or "0" or "no" or "non" or "false" ? false : null;
				return on == null ? null : p with { Shadows = on.Value };
			case "colour" when typed.StartsWith('#'):
				return LightStore.ParseHex(typed) is { } c ? p with { Color = c, Temperature = -1 } : null;
			case "colour":
				return Bulk.TryApply(typed, p.Temperature > 0 ? p.Temperature : 0, out double k) ? p with { Temperature = (float)Math.Clamp(k, 1000, 40000) } : null;
			case "radius":
				return Bulk.TryApply(typed, p.Radius, out double r) ? p with { Radius = (float)Math.Clamp(r, 0.05, 1000) } : null;
			case "cone":
				string[] parts = typed.Split('/');
				if (parts.Length == 2 && Bulk.TryApply(parts[0], p.InnerAngle, out double inner) && Bulk.TryApply(parts[1], p.OuterAngle, out double outer))
				{
					return p with { InnerAngle = (float)Math.Clamp(Math.Min(inner, outer), 0, 179), OuterAngle = (float)Math.Clamp(outer, 1, 179) };
				}
				if (!Bulk.TryApply(typed, p.OuterAngle, out double o))
				{
					return null;
				}
				float clamped = (float)Math.Clamp(o, 1, 179);
				return p with { OuterAngle = clamped, InnerAngle = Math.Min(p.InnerAngle, clamped) };
			case "intensity":
				LightCarrier carrier = LightStore.Peek(p);
				if (_inLumen)
				{
					return Bulk.TryApply(typed, p.Intensity, out double lm) ? LightStore.Set(LightStore.Set(p, "unit", LightStore.Lumen), "intensity", Math.Clamp(lm, 0, 1000000)) : null;
				}
				return Bulk.TryApply(typed, LightStore.Number(p, carrier, "intensity"), out double v) ? LightStore.Set(p, "intensity", v) : null;
		}
		return null;
	}

	// Opens the dock on the table (the section header's key button, Ctrl+Shift+L).
	internal static void Open() => LibraryDock.ShowTab(TabId);

	// For the checks: a typed cell's bulk edit on Studio's selection.
	internal static void ApplySelected(StudioSession s, string key, string typed) => Apply(s, key, typed);

	// For the checks: the tab shown and rendered to a raw BGRA file.
	// width: the table laid out at that width (a 340 px side dock) for the capture, then given back to its zone.
	internal static async System.Threading.Tasks.Task Capture(string file, double width = double.NaN)
	{
		try
		{
			LibraryDock.ShowTab(TabId);
			Root.Width = width;
			Root.HorizontalAlignment = double.IsNaN(width) ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
			Invalidate();
			await System.Threading.Tasks.Task.Delay(300);
			Refresh();
			await System.Threading.Tasks.Task.Delay(300);
			var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
			await bitmap.RenderAsync(Root);
			Root.Width = double.NaN;
			Root.HorizontalAlignment = HorizontalAlignment.Stretch;
			byte[] pixels = System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.ToArray(await bitmap.GetPixelsAsync());
			await using var stream = System.IO.File.Create(file);
			stream.Write(BitConverter.GetBytes(bitmap.PixelWidth));
			stream.Write(BitConverter.GetBytes(bitmap.PixelHeight));
			stream.Write(pixels);
			StudioLog.Info(Part, $"check capture: {file} ({bitmap.PixelWidth} x {bitmap.PixelHeight})");
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "table check capture failed", ex);
		}
	}

	private static Action AskLookName(Button anchor) => () =>
	{
		if (Session is not { } s)
		{
			return;
		}
		EditorDocument doc = MaterialStudio.Document(s);
		var ids = MaterialStudio.SelectedIds(s).Where(id => doc.Project.Changes.Elements.TryGetValue(id, out AuthoredElement? e) && e.Properties.Kind == ElementKind.Light).ToList();
		if (ids.Count == 0)
		{
			LightEdit.Status(s, L.T("Select the lights that will follow the preset first."));
			return;
		}
		var box = new TextBox { PlaceholderText = L.T("Name of the preset"), Width = 220 };
		var ok = new Button { Content = L.T("Save"), Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
		var flyout = new Microsoft.UI.Xaml.Controls.Flyout { Content = new StackPanel { Spacing = 8, Children = { box, ok } } };
		void Done()
		{
			string name = box.Text.Trim();
			if (name.Length == 0)
			{
				return;
			}
			flyout.Hide();
			LightLook look = LightLookStore.New(name, doc.Project.Changes.Elements[ids[0]].Properties);
			int n = LightEdit.CommitMany(s, ids.ToDictionary(id => id, id => LightStore.ApplyLook(doc.Project.Changes.Elements[id].Properties, look)), L.F("Light: new preset {0}", name));
			LightEdit.Status(s, L.F("Preset saved: {0} lights follow it", n));
			Invalidate();
		}
		ok.Click += (_, _) => Guard("save look", Done);
		box.KeyDown += (_, e) =>
		{
			if (e.Key == VirtualKey.Enter)
			{
				Guard("save look", Done);
			}
		};
		flyout.ShowAt(anchor);
		box.Focus(FocusState.Programmatic);
	};

	private static void Guard(string what, Action action)
	{
		try
		{
			action();
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, $"light table: {what} failed", ex);
		}
	}
}
