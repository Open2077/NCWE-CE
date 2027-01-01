// SPDX-License-Identifier: GPL-3.0-only
// The Keyboard shortcuts page of the Preferences window, in two
// views. The list: Studio's own sections (MainWindow.ShortcutSections, read by reflection, so the actions added here
// come with them), a key cap to click and press again, a reset arrow on a changed key, the fixed keys greyed, then the
// other fixed keys (ExtraKeys). The keyboard: the board drawn from Windows' layout (scan codes read through the keyboard
// layout in use), one layer at a time (no modifier, Ctrl, Shift, Alt, right button held), each key coloured by family.
// The keys live in Studio's settings (StudioSettings.Shortcuts) and follow Studio's rule: a key does one thing, giving it
// to an action takes it from another.
using System;
using System.Collections.Generic;
using System.Globalization;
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
using Windows.System;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

public static partial class RenderMenu
{
	private static class Keys
	{
		private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

		private static string? _capturing;

		private static readonly TextBlock Status = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 0, 0, 0) };

		private static readonly List<(string Action, Button Cap, Button Reset, Border Bar)> Caps = new();

		private static int _layer;

		private static int _selectedScan = -1;

		// For a check by capture (Prefs.Check): the selected key (scan code) and the layer shown.
		public static void Select(int scan, int layer) => (_selectedScan, _layer) = (scan, Math.Clamp(layer, 0, 4));

		// ---- Studio's keys ---------------------------------------------------------------------------

		private static StudioSettings Settings => _studio!.Window._settings;

		private static string KeyFor(string action) => Settings.KeyFor(action);

		private static IDictionary<string, string> Overrides => Settings.Shortcuts;

		private static void Save() => Settings.Save();

		// StudioSettings.DefaultShortcuts: (Action, Label, Key) for every action a user can give a key.
		private static (string Action, string Key)[] Defaults()
		{
			return StudioSettings.DefaultShortcuts.Select(t => (t.Action, t.Key)).ToArray();
		}

		private static string DefaultKey(string action) => Defaults().FirstOrDefault(d => d.Action == action).Key ?? "None";

		private static string Label(string action) => MainWindow.ActionLabel(action) ?? action;

		private static string KeyText(string key) => MainWindow.KeyText(key) ?? key;

		private static string Glyph(string action) =>
			MainWindow.ActionGlyphs.TryGetValue(action, out string? s) ? s : "";

		private sealed record Section(string Title, string Glyph, string[] Actions, (string Glyph, string Label, string[] Keys)[] Fixed);

		// MainWindow.ShortcutSections(), in this window's own record.
		private static Section[] Sections() =>
			_studio!.Window.ShortcutSections()
				.Select(s => new Section(s.Title, s.Glyph, s.Actions, s.Fixed.Select(f => (f.Glyph, f.Label, f.Keys)).ToArray()))
				.ToArray();

		// The other fixed keys: the render menu, the bookmarks, the dock, the material sheet, the snapping keys.
		private static (string Glyph, string Label, string Keys)[] ExtraKeys() => new[]
		{
			("", L.T("View modes"), "Alt + 1 … 7"),
			("", L.T("Go to a bookmark"), "Ctrl + 1 … 9"),
			("", L.T("Save the view as a bookmark"), "Ctrl + Shift + B"),
			("", L.T("Dock the Library at the bottom, left or right"), "Ctrl + Shift + ← ↓ →"),
			("", L.T("Dock zone taller or shorter"), "Ctrl + Alt + ↑ ↓"),
			("", L.T("Material sheet as a column, or back"), "Ctrl + Shift + D"),
			("", L.T("Library card size"), L.T("Ctrl + wheel")),
			("", L.T("Distance of your project's icons"), L.T("Ctrl + Shift + wheel")),
			("", L.T("Slow move · smaller step · no box snap"), L.T("Shift · Ctrl · Alt")),
		};

		// Giving a key to an action takes it from any other (Studio's MainWindow.ShowShortcutsAsync, Bind).
		private static void Bind(string action, string key)
		{
			var said = new List<string>();
			if (key != "None")
			{
				foreach ((string other, string _) in Defaults().Where(d => d.Action != action && string.Equals(KeyFor(d.Action), key, StringComparison.OrdinalIgnoreCase)))
				{
					Overrides[other] = "None";
					said.Add(L.F("{0} was on “{1}”, which now has no key.", KeyText(key), Label(other)));
				}
			}
			Overrides[action] = key;
			Save();
			// Studio's own notes on a key it reads elsewhere too: a movement key of the game, and V.
			if (Enum.TryParse(key, out VirtualKey vk))
			{
				uint scan = MapVirtualKeyExW((uint)vk, 0, Layout());
				if (scan is 16 or 17 or 18 or 30 or 31 or 32 or 46 or 57)
				{
					said.Add(L.F("{0} also moves the camera while you look around (right button held).", KeyText(key)));
				}
				else if (vk == VirtualKey.V)
				{
					said.Add(L.T("V held while dragging also snaps onto vertices."));
				}
			}
			Status.Text = said.Count > 0 ? (key == "None" ? "" : L.F("“{0}”: {1}.", Label(action), KeyText(key)) + " ") + string.Join(" ", said)
				: key == "None" ? L.F("“{0}” has no key now.", Label(action)) : L.F("“{0}”: {1}.", Label(action), KeyText(key));
			StudioLog.Info("settings", $"key {action} = {key}" + (said.Count > 0 ? $", {said.Count} freed" : ""));
		}

		// The status line moves from page to page: out of its last parent first.
		private static TextBlock Detached(TextBlock t)
		{
			switch (t.Parent)
			{
				case Border b:
					b.Child = null;
					break;
				case Panel p:
					p.Children.Remove(t);
					break;
			}
			return t;
		}

		// For a check (Prefs.Check): a key given as a capture would.
		public static void CheckBind(string action, string key) => Bind(action, key);

		public static int ChangedCount() => Defaults().Count(d => !string.Equals(KeyFor(d.Action), d.Key, StringComparison.OrdinalIgnoreCase));

		public static Dictionary<string, string> Export() => Defaults().ToDictionary(d => d.Action, d => KeyFor(d.Action));

		// Imported keys go through Bind, so one key ends on one action; a key name Windows does not know is skipped.
		public static int Import(JsonElement keys)
		{
			int n = 0;
			foreach (JsonProperty k in keys.EnumerateObject())
			{
				string? key = k.Value.ValueKind == JsonValueKind.String ? k.Value.GetString() : null;
				if (key != null && Defaults().Any(d => d.Action == k.Name) && (key == "None" || Enum.TryParse(key, out VirtualKey _) || int.TryParse(key, out int _)))
				{
					Bind(k.Name, key);
					n++;
				}
				else
				{
					StudioLog.Warn("settings", $"import: key {k.Name} = {k.Value} skipped");
				}
			}
			return n;
		}

		public static void ResetAll()
		{
			Overrides.Clear();
			Save();
			Status.Text = L.T("Every key is back to its default.");
		}

		// ---- Capture: the next key pressed in the window ----------------------------------------------

		// A capture in progress ends: the window closed, the page changed, or the search took the keyboard.
		public static void Cancel()
		{
			if (_capturing != null)
			{
				_capturing = null;
				Status.Text = L.T("Nothing changed.");
				Prefs.Changed();
			}
		}

		// The window closed: nothing of it is kept but the layer and the selected key.
		public static void Forget()
		{
			_capturing = null;
			_drawBoard = null;
			_showView = null;
			Caps.Clear();
		}

		private static void Capture(string action)
		{
			_capturing = action;
			Status.Text = L.F("Press the new key for “{0}”. Esc cancels, Backspace leaves it without a key.", Label(action));
			Prefs.Changed();
		}

		public static void OnKey(KeyRoutedEventArgs e)
		{
			if (_capturing == null)
			{
				return;
			}
			e.Handled = true;
			VirtualKey k = e.Key;
			if (k is VirtualKey.None or VirtualKey.Shift or VirtualKey.Control or VirtualKey.Menu or VirtualKey.LeftShift or VirtualKey.RightShift or VirtualKey.LeftControl or VirtualKey.RightControl
				or VirtualKey.LeftMenu or VirtualKey.RightMenu or VirtualKey.LeftWindows or VirtualKey.RightWindows)
			{
				return;
			}
			string action = _capturing;
			_capturing = null;
			if (k == VirtualKey.Escape)
			{
				Status.Text = L.T("Nothing changed.");
			}
			else
			{
				Bind(action, k == VirtualKey.Back ? "None" : k.ToString());
			}
			Prefs.Changed();
		}

		// ---- The list ------------------------------------------------------------------------------------

		// Liste · Clavier, in the page's header.
		private static Action? _showView;

		// The switch shows the view the page draws (a check may have set it).
		public static void ShowView() => _showView?.Invoke();

		public static StackPanel ViewSwitch()
		{
			var list = new ToggleButton { Content = Pair("", L.T("List")), CornerRadius = new CornerRadius(4, 0, 0, 4), Padding = new Thickness(10, 4, 12, 5) };
			var board = new ToggleButton { Content = Pair("", L.T("Keyboard")), CornerRadius = new CornerRadius(0, 4, 4, 0), Padding = new Thickness(10, 4, 12, 5) };
			void Show() => (list.IsChecked, board.IsChecked) = (!_s.SettingsKeyboard, _s.SettingsKeyboard);
			_showView = Show;
			list.Click += (_, _) => Guard("shortcuts list", () => { Change("shortcuts view", () => _s.SettingsKeyboard = false); Show(); Prefs.Go("keys"); });
			board.Click += (_, _) => Guard("shortcuts keyboard", () => { Change("shortcuts view", () => _s.SettingsKeyboard = true); Show(); Prefs.Go("keys"); });
			Show();
			return new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 0, 0, 0), Children = { list, board } };
		}

		private static StackPanel Pair(string glyph, string text) => new() { Orientation = Orientation.Horizontal, Spacing = 6, Children = { new FontIcon { Glyph = glyph, FontSize = 12 }, new TextBlock { Text = text, FontSize = 13 } } };

		// The list's cards for a search (or all of them), the rows matching it; how many rows.
		public static int AddList(string query, bool changedOnly, string? page)
		{
			Caps.Clear();
			// The list is drawn: the keyboard of an earlier render is no longer on screen.
			_drawBoard = null;
			int rows = 0;
			if (Status.Text.Length > 0 && query.Length == 0)
			{
				Status.Foreground = Brush("AccentBrush");
				Prefs.Add(Detached(Status));
			}
			foreach (Section s in Sections())
			{
				StackPanel? holder = null;
				foreach (string action in s.Actions)
				{
					string key = KeyFor(action);
					bool changed = !string.Equals(key, DefaultKey(action), StringComparison.OrdinalIgnoreCase);
					if ((query.Length > 0 && !Prefs.Matches(Label(action), query) && !Prefs.Matches(KeyText(key), query)) || (changedOnly && !changed))
					{
						continue;
					}
					holder ??= Prefs.Card(s.Title, page);
					holder.Children.Add(ActionRow(action));
					rows++;
				}
				foreach ((string glyph, string label, string[] keys) in s.Fixed)
				{
					string text = string.Join(" ", keys);
					if (changedOnly || (query.Length > 0 && !Prefs.Matches(label, query)))
					{
						continue;
					}
					holder ??= Prefs.Card(s.Title, page);
					holder.Children.Add(FixedRow(glyph, label, text));
					rows++;
				}
			}
			StackPanel? extra = null;
			foreach ((string glyph, string label, string keys) in ExtraKeys())
			{
				if (changedOnly || (query.Length > 0 && !Prefs.Matches(label, query)))
				{
					continue;
				}
				extra ??= Prefs.Card(L.T("Fixed keys"), page);
				extra.Children.Add(FixedRow(glyph, label, keys));
				rows++;
			}
			return rows;
		}

		private static Grid Line(string glyph, string label, FrameworkElement right, Button? reset, Border? bar, bool dim = false)
		{
			var grid = new Grid { MinHeight = 40, Padding = new Thickness(14, 4, 8, 4), ColumnSpacing = 12, BorderBrush = Brush("HairlineBrush"), BorderThickness = new Thickness(0, 0, 0, 1),
				ColumnDefinitions = { new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition { Width = new GridLength(30) } } };
			if (bar != null)
			{
				grid.Children.Add(bar);
			}
			grid.Children.Add(new FontIcon { Glyph = glyph, FontSize = 14, Foreground = Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center });
			var text = new TextBlock { Text = label, FontSize = 14, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Foreground = dim ? Brush("TextSecondaryBrush") : Brush("TextPrimaryBrush") };
			Grid.SetColumn(text, 1);
			grid.Children.Add(text);
			right.VerticalAlignment = VerticalAlignment.Center;
			Grid.SetColumn(right, 2);
			grid.Children.Add(right);
			if (reset != null)
			{
				Grid.SetColumn(reset, 3);
				grid.Children.Add(reset);
			}
			return grid;
		}

		private static Grid ActionRow(string action)
		{
			var cap = new Button { MinWidth = 44, Height = 30, Padding = new Thickness(10, 0, 10, 0), CornerRadius = new CornerRadius(5), BorderThickness = new Thickness(1, 1, 1, 2), FontFamily = Font("MonoFont"), FontSize = 12 };
			cap.Click += (_, _) => Guard("capture key", () => Capture(action));
			// Studio's dialog ends a capture when its key cap loses the focus: so does this one.
			cap.LostFocus += (_, _) => Guard("capture key focus", () => { if (_capturing == action) Cancel(); });
			var reset = new Button { Width = 28, Height = 28, Padding = new Thickness(0), BorderThickness = new Thickness(0), Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)),
				Content = new FontIcon { Glyph = "", FontSize = 14, Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xE8, 0xB8, 0x60)) } };
			reset.Click += (_, _) => Guard("reset key", () => { Bind(action, DefaultKey(action)); Prefs.Changed(); });
			var bar = new Border { Width = 3, Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xE8, 0xB8, 0x60)), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(-14, 0, 0, 0) };
			Grid.SetColumnSpan(bar, 1);
			Caps.Add((action, cap, reset, bar));
			Grid row = Line(Glyph(action), Label(action), cap, reset, bar);
			AutomationProperties.SetName(cap, L.F("Key of “{0}”", Label(action)));
			return row;
		}

		private static Grid FixedRow(string glyph, string label, string keys)
		{
			var chip = new Border { Height = 28, Padding = new Thickness(8, 0, 8, 0), CornerRadius = new CornerRadius(5), BorderThickness = new Thickness(1, 1, 1, 2), BorderBrush = Brush("HairlineBrush"), Opacity = 0.8,
				Child = new TextBlock { Text = keys, FontSize = 12, FontFamily = Font("MonoFont"), VerticalAlignment = VerticalAlignment.Center, Foreground = Brush("TextSecondaryBrush") } };
			var lockIcon = new FontIcon { Glyph = "", FontSize = 12, Foreground = Brush("TextSecondaryBrush") };
			ToolTipService.SetToolTip(lockIcon, L.T("A fixed key"));
			var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { chip, lockIcon } };
			return Line(glyph, label, right, null, null, dim: true);
		}

		public static void Refresh()
		{
			foreach ((string action, Button cap, Button reset, Border bar) in Caps)
			{
				string key = KeyFor(action);
				bool changed = !string.Equals(key, DefaultKey(action), StringComparison.OrdinalIgnoreCase);
				cap.Content = _capturing == action ? L.T("Press a key…") : key == "None" ? L.T("None") : KeyText(key);
				cap.BorderBrush = _capturing == action ? Brush("AccentBrush") : Brush("HairlineBrush");
				reset.Visibility = bar.Visibility = changed ? Visibility.Visible : Visibility.Collapsed;
				string tip = L.F("Reset to its default: {0}", KeyText(DefaultKey(action)));
				ToolTipService.SetToolTip(reset, tip);
				AutomationProperties.SetName(reset, tip);
			}
			_drawBoard?.Invoke();
		}

		// ---- The keyboard -------------------------------------------------------------------------------

		private static Action? _drawBoard;

		// A key of the board: its scan code (0xE0xx for an extended key), width in key units; a scan of 0 is a gap, -1
		// the lower half of the ISO Enter. One table per physical form: ANSI (United States, Poland), ISO (most of
		// Europe), JIS (Japan: 半角/全角, ¥, ろ, 無変換, 変換, かな), ABNT2 (Brazil: one more key before the right Shift).
		// The function row and the navigation block are the same on the four.
		private static readonly (int Scan, double W)[] FunctionRow =
			{ (0x01, 1.0), (0, 1), (0x3B, 1), (0x3C, 1), (0x3D, 1), (0x3E, 1), (0, .5), (0x3F, 1), (0x40, 1), (0x41, 1), (0x42, 1), (0, .5), (0x43, 1), (0x44, 1), (0x57, 1), (0x58, 1), (0, .5), (0xE037, 1), (0x46, 1), (0xE045, 1) };

		private static readonly (int, double)[] NavTop = { (0, .5), (0xE052, 1), (0xE047, 1), (0xE049, 1) }, NavMid = { (0, .5), (0xE053, 1), (0xE04F, 1), (0xE051, 1) };

		private static (int, double)[] Span(int from, int to) => Enumerable.Range(from, to - from + 1).Select(s => (s, 1.0)).ToArray();

		private static (int, double)[] KeyRow(params object[] parts) => parts.SelectMany(p => p is (int, double)[] many ? many : new[] { ((int, double))p }).ToArray();

		private static readonly (int, double)[] Bottom = { (0x1D, 1.25), (0xE05B, 1.25), (0x38, 1.25), (0x39, 6.25), (0xE038, 1.25), (0xE05C, 1.25), (0xE05D, 1.25), (0xE01D, 1.25), (0, .5), (0xE04B, 1), (0xE050, 1), (0xE04D, 1) };

		private static readonly Dictionary<string, (int Scan, double W)[][]> Forms = new()
		{
			["iso"] = new[]
			{
				FunctionRow,
				KeyRow((0x29, 1.0), Span(0x02, 0x0D), (0x0E, 2.0), NavTop),
				KeyRow((0x0F, 1.5), Span(0x10, 0x1B), (0x1C, 1.5), NavMid),
				KeyRow((0x3A, 1.75), Span(0x1E, 0x28), (0x2B, 1.0), (-1, 1.25)),
				KeyRow((0x2A, 1.25), (0x56, 1.0), Span(0x2C, 0x35), (0x36, 2.75), (0, 1.5), (0xE048, 1.0)),
				Bottom,
			},
			["ansi"] = new[]
			{
				FunctionRow,
				KeyRow((0x29, 1.0), Span(0x02, 0x0D), (0x0E, 2.0), NavTop),
				KeyRow((0x0F, 1.5), Span(0x10, 0x1B), (0x2B, 1.5), NavMid),
				KeyRow((0x3A, 1.75), Span(0x1E, 0x28), (0x1C, 2.25)),
				KeyRow((0x2A, 2.25), Span(0x2C, 0x35), (0x36, 2.75), (0, 1.5), (0xE048, 1.0)),
				Bottom,
			},
			["jis"] = new[]
			{
				FunctionRow,
				KeyRow((0x29, 1.0), Span(0x02, 0x0D), (0x7D, 1.0), (0x0E, 1.0), NavTop),
				KeyRow((0x0F, 1.5), Span(0x10, 0x1B), (0x1C, 1.5), NavMid),
				KeyRow((0x3A, 1.75), Span(0x1E, 0x28), (0x2B, 1.0), (-1, 1.25)),
				KeyRow((0x2A, 2.25), Span(0x2C, 0x35), (0x73, 1.0), (0x36, 1.75), (0, 1.5), (0xE048, 1.0)),
				new[] { (0x1D, 1.25), (0xE05B, 1.25), (0x38, 1.25), (0x7B, 1.25), (0x39, 2.5), (0x79, 1.25), (0x70, 1.25), (0xE038, 1.25), (0xE05C, 1.25), (0xE05D, 1.25), (0xE01D, 1.25), (0, .5), (0xE04B, 1), (0xE050, 1), (0xE04D, 1) },
			},
			["abnt2"] = new[]
			{
				FunctionRow,
				KeyRow((0x29, 1.0), Span(0x02, 0x0D), (0x0E, 2.0), NavTop),
				KeyRow((0x0F, 1.5), Span(0x10, 0x1B), (0x1C, 1.5), NavMid),
				KeyRow((0x3A, 1.75), Span(0x1E, 0x28), (0x2B, 1.0), (-1, 1.25)),
				KeyRow((0x2A, 1.25), (0x56, 1.0), Span(0x2C, 0x35), (0x73, 1.0), (0x36, 1.75), (0, 1.5), (0xE048, 1.0)),
				Bottom,
			},
		};

		public static readonly string[] FormIds = { "auto", "ansi", "iso", "jis", "abnt2" };

		// For a check by capture: a keyboard language and a layout (an HKL already loaded in this session) to draw.
		private static string? _forceLang;

		private static IntPtr _forceHkl;

		public static void Force(string? lang, IntPtr hkl) => (_forceLang, _forceHkl) = (lang, hkl);

		private static (int Scan, double W)[][] Rows => Forms[Form()];

		// The language of the keyboard layout in use: the layout half of its HKL, or its language half when the layout
		// half is a device id (0xF…).
		private static int LayoutLang()
		{
			long h = Layout().ToInt64();
			int layout = (int)((h >> 16) & 0xFFFF);
			return (layout & 0xF000) == 0xF000 ? (int)(h & 0xFFFF) : layout;
		}

		// The keyboard's language, for the names printed on its keys: one of NCWE's six, English for any other.
		private static string KeyboardLang() => _forceLang ?? (LayoutLang() & 0x3FF) switch
		{
			0x0C => "fr", 0x0A => "es", 0x16 => "pt", 0x15 => "pl", 0x11 => "ja", _ => "en",
		};

		// The language of the names printed on keys without a character: Studio's by default, so a French user on a US
		private static string NamesLang()
		{
			if (_forceLang != null)
			{
				return _forceLang;
			}
			if (_s.KeyNames == "keyboard")
			{
				return KeyboardLang();
			}
			string code = L.Code.Length >= 2 ? L.Code[..2].ToLowerInvariant() : "en";
			return Printed.ContainsKey(code) ? code : "en";
		}

		// The physical form the layout comes on: JIS for Japanese, ABNT2 for Brazilian Portuguese, ANSI for US English,
		// Polish, Korean and Chinese, ISO for the others. The setting overrides it for a keyboard bought elsewhere.
		public static string AutoForm()
		{
			string lang = KeyboardLang();
			int id = LayoutLang();
			return lang == "ja" ? "jis" : id == 0x0416 ? "abnt2" : lang == "pl" || id == 0x0409 || (id & 0x3FF) is 0x12 or 0x04 ? "ansi" : "iso";
		}

		private static string Form() => _s.KeyboardForm is "ansi" or "iso" or "jis" or "abnt2" ? _s.KeyboardForm : AutoForm();

		// The names printed on the keys that carry no character, by keyboard language, as the keyboards sold there print
		private static readonly Dictionary<string, Dictionary<int, string>> Printed = new()
		{
			["en"] = new() { [0x1B] = "Esc", [0x09] = "Tab", [0x14] = "Caps Lock", [0x10] = "Shift", [0x0D] = "Enter", [0x2D] = "Insert", [0x24] = "Home", [0x21] = "PgUp", [0x2E] = "Delete", [0x23] = "End", [0x22] = "PgDn", [0x5D] = "Menu", [0x2C] = "PrtSc", [0x91] = "ScrLk", [0x13] = "Pause", [0x39] = "Space" },
			["fr"] = new() { [0x1B] = "Échap", [0x09] = "Tab", [0x14] = "Verr. maj", [0x10] = "Maj", [0x0D] = "Entrée", [0x2D] = "Inser", [0x24] = "Début", [0x21] = "Pg préc", [0x2E] = "Suppr", [0x23] = "Fin", [0x22] = "Pg suiv", [0x5D] = "Menu", [0x2C] = "Impr écran", [0x91] = "Arrêt défil", [0x13] = "Pause", [0x39] = "Espace" },
			["es"] = new() { [0x1B] = "Esc", [0x09] = "Tab", [0x14] = "Bloq Mayús", [0x10] = "Mayús", [0x0D] = "Intro", [0x2D] = "Insert", [0x24] = "Inicio", [0x21] = "Re Pág", [0x2E] = "Supr", [0x23] = "Fin", [0x22] = "Av Pág", [0x5D] = "Menú", [0x2C] = "Impr Pant", [0x91] = "Bloq Despl", [0x13] = "Pausa", [0x39] = "Espacio" },
			["pt"] = new() { [0x1B] = "Esc", [0x09] = "Tab", [0x14] = "Caps Lock", [0x10] = "Shift", [0x0D] = "Enter", [0x2D] = "Insert", [0x24] = "Home", [0x21] = "PgUp", [0x2E] = "Delete", [0x23] = "End", [0x22] = "PgDn", [0x5D] = "Menu", [0x2C] = "PrtSc", [0x91] = "ScrLk", [0x13] = "Pause", [0x39] = "Espaço" },
			["pl"] = new() { [0x1B] = "Esc", [0x09] = "Tab", [0x14] = "Caps Lock", [0x10] = "Shift", [0x0D] = "Enter", [0x2D] = "Insert", [0x24] = "Home", [0x21] = "PgUp", [0x2E] = "Delete", [0x23] = "End", [0x22] = "PgDn", [0x5D] = "Menu", [0x2C] = "PrtSc", [0x91] = "ScrLk", [0x13] = "Pause", [0x39] = "Spacja" },
			["ja"] = new() { [0x1B] = "Esc", [0x09] = "Tab", [0x14] = "英数", [0x10] = "Shift", [0x0D] = "Enter", [0x2D] = "Insert", [0x24] = "Home", [0x21] = "PageUp", [0x2E] = "Delete", [0x23] = "End", [0x22] = "PageDown", [0x5D] = "Menu", [0x2C] = "PrtSc", [0x91] = "ScrLk", [0x13] = "Pause", [0x39] = "スペース" },
		};

		// The JIS keys, by scan code: they keep their Japanese names on every JIS keyboard.
		private static readonly Dictionary<int, string> JisNames = new() { [0x29] = "半角/全角", [0x7D] = "¥", [0x73] = "ろ", [0x7B] = "無変換", [0x79] = "変換", [0x70] = "かな" };

		// The virtual key of each scan code of the form drawn, in the layout in use.
		private static Dictionary<int, int> VkOf()
		{
			var vkOf = new Dictionary<int, int>();
			foreach ((int scan, double _) in Rows.SelectMany(r => r).Where(k => k.Scan > 0))
			{
				int vk = (int)MapVirtualKeyExW((uint)(scan > 0xFF ? 0xE000 | (scan & 0xFF) : scan), 3, Layout());
				vk = scan switch { 0xE037 => 0x2C, 0xE045 => 0x13, 0x45 => 0x90, _ => vk };
				if (vk != 0)
				{
					vkOf[scan] = vk;
				}
			}
			return vkOf;
		}

		private const double Units = 18.5, Gap = 4;

		private static readonly string[] LayerNames = { "None", "Ctrl", "Shift", "Alt", "Right" };

		// What a key does in each layer: (layer, family, label). Family: tool, act, bl (Blender keys), fix, move.
		private static Dictionary<int, List<(int Layer, string Family, string Label, string? Action)>> Bindings(Dictionary<int, int> scanOfVk)
		{
			var map = new Dictionary<int, List<(int, string, string, string?)>>();
			void Add(int vk, int layer, string family, string label, string? action = null)
			{
				if (scanOfVk.TryGetValue(vk, out int scan))
				{
					(map.TryGetValue(scan, out var l) ? l : map[scan] = new()).Add((layer, family, label, action));
				}
			}
			Section[] sections = Sections();
			foreach (Section s in sections)
			{
				bool tools = s == sections[0];
				foreach (string action in s.Actions)
				{
					if (Vk(KeyFor(action)) is int vk)
					{
						Add(vk, 0, tools ? "tool" : "act", Label(action), action);
					}
				}
				string family = s.Glyph == "" ? "bl" : s.Glyph == "" ? "move" : "fix";
				foreach ((string _, string label, string[] keys) in s.Fixed)
				{
					var parsed = Parse(keys).ToList();
					string[] parts = label.Split(" · ");
					for (int i = 0; i < parsed.Count; i++)
					{
						Add(parsed[i].Vk, family == "move" ? 4 : parsed[i].Layer, family, parts.Length == parsed.Count ? parts[i] : label);
					}
				}
			}
			for (int i = 1; i <= 9; i++)
			{
				if (i <= 7)
				{
					Add(0x30 + i, 3, "fix", L.F("View mode {0}", i));
				}
				Add(0x30 + i, 1, "fix", L.F("Bookmark {0}", i));
			}
			return map;
		}

		private static int? Vk(string name) =>
			name == "None" || name.Length == 0 ? null : Enum.TryParse(name, out VirtualKey k) ? (int)k : int.TryParse(name, out int n) ? n : null;

		// Studio's fixed keys as written ("Ctrl", "+", "Z"; "V", "/", "B"; "Shift", "+", "X", "/", "Y"): each key with
		// its layer, a modifier carried over to the next keys of a "/" list. Mouse buttons and wheels are not keys.
		private static IEnumerable<(int Layer, int Vk)> Parse(string[] parts)
		{
			int layer = 0;
			bool afterPlus = false;
			foreach (string p in parts)
			{
				switch (p)
				{
					case "+":
						afterPlus = true;
						continue;
					case "/":
						continue;
					case "Ctrl":
						layer = 1;
						continue;
					case "Shift":
						layer = layer == 0 ? 2 : layer;
						continue;
					case "Alt":
						layer = layer == 0 ? 3 : layer;
						continue;
				}
				int? vk = p.Length == 1 && VkKeyScanExW(p[0], Layout()) is short v && v != -1 ? v & 0xFF
					: p.Length >= 2 && p[0] == 'F' && int.TryParse(p.AsSpan(1), out int f) && f is >= 1 and <= 12 ? 0x6F + f
					: p == "Esc" ? 0x1B : p == StudioText("Delete") ? 0x2E : p == StudioText("Backspace") ? 0x08 : p == StudioText("Enter") ? 0x0D : p == StudioText("Space") ? 0x20 : null;
				if (vk is int k)
				{
					yield return (layer, k);
				}
				_ = afterPlus;
			}
		}

		private static string StudioText(string english) => Loc.T(english);

		// The board's card: the layers, the legend, the keys, the selected key's line.
		public static void Board()
		{
			// The virtual key of each scan code in the layout in use, and the reverse: read again at each draw, since
			// the form can change.
			Dictionary<int, int> vkOf = VkOf();
			Dictionary<int, int> scanOf = vkOf.GroupBy(kv => kv.Value).ToDictionary(g => g.Key, g => g.First().Key);
			var bindings = Bindings(scanOf);
			var holder = Prefs.Card(L.T("Keyboard"), null);
			var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14, Padding = new Thickness(14, 10, 14, 6) };
			var layers = new StackPanel { Orientation = Orientation.Horizontal };
			string[] layerText = { L.T("No modifier"), "Ctrl", L.T("Shift"), "Alt", L.T("Right button held") };
			var layerButtons = new List<ToggleButton>();
			for (int i = 0; i < layerText.Length; i++)
			{
				int layer = i;
				var b = new ToggleButton { Content = layerText[i], FontSize = 13, CornerRadius = new CornerRadius(0), Padding = new Thickness(11, 4, 11, 5), IsChecked = i == _layer };
				b.Click += (_, _) => Guard("keyboard layer", () => { _layer = layer; foreach (ToggleButton o in layerButtons) o.IsChecked = o == b; _drawBoard?.Invoke(); });
				layerButtons.Add(b);
				layers.Children.Add(b);
			}
			tools.Children.Add(layers);
			var legend = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, VerticalAlignment = VerticalAlignment.Center };
			foreach ((string family, string text) in new[] { ("tool", L.T("Tools")), ("act", L.T("Actions")), ("bl", L.T("Blender shortcuts")), ("move", L.T("Moving")), ("fix", L.T("Fixed")), ("", L.T("Free")) })
			{
				legend.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Children = { new Border { Width = 12, Height = 12, CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(1), Background = Ground(family), BorderBrush = Edge(family) }, new TextBlock { Text = text, FontSize = 12, Foreground = Brush("TextSecondaryBrush") } } });
			}
			tools.Children.Add(legend);
			holder.Children.Add(new ScrollViewer { Content = tools, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalScrollMode = ScrollMode.Auto, VerticalScrollMode = ScrollMode.Disabled });
			var canvas = new Canvas { Margin = new Thickness(14, 6, 14, 10), HorizontalAlignment = HorizontalAlignment.Stretch };
			var host = new Grid { Children = { canvas } };
			holder.Children.Add(host);
			var detail = new Grid { Margin = new Thickness(14, 0, 14, 14), Padding = new Thickness(12, 10, 12, 10), ColumnSpacing = 14, CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), BorderBrush = Brush("HairlineBrush"), Background = Brush("PaneHeaderBrush"),
				ColumnDefinitions = { new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } } };
			holder.Children.Add(detail);
			if (Status.Text.Length > 0)
			{
				Status.Foreground = Brush("AccentBrush");
				holder.Children.Add(new Border { Padding = new Thickness(14, 0, 14, 12), Child = Detached(Status) });
			}
			string drawn = "";
			void Draw()
			{
				double width = host.ActualWidth - 28;
				if (width <= 0)
				{
					return;
				}
				vkOf = VkOf();
				scanOf = vkOf.GroupBy(kv => kv.Value).ToDictionary(g => g.Key, g => g.First().Key);
				bindings = Bindings(scanOf);
				// What the board shows: drawn again only when it differs from the last draw.
				string state = string.Join("|", Math.Round(width), Layout(), Form(), NamesLang(), _layer, _selectedScan, _capturing,
					string.Join(";", bindings.OrderBy(kv => kv.Key).Select(kv => kv.Key + ":" + string.Join(",", kv.Value.Select(b => b.Layer + b.Family + b.Label + b.Action)))));
				if (state == drawn)
				{
					return;
				}
				drawn = state;
				canvas.Children.Clear();
				double unit = (width - Gap * 18) / Units;
				if (unit < 12)
				{
					return;
				}
				double h = Math.Clamp(unit * 1.12, 30, 60);
				bool names = unit >= 40;
				double y = 0;
				for (int r = 0; r < Rows.Length; r++)
				{
					double x = 0, rowH = r == 0 ? h * 0.85 : h;
					foreach ((int scan, double w) in Rows[r])
					{
						double kw = w * unit + (w - 1) * Gap;
						if (scan == -1)
						{
							// The tail of the ISO Enter key, under its top on the row above.
							canvas.Children.Add(At(new Border { Width = kw, Height = rowH + Gap + 2, CornerRadius = new CornerRadius(0, 0, 5, 5), Background = Ground(Family(bindings, 0x1C)), BorderBrush = Edge(Family(bindings, 0x1C)), BorderThickness = new Thickness(1, 0, 1, 3) }, x, y - Gap - 2));
						}
						else if (scan > 0)
						{
							canvas.Children.Add(At(Key(scan, vkOf.GetValueOrDefault(scan), kw, rowH, names, bindings, Draw), x, y));
						}
						x += kw + Gap;
					}
					y += rowH + Gap + (r == 0 ? 6 : 0);
				}
				canvas.Height = y;
				StudioLog.Debug("settings", $"keyboard drawn: {canvas.Children.Count} keys, form {Form()}, layer {_layer}");
				Detail(detail, vkOf, bindings);
			}
			host.SizeChanged += (_, _) => Guard("keyboard layout", Draw);
			_drawBoard = () => Guard("keyboard draw", Draw);

		}

		private static UIElement At(FrameworkElement e, double x, double y)
		{
			Canvas.SetLeft(e, x);
			Canvas.SetTop(e, y);
			return e;
		}

		private static string Family(Dictionary<int, List<(int Layer, string Family, string Label, string? Action)>> b, int scan) =>
			b.TryGetValue(scan, out var l) && l.FirstOrDefault(x => x.Layer == _layer) is { Label: not null } hit ? hit.Family : "";

		private static Brush Ground(string family) => new SolidColorBrush(family switch
		{
			"tool" => Windows.UI.Color.FromArgb(255, 0x23, 0x36, 0x4F),
			"act" => Windows.UI.Color.FromArgb(255, 0x21, 0x40, 0x3A),
			"bl" => Windows.UI.Color.FromArgb(255, 0x45, 0x35, 0x1F),
			"move" => Windows.UI.Color.FromArgb(255, 0x35, 0x2A, 0x4A),
			"fix" => Windows.UI.Color.FromArgb(255, 0x2B, 0x2D, 0x33),
			_ => Windows.UI.Color.FromArgb(255, 0x24, 0x27, 0x2D),
		});

		// The action tag's text, light enough on its dark band (#15171B): 7:1 or more.
		private static Brush Ink(string family) => new SolidColorBrush(family switch
		{
			"tool" => Windows.UI.Color.FromArgb(255, 0x8F, 0xBE, 0xF2),
			"act" => Windows.UI.Color.FromArgb(255, 0x6F, 0xDB, 0xBE),
			"bl" => Windows.UI.Color.FromArgb(255, 0xEC, 0xC0, 0x72),
			"move" => Windows.UI.Color.FromArgb(255, 0xC0, 0xAA, 0xF4),
			_ => Windows.UI.Color.FromArgb(255, 0xC9, 0xCC, 0xD2),
		});

		private static Brush Edge(string family) => new SolidColorBrush(family switch
		{
			"tool" => Windows.UI.Color.FromArgb(255, 0x3D, 0x7D, 0xCA),
			"act" => Windows.UI.Color.FromArgb(255, 0x3F, 0xA9, 0x8F),
			"bl" => Windows.UI.Color.FromArgb(255, 0xC9, 0x8A, 0x3A),
			"move" => Windows.UI.Color.FromArgb(255, 0x8E, 0x6F, 0xD0),
			"fix" => Windows.UI.Color.FromArgb(255, 0x5A, 0x5E, 0x66),
			_ => Windows.UI.Color.FromArgb(255, 0x3A, 0x3E, 0x46),
		});

		// One keycap: its legend small at the top left, the action's short name large under it.
		private static FrameworkElement Key(int scan, int vk, double w, double h, bool names, Dictionary<int, List<(int Layer, string Family, string Label, string? Action)>> bindings, Action redraw)
		{
			string family = Family(bindings, scan);
			var hit = bindings.TryGetValue(scan, out var l) ? l.Where(x => x.Layer == _layer).ToList() : new();
			var stack = new Grid { RowDefinitions = { new RowDefinition { Height = GridLength.Auto }, new RowDefinition() } };
			// A long printed name (半角/全角, PageDown, Bloq Mayús) gets a smaller size to fit its key, never a cut.
			string legend = Legend(scan, vk);
			double ems = legend.Sum(c => c > 0x2E80 ? 1.0 : 0.62);
			double size = Math.Clamp((w - 10) / Math.Max(ems, 1), 8.5, names ? 12.5 : 11);
			stack.Children.Add(new TextBlock { Text = legend, FontSize = size, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xE8, 0xEA, 0xEE)), TextTrimming = TextTrimming.Clip });
			// The action is a tag on the key, not a second print: a dark band at its foot, written in its family's
			// colour, so it never reads as the key's own name printed above it.
			if (names && hit.Count > 0)
			{
				var name = new TextBlock { Text = hit[0].Action is string act && ShortName(act) is string sn ? sn : Short(hit[0].Label), FontSize = 11, CharacterSpacing = -25, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = Ink(family), TextTrimming = TextTrimming.CharacterEllipsis, HorizontalAlignment = HorizontalAlignment.Center };
				var tag = new Border { Child = name, Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x15, 0x17, 0x1B)), CornerRadius = new CornerRadius(3), Padding = new Thickness(1, 1, 1, 2), Margin = new Thickness(-3, 0, -2, -1), VerticalAlignment = VerticalAlignment.Bottom };
				Grid.SetRow(tag, 1);
				stack.Children.Add(tag);
			}
			var key = new Button
			{
				Width = w, Height = h, Padding = new Thickness(5, 3, 4, 3), CornerRadius = new CornerRadius(5), BorderThickness = new Thickness(1, 1, 1, 3),
				Background = Ground(family), BorderBrush = scan == _selectedScan ? new SolidColorBrush(Windows.UI.Color.FromArgb(255, 255, 255, 255)) : Edge(family),
				HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch, Content = stack,
			};
			if (scan == _selectedScan)
			{
				key.BorderThickness = new Thickness(2, 2, 2, 3);
			}
			string tip = hit.Count == 0 ? L.F("{0}: free", Legend(scan, vk)) : Legend(scan, vk) + " · " + string.Join(" · ", hit.Select(x => x.Label));
			ToolTipService.SetToolTip(key, tip);
			AutomationProperties.SetName(key, tip);
			key.Click += (_, _) => Guard("keyboard key", () => { _selectedScan = scan; redraw(); });
			return key;
		}

		// The selected key: what it does in each layer, and the button that gives it to its action anew.
		private static void Detail(Grid detail, Dictionary<int, int> vkOf, Dictionary<int, List<(int Layer, string Family, string Label, string? Action)>> bindings)
		{
			detail.Children.Clear();
			if (_selectedScan < 0)
			{
				detail.Children.Add(new TextBlock { Text = L.T("Click a key to see what it does with each modifier."), FontSize = 12, Foreground = Brush("TextSecondaryBrush") });
				return;
			}
			string legend = Legend(_selectedScan, vkOf.GetValueOrDefault(_selectedScan));
			detail.Children.Add(new Border { Padding = new Thickness(12, 6, 12, 6), CornerRadius = new CornerRadius(5), BorderThickness = new Thickness(1, 1, 1, 3), BorderBrush = Brush("HairlineBrush"),
				Child = new TextBlock { Text = legend, FontFamily = Font("MonoFont"), FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold } });
			var all = bindings.TryGetValue(_selectedScan, out var l) ? l : new();
			string[] layerText = { L.T("No modifier"), "Ctrl", L.T("Shift"), "Alt", L.T("Right button held") };
			var lines = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
			lines.Children.Add(new TextBlock { Text = all.Count == 0 ? L.T("Free in every layer.") : string.Join(" · ", all.Select(x => $"{layerText[x.Layer]} : {x.Label}")), FontSize = 13, TextWrapping = TextWrapping.Wrap });
			Grid.SetColumn(lines, 1);
			detail.Children.Add(lines);
			if (all.FirstOrDefault(x => x.Action != null && x.Layer == 0) is { Action: string action })
			{
				var change = new Button { Content = L.T("Change the key…") };
				change.Click += (_, _) => Guard("change key", () => Capture(action));
				Grid.SetColumn(change, 2);
				detail.Children.Add(change);
			}
		}

		// A key's legend: the name printed on it by the keyboard's language (Printed, JisNames), else its character in the
		// layout in use (the digit of the number row with its own character).
		private static string Legend(int scan, int vk)
		{
			string lang = NamesLang();
			Dictionary<int, string> printed = Printed[lang];
			if (Form() == "jis" && JisNames.TryGetValue(scan, out string? jis))
			{
				return jis;
			}
			switch (scan)
			{
				case 0x39:
					return printed[0x39];
				case 0xE038:
					return KeyboardLang() == "ja" || LayoutLang() is 0x0409 or 0x0415 ? "Alt" : "Alt Gr";
			}
			string? named = vk switch
			{
				0x1B or 0x09 or 0x14 or 0x0D or 0x2D or 0x24 or 0x21 or 0x2E or 0x23 or 0x22 or 0x5D or 0x2C or 0x91 or 0x13 => printed[vk],
				0x10 or 0xA0 or 0xA1 => printed[0x10], 0x11 or 0xA2 or 0xA3 => "Ctrl", 0x5B or 0x5C => "Win", 0x12 or 0xA4 => "Alt", 0xA5 => "Alt Gr",
				0x08 => "⌫", 0x26 => "↑", 0x28 => "↓", 0x25 => "←", 0x27 => "→",
				>= 0x70 and <= 0x7B => "F" + (vk - 0x6F).ToString(CultureInfo.InvariantCulture),
				_ => null,
			};
			if (named != null)
			{
				return named;
			}
			string plain = Char(vk, scan, false), shifted = Char(vk, scan, true);
			if (shifted.Length == 1 && char.IsDigit(shifted[0]) && plain != shifted)
			{
				return shifted + " " + plain;
			}
			return plain.ToUpper(CultureInfo.CurrentCulture);
		}

		private static string Char(int vk, int scan, bool shift)
		{
			var state = new byte[256];
			if (shift)
			{
				state[0x10] = 0x80;
			}
			var buf = new char[4];
			// Flag 4: the call leaves the keyboard's dead-key state as it was (Windows 10 1607 and later).
			int n = ToUnicodeEx((uint)vk, (uint)(scan & 0xFF), state, buf, buf.Length, 4, Layout());
			return n > 0 ? new string(buf, 0, n) : n < 0 ? buf[0].ToString() : "";
		}

		private static string Short(string label)
		{
			int cut = label.IndexOfAny(new[] { '(', ':', ',' });
			string s = (cut > 0 ? label[..cut] : label).Trim();
			s = s.Length > 9 && s.IndexOf(' ') > 0 ? s[..s.IndexOf(' ')] : s;
			return s.Length > 0 ? char.ToUpper(s[0], CultureInfo.CurrentCulture) + s[1..] : s;
		}

		// The rebindable actions' names on a keycap: short enough for a key of about 48 px.
		private static string? ShortName(string action) => action switch
		{
			"Select" => L.T("Pick"), "Move" => L.T("Grab"), "Rotate" => L.T("Rotate"), "Scale" => L.T("Scale"), "Place" => L.T("Place"),
			"Road" => L.T("Road"), "Element" => L.T("Element"), "Traffic" => L.T("Traffic"), "Elevator" => L.T("Lift"), "Terrain" => L.T("Terrain"),
			"Focus" => L.T("Frame"), "Delete" => L.T("Del"), "Drop" => L.T("Drop"), "Hide" => L.T("Hide"), "Lock" => L.T("Lock"),
			"Deselect" => L.T("Deselect"), "Finish" => L.T("Finish"), "Radial" => L.T("Radial"), "MeshEdit" => L.T("Mesh"), "ToggleWalk" => L.T("Fly/walk"),
			"Note" => L.T("Note"), "MoveToFolder" => L.T("Folder"), "Isolate" => L.T("Isolate"),
			_ => null,
		};

		private static IntPtr Layout() => _forceHkl != IntPtr.Zero ? _forceHkl : GetKeyboardLayout(GetWindowThreadProcessId(WinRT.Interop.WindowNative.GetWindowHandle(_window!), IntPtr.Zero));

		// The layouts loaded in this session, for a check that draws another one than the active (nothing is loaded).
		public static IntPtr LoadedLayout(string hex)
		{
			int n = GetKeyboardLayoutList(0, null);
			var list = new IntPtr[n];
			GetKeyboardLayoutList(n, list);
			return list.FirstOrDefault(h => h.ToInt64().ToString("x8", CultureInfo.InvariantCulture).EndsWith(hex.ToLowerInvariant().TrimStart('0'), StringComparison.Ordinal));
		}

		[DllImport("user32.dll")]
		private static extern int GetKeyboardLayoutList(int count, [Out] IntPtr[]? list);

		[DllImport("user32.dll")]
		private static extern IntPtr GetKeyboardLayout(uint thread);

		[DllImport("user32.dll")]
		private static extern uint GetWindowThreadProcessId(IntPtr hwnd, IntPtr process);

		[DllImport("user32.dll")]
		private static extern uint MapVirtualKeyExW(uint code, uint mapType, IntPtr hkl);

		[DllImport("user32.dll", CharSet = CharSet.Unicode)]
		private static extern short VkKeyScanExW(char ch, IntPtr hkl);

		[DllImport("user32.dll", CharSet = CharSet.Unicode)]
		private static extern int ToUnicodeEx(uint vk, uint scan, byte[] state, [Out] char[] buf, int size, uint flags, IntPtr hkl);
	}
}
