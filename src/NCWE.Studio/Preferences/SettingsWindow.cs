// SPDX-License-Identifier: GPL-3.0-only
// The Preferences window, opened by Edit > Preferences…. It gathers
// the options of Studio and of the toolbar popups, in Studio's look: the categories on the left with the
// count of their changed values, one search over every page, a yellow bar and a reset arrow on each changed row, a
// shows at once in the 3D view and is saved at once.
// Each option is one Pref: how to read it, how to set it (through Studio's own setters or the render menu's state, as
// the popups do), and its default. Search, reset, counts, export and import all work from that. The shortcuts page
// (list and keyboard) is in SettingsKeys.cs.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

public static partial class RenderMenu
{
	// For StudioPrefs: the render menu's saved state, and a preference written and saved.
	internal static MenuState State => _s;

	internal static void SavePreference(string what, Action write) => Guard(what, () => { write(); _s.Save(); });

	internal static void OpenSettings(string? page = null) => Guard("preferences window", () => Prefs.Open(page));

	// At start: the saved preferences that no popup applies.
	internal static void ApplyPreferencesAtStart() => Guard("preferences at start", () => TextureScale.On = _s.KeepTextureScale);

	// At start: NCWE_SETTINGS_OPEN opens the window in a state, once Studio has drawn (Prefs.Check). Several
	internal static void CheckSettings()
	{
		if (Environment.GetEnvironmentVariable("NCWE_SETTINGS_OPEN") is { Length: > 0 } specs)
		{
			string[] states = specs.Split('|', StringSplitOptions.RemoveEmptyEntries);
			for (int i = 0; i < states.Length; i++)
			{
				string spec = states[i];
				Later(() => Guard("preferences check", () => Prefs.Check(spec)), TimeSpan.FromSeconds(10 + 5 * i));
			}
		}
	}

	// The tooltip of Edit > Preferences… (HiddenFeatures.AttachPreferences).
	internal static string PreferencesTip => L.T("Every option of Studio and the keyboard shortcuts");

