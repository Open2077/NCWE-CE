// SPDX-License-Identifier: GPL-3.0-only
// Four features Studio has but hides, made visible.
// - View bookmarks (Studio's own list, the World tab's) get a section in the Camera drop-down. The list
//   can be very long: the section shows the first nine, each with its key Ctrl+1 to
//   Ctrl+9, and a search field over all of them once there are more. Ctrl+Shift+B saves the view.
// - File > Check the project… runs StudioSession.ValidateAsync, until now reached by the MCP only, and
//   lists what would stop or change an export. A line that names a piece of the project gets a Go button.
// - An Erase switch under the terrain brushes sets the brush's own Erase flag, reached before only by
//   holding Alt during a stroke. It says what it does for the brush in hand, and is off for the brushes
//   without an opposite.
// RenderMenu.Attach calls AttachHidden, RenderMenu.HandleKey calls HandleHiddenKey.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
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
using NCWE.Studio.Viewport;

namespace NCWE.Studio;

public static partial class RenderMenu
{
	private static void AttachHidden()
	{
		Guard("note tool button", AttachNotes);
		Guard("check the project", AttachProjectCheck);
		Guard("open any project file", AttachOpenAnyProject);
		Guard("preferences", AttachPreferences);
		Guard("pivot menu", AttachPivotMenu);
		Guard("terrain erase switch", AttachTerrainErase);
		Guard("view menu", AttachViewMenu);
	}

	// Called from HandleKey, before Studio's own keys.
	private static bool HandleHiddenKey(Microsoft.UI.Xaml.Input.KeyRoutedEventArgs args)
	{
		if (args is not KeyRoutedEventArgs e || _studio == null)
		{
			return false;
		}
		bool ctrl = Held(0x11), shift = Held(0x10), alt = Held(0x12);
		bool text = _window?.Content?.XamlRoot is { } root && FocusManager.GetFocusedElement(root) is TextBox or PasswordBox or RichEditBox or AutoSuggestBox or NumberBox;
		return HandleBookmarkKey(e, ctrl, shift, alt, text) || HandleNoteKey(e, ctrl, shift, alt, text) || HandleIsolateKey(e, ctrl, shift, alt, text);
	}

	// Isolate selection has its own changeable key, the "Isolate" action of Studio's shortcut table, unset
	// by default; Shift + the Hide key still isolates, as Studio does. Studio's key switch has no case for the
	// action, so it is handled here.
	private static readonly Lazy<bool> IsolateAction = new(() =>
	{
		return StudioSettings.DefaultShortcuts.Any(entry => entry.Action == "Isolate");
	});

	private static bool HandleIsolateKey(KeyRoutedEventArgs e, bool ctrl, bool shift, bool alt, bool text)
	{
		if (ctrl || shift || alt || text || e.KeyStatus.WasKeyDown || !IsolateAction.Value || !IsStudioKey(e.Key, "Isolate") || ViewportSession() is not { } session)
		{
			return false;
		}
		session.ToggleIsolation();
		e.Handled = true;
		return true;
	}

	private static bool Held(int key) => (GetKeyState(key) & 0x8000) != 0;

	// ---- View bookmarks ---------------------------------------------------------------------------------------

	// The rows shown without a search: the ones Ctrl+1 to Ctrl+9 reach.
	private const int BookmarkKeys = 9;

	private static IList? Bookmarks()
	{
		if (_sampleBookmarks != null)
		{
			return _sampleBookmarks;
		}
		return _studio!.Window._settings.Bookmarks;
	}

	private static string BookmarkName(object bookmark) => ((CameraBookmark)bookmark).Name;

	private static string BookmarkPlace(object bookmark)
	{
		var b = (CameraBookmark)bookmark;
		return $"{b.X:0} {b.Y:0} {b.Z:0}";
	}

	private static void GoToBookmark(object bookmark)
	{
		StudioSession? session = _studio!.Window.Session;
		if (session == null)
		{
			return;
		}
		session.GoTo((CameraBookmark)bookmark);
		StudioLog.Info(Part, "went to bookmark " + BookmarkName(bookmark));
	}