	// A link at the foot of a popup: closes it and opens the window at its page.
	internal static HyperlinkButton SettingsLink(string page, FlyoutBase? close = null)
	{
		var link = new HyperlinkButton { Content = L.T("Settings…"), FontSize = 12, Padding = new Thickness(0, 4, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
		ToolTipService.SetToolTip(link, L.T("Every option of this menu, and the others, in Edit > Preferences"));
		link.Click += (_, _) => { close?.Hide(); OpenSettings(page); };
		return link;
	}

	private sealed record PrefPage(string Id, string Glyph, string Name);

	// One option of the window. Kind: "bool", "number", "choice", "gizmo", "swatch", "colour", "action", "info". Values are bool, double or
	// string, so they go to JSON as they are.
	private sealed class Pref
	{
		public string Id = "", Page = "", Section = "", Label = "";
		public string? Note;
		public string Kind = "bool";
		public Func<object?> Get = () => null;
		public Action<object?> Set = _ => { };
		public Func<object?>? Default;
		public double Min, Max = 1, Step = 1;
		public int Digits;
		public string Unit = "";
		public (string Value, string Label)[] Choices = Array.Empty<(string, string)>();
		public Func<string?>? NotBuilt;
		// The row is shown only while this is true (a value that only means something with another one on).
		public Func<bool>? When;
		// A swatch choice's top and bottom colours, by value.
		public Func<string, (Windows.UI.Color Top, Windows.UI.Color Bottom)?>? Swatch;
		public string ActionText = "";
		public Action? Act;
		// Built once, then moved between the cards of the pages and of the search.
		public Grid? Row;
		public Border? Bar;
		public Button? Reset;
		public Border? Tag;
		public Action? Show;

		public bool HasDefault => Default != null;

		public bool Changed => Default != null && !Same(Get(), Default());
	}

	private static bool Same(object? a, object? b)
	{
		if (a is double x && b is double y)
		{
			return Math.Abs(x - y) <= Math.Max(1e-4, Math.Abs(y) * 1e-4);
		}
		return Equals(a?.ToString(), b?.ToString());
	}

	private static class Prefs
	{
		private static readonly PrefPage[] Pages =
		{
			new("interface", "", L.T("Interface")),
			new("viewport", "", L.T("3D view")),
			new("render", "", L.T("Render")),
			new("edit", "", L.T("Editing")),
			new("world", "", L.T("World")),
			new("assets", "\uE7B8", L.T("Assets mode")),
			new("keys", "", L.T("Keyboard shortcuts")),
			new("system", "", L.T("System")),
		};

		private static Window? _win;

		private static List<Pref> _all = new();

		private static string _page = "interface";

		private static bool _sync, _changedOnly;

		private static TextBox? _search;

		private static ListView? _nav;

		private static TextBlock? _title, _crumbs;

		private static ToggleButton? _changedChip;

		private static StackPanel? _cards;

		private static ScrollViewer? _scroll;

		private static StackPanel? _keysView;

		private static readonly List<StackPanel> Holders = new();

		private static readonly Dictionary<string, (Grid Item, Border Badge, TextBlock Count)> NavItems = new();

		// Studio's StudioSettings, read and written by the property name each preference row gives.
		private static StudioSettings Settings => _studio!.Window._settings;

		// Reflection stays: the preference rows name their StudioSettings property in a table, read and written here.
		private static object? S(string name) => Settings.GetType().GetProperty(name)?.GetValue(Settings);

		private static void SetS(string name, object? value)
		{
			PropertyInfo p = Settings.GetType().GetProperty(name) ?? throw new MissingMemberException("StudioSettings", name);
			p.SetValue(Settings, value);
			Settings.Save();
		}

		private static string Text(string english) => L.T(english);

		// NCWE_SETTINGS_OPEN="page=keys;kb=1;search=pas;changed=1;key=35;layer=1": the window in that state, for a
		// check by capture. set= and bind= save what they set, as a click would: a check runs on a test copy.
		public static void Check(string spec)
		{
			var kv = spec.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2)).ToDictionary(p => p[0].Trim(), p => p.Length > 1 ? p[1].Trim() : "1");
			if (kv.TryGetValue("kb", out string? kb))
			{
				_s.SettingsKeyboard = kb == "1";
			}
			// kblang=<en|fr|es|pt|pl|ja> names the keys as that keyboard; hkl=<id> draws a layout already loaded.
			Keys.Force(kv.GetValueOrDefault("kblang"), kv.TryGetValue("hkl", out string? hkl) ? Keys.LoadedLayout(hkl) : IntPtr.Zero);
			Keys.Select(kv.TryGetValue("key", out string? key) && int.TryParse(key, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int scan) ? scan : -1,
				kv.TryGetValue("layer", out string? layer) && int.TryParse(layer, out int l) ? l : 0);
			Open(kv.GetValueOrDefault("page", "interface"));
			// Each state stands alone: a filter or search it does not name is cleared.
			_changedOnly = kv.GetValueOrDefault("changed") == "1";
			if (_changedChip != null)
			{
				_changedChip.IsChecked = _changedOnly;
			}
			if (_search != null)
			{
				_search.Text = kv.GetValueOrDefault("search", "");
			}
			// set=<id>:<value>,<id>:<value> sets options as a click would; bind=<action>:<key> gives a key.
			foreach (string pair in kv.GetValueOrDefault("set", "").Split(',', StringSplitOptions.RemoveEmptyEntries))
			{
				string[] iv = pair.Split(':', 2);
				if (_all.FirstOrDefault(p => p.Id == iv[0]) is { } p && iv.Length == 2)
				{
					object value = p.Kind == "bool" ? iv[1] == "true" : p.Kind == "number" ? double.Parse(iv[1], CultureInfo.InvariantCulture) : iv[1];
					Apply(p, value, "check set");
				}
				else
				{
					StudioLog.Warn("settings", "check: no option " + pair);
				}
			}
			if (kv.GetValueOrDefault("bind") is { } bind && bind.Split(':', 2) is { Length: 2 } ak)
			{
				Keys.CheckBind(ak[0], ak[1]);
			}
			Render();
			StudioLog.Info("settings", "preferences open for a check: " + spec);
		}

		public static void Open(string? page)
		{
			if (_win != null)
			{
				if (page != null)
				{
					ClearFilters();
				}
				Go(page ?? _page);
				_win.Activate();
				return;
			}
			_changedOnly = false;
			_all = Build();
			_page = page ?? (Pages.Any(p => p.Id == _s.SettingsPage) ? _s.SettingsPage : "interface");
			_win = new Window { Title = L.T("Preferences") };
			_win.Content = Root();
			_win.ExtendsContentIntoTitleBar = true;
			_win.SetTitleBar(_dragRegion);
			Chrome(_win);
			_win.Activated += (_, e) => Guard("preferences activated", () => { if (e.WindowActivationState != WindowActivationState.Deactivated) Refresh(); });
			_win.Closed += (_, _) => Guard("preferences closed", () =>
			{
				Change("preferences page", () => _s.SettingsPage = _page);
				foreach (StackPanel h in Holders)
				{
					h.Children.Clear();
				}
				Holders.Clear();
				NavItems.Clear();
				Keys.Forget();
				_win = null;
				StudioLog.Info("settings", "preferences window closed on " + _page);
			});
			Go(_page);
			_win.Activate();
			StudioLog.Info("settings", $"preferences window opened on {_page}: {_all.Count} options, {_all.Count(p => p.Changed)} changed");
		}

		// ---- The window --------------------------------------------------------------------------------

		private static Grid? _dragRegion;

		private static FrameworkElement Root()
		{
			var root = new Grid { RequestedTheme = ElementTheme.Dark, Background = Brush("ShellBackgroundBrush"), RowDefinitions = { new RowDefinition { Height = new GridLength(32) }, new RowDefinition() } };
			_dragRegion = new Grid { Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)) };
			var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false,
				Children = { new FontIcon { Glyph = "", FontSize = 13 }, new TextBlock { Text = L.T("Preferences"), FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold }, new TextBlock { Text = "NCWE Studio", FontSize = 12, Foreground = Brush("TextSecondaryBrush") } } };
			var bar = new Grid { BorderBrush = Brush("HairlineBrush"), BorderThickness = new Thickness(0, 0, 0, 1), Children = { _dragRegion, title } };
			root.Children.Add(bar);
			var body = new Grid { ColumnDefinitions = { new ColumnDefinition { Width = new GridLength(240) }, new ColumnDefinition() } };
			Grid.SetRow(body, 1);
			root.Children.Add(body);
			body.Children.Add(Nav());
			FrameworkElement content = Content();
			Grid.SetColumn(content, 1);
			body.Children.Add(content);
			// Ctrl+F: the search. Esc in the search: cleared.
			root.KeyboardAccelerators.Add(Accelerator(Windows.System.VirtualKey.F, Windows.System.VirtualKeyModifiers.Control, () => _search?.Focus(FocusState.Keyboard)));
			root.PreviewKeyDown += (_, e) => Guard("preferences key", () => Keys.OnKey(e));
			return root;
		}

		private static KeyboardAccelerator Accelerator(Windows.System.VirtualKey key, Windows.System.VirtualKeyModifiers mods, Action act)
		{
			var a = new KeyboardAccelerator { Key = key, Modifiers = mods };
			a.Invoked += (_, e) => { e.Handled = true; Guard("preferences shortcut", act); };
			return a;
		}

		private static FrameworkElement Nav()
		{
			var grid = new Grid { Background = Brush("SidebarBackgroundBrush"), BorderBrush = Brush("HairlineBrush"), BorderThickness = new Thickness(0, 0, 1, 0), Padding = new Thickness(10, 12, 10, 10),
				RowDefinitions = { new RowDefinition { Height = GridLength.Auto }, new RowDefinition(), new RowDefinition { Height = GridLength.Auto } } };
			_search = new TextBox { PlaceholderText = L.T("Search a setting"), Margin = new Thickness(0, 0, 0, 10) };
			AutomationProperties.SetName(_search, L.T("Search a setting"));
			_search.TextChanged += (_, _) => Guard("preferences search", Render);
			// A key capture in progress ends when the search takes the keyboard: its letters are a search.
			_search.GotFocus += (_, _) => Guard("preferences search focus", Keys.Cancel);
			_search.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Escape && _search.Text.Length > 0) { _search.Text = ""; e.Handled = true; } };
			grid.Children.Add(_search);
			_nav = new ListView { SelectionMode = ListViewSelectionMode.Single, IsItemClickEnabled = true };
			foreach (PrefPage p in Pages)
			{
				var count = new TextBlock { FontSize = 11, Foreground = Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center };
				var badge = new Border { CornerRadius = new CornerRadius(9), MinWidth = 18, Height = 18, Padding = new Thickness(5, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center, Child = count };
				var item = new Grid { Tag = p.Id, ColumnSpacing = 12, Padding = new Thickness(0, 6, 0, 6), ColumnDefinitions = { new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } } };
				item.Children.Add(new FontIcon { Glyph = p.Glyph, FontSize = 15 });
				var name = new TextBlock { Text = p.Name, FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
				ToolTipService.SetToolTip(name, p.Name);
				Grid.SetColumn(name, 1);
				item.Children.Add(name);
				Grid.SetColumn(badge, 2);
				item.Children.Add(badge);
				AutomationProperties.SetName(item, p.Name);
				_nav.Items.Add(item);
				NavItems[p.Id] = (item, badge, count);
			}
			_nav.ItemClick += (_, e) => Guard("preferences page", () => { if (e.ClickedItem is Grid { Tag: string id }) { if (_search!.Text.Length > 0) _search.Text = ""; Go(id); } });
			Grid.SetRow(_nav, 1);
			grid.Children.Add(_nav);
			var more = new Button { Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { new FontIcon { Glyph = "", FontSize = 13 }, new TextBlock { Text = L.T("More") } } },
				Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)), BorderThickness = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Flyout = MoreMenu() };
			AutomationProperties.SetName(more, L.T("More: export, import, reset all"));
			Grid.SetRow(more, 2);
			grid.Children.Add(more);
			return grid;
		}

		private static MenuFlyout MoreMenu()
		{
			MenuFlyoutItem Item(string glyph, string text, Action act)
			{
				var i = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
				i.Click += (_, _) => Guard(text, act);
				return i;
			}
			return new MenuFlyout
			{
				Placement = FlyoutPlacementMode.TopEdgeAlignedLeft,
				Items =
				{
					Item("", L.T("Export preferences…"), () => _ = ExportAsync()),
					Item("", L.T("Import preferences…"), () => _ = ImportAsync()),
					new MenuFlyoutSeparator(),
					Item("", L.T("Reset all…"), () => _ = ResetAllAsync()),
					Item("", L.T("Open the settings folder"), () => Process.Start(new ProcessStartInfo(System.IO.Path.GetDirectoryName(StudioLog.Path)!) { UseShellExecute = true })),
				},
			};
		}

		private static FrameworkElement Content()
		{
			var grid = new Grid { RowDefinitions = { new RowDefinition { Height = GridLength.Auto }, new RowDefinition() }, Padding = new Thickness(22, 14, 8, 0) };
			var head = new Grid { ColumnSpacing = 12, Margin = new Thickness(0, 0, 14, 12), ColumnDefinitions = { new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } } };
			_title = new TextBlock { FontSize = 20, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
			head.Children.Add(_title);
			_crumbs = new TextBlock { FontSize = 12, Foreground = Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center };
			Grid.SetColumn(_crumbs, 1);
			head.Children.Add(_crumbs);
			_keysView = Keys.ViewSwitch();
			Grid.SetColumn(_keysView, 1);
			head.Children.Add(_keysView);
			_changedChip = new ToggleButton { FontSize = 12, CornerRadius = new CornerRadius(14), Padding = new Thickness(10, 3, 12, 4) };
			ToolTipService.SetToolTip(_changedChip, L.T("Show only the settings that differ from their default"));
			_changedChip.Click += (_, _) => Guard("changed only", () => { _changedOnly = _changedChip.IsChecked == true; Render(); });
			Grid.SetColumn(_changedChip, 3);
			head.Children.Add(_changedChip);
			grid.Children.Add(head);
			_cards = new StackPanel { Spacing = 10, Padding = new Thickness(0, 0, 14, 20) };
			_scroll = new ScrollViewer { Content = _cards, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Disabled };
			Grid.SetRow(_scroll, 1);
			grid.Children.Add(_scroll);
			return grid;
		}

		// The window owned by Studio's (it stays above it and closes with it), sized from Studio's window: 1400 x 840 on
		// 1920 x 1080, 70 % of a smaller one, centred on Studio. Its icon and caption buttons as Studio's.
		private static void Chrome(Window win)
		{
			IntPtr hwnd = WinRT.Interop.WindowNative.GetWindowHandle(win);
			IntPtr main = WinRT.Interop.WindowNative.GetWindowHandle(_window!);
			SetWindowLongPtr(hwnd, -8, main);
			double scale = GetDpiForWindow(main) / 96.0;
			// Sized from Studio's own window, kept inside the monitor's work area.
			var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
			GetMonitorInfo(MonitorFromWindow(main, 2), ref info);
			GetWindowRect(main, out Rect32 studio);
			Rect32 area = new()
			{
				Left = Math.Max(studio.Left, info.Work.Left), Top = Math.Max(studio.Top, info.Work.Top),
				Right = Math.Min(studio.Right, info.Work.Right), Bottom = Math.Min(studio.Bottom, info.Work.Bottom),
			};
			int sw = Math.Max(area.Right - area.Left, 800), sh = Math.Max(area.Bottom - area.Top, 520);
			double ew = sw / scale, eh = sh / scale;
			double w = ew >= 1600 ? Math.Min(1400, ew * 0.73) : ew * 0.70, h = ew >= 1600 ? Math.Min(840, eh * 0.78) : eh * 0.84;
			int pw = (int)(Math.Max(720, w) * scale), ph = (int)(Math.Max(480, h) * scale);
			SetWindowPos(hwnd, IntPtr.Zero, area.Left + (sw - pw) / 2, area.Top + (sh - ph) / 2, pw, ph, 0x0014);
			try
			{
				Brand.SetIcon(win);
				if (win.AppWindow?.TitleBar is { } titleBar)
				{
					titleBar.ButtonBackgroundColor = Windows.UI.Color.FromArgb(0, 0, 0, 0);
					titleBar.ButtonInactiveBackgroundColor = Windows.UI.Color.FromArgb(0, 0, 0, 0);
					titleBar.ButtonForegroundColor = Windows.UI.Color.FromArgb(255, 236, 239, 244);
					titleBar.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(255, 34, 39, 51);
					titleBar.ButtonPressedBackgroundColor = Windows.UI.Color.FromArgb(255, 42, 47, 58);
				}
			}
			catch (Exception ex)
			{
				StudioLog.Warn("settings", "preferences window keeps Windows' caption look: " + ex.Message);
			}
			StudioLog.Info("settings", $"preferences window {pw} x {ph} px at {scale:0.##}x on a {sw} x {sh} px Studio window");
		}

		// ---- Pages, search and rows ---------------------------------------------------------------------

		private static void ClearFilters()
		{
			_changedOnly = false;
			if (_changedChip != null)
			{
				_changedChip.IsChecked = false;
			}
			if (_search != null)
			{
				_search.Text = "";
			}
		}

		internal static void Go(string page)
		{
			Keys.Cancel();
			_page = Pages.Any(p => p.Id == page) ? page : "interface";
			if (_nav != null && NavItems.TryGetValue(_page, out var item))
			{
				_nav.SelectedItem = item.Item;
			}
			Render();
			_scroll?.ChangeView(null, 0, null, true);
		}

		private static string Query => _search?.Text.Trim() ?? "";

		internal static bool Matches(string text, string query)
		{
			if (query.Length == 0)
			{
				return true;
			}
			string t = Fold(text), q = Fold(query);
			for (int i = t.IndexOf(q, StringComparison.Ordinal); i >= 0; i = t.IndexOf(q, i + 1, StringComparison.Ordinal))
			{
				if (i == 0 || !char.IsLetterOrDigit(t[i - 1]))
				{
					return true;
				}
			}
			return false;
		}

		private static string Fold(string s) => new string(s.Normalize(System.Text.NormalizationForm.FormD).Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark).ToArray()).ToLowerInvariant();

		private static bool Hit(Pref p) => Matches(p.Label, Query) || (p.Note != null && Matches(p.Note, Query)) || Matches(p.Section, Query);

		private static void Render()
		{
			if (_cards == null)
			{
				return;
			}
			foreach (StackPanel h in Holders)
			{
				h.Children.Clear();
			}
			Holders.Clear();
			_cards.Children.Clear();
			string q = Query;
			bool searching = q.Length > 0;
			PrefPage page = Pages.First(p => p.Id == _page);
			_title!.Text = searching ? L.T("Results") : page.Name;
			bool keyboard = !searching && _page == "keys" && _s.SettingsKeyboard;
			_keysView!.Visibility = !searching && _page == "keys" ? Visibility.Visible : Visibility.Collapsed;
			Keys.ShowView();
			int hits = 0;
			HashSet<string> pagesHit = new();
			foreach (PrefPage p in searching ? Pages : new[] { page })
			{
				foreach (IGrouping<string, Pref> section in _all.Where(x => x.Page == p.Id).GroupBy(x => x.Section))
				{
					Pref[] rows = section.Where(x => (!searching || Hit(x)) && (!_changedOnly || x.Changed)).ToArray();
					if (rows.Length == 0)
					{
						continue;
					}
					hits += rows.Length;
					pagesHit.Add(p.Id);
					StackPanel holder = Card(section.Key, searching ? p.Name : null);
					foreach (Pref r in rows)
					{
						holder.Children.Add(RowOf(r));
					}
				}
				if (p.Id == "keys" && !keyboard)
				{
					int n = Keys.AddList(q, _changedOnly, searching ? p.Name : null);
					hits += n;
					if (n > 0)
					{
						pagesHit.Add(p.Id);
					}
				}
			}
			if (keyboard)
			{
				Keys.Board();
			}
			_crumbs!.Visibility = searching ? Visibility.Visible : Visibility.Collapsed;
			_crumbs.Text = L.F("{0} settings in {1} pages", hits, pagesHit.Count);
			if (hits == 0 && !keyboard)
			{
				_cards.Children.Add(new TextBlock { Text = _changedOnly && !searching ? L.T("No setting differs from its default.") : L.T("No setting matches."), Foreground = Brush("TextSecondaryBrush"), Margin = new Thickness(0, 40, 0, 0), HorizontalAlignment = HorizontalAlignment.Center });
			}
			foreach ((string id, (Grid item, Border _, TextBlock _)) in NavItems)
			{
				item.Opacity = searching && !pagesHit.Contains(id) ? 0.45 : 1;
			}
			if (_nav != null)
			{
				_nav.SelectedItem = searching ? null : NavItems[_page].Item;
			}
			Refresh();
		}

		// A section's card: its title, the page it belongs to during a search, and the rows.
		internal static StackPanel Card(string title, string? page)
		{
			var rows = new StackPanel();
			var head = new Grid { Background = Brush("PaneHeaderBrush"), Padding = new Thickness(14, 8, 14, 8), BorderBrush = Brush("HairlineBrush"), BorderThickness = new Thickness(0, 0, 0, 1), ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } } };
			head.Children.Add(new TextBlock { Text = title.ToUpper(CultureInfo.CurrentCulture), FontSize = 11.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, CharacterSpacing = 60, Foreground = Brush("TextSecondaryBrush") });
			if (page != null)
			{
				var where = new TextBlock { Text = page, FontSize = 12, Foreground = Brush("AccentBrush") };
				Grid.SetColumn(where, 1);
				head.Children.Add(where);
			}
			var card = new Border { Background = Brush("SidebarBackgroundBrush"), BorderBrush = Brush("HairlineBrush"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Child = new StackPanel { Children = { head, rows } } };
			_cards!.Children.Add(card);
			Holders.Add(rows);
			return rows;
		}

		internal static void Add(UIElement e) => _cards?.Children.Add(e);

		private static Grid RowOf(Pref p)
		{
			if (p.Row != null)
			{
				return p.Row;
			}
			var grid = new Grid { MinHeight = 44, Padding = new Thickness(14, 6, 8, 6), ColumnSpacing = 12, BorderBrush = Brush("HairlineBrush"), BorderThickness = new Thickness(0, 0, 0, 1),
				ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition { Width = new GridLength(30) } } };
			p.Bar = new Border { Width = 3, CornerRadius = new CornerRadius(0, 2, 2, 0), Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xE8, 0xB8, 0x60)), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(-14, 0, 0, 0), Visibility = Visibility.Collapsed };
			grid.Children.Add(p.Bar);
			var label = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { new TextBlock { Text = p.Label, FontSize = 14, TextWrapping = TextWrapping.Wrap } } };
			if (p.Note != null)
			{
				label.Children.Add(new TextBlock { Text = p.Note, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Brush("TextSecondaryBrush") });
			}
			grid.Children.Add(label);
			p.Tag = new Border { BorderBrush = Brush("TextSecondaryBrush"), BorderThickness = new Thickness(1), Padding = new Thickness(6, 1, 6, 2), VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed,
				Child = new TextBlock { Text = NotBuilt, FontSize = 12, Foreground = Brush("TextSecondaryBrush") } };
			Grid.SetColumn(p.Tag, 1);
			grid.Children.Add(p.Tag);
			FrameworkElement control = Control(p);
			control.VerticalAlignment = VerticalAlignment.Center;
			AutomationProperties.SetName(control, p.Label);
			Grid.SetColumn(control, 2);
			grid.Children.Add(control);
			if (p.HasDefault)
			{
				p.Reset = new Button { Width = 28, Height = 28, Padding = new Thickness(0), BorderThickness = new Thickness(0), Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)), VerticalAlignment = VerticalAlignment.Center,
					Content = new FontIcon { Glyph = "", FontSize = 14, Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xE8, 0xB8, 0x60)) }, Visibility = Visibility.Collapsed };
				p.Reset.Click += (_, _) => Apply(p, p.Default!(), "reset");
				Grid.SetColumn(p.Reset, 3);
				grid.Children.Add(p.Reset);
			}
			p.Row = grid;
			return grid;
		}

		// The control of a kind, which shows the value (Show) and sets it on a change.
		private static FrameworkElement Control(Pref p)
		{
			switch (p.Kind)
			{
				case "bool":
				{
					ToggleSwitch s = Switch();
					s.Toggled += (_, _) => { if (!_sync) Apply(p, s.IsOn, "set"); };
					p.Show = () => s.IsOn = p.Get() is true;
					return s;
				}
				case "number":
				{
					var f = new NumberField(p.Min, p.Max, p.Step, p.Digits, p.Unit);
					// The unit takes one width on every row, so the fields line up.
					if (f.Panel.Children.Count > 1 && f.Panel.Children[1] is TextBlock unit)
					{
						unit.MinWidth = 30;
					}
					f.Changed = v => { if (!_sync) Apply(p, v, "set"); };
					p.Show = () => f.Value = p.Get() is double d ? d : p.Min;
					return f.Panel;
				}
				case "choice" when p.Choices.Length > 5 || p.Choices.Sum(c => c.Label.Length) > 44:
				{
					var box = new ComboBox { MinWidth = 170, FontSize = 13 };
					foreach ((string value, string text) in p.Choices)
					{
						box.Items.Add(new ComboBoxItem { Content = text, Tag = value });
					}
					box.SelectionChanged += (_, _) => { if (!_sync && box.SelectedItem is ComboBoxItem { Tag: string v }) Apply(p, v, "set"); };
					p.Show = () => box.SelectedItem = box.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == p.Get()?.ToString());
					return box;
				}
				case "choice":
				case "gizmo":
				{
					var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = p.Kind == "gizmo" ? 8 : 0 };
					var buttons = new List<(ToggleButton, string)>();
					foreach ((string value, string text) in p.Choices)
					{
						var b = p.Kind == "gizmo"
							? new ToggleButton { Width = 82, Padding = new Thickness(4, 6, 4, 5), CornerRadius = new CornerRadius(6), Content = new StackPanel { Spacing = 4, Children = { GizmoIcon(value), new TextBlock { Text = text, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center } } } }
							: new ToggleButton { Content = text, FontSize = 13, CornerRadius = new CornerRadius(0), Padding = new Thickness(11, 4, 11, 5) };
						AutomationProperties.SetName(b, text);
						b.Click += (_, _) => { if (!_sync) Apply(p, value, "set"); };
						panel.Children.Add(b);
						buttons.Add((b, value));
					}
					p.Show = () =>
					{
						string? v = p.Get()?.ToString();
						foreach ((ToggleButton b, string value) in buttons)
						{
							b.IsChecked = value == v;
						}
					};
					return panel;
				}
				case "swatch":
				{
					var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
					var tiles = new List<(ToggleButton, string, Border)>();
					foreach ((string value, string text) in p.Choices)
					{
						var chip = new Border { Width = 40, Height = 24, CornerRadius = new CornerRadius(3), BorderBrush = Brush("HairlineBrush"), BorderThickness = new Thickness(1), HorizontalAlignment = HorizontalAlignment.Center };
						var b = new ToggleButton { Width = 60, Padding = new Thickness(3, 5, 3, 4), CornerRadius = new CornerRadius(6),
							Content = new StackPanel { Spacing = 3, Children = { chip, new TextBlock { Text = text, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, HorizontalAlignment = HorizontalAlignment.Center } } } };
						ToolTipService.SetToolTip(b, text);
						AutomationProperties.SetName(b, text);
						b.Click += (_, _) => { if (!_sync) Apply(p, value, "set"); };
						panel.Children.Add(b);
						tiles.Add((b, value, chip));
					}
					p.Show = () =>
					{
						string? v = p.Get()?.ToString();
						foreach ((ToggleButton b, string value, Border chip) in tiles)
						{
							b.IsChecked = value == v;
							chip.Background = p.Swatch?.Invoke(value) is { } c
								? new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(0, 1), GradientStops = { new GradientStop { Color = c.Top, Offset = 0 }, new GradientStop { Color = c.Bottom, Offset = 1 } } }
								: null;
						}
					};
					return panel;
				}
				case "colour":
				{
					var chip = new Border { Width = 24, Height = 24, CornerRadius = new CornerRadius(3), BorderBrush = Brush("HairlineBrush"), BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center };
					var box = new TextBox { Width = 96, MaxLength = 7, FontFamily = Font("MonoFont"), FontSize = 13, PlaceholderText = "#rrggbb" };
					void Commit()
					{
						string t = box.Text.Trim();
						t = t.StartsWith('#') ? t : "#" + t;
						if (!_sync && !string.Equals(t, p.Get()?.ToString(), StringComparison.OrdinalIgnoreCase))
						{
							Apply(p, t, "set");
						}
					}
					box.LostFocus += (_, _) => Commit();
					box.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { Commit(); e.Handled = true; } };
					p.Show = () =>
					{
						string v = p.Get()?.ToString() ?? "";
						box.Text = v;
						chip.Background = Colour(v) is { } c ? new SolidColorBrush(c) : null;
					};
					return new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { chip, box } };
				}
				case "action":
				{
					var b = new Button { Content = p.ActionText, FontSize = 13 };
					b.Click += (_, _) => Guard(p.Id, () => { p.Act?.Invoke(); Refresh(); });
					return b;
				}
				default:
				{
					var t = new TextBox { IsReadOnly = true, FontFamily = Font("MonoFont"), FontSize = 12, MaxWidth = 380, BorderThickness = new Thickness(1) };
					p.Show = () => t.Text = p.Get()?.ToString() ?? "";
					var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { t } };
					if (p.Act != null)
					{
						var open = new Button { Content = new FontIcon { Glyph = "", FontSize = 13 }, Padding = new Thickness(8, 6, 8, 6) };
						ToolTipService.SetToolTip(open, p.ActionText);
						AutomationProperties.SetName(open, p.ActionText);
						open.Click += (_, _) => Guard(p.Id, p.Act);
						panel.Children.Add(open);
					}
					return panel;
				}
			}
		}

		// The four looks of the view gizmo, drawn small on their buttons.
		private static FrameworkElement GizmoIcon(string style)
		{
			var c = new Canvas { Width = 40, Height = 40, HorizontalAlignment = HorizontalAlignment.Center };
			SolidColorBrush X = new(Windows.UI.Color.FromArgb(255, 0xE0, 0x60, 0x5C)), Y = new(Windows.UI.Color.FromArgb(255, 0x6C, 0xBF, 0x4A)), Z = new(Windows.UI.Color.FromArgb(255, 0x4A, 0x8F, 0xE0));
			void Line(double x2, double y2, Brush b, double t = 2) => c.Children.Add(new Line { X1 = 20, Y1 = 21, X2 = x2, Y2 = y2, Stroke = b, StrokeThickness = t });
			void Dot(double x, double y, double r, Brush b)
			{
				var e = new Ellipse { Width = r * 2, Height = r * 2, Fill = b };
				Canvas.SetLeft(e, x - r);
				Canvas.SetTop(e, y - r);
				c.Children.Add(e);
			}
			switch (style)
			{
				case "cube":
					var face = new Polygon { Points = { new(20, 6), new(33, 13), new(33, 27), new(20, 34), new(7, 27), new(7, 13) }, Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x3A, 0x3D, 0x44)), Stroke = Brush("TextSecondaryBrush") };
					c.Children.Add(face);
					c.Children.Add(new Polygon { Points = { new(20, 6), new(33, 13), new(20, 20), new(7, 13) }, Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x4A, 0x4E, 0x56)), Stroke = Brush("TextSecondaryBrush") });
					c.Children.Add(new Line { X1 = 20, Y1 = 20, X2 = 20, Y2 = 34, Stroke = Brush("TextSecondaryBrush") });
					break;
				case "axes":
					Line(35, 16, X, 2.4);
					Line(20, 5, Z, 2.4);
					Line(8, 32, Y, 2.4);
					break;
				case "cones":
					c.Children.Add(new Polygon { Points = { new(20, 20), new(35, 15), new(33, 22) }, Fill = X });
					c.Children.Add(new Polygon { Points = { new(20, 20), new(17, 4), new(24, 5) }, Fill = Z });
					c.Children.Add(new Polygon { Points = { new(20, 20), new(6, 30), new(11, 34) }, Fill = Y });
					break;
				default:
					Line(34, 14, X);
					Line(22, 5, Z);
					Line(9, 29, Y);
					Dot(34, 14, 5, X);
					Dot(22, 5, 4.5, Z);
					Dot(9, 29, 4.5, Y);
					break;
			}
			return c;
		}

		// A value set from the window: through the option's own path, saved, every row and popup shown again.
		private static void Apply(Pref p, object? value, string how)
		{
			if (Set(p, value, how))
			{
				_s.Save();
			}
			RefreshResets();
			Refresh();
			// Some setters finish later (the tool header detaches at the next turn): shown again then.
			Later(() => Guard("preferences refresh", Refresh), TimeSpan.FromMilliseconds(300));
		}

		// A value checked against the option (a number within its range, a choice among its own, a bool), then set.
		// False when it does not fit or its setter failed: the failure is logged with its own exception.
		private static bool Set(Pref p, object? value, string how)
		{
			object? fit = p.Kind switch
			{
				"bool" => value as bool?,
				"number" => value is double or float or int or long ? Math.Clamp(Convert.ToDouble(value, CultureInfo.InvariantCulture), p.Min, p.Max) : null,
				"choice" or "gizmo" or "swatch" => p.Choices.Any(c => c.Value == value?.ToString()) ? value!.ToString() : null,
				"colour" => StudioPrefs.IsColour(value?.ToString()) ? value!.ToString()!.ToLowerInvariant() : null,
				_ => null,
			};
			if (fit == null)
			{
				StudioLog.Warn("settings", $"{how} {p.Id}: {value ?? "null"} does not fit, left as it was");
				return false;
			}
			try
			{
				p.Set(fit);
				StudioLog.Info("settings", $"{how} {p.Id} = {fit}");
				return true;
			}
			catch (Exception ex)
			{
				StudioLog.Error("settings", $"{how} {p.Id} = {fit} failed", ex is TargetInvocationException { InnerException: { } inner } ? inner : ex);
				return false;
			}
		}

		// Every control shows its value again (a popup or the MCP may have changed it), the bars, arrows and counts.
		private static void Refresh()
		{
			if (_win == null)
			{
				return;
			}
			_sync = true;
			try
			{
				foreach (Pref p in _all)
				{
					Guard("show " + p.Id, () =>
					{
						p.Show?.Invoke();
						bool changed = p.Changed;
						if (p.Bar != null)
						{
							p.Bar.Visibility = changed ? Visibility.Visible : Visibility.Collapsed;
						}
						if (p.Reset != null)
						{
							p.Reset.Visibility = changed ? Visibility.Visible : Visibility.Collapsed;
							string tip = L.F("Reset to its default: {0}", Shown(p, p.Default!()));
							ToolTipService.SetToolTip(p.Reset, tip);
							AutomationProperties.SetName(p.Reset, tip);
						}
						if (p.Row != null && p.When != null)
						{
							p.Row.Visibility = p.When() ? Visibility.Visible : Visibility.Collapsed;
						}
						if (p.Tag != null)
						{
							string? why = p.NotBuilt?.Invoke();
							p.Tag.Visibility = why != null ? Visibility.Visible : Visibility.Collapsed;
							ToolTipService.SetToolTip(p.Tag, why);
						}
					});
				}
				Keys.Refresh();
			}
			finally
			{
				_sync = false;
			}
			int total = 0;
			foreach (PrefPage page in Pages)
			{
				int n = _all.Count(x => x.Page == page.Id && x.Changed) + (page.Id == "keys" ? Keys.ChangedCount() : 0);
				total += n;
				(Grid item, Border badge, TextBlock count) = NavItems[page.Id];
				count.Text = n > 0 ? n.ToString(CultureInfo.CurrentCulture) : "";
				badge.Background = n > 0 ? new SolidColorBrush(Windows.UI.Color.FromArgb(40, 0xE8, 0xB8, 0x60)) : null;
				count.Foreground = n > 0 ? new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xE8, 0xB8, 0x60)) : Brush("TextSecondaryBrush");
				AutomationProperties.SetName(item, n > 0 ? L.F("{0}, {1} changed", page.Name, n) : page.Name);
			}
			if (_changedChip != null)
			{
				_changedChip.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { new FontIcon { Glyph = "", FontSize = 11 }, new TextBlock { Text = L.F("Changed only · {0}", total) } } };
			}
		}

		// A value as the row shows it: the choice's label, the number with its unit, on or off.
		// A list the Assets mode publishes on RenderMenu, as tuples.
		private static IEnumerable<System.Runtime.CompilerServices.ITuple> AssetsList(string name) => name switch
		{
			"AssetsBackgroundChoices" => RenderMenu.AssetsBackgroundChoices.Select(t => (System.Runtime.CompilerServices.ITuple)t).ToArray(),
			"AssetsFigureChoices" => RenderMenu.AssetsFigureChoices.Select(t => (System.Runtime.CompilerServices.ITuple)t).ToArray(),
			_ => Array.Empty<System.Runtime.CompilerServices.ITuple>(),
		};

		private static Windows.UI.Color? Colour(string? hex) => StudioPrefs.IsColour(hex)
			? Windows.UI.Color.FromArgb(255, Convert.ToByte(hex!.Substring(1, 2), 16), Convert.ToByte(hex.Substring(3, 2), 16), Convert.ToByte(hex.Substring(5, 2), 16))
			: null;

		private static string Shown(Pref p, object? v) => p.Kind switch
		{
			"bool" => v is true ? L.T("on") : L.T("off"),
			"number" => v is double d ? (d.ToString("N" + p.Digits, CultureInfo.CurrentCulture) + (p.Unit.Length > 0 ? " " + p.Unit : "")) : "",
			_ => p.Choices.FirstOrDefault(c => c.Value == v?.ToString()).Label ?? v?.ToString() ?? "",
		};

		internal static void Changed() => Refresh();

		// ---- Export, import, reset all -----------------------------------------------------------------

		// Each option's value, one that fails to read left out (and logged).
		private static Dictionary<string, object?> Values()
		{
			var values = new Dictionary<string, object?>();
			foreach (Pref p in _all.Where(p => p.HasDefault))
			{
				try
				{
					values[p.Id] = p.Get();
				}
				catch (Exception ex)
				{
					StudioLog.Warn("settings", $"export: {p.Id} not read: {ex.Message}");
				}
			}
			return values;
		}

		private static async System.Threading.Tasks.Task ExportAsync()
		{
			string path = "";
			try
			{
				var picker = new Windows.Storage.Pickers.FileSavePicker { SuggestedFileName = "ncwe-preferences", SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary };
				picker.FileTypeChoices.Add("JSON", new List<string> { ".json" });
				WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(_win!));
				Windows.Storage.StorageFile? file = await picker.PickSaveFileAsync();
				if (file == null)
				{
					return;
				}
				path = file.Path;
				Dictionary<string, object?> values = Values();
				var data = new Dictionary<string, object?> { ["format"] = "ncwe-studio-preferences/1", ["settings"] = values, ["shortcuts"] = Keys.Export() };
				File.WriteAllText(path, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
				StudioLog.Info("settings", $"preferences exported to {path}: {values.Count} settings");
			}
			catch (Exception ex)
			{
				StudioLog.Error("settings", $"preferences not exported to {path}", ex);
				await Say(L.T("Export preferences…"), L.F("The preferences could not be written: {0}", ex.Message));
			}
		}

		private static async System.Threading.Tasks.Task ImportAsync()
		{
			string path = "";
			int applied = 0, skipped = 0;
			try
			{
				var picker = new Windows.Storage.Pickers.FileOpenPicker { SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary };
				picker.FileTypeFilter.Add(".json");
				WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(_win!));
				Windows.Storage.StorageFile? file = await picker.PickSingleFileAsync();
				if (file == null)
				{
					return;
				}
				path = file.Path;
				using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
				if (doc.RootElement.TryGetProperty("settings", out JsonElement settings))
				{
					foreach (JsonProperty v in settings.EnumerateObject())
					{
						// A file exported by a pre-release build names some options "patch.<name>": they are "studio.<name>" now.
						string id = v.Name.StartsWith("patch.", StringComparison.Ordinal) ? "studio." + v.Name["patch.".Length..] : v.Name;
						Pref? p = _all.FirstOrDefault(x => x.Id == id && x.HasDefault);
						object? value = v.Value.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, JsonValueKind.Number => v.Value.GetDouble(), JsonValueKind.String => v.Value.GetString(), _ => null };
						// The language waits for the next start, and its prompt belongs to Studio's window: left to the row.
						if (p == null || p.Id == "studio.language" || !Set(p, value, "import"))
						{
							skipped++;
							continue;
						}
						applied++;
					}
				}
				if (doc.RootElement.TryGetProperty("shortcuts", out JsonElement keys))
				{
					applied += Keys.Import(keys);
				}
			}
			catch (Exception ex)
			{
				StudioLog.Error("settings", $"preferences not imported from {path}", ex);
				await Say(L.T("Import preferences"), L.F("This file could not be read: {0}", ex.Message));
			}
			finally
			{
				// What was set before a failure stays set: saved, and shown.
				Guard("import save", _s.Save);
				RefreshResets();
				Render();
			}
			if (path.Length > 0)
			{
				StudioLog.Info("settings", $"preferences imported from {path}: {applied} applied, {skipped} skipped");
				await Say(L.T("Import preferences"), L.F("{0} settings applied, {1} not known to this Studio.", applied, skipped));
			}
		}

		private static async System.Threading.Tasks.Task<bool> Confirm(string title, string text, string yes)
		{
			var dialog = new ContentDialog { XamlRoot = _win!.Content.XamlRoot, Title = title, Content = text, PrimaryButtonText = yes, CloseButtonText = L.T("Cancel"), DefaultButton = ContentDialogButton.Close };
			return await dialog.ShowAsync() == ContentDialogResult.Primary;
		}

		private static async System.Threading.Tasks.Task ResetAllAsync()
		{
			int n = _all.Count(p => p.Changed) + Keys.ChangedCount();
			if (!await Confirm(L.T("Reset all preferences?"), L.F("{0} settings and keys go back to their default. Your projects, bookmarks and layout stay.", n), L.T("Reset all")))
			{
				return;
			}
			// The language stays: going back to it is a restart, asked on its own row.
			foreach (Pref p in _all.Where(p => p.Changed && p.Id != "studio.language"))
			{
				Set(p, p.Default!(), "reset all");
			}
			Guard("reset keys", Keys.ResetAll);
			Guard("reset all save", _s.Save);
			RefreshResets();
			Render();
			StudioLog.Info("settings", $"every preference reset: {n} were changed");
		}

		private static async System.Threading.Tasks.Task ResetKeysAsync()
		{
			int n = Keys.ChangedCount();
			if (n == 0 || !await Confirm(L.T("Reset every key?"), L.F("{0} keys go back to their default.", n), L.T("Reset all")))
			{
				return;
			}
			Guard("reset keys", Keys.ResetAll);
			Refresh();
		}

		private static async System.Threading.Tasks.Task Say(string title, string text)
		{
			try
			{
				await new ContentDialog { XamlRoot = _win!.Content.XamlRoot, Title = title, Content = text, CloseButtonText = L.T("Close") }.ShowAsync();
			}
			catch (Exception ex)
			{
				StudioLog.Warn("settings", $"dialog “{title}” not shown: {ex.Message}");
			}
		}

		// ---- The options --------------------------------------------------------------------------------

		private static List<Pref> Build()
		{
			var all = new List<Pref>();
			string page = "", section = "";
			void P(string id, string label, string kind, Func<object?> get, Action<object?> set, Func<object?>? def, string? note = null, Action<Pref>? more = null)
			{
				var p = new Pref { Id = id, Page = page, Section = section, Label = label, Kind = kind, Get = get, Set = set, Default = def, Note = note };
				more?.Invoke(p);
				all.Add(p);
			}
			Action<Pref> Num(double min, double max, double step, int digits, string unit) => p => (p.Min, p.Max, p.Step, p.Digits, p.Unit) = (min, max, step, digits, unit);
			Action<Pref> Pick(params (string, string)[] choices) => p => p.Choices = choices;
			double D(object? v) => Convert.ToDouble(v, CultureInfo.InvariantCulture);

			// Interface
			page = "interface";
			section = L.T("Language and start");
			P("studio.language", L.T("Language"), "choice", () => (S("Language") as string) ?? "auto", v => Language(v?.ToString() ?? "auto"), () => "en",
				L.T("Applies at the next start of Studio."), Pick(Languages()));
			P("studio.home_at_startup", L.T("Show the home screen at startup"), "bool", () => S("ShowHomeAtStartup"), v => SetS("ShowHomeAtStartup", v is true), () => true);
			section = L.T("Inspector");
			P("studio.inspector_labels", L.T("A label under each icon of the pane"), "bool", () => StudioPrefs.InspectorLabels, v => StudioPrefs.InspectorLabels = v is true, () => false,
				L.T("Without labels the buttons are smaller."));
			section = L.T("Toolbar");
			P("studio.tool_header", L.T("The active tool's bar"), "choice", () => ToolHeader.Attached ? "attached" : "floating", v => ToolHeader.SetAttached(v?.ToString() == "attached", save: true), () => "attached",
				L.T("Attached above the 3D view, or floating over it."), Pick(("attached", L.T("Attached")), ("floating", L.T("Floating"))));
			P("studio.toolbar_vertical", L.T("Vertical floating toolbar"), "bool", () => S("ToolbarVertical"), v => _studio!.Window.SetToolbarVertical(v is true), () => false);
			P("studio.toolbar_position", L.T("Position of the floating toolbar"), "action", () => null, _ => { }, null, more: p =>
			{
				p.ActionText = L.T("Reset");
				p.Act = () => _studio!.Window.OnResetToolbar(null, new RoutedEventArgs());
			});
			section = L.T("Library");
			P("studio.card_size", L.T("Card size"), "number", () => CardSize(), v => CardSize(D(v)), () => 194.0, L.T("Also Ctrl + wheel over the Library."), Num(110, 300, 1, 0, "px"));

			// 3D view
			page = "viewport";
			section = L.T("Camera");
			P("studio.field_of_view", L.T("Field of view"), "number", () => FieldOfView(), v => { _studio!.Window.SetFieldOfView((float)D(v)); SetS("FieldOfView", (float)D(v)); ToolbarCompact.RefreshCamera(); }, () => 45.0, more: Num(10, 120, 1, 0, "°"));
			P("studio.fly_speed", L.T("Fly speed"), "number", () => FlySpeed(), v => { FlySpeed(D(v)); ToolbarCompact.RefreshCamera(); }, () => 25.0, L.T("Also the mouse wheel in the 3D view."), Num(0.5, 800, 0.5, 1, "m/s"));
			section = L.T("View orientation gizmo");
			P("studio.show_view_gizmo", L.T("Show the view gizmo"), "bool", () => _s.ShowViewGizmo, v => { _s.ShowViewGizmo = v is true; ViewGizmo.Refresh(); }, () => true,
				L.T("At the top right of the 3D view. Also View > Camera."));
			P("studio.view_gizmo", L.T("Look"), "gizmo", () => StudioPrefs.ViewGizmo, v => StudioPrefs.ViewGizmo = v?.ToString() ?? "circles", () => "circles",
				L.T("A click on an axis aligns the view on it, a drag turns the view."),
				p => { p.Choices = new[] { ("circles", L.T("Circles")), ("cube", L.T("Cube")), ("axes", L.T("Axes only")), ("cones", L.T("Cones")) }; });
			section = L.T("Display");
			P("studio.selection_tint", L.T("Selection tint"), "number", () => (double)SelectionTint(), v => SetSelectionTint((float)D(v)), () => 0.35, L.T("0 keeps the selected object's true look."), Num(0, 1, 0.05, 2, ""));
			P("studio.wire_range", L.T("Wireframe on solid range"), "number", () => (double)WireRange(), v => SetWireRange((float)D(v)), () => 80.0, more: Num(10, 1000, 10, 0, "m"));
			P("studio.traffic_range", L.T("Traffic paths range"), "number", () => Convert.ToDouble(S("TrafficRange")), v => _studio!.Window.TrafficRangeSlider.Value = D(v), () => 150.0, more: Num(20, 1000, 10, 0, "m"));
			section = L.T("Icons");
			P("studio.project_icons", L.T("Your project's elements"), "bool", () => S("ShowProjectIcons"), v => { if (World) _studio!.Window.SetProjectIcons(v is true, null); else { SetS("ShowProjectIcons", v is true); Menu("ProjectIconsMenu", v is true); } }, () => true);
			P("studio.project_icon_range", L.T("Their distance"), "choice", () => Convert.ToDouble(S("ProjectIconRange")).ToString(CultureInfo.InvariantCulture), v => { if (World) _studio!.Window.SetProjectIcons(null, (float)D(v)); else SetS("ProjectIconRange", (float)D(v)); }, () => "75",
				more: Pick(("10", "10 m"), ("25", "25 m"), ("50", "50 m"), ("75", "75 m"), ("150", "150 m")));
			P("studio.game_icons", L.T("The game's lights, sounds and effects"), "bool", () => S("ShowMarkerIcons"), v => StudioSwitch("ShowMarkerIcons", "MarkersMenu", v is true), () => false);
			P("studio.door_icons", L.T("The game's doors"), "bool", () => S("ShowDoorIcons"), v => StudioSwitch("ShowDoorIcons", "DoorIconsMenu", v is true), () => true);
			P("studio.door_openings", L.T("How doors open"), "bool", () => S("ShowDoorOpenings"), v => StudioSwitch("ShowDoorOpenings", "DoorOpeningsMenu", v is true), () => false);
			P("studio.icon_range", L.T("Distance of the game's icons"), "choice", () => Convert.ToDouble(S("IconRange")).ToString(CultureInfo.InvariantCulture), v => SetS("IconRange", (float)D(v)), () => "50",
				more: Pick(("25", "25 m"), ("50", "50 m"), ("100", "100 m"), ("200", "200 m")));

			// Render
			page = "render";
			section = L.T("Quality");
			P("studio.quality", L.T("Render quality"), "choice", () => _s.Level >= 0 ? _s.Level.ToString(CultureInfo.InvariantCulture) : "custom", v => { if (int.TryParse(v?.ToString(), out int i)) { ApplyLevel(i); } }, () => "2",
				L.T("Sets the materials, the textures and the effects. The effects one by one stay in the toolbar's Effects button."),
				Pick(Quality.Levels.Select((q, i) => (i.ToString(CultureInfo.InvariantCulture), LevelName(q.Name))).ToArray()));
			P("studio.material_range", L.T("Game materials within"), "number", () => (double)(_studio!.Renderer?.MaterialRange ?? Base().MaterialRange), v => { ApplyMaterials((float)D(v), null); MarkCustom(); UpdateLabels(); }, () => (double)Base().MaterialRange,
				L.T("Its default follows the quality level."), Num(20, 600, 10, 0, "m"));
			P("studio.textures", L.T("Textures"), "choice", () => (_studio!.Renderer?.TextureLimit ?? Base().TextureLimit).ToString(CultureInfo.InvariantCulture), v => { ApplyMaterials(null, int.Parse(v!.ToString()!, CultureInfo.InvariantCulture)); MarkCustom(); UpdateLabels(); },
				() => Base().TextureLimit.ToString(CultureInfo.InvariantCulture), more: Pick(("512", "512 px"), ("1024", "1024 px"), ("2048", "2048 px")));
			P("studio.streaming_distance", L.T("Streaming distance"), "choice", () => (ToolbarCompact.Distance?.SelectedIndex ?? 1).ToString(CultureInfo.InvariantCulture), v => { if (ToolbarCompact.Distance is { } box) box.SelectedIndex = int.Parse(v!.ToString()!, CultureInfo.InvariantCulture); }, () => "1",
				more: Pick(("0", L.T("Near")), ("1", L.T("Medium")), ("2", L.T("Far"))));
			P("studio.light_grid", L.T("Light grid"), "bool", () => _s.LightGrid, v => _s.LightGrid = D3DRenderer.LightGrid = v is true, () => true, L.T("Each pixel visits only the lights of its 5 m cell: the same picture, faster."));
			section = L.T("Frame rate");
			P("studio.limit_on", L.T("Limit the frame rate"), "bool", () => _s.LimitOn, v => { _s.LimitOn = FramePacer.LimitOn = v is true; UpdateLabels(); }, () => true);
			P("studio.limit_fps", L.T("Maximum FPS"), "number", () => (double)_s.LimitFps, v => { _s.LimitFps = FramePacer.LimitFps = (int)Math.Round(D(v)); UpdateLabels(); }, () => 60.0, more: Num(10, 240, 1, 0, "fps"));
			P("studio.background", L.T("In the background"), "choice", () => _s.Background.ToString(), v => _s.Background = FramePacer.Background = Enum.Parse<BackgroundRate>(v!.ToString()!), () => BackgroundRate.Pause.ToString(),
				L.T("Studio minimised or hidden. Out of focus, it keeps the maximum."), Pick((BackgroundRate.Pause.ToString(), L.T("Pause")), (BackgroundRate.Ten.ToString(), L.T("10 fps")), (BackgroundRate.Same.ToString(), L.T("As in front"))));
			P("studio.idle_fps", L.T("FPS when idle"), "number", () => (double)D3DRenderer.IdleFps, v => _s.IdleFps = D3DRenderer.IdleFps = (int)Math.Round(D(v)), () => 4.0,
				L.T("Nothing moves, loads or changes: the view is redrawn only this often. 0 redraws every frame."), Num(0, 60, 1, 0, "fps"));
			section = L.T("Game render");
			P("studio.auto_interior", L.T("Interiors like the game (auto)"), "bool", () => _s.AutoInterior, v => { _s.AutoInterior = v is true; ApplyEffects(); MarkCustom(); UpdateLabels(); }, () => false,
				L.T("Inside a game interior, the world light goes off. It can be wrong from one room to the next."));

			// Editing
			page = "edit";
			section = L.T("Snapping");
			void Snap(string id, string label, Func<float> get, Action<float> set, double def, Action<Pref> num, string? note = null) =>
				P(id, label, "number", () => (double)get(), v => { set((float)D(v)); ApplySnap(); SnapLabel(); }, () => def, note, num);
			Snap("studio.move_step", L.T("Move step"), () => _s.MoveStep, v => _s.MoveStep = v, 0.5, Num(0.001, 100, 0.1, 3, "m"));
			Snap("studio.turn_step", L.T("Rotation step"), () => _s.TurnStep, v => _s.TurnStep = v, 15, Num(0.1, 90, 1, 1, "°"));
			Snap("studio.scale_step", L.T("Scale step"), () => _s.ScaleStep, v => _s.ScaleStep = v, 0.1, Num(0.001, 1, 0.01, 3, "×"));
			void SnapSwitch(string id, string label, Func<bool> get, Action<bool> set, bool def, string? note = null) =>
				P(id, label, "bool", () => get(), v => { set(v is true); ApplySnap(); SnapLabel(); }, () => def, note);
			SnapSwitch("studio.snap_grid", L.T("World grid"), () => _s.SnapGrid, v => _s.SnapGrid = v, false, L.T("On: a move lands on the fixed world grid of the move step. Off: it moves by whole steps from where the drag started."));
			SnapSwitch("studio.snap_objects", L.T("Snap to nearby boxes"), () => _s.SnapObjects, v => _s.SnapObjects = v, true);
			SnapSwitch("studio.snap_surface", L.T("Place on surfaces"), () => _s.SnapSurface, v => _s.SnapSurface = v, false);
			Snap("studio.precision_factor", L.T("Shift: slow move"), () => _s.PrecisionFactor, v => _s.PrecisionFactor = v, 0.1, Num(0.01, 1, 0.01, 2, "×"));
			section = L.T("Placing");
			SnapSwitch("studio.default_collision", L.T("Collision on placed meshes"), () => _s.DefaultCollision, v => _s.DefaultCollision = v, true, L.T("Each mesh placed from the Library gets a collision box that follows it."));
			P("studio.keep_texture_scale", L.T("Keep the texture scale when stretching"), "bool", () => TextureScale.On, v => _s.KeepTextureScale = TextureScale.On = v is true, () => true,
				L.T("Stretched by more than 5 %, an object's UVs are rescaled so its texture does not stretch. Atlas parts and multilayer mask regions stay as they are."));
			P("studio.align_placed", L.T("Line up placed objects with their neighbour"), "bool", () => S("AlignPlaced"), v => _studio!.Window.SetAlignPlaced(v is true), () => true, L.T("Hold Alt to place one freely."));
			P("studio.place_preview", L.T("Show what you place under the cursor"), "bool", () => S("PlacePreview"), v => _studio!.Window.SetPlacePreview(v is true), () => true, L.T("Hold Alt to place one freely."));
			P("studio.fit_walls", L.T("Fit windows and doors into walls"), "bool", () => S("FitWalls"), v => _studio!.Window.SetFitWalls(v is true), () => true, L.T("Hold Alt to place one freely."));
			P("studio.prefab_group", L.T("Place prefabs as a linked group"), "bool", () => PrefabGroup.Enabled, v => PrefabGroup.Enabled = v is true, () => true);

			// World
			page = "assets";
			section = L.T("Stage");
			Action<Pref> Assets(string name, Action<Pref>? more = null) => p =>
			{
				more?.Invoke(p);
			};
			var backgrounds = AssetsList("AssetsBackgroundChoices").Where(t => t.Length >= 4 && t[0] is string && t[2] is Windows.UI.Color && t[3] is Windows.UI.Color)
				.ToDictionary(t => (string)t[0]!, t => ((string)(t[1] ?? t[0])!, (Windows.UI.Color)t[2]!, (Windows.UI.Color)t[3]!));
			P("studio.assets_background", L.T("Background"), "swatch", () => StudioPrefs.AssetsBackground, v => StudioPrefs.AssetsBackground = v?.ToString() ?? "grey", () => StudioPrefs.AssetsBackgrounds[0], null,
				Assets(nameof(StudioPrefs.AssetsBackground), p =>
				{
					p.Choices = StudioPrefs.AssetsBackgrounds.Select(k => (k, backgrounds.TryGetValue(k, out var b) ? b.Item1 : k == "custom" ? L.T("Custom") : k)).ToArray();
					p.Swatch = k => k == "custom" ? Colour(StudioPrefs.AssetsCustomColour) is { } c ? (c, c) : null : backgrounds.TryGetValue(k, out var b) ? (b.Item2, b.Item3) : null;
				}));
			P("studio.assets_custom_colour", L.T("Custom colour"), "colour", () => StudioPrefs.AssetsCustomColour, v => StudioPrefs.AssetsCustomColour = v?.ToString() ?? StudioPrefs.AssetsDefaultColour, () => StudioPrefs.AssetsDefaultColour,
				L.T("Six hexadecimal digits: #rrggbb."), Assets(nameof(StudioPrefs.AssetsCustomColour), p => p.When = () => StudioPrefs.AssetsBackground == "custom"));
			P("studio.assets_grid", L.T("Grid"), "bool", () => StudioPrefs.AssetsGrid, v => StudioPrefs.AssetsGrid = v is true, () => true, null, Assets(nameof(StudioPrefs.AssetsGrid)));
			P("studio.assets_floor_shadow", L.T("Floor shadow"), "bool", () => StudioPrefs.AssetsFloorShadow, v => StudioPrefs.AssetsFloorShadow = v is true, () => true, null, Assets(nameof(StudioPrefs.AssetsFloorShadow)));
			P("studio.assets_light", L.T("Light"), "choice", () => StudioPrefs.AssetsLight, v => StudioPrefs.AssetsLight = v?.ToString() ?? "studio", () => StudioPrefs.AssetsLights[0], null,
				Assets(nameof(StudioPrefs.AssetsLight), Pick(("studio", L.T("Studio")), ("day", L.T("Day")), ("neutral", L.T("Neutral")))));
			section = L.T("Scale");
			P("studio.assets_figure", L.T("Figure for scale"), "bool", () => StudioPrefs.AssetsFigure, v => StudioPrefs.AssetsFigure = v is true, () => false,
				L.T("A game character stands beside the asset."), Assets(nameof(StudioPrefs.AssetsFigure)));
			var figures = AssetsList("AssetsFigureChoices").Where(t => t.Length >= 2 && t[0] is string).Select(t => ((string)t[0]!, (t[1] as string) ?? (string)t[0]!)).ToArray();
			P("studio.assets_figure_character", L.T("Character"), "choice", () => StudioPrefs.AssetsFigureCharacter, v => StudioPrefs.AssetsFigureCharacter = v?.ToString() ?? StudioPrefs.AssetsDefaultFigure, () => StudioPrefs.AssetsDefaultFigure, null,
				Assets(nameof(StudioPrefs.AssetsFigureCharacter), p =>
				{
					p.Choices = figures.Length > 0 ? figures : new[] { (StudioPrefs.AssetsDefaultFigure, StudioPrefs.AssetsDefaultFigure) };
					p.When = () => StudioPrefs.AssetsFigure;
				}));

			page = "world";
			section = L.T("Loading");
			P("studio.preflight", L.T("Preload the surroundings"), "bool", () => S("Preflight"), v => StudioSwitch("Preflight", "PreflightMenu", v is true), () => true, L.T("Reads the sectors around the camera before you reach them."));
			P("studio.draw_distance", L.T("Distant city draw distance"), "choice", () => (_studio!.Renderer is { } r ? (double)r.DrawDistance : Convert.ToDouble(S("DrawDistance"))).ToString(CultureInfo.InvariantCulture), v => { if (_studio!.Renderer != null) _studio.Window.SetDrawDistance((float)D(v)); else SetS("DrawDistance", (float)D(v)); }, () => "0",
				more: Pick(("0", L.T("No limit")), ("100", "100 m"), ("200", "200 m"), ("400", "400 m"), ("800", "800 m")));

			// Keyboard shortcuts: the style above the keys (SettingsKeys.cs draws the keys).
			page = "keys";
			section = L.T("Style");
			P("studio.blender_keys", L.T("Blender shortcuts (G, R, S)"), "bool", () => S("BlenderKeys") is true, v => _studio!.Window.SetBlenderKeys(v is true), () => false,
				L.T("G, R and S move, turn and scale the selection, then X, Y or Z keeps one axis."));
			P("keys.form", L.T("Keyboard shape"), "choice", () => _s.KeyboardForm, v => _s.KeyboardForm = v?.ToString() ?? "auto", () => "auto",
				L.F("Automatic follows the keyboard layout Windows uses: {0} here. ANSI: United States, Poland. ISO: most of Europe, Spain, Portugal. JIS: Japan. ABNT2: Brazil.", Keys.AutoForm().ToUpperInvariant()),
				Pick(("auto", L.T("Automatic")), ("ansi", "ANSI"), ("iso", "ISO"), ("jis", "JIS"), ("abnt2", "ABNT2")));
			P("keys.names", L.T("Key names"), "choice", () => _s.KeyNames, v => _s.KeyNames = v?.ToString() ?? "ui", () => "ui",
				L.T("The letters and the shape always follow the keyboard. The names of Enter, Shift, Delete… follow this choice: on a US keyboard, a French interface still names Enter in French."),
				Pick(("ui", L.T("Studio's language")), ("keyboard", L.T("The keyboard's language"))));
			P("keys.reset_all", L.T("Every key"), "action", () => null, _ => { }, null, more: p =>
			{
				p.ActionText = L.T("Reset all");
				p.Act = () => _ = ResetKeysAsync();
			});

			// System
			page = "system";
			section = L.T("Console");
			void Console(string id, string label, Func<bool> get, Action<bool> set, bool def) =>
				P(id, label, "bool", () => get(), v => { set(v is true); ApplyConsoleFilters(); }, () => def);
			Console("studio.console_errors", L.T("Errors"), () => _s.ConsoleErrors, v => _s.ConsoleErrors = v, true);
			Console("studio.console_warnings", L.T("Warnings"), () => _s.ConsoleWarnings, v => _s.ConsoleWarnings = v, true);
			Console("studio.console_infos", L.T("Info"), () => _s.ConsoleInfos, v => _s.ConsoleInfos = v, false);
			Console("studio.console_collapse", L.T("Collapse repeated lines"), () => _s.ConsoleCollapse, v => _s.ConsoleCollapse = v, true);
			P("studio.log_file", L.T("Log file"), "info", () => StudioLog.Path, _ => { }, null, L.T("Debug lines go to the file only. Past 8 MB it moves to .old at the next start."), p =>
			{
				p.ActionText = L.T("Open the log's folder");
				p.Act = () => Process.Start(new ProcessStartInfo(System.IO.Path.GetDirectoryName(StudioLog.Path)!) { UseShellExecute = true });
			});
			section = L.T("AI agents");
			P("studio.ai_bridge", L.T("AI bridge (MCP)"), "bool", () => S("AiBridge"), v => { if (v is true) { _studio!.Window.StartBridge(); } else { _studio!.Window.StopBridge(); } }, () => true, L.T("Agents can drive this Studio through its pipe."));
			section = L.T("Game");
			P("studio.game", L.T("Game folder"), "info", () => S("Game"), _ => { }, null);
			StudioLog.Info("settings", $"preferences built: {all.Count} options in {all.Select(p => p.Page).Distinct().Count()} pages");
			return all;
		}

		// A world is loaded: Studio's handlers act on its session (they do nothing without one).
		private static bool World => _studio!.Window.Session != null;

		// One of Studio's switches: its handler with a world, else its setting and its menu tick, which the handler
		// would have set.
		private static void StudioSwitch(string setting, string menu, bool on)
		{
			if (World)
			{
				_studio!.Toggle(menu, on);
				return;
			}
			SetS(setting, on);
			Menu(menu, on);
		}

		private static void Menu(string menu, bool on) => _studio!.MenuItem(menu).IsChecked = on;

		// The language for the next start, saved as Studio's Help > Language does (MainWindow.ChooseLanguage) but
		// without its restart prompt, which opens on Studio's window under this one. The row says it waits.
		private static void Language(string code)
		{
			SetS("Language", code);
			Guard("language menu", () => _studio!.Window.InitializeLanguage());
		}

		// Studio's languages (Loc.Languages: code and name), and its automatic choice.
		private static (string, string)[] Languages()
		{
			var list = new List<(string, string)> { ("auto", L.T("Automatic (Windows)")) };
			try
			{
				foreach (Loc.Language l in Loc.Languages)
				{
					list.Add((l.Code, l.Name));
				}
			}
			catch (Exception ex)
			{
				StudioLog.Warn("settings", "Studio's languages not read: " + ex.Message);
			}
			if (list.Count == 1)
			{
				list.Add(("en", "English"));
				list.Add(("fr", "Français"));
			}
			return list.ToArray();
		}

		// The field of view as Studio shows it (its label), and the fly speed on Studio's log slider
		// (MainWindow.SpeedToSlider: 0.5 to 800 m/s over 0 to 100).
		private static double FieldOfView() =>
			double.TryParse(_studio!.Window.FieldOfViewLabel.Text.TrimEnd('°'), NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : Convert.ToDouble(S("FieldOfView"));

		private static double FlySpeed() =>
			_studio!.Window._viewport is { } vp && vp.FlySpeed is float f ? f : Convert.ToDouble(S("FlySpeed"));

		private static void FlySpeed(double speed) =>
			_studio!.Window.SpeedSlider.Value = Math.Log(Math.Clamp(speed, 0.5, 800) / 0.5) / Math.Log(1600.0) * 100.0;

		// The Library's card size (LibraryCards keeps it in its own file).
		private static double CardSize() => LibraryCards.Size;

		private static void CardSize(double size) => LibraryCards.CheckSize(size);
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct Rect32
	{
		public int Left, Top, Right, Bottom;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct MonitorInfo
	{
		public int Size;
		public Rect32 Monitor, Work;
		public uint Flags;
	}

	[DllImport("user32.dll")]
	private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);

	[DllImport("user32.dll")]
	private static extern bool GetWindowRect(IntPtr hwnd, out Rect32 rect);

	[DllImport("user32.dll")]
	private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

	[DllImport("user32.dll")]
	private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

	// GetDpiForWindow and SetWindowPos: HiddenFeatures.cs declares them for the whole class.
}