	// Studio's own add (MainWindow.OnAddBookmark): its name box, its list, its map pins and its saved settings.
	private static void SaveBookmark(string name)
	{
		if (_studio!.Window.Session == null)
		{
			return;
		}
		_studio.Window.BookmarkName.Text = name.Trim();
		_studio.Window.OnAddBookmark(null, new RoutedEventArgs());
		StudioLog.Info(Part, "view bookmark saved" + (name.Trim().Length > 0 ? ": " + name.Trim() : ""));
	}

	private static bool HandleBookmarkKey(KeyRoutedEventArgs e, bool ctrl, bool shift, bool alt, bool text)
	{
		if (!ctrl || alt || text)
		{
			return false;
		}
		if (shift && e.Key == VirtualKey.B)
		{
			Guard("save view key", () => SaveBookmark(""));
			e.Handled = true;
			return true;
		}
		int digit = e.Key >= VirtualKey.Number1 && e.Key <= VirtualKey.Number9 ? e.Key - VirtualKey.Number0
			: e.Key >= VirtualKey.NumberPad1 && e.Key <= VirtualKey.NumberPad9 ? e.Key - VirtualKey.NumberPad0 : 0;
		if (shift || digit == 0)
		{
			return false;
		}
		Guard("bookmark key", () =>
		{
			if (Bookmarks() is { } list && digit <= list.Count && list[digit - 1] is { } bookmark)
			{
				GoToBookmark(bookmark);
			}
		});
		e.Handled = true;
		return true;
	}

	// The Camera drop-down's Bookmarks section (ToolbarCompact.CameraButton adds it).
	internal static UIElement BookmarkSection(Func<FlyoutBase?> flyout)
	{
		var count = new TextBlock { FontSize = 12, Foreground = Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(8, 0, 0, 1) };
		var title = new StackPanel
		{
			Orientation = Orientation.Horizontal,
			Margin = new Thickness(0, 12, 0, 0),
			Children =
			{
				new FontIcon { Glyph = "\uE718", FontSize = 14, Margin = new Thickness(0, 0, 8, 0) },
				new TextBlock { Text = L.T("Bookmarks"), FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
				count,
			},
		};
		var search = new TextBox { FontSize = 12, Visibility = Visibility.Collapsed };
		var searchRow = new Grid { ColumnSpacing = 8, ColumnDefinitions = { new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition() }, Visibility = Visibility.Collapsed };
		var searchIcon = new FontIcon { Glyph = "\uE721", FontSize = 13, Foreground = Brush("TextSecondaryBrush") };
		Grid.SetColumn(search, 1);
		searchRow.Children.Add(searchIcon);
		searchRow.Children.Add(search);
		var rows = new StackPanel { Spacing = 1 };
		var scroller = new ScrollViewer { Content = rows, MaxHeight = 30 * BookmarkKeys + 8, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
		var more = new TextBlock { FontSize = 12, Foreground = Brush("TextSecondaryBrush"), Margin = new Thickness(4, 2, 0, 0), TextWrapping = TextWrapping.Wrap };
		var empty = Hint(L.T("Bookmark the places you edit often."));

		var name = new TextBox { FontSize = 12, PlaceholderText = L.T("Name this view") };
		var save = new Button
		{
			Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { new FontIcon { Glyph = "\uE718", FontSize = 13 }, new TextBlock { Text = L.T("Save view"), FontSize = 12 } } },
		};
		ToolTipService.SetToolTip(save, L.T("Saves where the camera is and where it looks  (Ctrl+Shift+B)"));
		var saveRow = new Grid { ColumnSpacing = 8, ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } }, Margin = new Thickness(0, 6, 0, 0) };
		Grid.SetColumn(save, 1);
		saveRow.Children.Add(name);
		saveRow.Children.Add(save);

		UIElement Row(object bookmark, int index)
		{
			var grid = new Grid { ColumnSpacing = 8, ColumnDefinitions = { new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } } };
			var label = new TextBlock { Text = BookmarkName(bookmark), FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
			var key = new TextBlock { Text = index < BookmarkKeys ? $"Ctrl+{index + 1}" : "", FontSize = 11, Foreground = Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center };
			Grid.SetColumn(label, 1);
			Grid.SetColumn(key, 2);
			grid.Children.Add(new FontIcon { Glyph = "\uE718", FontSize = 12, Foreground = Brush("TextSecondaryBrush") });
			grid.Children.Add(label);
			grid.Children.Add(key);
			var button = new Button
			{
				Content = grid,
				Height = 30,
				HorizontalAlignment = HorizontalAlignment.Stretch,
				HorizontalContentAlignment = HorizontalAlignment.Stretch,
				Padding = new Thickness(8, 0, 8, 0),
				Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)),
				BorderThickness = new Thickness(0),
			};
			ToolTipService.SetToolTip(button, $"{BookmarkName(bookmark)}\n{BookmarkPlace(bookmark)}");
			AutomationProperties.SetName(button, BookmarkName(bookmark));
			button.Click += (_, _) => Guard("go to bookmark", () => { GoToBookmark(bookmark); flyout()?.Hide(); });
			return button;
		}

		void Fill()
		{
			if (_bookmarkSearchText is { } sample)
			{
				_bookmarkSearchText = null;
				search.Text = sample;
				return;
			}
			IList list = Bookmarks() ?? Array.Empty<object>();
			int total = list.Count;
			count.Text = total > 0 ? total.ToString() : "";
			bool long_ = total > BookmarkKeys;
			searchRow.Visibility = long_ ? Visibility.Visible : Visibility.Collapsed;
			search.Visibility = searchRow.Visibility;
			search.PlaceholderText = L.F("Search the {0} views…", total);
			string query = long_ ? search.Text.Trim() : "";
			rows.Children.Clear();
			var shown = new List<(object Bookmark, int Index)>();
			for (int i = 0; i < total; i++)
			{
				if (list[i] is { } b && (query.Length == 0 ? i < BookmarkKeys : BookmarkName(b).Contains(query, StringComparison.CurrentCultureIgnoreCase)))
				{
					shown.Add((b, i));
				}
			}
			foreach ((object b, int i) in shown)
			{
				rows.Children.Add(Row(b, i));
			}
			empty.Visibility = total == 0 ? Visibility.Visible : Visibility.Collapsed;
			more.Text = query.Length == 0
				? (long_ ? L.F("{0} more: type a name above to find them.", total - BookmarkKeys) : "")
				: (shown.Count == 0 ? L.T("No view has this name.") : "");
			more.Visibility = more.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
		}

		search.TextChanged += (_, _) => Guard("bookmark search", Fill);
		save.Click += (_, _) => Guard("save view", () => { SaveBookmark(name.Text); name.Text = ""; Fill(); });
		name.KeyDown += (_, e) =>
		{
			if (e.Key == VirtualKey.Enter)
			{
				Guard("save view", () => { SaveBookmark(name.Text); name.Text = ""; Fill(); });
				e.Handled = true;
			}
		};
		var section = new StackPanel { Spacing = 4, Children = { title, searchRow, scroller, more, empty, saveRow } };
		section.Loaded += (_, _) => Guard("bookmarks", Fill);
		_fillBookmarks = Fill;
		return section;
	}

	private static Action? _fillBookmarks;

	// The Camera drop-down's Opening calls this: the list follows the World tab's edits.
	internal static void RefreshBookmarks() => Guard("bookmarks", () => _fillBookmarks?.Invoke());

	// ---- File > Check the project… ----------------------------------------------------------------------------

	private static void AttachProjectCheck()
	{
		var bar = _studio!.Window.MainMenu;
		MenuBarItem file = bar.Items[0];
		// Before the exports: the first item with the ArchiveXL export's glyph, the window's language aside.
		int at = file.Items.ToList().FindIndex(i => i is MenuFlyoutItem { Icon: FontIcon { Glyph: "\uEDE1" } });
		var item = new MenuFlyoutItem { Text = L.T("Check the project…"), Icon = new FontIcon { Glyph = "\uE9D5" } };
		ToolTipService.SetToolTip(item, L.T("Lists what would stop the export or change what it writes, before you export"));
		item.Click += (_, _) => _ = CheckProjectAsync();
		if (at < 0)
		{
			file.Items.Add(item);
		}
		else
		{
			file.Items.Insert(at, item);
		}
	}

	// ---- File > Open… ---------------------------------------------------------------------------------------

	// Studio's Open (MainWindow.OnOpenProject) lists *.json only: a project saved as .ncwe opened from the recent
	// list but not from Open. Studio's File > Open and the home screen's Open are hidden, and two items in their
	// place pick .json and .ncwe, then open through MainWindow.OpenRecent, which also asks to keep unsaved changes
	// and waits for the game to load.
	private static readonly string[] ProjectFiles = { ".json", ".ncwe" };

	private static void AttachOpenAnyProject()
	{
		var bar = _studio!.Window.MainMenu;
		var items = bar.Items[0].Items;
		// Studio's item: Ctrl+O, else the open-file or open-folder glyph.
		MenuFlyoutItem? open = items.OfType<MenuFlyoutItem>().FirstOrDefault(i => i.KeyboardAccelerators.Any(k => k.Key == VirtualKey.O && k.Modifiers == VirtualKeyModifiers.Control))
			?? items.OfType<MenuFlyoutItem>().FirstOrDefault(i => i.Icon is FontIcon { Glyph: "\uE8E5" or "\uE838" or "\uED25" });
		if (open == null)
		{
			StudioLog.Warn(Part, "File > Open not found, .ncwe files stay out of its picker: " + string.Join(" | ", items.OfType<MenuFlyoutItem>().Select(i => i.Text)));
			return;
		}
		var ours = new MenuFlyoutItem { Text = open.Text, Icon = open.Icon is FontIcon f ? new FontIcon { Glyph = f.Glyph } : null };
		ToolTipService.SetToolTip(ours, L.T("Opens a project saved as .ncwe or .ncwe.json"));
		var keys = open.KeyboardAccelerators.ToList();
		open.KeyboardAccelerators.Clear();
		keys.ForEach(ours.KeyboardAccelerators.Add);
		ours.Click += (_, _) => _ = OpenAnyProjectAsync();
		items.Insert(items.IndexOf(open), ours);
		open.Visibility = Visibility.Collapsed;
		if (_studio.Window.HomeOpenButton is Button home)
		{
			home.Click -= _studio.Window.OnOpenProject;
			home.Click += (_, _) => _ = OpenAnyProjectAsync();
		}
		StudioLog.Info(Part, $"File > Open picks .json and .ncwe: '{open.Text}', {keys.Count} shortcut(s) moved");
	}

	// ---- Edit > Preferences… ---------------------------------------------------------------------------------

	// Help > Keyboard shortcuts… moves to the end of Edit as Preferences…, as in Blender and Unreal: it opens the
	// Preferences window (SettingsWindow.cs), whose Keyboard shortcuts page replaces Studio's dialog. Studio's own
	// Edit > Preferences submenu (line up placed objects, Blender shortcuts) is hidden: both switches are in the window.
	private static void AttachPreferences()
	{
		var bar = _studio!.Window.MainMenu;
		string[] names = { StudioLoc("Keyboard shortcuts…"), StudioLoc("Keyboard shortcuts") };
		var found = bar.Items.SelectMany(m => m.Items.OfType<MenuFlyoutItem>().Select(i => (Menu: m, Item: i))).FirstOrDefault(x => names.Contains(x.Item.Text));
		if (found.Item == null)
		{
			StudioLog.Warn(Part, "Keyboard shortcuts item not found, Preferences not added");
			return;
		}
		found.Item.Visibility = Visibility.Collapsed;
		MenuBarItem edit = bar.Items[1];
		var item = new MenuFlyoutItem { Text = L.T("Preferences…"), Icon = new FontIcon { Glyph = "\uE713" } };
		ToolTipService.SetToolTip(item, PreferencesTip);
		item.Click += (_, _) => Guard("preferences", () => OpenSettings());
		ToggleMenuFlyoutItem align = _studio.Window.AlignPlacedMenu;
		foreach (MenuFlyoutSubItem sub in edit.Items.OfType<MenuFlyoutSubItem>().Where(s => s.Items.Contains(align)))
		{
			sub.Visibility = Visibility.Collapsed;
		}
		edit.Items.Add(new MenuFlyoutSeparator());
		edit.Items.Add(item);
		ApplyPreferencesAtStart();
		CheckSettings();
		StudioLog.Info(Part, $"Preferences in '{edit.Title}', '{found.Item.Text}' hidden in '{found.Menu.Title}'");
	}

	// A text in Studio's own language, by Studio's catalog.
	private static string StudioLoc(string english) => Loc.T(english);

	private static async Task OpenAnyProjectAsync()
	{
		try
		{
			Task<string?> pick = _studio!.Window.PickFile(Microsoft.Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary, ProjectFiles);
			if (await pick is { } path)
			{
				StudioLog.Info(Part, "open project: " + path);
				_studio.Window.OpenRecent(path);
			}
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "open project failed", ex);
		}
	}

	// Lines of ExportPreparation.Validate that end with the id of a piece of the project.
	private static readonly Regex PieceLine = new(@"^(?:Source identity or placement guards changed|Unsupported edit|Collision shapes switched off no longer exist|Game collision cannot be scaled): ([^\s:]+)", RegexOptions.CultureInvariant);

	private static async Task CheckProjectAsync()
	{
		try
		{
			StudioSession? session = _studio!.Window.Session;
			var list = new StackPanel { Spacing = 6 };
			var status = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { new ProgressRing { IsActive = true, Width = 18, Height = 18 }, new TextBlock { Text = L.T("Checking the project against the game's sectors…"), FontSize = 13 } } };
			var body = new StackPanel { Spacing = 12, Width = 560, Children = { status, new ScrollViewer { Content = list, MaxHeight = 380, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } } };
			var dialog = new ContentDialog
			{
				XamlRoot = _window!.Content.XamlRoot,
				Title = L.T("Check the project"),
				Content = body,
				CloseButtonText = L.T("Close"),
				DefaultButton = ContentDialogButton.Close,
			};
			if (session == null)
			{
				status.Children.Clear();
				status.Children.Add(new TextBlock { Text = L.T("Open a project first."), FontSize = 13 });
				await dialog.ShowAsync();
				return;
			}
			Task<ContentDialogResult> shown = dialog.ShowAsync().AsTask();
			List<string> problems;
			try
			{
				problems = (await session.ValidateAsync()).ToList();
			}
			catch (Exception ex)
			{
				// EditorDocument.ValidateProject throws on a project it cannot read: its message is the problem.
				Exception inner = ex is TargetInvocationException { InnerException: { } i } ? i : ex;
				StudioLog.Error(Part, "project check threw", inner);
				problems = new List<string> { inner.Message };
			}
			StudioLog.Info(Part, $"project check: {problems.Count} problem(s)" + (problems.Count > 0 ? ": " + string.Join(" | ", problems.Take(5)) : ""));
			status.Children.Clear();
			if (problems.Count == 1 && problems[0] == "Open the game first.")
			{
				status.Children.Add(new FontIcon { Glyph = "\uE946", FontSize = 16 });
				status.Children.Add(new TextBlock { Text = L.T("Open the game first: the check compares the project with the game's sectors."), FontSize = 13, TextWrapping = TextWrapping.Wrap, MaxWidth = 520 });
				await shown;
				return;
			}
			bool ok = problems.Count == 0;
			status.Children.Add(new FontIcon { Glyph = ok ? "\uE73E" : "\uE7BA", FontSize = 16, Foreground = ok ? Brush("SystemFillColorSuccessBrush") : Brush("SystemFillColorCautionBrush") });
			status.Children.Add(new TextBlock
			{
				Text = ok ? L.T("No problem found: the project exports as it is.")
					: problems.Count == 1 ? L.T("One problem: the export would stop or change this piece.")
					: L.F("{0} problems: the export would stop or change these pieces.", problems.Count),
				FontSize = 13,
				TextWrapping = TextWrapping.Wrap,
				MaxWidth = 520,
			});
			foreach (string problem in problems)
			{
				var row = new Grid { ColumnSpacing = 8, ColumnDefinitions = { new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } } };
				var text = new TextBlock { Text = problem, FontSize = 12, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
				Grid.SetColumn(text, 1);
				row.Children.Add(new FontIcon { Glyph = "\uE7BA", FontSize = 12, Foreground = Brush("SystemFillColorCautionBrush"), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) });
				row.Children.Add(text);
				if (PieceLine.Match(problem) is { Success: true } m)
				{
					string id = m.Groups[1].Value;
					var go = new Button { Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { new FontIcon { Glyph = "\uE71E", FontSize = 12 }, new TextBlock { Text = L.T("Focus"), FontSize = 12 } } }, VerticalAlignment = VerticalAlignment.Top };
					ToolTipService.SetToolTip(go, L.T("Selects this piece and frames it in the 3D view"));
					go.Click += (_, _) => Guard("project check go", () =>
					{
						session.Select(id, true);
						session.FrameSelection();
						dialog.Hide();
					});
					Grid.SetColumn(go, 2);
					row.Children.Add(go);
				}
				list.Children.Add(row);
			}
			await shown;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "project check failed", ex);
		}
	}

	// ---- Terrain: the Erase switch ----------------------------------------------------------------------------

	private static ToggleSwitch? _eraseSwitch;

	private static TextBlock? _eraseText;

	private static bool _syncingErase;

	// What Erase does for each brush that has an opposite (MainWindow.TerrainBrushes' "Alt:" tooltips).
	private static string? EraseMeaning(string kind) => kind switch
	{
		"Raise" => L.T("Lowers the ground"),
		"Lower" => L.T("Raises the ground"),
		"Hole" => L.T("Fills the hole again"),
		"Paint" => L.T("Removes the paint"),
		"ClearPlants" => L.T("Brings the plants back"),
		_ => null,
	};

	private static void AttachTerrainErase()
	{
		var brushes = _studio!.Window.TerrainBrushGrid;
		var panel = (Panel)brushes.Parent;
		_eraseSwitch = Switch();
		_eraseText = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Foreground = Brush("TextSecondaryBrush") };
		var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center, Children = { new FontIcon { Glyph = "\uE75C", FontSize = 14 }, new TextBlock { Text = L.T("Erase"), FontSize = 13, VerticalAlignment = VerticalAlignment.Center } } };
		var row = new Grid { ColumnSpacing = 10, Margin = new Thickness(0, 6, 0, 2), ColumnDefinitions = { new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } } };
		Grid.SetColumn(_eraseText, 1);
		Grid.SetColumn(_eraseSwitch, 2);
		row.Children.Add(label);
		row.Children.Add(_eraseText);
		row.Children.Add(_eraseSwitch);
		ToolTipService.SetToolTip(row, L.T("The brush's opposite effect, without holding Alt. Alt still swaps it for one stroke."));
		AutomationProperties.SetName(_eraseSwitch, L.T("Erase"));
		panel.Children.Insert(panel.Children.IndexOf(brushes) + 1, row);
		_eraseSwitch.Toggled += (_, _) => Guard("terrain erase", () =>
		{
			if (!_syncingErase)
			{
				SetErase(_eraseSwitch.IsOn);
			}
		});
		// Studio sets Erase back to off when a brush or a paint layer is picked: any click in the panel re-reads it.
		panel.AddHandler(UIElement.TappedEvent, new TappedEventHandler((_, _) => Later(() => Guard("terrain erase state", SyncErase))), true);
		panel.AddHandler(UIElement.KeyUpEvent, new KeyEventHandler((_, _) => Later(() => Guard("terrain erase state", SyncErase))), true);
		_studio.Window.TerrainTool.RegisterPropertyChangedCallback(ToggleButton.IsCheckedProperty, (_, _) => Guard("terrain erase state", SyncErase));
		row.Loaded += (_, _) => Guard("terrain erase state", SyncErase);
	}

	private static NCWE.Core.Terrain.TerrainBrush? TerrainBrush(out StudioSession? session)
	{
		session = _studio!.Window.Session;
		return session?.TerrainBrush;
	}

	private static void SyncErase()
	{
		if (_eraseSwitch == null || _eraseText == null || TerrainBrush(out _) is not { } brush)
		{
			return;
		}
		string kind = brush.Kind.ToString();
		bool erase = brush.Erase;
		string? meaning = EraseMeaning(kind);
		_syncingErase = true;
		try
		{
			_eraseSwitch.IsEnabled = meaning != null;
			_eraseSwitch.IsOn = erase && meaning != null;
			_eraseText.Text = meaning ?? L.T("No opposite for this brush");
		}
		finally
		{
			_syncingErase = false;
		}
	}

	// TerrainBrush is a record: a copy with Erase changed, validated as Studio's SetTerrainBrush does.
	private static void SetErase(bool on)
	{
		if (TerrainBrush(out StudioSession? session) is not { } brush || session == null)
		{
			return;
		}
		session.TerrainBrush = (brush with { Erase = on }).Validated();
		StudioLog.Info(Part, "terrain erase " + (on ? "on" : "off"));
		SyncErase();
	}
	// ---- Checks by capture -------------------------------------------------------------------------------------

	// Sample bookmarks for a check by capture, never written to Studio's settings.
	private static List<CameraBookmark>? _sampleBookmarks;

	private static readonly string[] SampleNames =
	{
		"Militech tower lobby", "Militech tower, 12th floor offices", "City hall, council room", "Afterlife entrance",
		"Kabuki market, east alley", "Heywood plaza fountain", "Japantown rooftops", "Northside warehouse 3",
		"Pacifica mall atrium", "Watson docks crane", "Arasaka waterfront gate", "Badlands gas station",
		"Charter Hill park", "Corpo Plaza metro",
	};

	// NCWE_MENU_OPEN=notes|terrain|check|bookmarks|bookmarks-search: the feature in its state, for a check by capture.
	private static bool CheckHidden(string? state)
	{
		CheckWindowSize(Environment.GetEnvironmentVariable("NCWE_WINDOW_SIZE"));
		if (CheckViewMenu(state))
		{
			return true;
		}
		if (state is not ("notes" or "terrain" or "check" or "bookmarks" or "bookmarks-search"))
		{
			return false;
		}
		Later(() => Guard("hidden features check " + state, () =>
		{
			switch (state)
			{
				case "notes":
					StartNote(1);
					break;
				case "terrain":
					_studio!.Window.SetTool(EditorTool.Terrain);
					Later(() => Guard("terrain erase check", () => { _studio.Window.ShowTab("Inspector"); SetErase(true); }), TimeSpan.FromSeconds(1));
					break;
				case "check":
					// After the game index has opened (about 20 s on this machine): the check reads its sectors.
					Later(() => _ = CheckProjectAsync(), TimeSpan.FromSeconds(20));
					break;
				default:
					_sampleBookmarks = SampleNames.Select((n, i) => new CameraBookmark(n, -1200f + 37 * i, 450f - 21 * i, 12f + i, 90f, -10f)).ToList();
					if (state == "bookmarks-search")
					{
						_bookmarkSearchText = "tower";
					}
					DropDownButton camera = ToolbarCompact.Camera!;
					camera.Flyout.Opened += (_, _) => Later(() => _ = CheckCapture.Run(camera, state), TimeSpan.FromSeconds(3));
					// A popup closes as soon as its window is not the active one: the test window comes to the front first.
					_window!.Activate();
					camera.Flyout.ShowAt(camera);
					break;
			}
			StudioLog.Info(Part, "hidden features check: " + state);
		}), TimeSpan.FromSeconds(3));
		return true;
	}

	private static string? _bookmarkSearchText;

	[System.Runtime.InteropServices.DllImport("user32.dll")]
	private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

	[System.Runtime.InteropServices.DllImport("user32.dll")]
	private static extern uint GetDpiForWindow(IntPtr hwnd);

	// NCWE_WINDOW_SIZE=1280x720: the window at that size in effective pixels, for a check of the floor format.
	private static void CheckWindowSize(string? size)
	{
		string[] wh = (size ?? "").Split('x');
		if (wh.Length != 2 || !int.TryParse(wh[0], out int w) || !int.TryParse(wh[1], out int h))
		{
			return;
		}
		IntPtr hwnd = WinRT.Interop.WindowNative.GetWindowHandle(_window);
		double scale = GetDpiForWindow(hwnd) / 96.0;
		// SWP_NOMOVE | SWP_NOZORDER
		SetWindowPos(hwnd, IntPtr.Zero, 0, 0, (int)(w * scale), (int)(h * scale), 0x0002 | 0x0004);
		StudioLog.Info(Part, $"window set to {w}x{h} epx for a check (scale {scale:0.##})");
	}
}
