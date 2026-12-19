// SPDX-License-Identifier: GPL-3.0-only
// tabs Assets, Sounds, Effects and My prefabs, which choose the source, and BROWSE drops its source rows. Assets is
// today's Library unchanged. Sounds and Effects hide the left bar and take the full width. My prefabs has its own
// layout: a left bar (All prefabs, Recent, the folder tree), a page in the results column (search, Save the
// selection…, sort, the tags as chips, folder tiles then prefab cards) and the right panel in the Library's own
// layout, filled with the prefab's facts and actions. Docked (LibraryDock.cs), the tabs sit in the dock's tab bar.
// The prefab files are Studio's (%LOCALAPPDATA%\NCWE\Prefabs, PrefabLibrary.Directory), with the folders
// and "tags" (PrefabFolders.cs). Placing, renaming, moving and deleting go through Studio's own PrefabLibrary and
// MainWindow.PlacePrefabCard, which calls the prefab folders and groups code; saving goes through
// MainWindow.SavePrefab with PrefabFolders' open folder set to the page's folder. Only the "tags" array is written here.
// Wired by LibraryDock.Hook, once per LibraryWindow, docked or floating.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;
using NCWE.Studio.Viewport;

namespace NCWE.Studio;

internal static class LibraryPrefabs
{
	private const string Part = "library-prefabs";

	private const string Suffix = ".ncwe-prefab.json";

	private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

	private static readonly Windows.UI.Color PrefabColour = Windows.UI.Color.FromArgb(255, 0x2A, 0x71, 0x50);

	private sealed class Item
	{
		public required string Kind; // "up", "folder" or "prefab"

		public required string Name;

		public required string Path;

		public string Folder = "";

		public int Items;

		public DateTimeOffset Saved;

		public string? Thumbnail;

		public string[] Tags = Array.Empty<string>();

		public string Contents = "";

		public string Description = "";
	}

	private sealed class NavRow
	{
		public required string Folder;

		public int Depth;

		public bool HasChildren;
	}

	private static StudioBridge? _studio;

	private static LibraryWindow? _lib;

	private static Grid? _body;

	private static ListView? _browse, _folders, _categories;

	private static readonly ListView Nav = new() { SelectionMode = ListViewSelectionMode.Single, Padding = new Thickness(0) };

	// All prefabs and Recent, above the folder tree in My prefabs' own left bar.
	private static readonly ListView Views = new() { SelectionMode = ListViewSelectionMode.Single, Padding = new Thickness(0) };

	private static readonly Border LeftBar = new() { Visibility = Visibility.Collapsed };

	// The source tabs: Assets, Sounds, Effects, My prefabs.
	private static readonly StackPanel SourceTabs = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 10, 0) };

	private static readonly Dictionary<string, Button> TabButtons = new();

	// Source tabs other parts of Studio add after My prefabs (AddSource): their page factory, called once per
	// LibraryWindow since one element cannot sit in two windows, and the page built for the current window.
	private static readonly List<(string Id, string Glyph, string Text, string Tip, Func<FrameworkElement> Page, string? Hint)> Sources = new();

	private static readonly Dictionary<string, FrameworkElement> SourcePages = new();

	private static readonly TextBlock PrefabTabCount = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };

	private static StackPanel? _title;

	private static string _tab = "assets";

	private static bool _syncing;

	// "folder" (the open folder), "all" (every prefab) or "recent" (the last placed).
	private static string _view = "all";

	private static string RecentPath => StudioState.Setting("studio-prefabs-recent.json");

	private static List<string> _recent = new();

	// Sounds and Effects take the full width: the dock's layout reads this for the navigation column.
	internal static bool FullWidth => _tab is "sounds" or "effects";

	internal static FrameworkElement Tabs => SourceTabs;

	internal static Panel? TitlePanel => _title;

	private static readonly HashSet<string> Expanded = new(StringComparer.OrdinalIgnoreCase);

	private static readonly Grid Page = new() { Visibility = Visibility.Collapsed };

	// My prefabs' search row: the search, Save the selection as a prefab… and the sort.
	private static readonly Grid PageTop = new() { Padding = new Thickness(16, 12, 16, 8), ColumnSpacing = 10 };

	// My prefabs' card size buttons, beside the slider of LibraryCards.cs.
	private static readonly Grid PageHead = new() { Padding = new Thickness(16, 2, 16, 8), ColumnSpacing = 10 };

	private static readonly StackPanel PageSizes = new() { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };

	private static ToggleButton? PageSmall, PageLarge;

	// The search rows of the four tabs (Studio's Assets, Sounds and Effects, and My prefabs) that wrap when narrow.
	private static readonly List<Grid> SearchRows = new();

	private static readonly Border Details = new() { Visibility = Visibility.Collapsed };

	private static readonly TextBox Search = new() { Height = 34, FontSize = 14, VerticalContentAlignment = VerticalAlignment.Center };

	private static readonly ComboBox Sort = new() { Height = 32, MinWidth = 128 };

	private static readonly TextBlock Title = new() { FontSize = 18, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };

	private static readonly TextBlock Count = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis };

	private static readonly StackPanel TagChips = new() { Orientation = Orientation.Horizontal, Spacing = 6 };

	private static readonly GridView Cards = new() { Padding = new Thickness(16, 0, 8, 16), SelectionMode = ListViewSelectionMode.Single, CanDragItems = true, IsItemClickEnabled = false };

	private static readonly StackPanel Empty = new() { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Spacing = 8, MaxWidth = 420, Visibility = Visibility.Collapsed };

	private static readonly TextBlock EmptyTitle = new() { FontSize = 16, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center };

	private static readonly TextBlock EmptyText = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center };

	private static readonly Button EmptyAction = new() { HorizontalAlignment = HorizontalAlignment.Center };

	private static readonly HashSet<string> ChosenTags = new(StringComparer.OrdinalIgnoreCase);

	private static List<Item> _all = new();

	private static string _folder = "";

	private static bool _shown;

	private static Item? _selected;

	private static FileSystemWatcher? _watcher;

	private static Item? _dragged;

	private static bool _dropHooked;

	// The UI thread, for the file watcher's events.
	private static System.Threading.SynchronizationContext? _ui;

	private static string Root => PrefabLibrary.Directory;

	// ---- Attaching to a LibraryWindow --------------------------------------------------------------------------------

	internal static void Attach(StudioBridge studio, LibraryWindow lib, Grid root, Grid? body)
	{
		try
		{
			// A new LibraryWindow (the old one really closed): this page's elements leave the old one's panels first, by
			// name, since Parent reads null in a window that was never shown.
			foreach (UIElement e in new UIElement[] { LeftBar, Page, Details }.Concat(SourcePages.Values))
			{
				_body?.Children.Remove(e);
			}
			SourcePages.Clear();
			_title?.Children.Remove(SourceTabs);
			LibraryDock.TabSlot.Children.Remove(SourceTabs);
			_studio = studio;
			_lib = lib;
			_studioStatus = null;
			_ui = System.Threading.SynchronizationContext.Current;
			_body = body ?? throw new InvalidOperationException("the Library's body grid was not found");
			_browse = lib.BrowseList;
			_folders = lib.FolderList;
			_categories = lib.CategoryList;
			// The tabs go after the Library's own title, before its subtitle, outside the drag region (its column 1).
			_title = root.Children.OfType<Grid>().FirstOrDefault(g => Grid.GetRow(g) == 0 && g.ColumnDefinitions.Count >= 3)?
				.Children.OfType<StackPanel>().FirstOrDefault(p => Grid.GetColumn(p) == 0);
			if (_title == null)
			{
				StudioLog.Warn(Part, "the Library's title row not found: the source tabs show only while docked");
			}
			BuildTabs();
			_title?.Children.Insert(Math.Min(2, _title.Children.Count), SourceTabs);
			_browse.ContainerContentChanging += (_, e) => Guard("browse row", () =>
			{
				if (!e.InRecycleQueue)
				{
					e.ItemContainer.Visibility = IsSource(e.Item) ? Visibility.Collapsed : Visibility.Visible;
				}
			});
			HideSourceRows();
			WireSearchRows(root);
			foreach (ListView list in new[] { _browse, _folders, _categories })
			{
				list.SelectionChanged += (_, _) => Guard("studio nav", () =>
				{
					if (list.SelectedItem != null && !_syncing)
					{
						SyncTab();
					}
				});
			}
			if (root.Resources.TryGetValue("NavListStyle", out object? style) && style is Style s)
			{
				Nav.Style = s;
				Views.Style = s;
			}
			// Studio's own nav column: the same room for its scrollbar.
			foreach (ScrollViewer nav in _body.Children.OfType<Border>().Where(b => b != LeftBar && Grid.GetColumn(b) == 0).Select(b => b.Child).OfType<ScrollViewer>())
			{
				nav.Padding = new Thickness(nav.Padding.Left, nav.Padding.Top, ScrollBarRoom, nav.Padding.Bottom);
			}
			BuildLeftBar();
			Grid.SetColumn(LeftBar, 0);
			_body.Children.Add(LeftBar);
			LoadRecent();
			BuildPage();
			BuildDetails();
			Grid.SetColumn(Page, 1);
			Grid.SetColumn(Details, 2);
			_body.Children.Add(Page);
			_body.Children.Add(Details);
			foreach ((string id, _, _, _, Func<FrameworkElement> page, _) in Sources)
			{
				MountSource(id, page);
			}
			// The card size of Assets (Studio's grid and its Small and Large buttons) and of My prefabs.
			ToggleButton studioSmall = lib.SmallCards;
			LibraryCards.Wire(lib.Cards, PanelOf(root, studioSmall), studioSmall, lib.LargeCards);
			LibraryCards.Wire(Cards, PageSizes, PageSmall, PageLarge);
			Load();
			FillNav();
			UpdateTabs();
			Watch();
			HookDrop();
			LibraryDecals.Attach(studio, lib, _body!);
			LibraryCollections.Attach(studio, lib);
			StudioLog.Info(Part, $"My prefabs attached to the Library: {_all.Count(i => i.Kind == "prefab")} prefabs in {Root}");
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "My prefabs not attached: the Library stays as Studio made it", ex);
		}
	}

	// ---- Reading the prefab files -------------------------------------------------------------------------------------

	private static void Load()
	{
		var items = new List<Item>();
		string root = Root;
		if (Directory.Exists(root))
		{
			foreach (string file in Directory.EnumerateFiles(root, "*" + Suffix, SearchOption.AllDirectories))
			{
				try
				{
					JsonNode? node = JsonNode.Parse(File.ReadAllText(file));
					if (node == null)
					{
						continue;
					}
					JsonArray? list = node["prefab"]?["Items"]?.AsArray();
					DateTimeOffset.TryParse(node["saved"]?.GetValue<string>(), out DateTimeOffset saved);
					string thumb = file[..^".json".Length] + ".png";
					items.Add(new Item
					{
						Kind = "prefab",
						Name = node["name"]?.GetValue<string>() ?? System.IO.Path.GetFileName(file)[..^Suffix.Length],
						Path = file,
						Folder = FolderOf(file),
						Items = list?.Count ?? 0,
						Saved = saved == default ? File.GetLastWriteTime(file) : saved,
						Thumbnail = File.Exists(thumb) ? thumb : null,
						Tags = node["tags"] is JsonArray tags ? tags.Select(t => t?.GetValue<string>()?.Trim().Replace(' ', '_') ?? "").Where(t => t.Length > 0).ToArray() : Array.Empty<string>(),
						Contents = list == null ? "" : string.Join(", ", list.GroupBy(i => i?["Kind"]?.GetValue<string>() ?? "?").OrderByDescending(g => g.Count()).Select(g => KindCount(g.Key, g.Count()))),
						Description = node["description"]?.GetValue<string>() ?? "",
					});
				}
				catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or UnauthorizedAccessException)
				{
					StudioLog.Warn(Part, $"{file}: not listed: {ex.Message}");
				}
			}
		}
		_all = items;
		PrefabsChanged?.Invoke();
	}

	private static string KindCount(string kind, int n) => kind switch
	{
		"mesh" => n == 1 ? L.T("1 prop") : L.F("{0} props", n),
		"entity" => n == 1 ? L.T("1 entity") : L.F("{0} entities", n),
		"light" => n == 1 ? L.T("1 light") : L.F("{0} lights", n),
		_ => $"{n} {kind}",
	};

	private static string FolderOf(string file)
	{
		string rel = System.IO.Path.GetRelativePath(Root, System.IO.Path.GetDirectoryName(file)!);
		return rel == "." ? "" : rel;
	}

	private static IEnumerable<string> FoldersIn(string folder)
	{
		string dir = System.IO.Path.Combine(Root, folder);
		return Directory.Exists(dir)
			? Directory.EnumerateDirectories(dir).Select(d => System.IO.Path.GetRelativePath(Root, d)).OrderBy(d => d, StringComparer.OrdinalIgnoreCase)
			: Enumerable.Empty<string>();
	}

	private static bool Under(Item i, string folder) =>
		folder.Length == 0 || i.Folder.Equals(folder, StringComparison.OrdinalIgnoreCase) || i.Folder.StartsWith(folder + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

	private static int CountUnder(string folder) => _all.Count(i => Under(i, folder));

	private static Item FolderItem(string folder) => new() { Kind = "folder", Name = System.IO.Path.GetFileName(folder), Path = System.IO.Path.Combine(Root, folder) + System.IO.Path.DirectorySeparatorChar, Folder = folder, Items = CountUnder(folder) };

	// A renamed folder carries the open folder and the unfolded rows under it to its new name.
	private static void Renamed(string old, string now)
	{
		string Moved(string f) => f.Equals(old, StringComparison.OrdinalIgnoreCase) ? now
			: f.StartsWith(old + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ? now + f[old.Length..] : f;
		_folder = Moved(_folder);
		string[] open = Expanded.ToArray();
		Expanded.Clear();
		Expanded.UnionWith(open.Select(Moved));
	}

	private static string Shown(string folder) => folder.Length == 0 ? L.T("My prefabs") : L.T("My prefabs") + " \\ " + folder;

	// A change on disk (Studio's save, the Add panel, an agent): read again while the page is shown.
	private static void Watch()
	{
		if (_watcher != null || !Directory.Exists(Root))
		{
			return;
		}
		_watcher = new FileSystemWatcher(Root) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite };
		bool pending = false;
		void Changed(object? _, FileSystemEventArgs e)
		{
			if (pending)
			{
				return;
			}
			pending = true;
			_ui?.Post(_ => RenderMenu.Later(() => { pending = false; Reload(); }, TimeSpan.FromMilliseconds(400)), null);
		}
		_watcher.Changed += Changed;
		_watcher.Created += Changed;
		_watcher.Deleted += Changed;
		_watcher.Renamed += (s, e) => Changed(s, e);
		_watcher.EnableRaisingEvents = true;
	}

	private static void Reload()
	{
		Guard("reload", () =>
		{
			string? keep = _selected?.Path;
			Load();
			if (!Directory.Exists(System.IO.Path.Combine(Root, _folder)))
			{
				_folder = "";
			}
			FillNav();
			UpdateTabs();
			if (_shown)
			{
				Refresh(keep);
			}
		});
	}

	// ---- The source tabs -------------------------------------------------------------------------------------------------------

	private static void BuildTabs()
	{
		if (SourceTabs.Children.Count > 0)
		{
			return;
		}
		foreach ((string id, string glyph, string text, string tip) in new[]
		{
			("assets", "\uE8F1", L.T("Assets"), L.T("The game's props and entities: everything, recently used, favorites, categories")),
			("sounds", "\uE8D6", L.T("Sounds"), L.T("The game's sounds, to listen to and copy")),
			("effects", "\uE945", L.T("Effects"), L.T("The game's visual effects, played in a preview")),
			("prefabs", "\uE81E", L.T("My prefabs"), L.T("Your prefabs: groups of objects you saved, to place again")),
		})
		{
			var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { new FontIcon { Glyph = glyph, FontSize = 12 }, new TextBlock { Text = text, FontSize = 12, VerticalAlignment = VerticalAlignment.Center } } };
			if (id == "prefabs")
			{
				PrefabTabCount.Foreground = Brush("TextTertiaryBrush");
				PrefabTabCount.Margin = new Thickness(4, 0, 0, 0);
				content.Children.Add(PrefabTabCount);
			}
			AddTabButton(id, content, tip);
		}
		foreach ((string id, string glyph, string text, string tip, _, _) in Sources)
		{
			AddTabButton(id, TabContent(glyph, text), tip);
		}
	}

	private static StackPanel TabContent(string glyph, string text) => new() { Orientation = Orientation.Horizontal, Spacing = 6, Children = { new FontIcon { Glyph = glyph, FontSize = 12 }, new TextBlock { Text = text, FontSize = 12, VerticalAlignment = VerticalAlignment.Center } } };

	private static void AddTabButton(string id, StackPanel content, string tip)
	{
		var b = new Button { Content = content, Height = 26, Padding = new Thickness(10, 0, 10, 0), CornerRadius = new CornerRadius(0), BorderThickness = new Thickness(0, 0, 1, 0), BorderBrush = Brush("HairlineBrush"), VerticalAlignment = VerticalAlignment.Center };
		Tip(b, tip);
		b.Click += (_, _) => Guard("tab " + id, () => SetTab(id));
		b.AllowDrop = true;
		b.DragOver += (_, e) => Guard("tab drag over " + id, () => SpringOver(id, e));
		b.DragEnter += (_, _) => StudioLog.Debug(Part, "drag enters the " + id + " tab");
		b.DragLeave += (_, _) => Guard("tab drag leave " + id, SpringCancel);
		b.Drop += (_, _) => Guard("tab drop " + id, () =>
		{
			if (TabDrops.TryGetValue(id, out Action? drop))
			{
				SpringCancel();
				drop();
			}
			else
			{
				SpringOpen(id);
			}
		});
		TabButtons[id] = b;
		SourceTabs.Children.Add(b);
	}

	// ---- A card held over a tab opens it ----------------------------------------------------------------------------------

	// As a file held over a tab in Explorer: a card dragged onto a tab and held there half a second opens that tab, and the
	// drag goes on into its page, where it can be dropped (a collection folder, the 3D view). The tab pages lie over
	// Studio's body without hiding it, so the card the drag started from stays in the tree and the system drag lives on.
	private static readonly TimeSpan SpringDelay = TimeSpan.FromMilliseconds(500);

	// A tab's own drop, for a tab that keeps what is dropped on its name (Collections): it runs instead of opening the tab.
	internal static readonly Dictionary<string, Action> TabDrops = new();

	// The open tab changed (a click, a held card, Studio's own navigation).
	internal static event Action<string>? TabChanged;
	private static DispatcherTimer? _spring;
	private static string? _springTab;

	private static void SpringOver(string id, DragEventArgs e)
	{
		if (id == _tab)
		{
			SpringCancel();
			return;
		}
		e.AcceptedOperation = TabDrops.ContainsKey(id) ? DataPackageOperation.Copy : DataPackageOperation.Link;
		e.DragUIOverride.Caption = TabDrops.ContainsKey(id) ? L.T("Drop: keep it unfiled · hold: open the tab") : L.T("Hold here: the tab opens");
		e.DragUIOverride.IsGlyphVisible = false;
		e.DragUIOverride.IsContentVisible = false;
		if (_springTab == id)
		{
			return;
		}
		_springTab = id;
		StudioLog.Debug(Part, "a dragged card over the " + id + " tab: it opens in " + SpringDelay.TotalMilliseconds + " ms");
		if (_spring == null)
		{
			_spring = new DispatcherTimer();
			_spring.Interval = SpringDelay;
			_spring.Tick += (_, _) => Guard("tab spring", () =>
			{
				_spring.Stop();
				if (_springTab is { } tab)
				{
					SpringOpen(tab);
				}
			});
		}
		_spring.Stop();
		_spring.Start();
	}

	private static void SpringCancel()
	{
		_springTab = null;
		_spring?.Stop();
	}

	private static void SpringOpen(string id)
	{
		SpringCancel();
		if (id != _tab)
		{
			StudioLog.Info(Part, "library tab " + id + " opened by a held card");
			SetTab(id);
		}
	}

	// ---- Source tabs added by other parts of Studio ---------------------------------------

	// A source tab after My prefabs. Its page fills the Library's body, over Studio's navigation, results and details, while
	// the tab is open; page() runs once for each LibraryWindow. Works docked and floating. hint is the line the Library's
	// status bar shows under that page (keys, drag and drop), blank when null.
	internal static void AddSource(string id, string glyph, string text, string tip, Func<FrameworkElement> page, string? hint = null)
	{
		if (Sources.Any(s => s.Id == id) || id is "assets" or "sounds" or "effects" or "prefabs")
		{
			StudioLog.Warn(Part, "library source " + id + " already exists");
			return;
		}
		Sources.Add((id, glyph, text, tip, page, hint));
		if (SourceTabs.Children.Count > 0)
		{
			AddTabButton(id, TabContent(glyph, text), tip);
			UpdateTabs();
		}
		if (_body != null)
		{
			MountSource(id, page);
		}
		StudioLog.Info(Part, "library source added: " + id);
	}

	// The Library's status bar (LibraryWindow.StatusText) is Studio's running line: each scope writes its own and nothing
	// puts the Assets one back. A source tab shows its hint; Studio's last line comes back when a Studio page opens again.
	private static string? _studioStatus;

	private static void StatusFor(string tab)
	{
		if (_lib?.StatusText is not TextBlock status)
		{
			return;
		}
		int at = Sources.FindIndex(s => s.Id == tab);
		if (at >= 0)
		{
			_studioStatus ??= status.Text;
			status.Text = Sources[at].Hint ?? "";
		}
		else if (_studioStatus != null)
		{
			status.Text = _studioStatus;
			_studioStatus = null;
		}
	}

	// Opens the Library (docked or in its window, as Ctrl+L does) on that source tab.
	internal static void ShowSource(string id)
	{
		if (Sources.All(s => s.Id != id))
		{
			return;
		}
		LibraryDock.OpenLibrary();
		RenderMenu.Later(() => Guard("show source " + id, () => SetTab(id)), TimeSpan.FromMilliseconds(50));
	}

	internal static bool SourceShown(string id) => _tab == id && SourcePages.ContainsKey(id) && LibraryDock.LibraryShown();

	private static void MountSource(string id, Func<FrameworkElement> page)
	{
		try
		{
			var host = new Border { Child = page(), Background = Brush("ShellBackgroundBrush"), Visibility = _tab == id ? Visibility.Visible : Visibility.Collapsed };
			Grid.SetColumnSpan(host, Math.Max(1, _body!.ColumnDefinitions.Count));
			Canvas.SetZIndex(host, 11);
			_body.Children.Add(host);
			SourcePages[id] = host;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "library source " + id + ": its page was not built", ex);
		}
	}

	// Narrow: the source tabs other than the open one keep their icon alone, their name in the tooltip.
	private static bool _compact;

	internal static void Compact(bool on)
	{
		if (_compact != on)
		{
			_compact = on;
			UpdateTabs();
		}
	}

	private static void UpdateTabs()
	{
		foreach ((string id, Button b) in TabButtons)
		{
			bool on = id == _tab;
			b.Background = on ? new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x25, 0x32, 0x46)) : new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
			b.Foreground = on ? Brush("TextPrimaryBrush") : Brush("TextSecondaryBrush");
			b.FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
			if (b.Content is StackPanel content)
			{
				for (int i = 1; i < content.Children.Count; i++)
				{
					content.Children[i].Visibility = _compact && !on ? Visibility.Collapsed : Visibility.Visible;
				}
			}
		}
		PrefabTabCount.Text = _all.Count(i => i.Kind == "prefab").ToString("N0", L.Culture);
		foreach ((string id, FrameworkElement host) in SourcePages)
		{
			host.Visibility = _tab == id ? Visibility.Visible : Visibility.Collapsed;
		}
	}

	// A tab chooses the source: Studio's own scope for Assets, Sounds and Effects, this page for My prefabs.
	private static void SetTab(string tab)
	{
		_tab = tab;
		LibraryDecals.Hide();
		StatusFor(tab);
		_syncing = true;
		try
		{
			switch (tab)
			{
				case "sounds":
					Show(false);
					Automate("scope", "Sounds");
					break;
				case "effects":
					Show(false);
					Automate("scope", "Effects");
					break;
				case "prefabs":
					if (!_shown)
					{
						OpenView(_view);
					}
					break;
				case var added when Sources.Any(s => s.Id == added):
					Show(false);
					break;
				default:
					Show(false);
					if (StudioScope() is "Sounds" or "Effects" or null)
					{
						Automate("scope", "All");
					}
					break;
			}
		}
		finally
		{
			_syncing = false;
		}
		UpdateTabs();
		LibraryDock.Relayout();
		StudioLog.Info(Part, "library tab " + tab);
		TabChanged?.Invoke(tab);
	}

	// Studio's scope changed on its own (its navigation, the MCP library op): the tab follows it.
	private static void SyncTab()
	{
		_tab = StudioScope() switch { "Sounds" => "sounds", "Effects" => "effects", _ => "assets" };
		Show(false);
		UpdateTabs();
		LibraryDock.Relayout();
	}

	private static string? StudioScope()
	{
		return _lib?._scope?.Kind;
	}

	private static void Automate(string action, string? value) =>
		_lib!.Automate(action, value, -1);

	private static bool IsSource(object? item) => (item as LibraryNavItem)?.Kind is "Sounds" or "Effects";

	// BROWSE keeps Everything and Recently used: the tabs choose Sounds and Effects.
	private static void HideSourceRows()
	{
		foreach (object item in _browse!.Items)
		{
			if (IsSource(item) && _browse.ContainerFromItem(item) is UIElement row)
			{
				row.Visibility = Visibility.Collapsed;
			}
		}
	}

	// ---- Search rows: narrow, the search takes the whole line ---------------------------------------------------------------

	// Docked on a side, or at the bottom beside the navigation and details columns, a search row leaves its search box a
	// few characters wide. When the row lacks room, the search takes the first line on its own and the
	// controls on its right (Studio's All / Props / Entities and sort, the sounds' tag and Stop, My prefabs' Save the
	// selection… and sort) go to a second line, aligned right.
	private static void WireSearchRows(Grid root)
	{
		foreach ((string name, TextBox box) in new[] { ("SearchBox", _lib!.SearchBox), ("SoundSearchBox", _lib.SoundSearchBox), ("EffectSearchBox", _lib.EffectSearchBox) })
		{
			if (RowOf(root, box) is { } row)
			{
				WireRow(row, box);
			}
			else
			{
				StudioLog.Warn(Part, name + "'s row not found: it keeps its single line");
			}
		}
		WireRow(PageTop, Search);
		// The head rows: the title keeps its line, the count and the card size go under it when the row lacks room.
		WireRow(PageHead, Title, 120);
		if (_lib!.ScopeTitle is TextBlock scopeTitle && RowOf(root, scopeTitle) is { } studioHead)
		{
			WireRow(studioHead, scopeTitle, 120);
		}
	}

	// The grid that holds the search box directly, found through the children (Parent reads null in a window never shown).
	private static Grid? RowOf(DependencyObject node, UIElement target)
	{
		IEnumerable<UIElement> children = node switch
		{
			Panel panel => panel.Children,
			Border { Child: { } child } => new[] { child },
			ScrollViewer { Content: UIElement content } => new[] { content },
			ContentControl { Content: UIElement content } => new[] { content },
			_ => Array.Empty<UIElement>(),
		};
		foreach (UIElement child in children)
		{
			if (child == target)
			{
				return node as Grid;
			}
			if (RowOf(child, target) is { } found)
			{
				return found;
			}
		}
		return null;
	}

	private static Panel? PanelOf(DependencyObject node, UIElement target)
	{
		IEnumerable<UIElement> children = node switch
		{
			Panel panel => panel.Children,
			Border { Child: { } child } => new[] { child },
			ScrollViewer { Content: UIElement content } => new[] { content },
			ContentControl { Content: UIElement content } => new[] { content },
			_ => Array.Empty<UIElement>(),
		};
		foreach (UIElement child in children)
		{
			if (child == target)
			{
				return node as Panel;
			}
			if (PanelOf(child, target) is { } found)
			{
				return found;
			}
		}
		return null;
	}

	private static void WireRow(Grid row, UIElement search, double? room = null)
	{
		if (SearchRows.Contains(row) || Grid.GetColumn((FrameworkElement)search) != 0)
		{
			return;
		}
		if (room != null)
		{
			FirstRoom[row] = room.Value;
		}
		SearchRows.Add(row);
		if (row.RowDefinitions.Count == 0)
		{
			row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
			row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		}
		// Built once: SizeChanged fires on every layout pass of a resize, and a lambda made inside the handler would allocate each time.
		System.Action fit = () => FitRow(row, search);
		row.SizeChanged += (_, _) => Guard("search row", fit);
	}

	// Narrow, Studio's Effects page shares its width between the list and the preview: its fixed 460 px preview column
	// leaves the list, and its search, no room at all on a 400 px side.
	private static GridLength? _effectsPreview;

	// Under this width a narrow Library stacks the Effects preview under its list.
	internal const double Stacked = 520;

	internal static void Narrow(bool on, double width)
	{
		if (_lib?.EffectsPage is not Grid page || page.ColumnDefinitions.Count < 2)
		{
			return;
		}
		_effectsPreview ??= page.ColumnDefinitions[1].Width;
		// Under 520 px even half the width leaves the list a few characters wide: the preview goes under the list.
		bool stacked = on && width < Stacked;
		FrameworkElement? preview = page.Children.OfType<FrameworkElement>().FirstOrDefault(c => Grid.GetColumn(c) == 1 || (Grid.GetRow(c) == 1 && page.RowDefinitions.Count == 2));
		if (stacked && page.RowDefinitions.Count == 0)
		{
			page.RowDefinitions.Add(new RowDefinition { Height = new GridLength(3, GridUnitType.Star) });
			page.RowDefinitions.Add(new RowDefinition { Height = new GridLength(2, GridUnitType.Star) });
		}
		if (preview != null)
		{
			Grid.SetColumn(preview, stacked ? 0 : 1);
			Grid.SetRow(preview, stacked ? 1 : 0);
		}
		page.ColumnDefinitions[1].Width = stacked ? new GridLength(0) : on ? new GridLength(1, GridUnitType.Star) : _effectsPreview.Value;
		if (!stacked && page.RowDefinitions.Count == 2)
		{
			page.RowDefinitions.Clear();
		}
	}

	private const double SearchRoom = 260;

	// The width a nav list leaves on its right for the vertical scrollbar, which overlays the content.
	private const double ScrollBarRoom = 14;

	// A head row's first element (a title) needs its own width, not a search box's.
	private static readonly Dictionary<Grid, double> FirstRoom = new();

	// One pass over the row's few children, into a reused buffer: called on every layout pass of a resize, it allocates nothing.
	private static readonly List<FrameworkElement> RowOthers = new();

	private static void FitRow(Grid row, UIElement search)
	{
		RowOthers.Clear();
		double widths = 0;
		for (int i = 0; i < row.Children.Count; i++)
		{
			if (row.Children[i] is FrameworkElement c && c != search && c.Visibility == Visibility.Visible)
			{
				RowOthers.Add(c);
				widths += c.DesiredSize.Width;
			}
		}
		if (RowOthers.Count == 0)
		{
			return;
		}
		double first = FirstRoom.TryGetValue(row, out double room) ? Math.Max(room, ((FrameworkElement)search).DesiredSize.Width) : SearchRoom;
		double needed = widths + row.ColumnSpacing * RowOthers.Count + first + row.Padding.Left + row.Padding.Right;
		bool wrap = row.ActualWidth < needed;
		if (wrap == (Grid.GetRow(RowOthers[0]) == 1))
		{
			return;
		}
		foreach (FrameworkElement c in RowOthers)
		{
			Grid.SetRow(c, wrap ? 1 : 0);
		}
		Grid.SetColumnSpan((FrameworkElement)search, wrap ? Math.Max(1, row.ColumnDefinitions.Count) : 1);
		row.RowSpacing = wrap ? 8 : 0;
	}

	// ---- My prefabs' left bar: All prefabs, Recent, then FOLDERS and their tree ------------------------------------------------

	private static void BuildLeftBar()
	{
		if (LeftBar.Child != null)
		{
			return;
		}
		LeftBar.Background = Brush("SidebarBackgroundBrush");
		LeftBar.BorderBrush = Brush("HairlineBrush");
		LeftBar.BorderThickness = new Thickness(0, 0, 1, 0);
		var stack = new StackPanel { Spacing = 2 };
		stack.Children.Add(SectionHeader(L.T("MY PREFABS"), new Thickness(16, 4, 0, 4)));
		Views.SelectionChanged += OnViewSelected;
		stack.Children.Add(Views);
		var folders = new Grid { Margin = new Thickness(16, 14, 8, 4) };
		folders.Children.Add(SectionHeader(L.T("FOLDERS"), new Thickness(0)));
		var add = new Button { Content = new FontIcon { Glyph = "\uE710", FontSize = 11 }, Width = 24, Height = 24, Padding = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Right, CornerRadius = new CornerRadius(0), Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)), BorderThickness = new Thickness(0) };
		Tip(add, L.T("New folder in the open folder"));
		add.Click += (_, _) => Guard("new folder", () => _ = NewFolder());
		folders.Children.Add(add);
		stack.Children.Add(folders);
		Nav.SelectionChanged += OnNavSelected;
		Nav.KeyDown += (_, e) => Guard("folder key", () => { if (NavKey(e.Key)) { e.Handled = true; } });
		stack.Children.Add(Nav);
		LeftBar.Child = new ScrollViewer { Content = stack, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 10, ScrollBarRoom, 10) };
	}

	private static TextBlock SectionHeader(string text, Thickness margin) => new() { Text = text, FontSize = 11, FontWeight = FontWeights.SemiBold, CharacterSpacing = 80, Foreground = Brush("TextSecondaryBrush"), Margin = margin, VerticalAlignment = VerticalAlignment.Center };

	private static void OnViewSelected(object sender, SelectionChangedEventArgs e)
	{
		Guard("prefab views", () =>
		{
			if (Views.SelectedItem is FrameworkElement { Tag: string view })
			{
				Nav.SelectionChanged -= OnNavSelected;
				Nav.SelectedItem = null;
				Nav.SelectionChanged += OnNavSelected;
				OpenView(view);
			}
		});
	}

	// Filled without its handler: a selection set here must not open the view again (it fills this list).
	private static void FillViews()
	{
		Views.SelectionChanged -= OnViewSelected;
		try
		{
			FillViewRows();
		}
		finally
		{
			Views.SelectionChanged += OnViewSelected;
		}
	}

	private static void FillViewRows()
	{
		Views.Items.Clear();
		Views.Items.Add(NavElement(new NavRow { Folder = "" }, "all", "\uE81E", L.T("All prefabs"), _all.Count(i => i.Kind == "prefab")));
		Views.Items.Add(NavElement(new NavRow { Folder = "" }, "recent", "\uE81C", L.T("Recent"), RecentItems().Count()));
		if (_shown && _view != "folder")
		{
			Views.SelectedIndex = _view == "recent" ? 1 : 0;
		}
	}

	private static void FillNav()
	{
		var rows = new List<NavRow>();
		AddRows(rows, "", 0);
		Nav.SelectionChanged -= OnNavSelected;
		Nav.Items.Clear();
		foreach (NavRow row in rows)
		{
			Nav.Items.Add(NavElement(row, null, null, null, CountUnder(row.Folder)));
		}
		if (_shown && _view == "folder")
		{
			Nav.SelectedIndex = rows.FindIndex(r => r.Folder.Equals(_folder, StringComparison.OrdinalIgnoreCase));
		}
		Nav.SelectionChanged += OnNavSelected;
		FillViews();
	}

	private static void AddRows(List<NavRow> rows, string folder, int depth)
	{
		foreach (string sub in FoldersIn(folder))
		{
			bool children = FoldersIn(sub).Any();
			rows.Add(new NavRow { Folder = sub, Depth = depth, HasChildren = children });
			if (children && Expanded.Contains(sub))
			{
				AddRows(rows, sub, depth + 1);
			}
		}
	}

	// A row like the Library's own NavTemplate: glyph, title, count, 30 px high; folders indented, with a chevron.
	private static FrameworkElement NavElement(NavRow row, string? view, string? glyphText, string? text, int count)
	{
		var grid = new Grid { Height = 30, ColumnSpacing = 10, Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)), Tag = view != null ? view : row, Padding = new Thickness(row.Depth * 16, 0, 0, 0) };
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		UIElement glyph;
		if (view != null)
		{
			glyph = new FontIcon { Glyph = glyphText!, FontSize = 14, Foreground = Brush("TextSecondaryBrush") };
		}
		else
		{
			var chevron = new FontIcon { Glyph = !row.HasChildren ? "\uE8B7" : Expanded.Contains(row.Folder) ? "\uE70D" : "\uE76C", FontSize = row.HasChildren ? 10 : 14, Foreground = Brush("TextSecondaryBrush") };
			glyph = chevron;
			if (row.HasChildren)
			{
				var toggle = new Border { Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)), Child = chevron };
				ToolTipService.SetToolTip(toggle, Expanded.Contains(row.Folder) ? L.T("Collapse this folder") : L.T("Expand this folder"));
				toggle.Tapped += (_, e) => Guard("fold folder", () =>
				{
					if (!Expanded.Remove(row.Folder))
					{
						Expanded.Add(row.Folder);
					}
					FillNav();
					e.Handled = true;
				});
				glyph = toggle;
			}
		}
		grid.Children.Add(glyph);
		var title = new TextBlock { Text = text ?? System.IO.Path.GetFileName(row.Folder), FontSize = 13, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
		Grid.SetColumn(title, 1);
		grid.Children.Add(title);
		var number = new TextBlock { Text = count.ToString("N0", L.Culture), FontSize = 11, Foreground = Brush("TextTertiaryBrush"), VerticalAlignment = VerticalAlignment.Center };
		Grid.SetColumn(number, 2);
		grid.Children.Add(number);
		ToolTipService.SetToolTip(grid, view switch { "all" => L.T("Every prefab, from every folder"), "recent" => L.T("The prefabs you placed last"), _ => Shown(row.Folder) });
		return grid;
	}

	// F2 on a folder of the tree renames it, through the same dialog as Rename….
	private static bool NavKey(VirtualKey key)
	{
		if (key != VirtualKey.F2 || Nav.SelectedItem is not FrameworkElement { Tag: NavRow { Folder.Length: > 0 } row })
		{
			return false;
		}
		_ = Rename(FolderItem(row.Folder));
		return true;
	}

	private static void OnNavSelected(object sender, SelectionChangedEventArgs e)
	{
		Guard("my prefabs nav", () =>
		{
			if (Nav.SelectedItem is not FrameworkElement { Tag: NavRow row })
			{
				return;
			}
			Open(row.Folder);
		});
	}

	private static async Task NewFolder()
	{
		string parent = _view == "folder" ? _folder : "";
		string? name = await Ask(L.T("New folder"), L.T("Name"), "", L.T("Create"));
		if (name is not { Length: > 0 })
		{
			return;
		}
		string safe = string.Concat(name.Trim().Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or ' ' ? c : '_')).Trim();
		Directory.CreateDirectory(System.IO.Path.Combine(Root, parent, safe));
		StudioLog.Info(Part, "prefab folder created: " + System.IO.Path.Combine(parent, safe));
		Open(System.IO.Path.Combine(parent, safe));
	}

	// ---- Recent: the prefabs placed last, newest first, kept in studio-prefabs-recent.json --------------------------------

	private static void LoadRecent()
	{
		try
		{
			if (File.Exists(RecentPath))
			{
				_recent = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(RecentPath)) ?? new List<string>();
			}
		}
		catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
		{
			StudioLog.Warn(Part, "recent prefabs not read: " + ex.Message);
		}
	}

	private static void Used(Item item)
	{
		_recent.RemoveAll(p => p.Equals(item.Path, StringComparison.OrdinalIgnoreCase));
		_recent.Insert(0, item.Path);
		if (_recent.Count > 30)
		{
			_recent.RemoveRange(30, _recent.Count - 30);
		}
		try
		{
			string tmp = RecentPath + ".tmp";
			File.WriteAllText(tmp, JsonSerializer.Serialize(_recent));
			File.Move(tmp, RecentPath, overwrite: true);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			StudioLog.Warn(Part, "recent prefabs not saved: " + ex.Message);
		}
		FillViews();
	}

	private static IEnumerable<Item> RecentItems() =>
		_recent.Select(p => _all.FirstOrDefault(i => i.Path.Equals(p, StringComparison.OrdinalIgnoreCase))).OfType<Item>();

		// ---- The page: search, Save the selection as a prefab…, sort, title, tags, cards ---------------------------------------------------

	private static void BuildPage()
	{
		if (Page.Children.Count > 0)
		{
			return;
		}
		Page.Background = Brush("ShellBackgroundBrush");
		Page.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		Page.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		Page.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		Page.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
		var top = PageTop;
		top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		Search.PlaceholderText = L.T("Search your prefabs: name, folder, #tag…");
		Search.TextChanged += (_, _) => Guard("search", () => Refresh(null));
		Search.KeyDown += (_, e) => Guard("search key", () =>
		{
			if (e.Key == VirtualKey.Down && Cards.Items.Count > 0)
			{
				Cards.SelectedIndex = Math.Max(0, Cards.SelectedIndex);
				Cards.Focus(FocusState.Keyboard);
				e.Handled = true;
			}
		});
		top.Children.Add(Search);
		Button save = IconText("", L.T("Save the selection as a prefab…"), L.T("Save the objects selected in the world as a prefab, in this folder"));
		save.Height = 34;
		save.Click += (_, _) => Guard("save selection", () => _ = SaveSelection());
		Grid.SetColumn(save, 1);
		top.Children.Add(save);
		Sort.Items.Add(L.T("Newest"));
		Sort.Items.Add(L.T("Name"));
		Sort.Items.Add(L.T("Most objects"));
		Sort.SelectedIndex = 0;
		ToolTipService.SetToolTip(Sort, L.T("Sort"));
		Sort.SelectionChanged += (_, _) => Guard("sort", () => Refresh(_selected?.Path));
		Grid.SetColumn(Sort, 2);
		top.Children.Add(Sort);
		Page.Children.Add(top);

		var head = PageHead;
		head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		head.Children.Add(Title);
		Count.Foreground = Brush("TextSecondaryBrush");
		Grid.SetColumn(Count, 1);
		head.Children.Add(Count);
		var sizes = PageSizes;
		ToggleButton small = PageSmall = SizeToggle("\uE80A", L.T("Small cards"));
		ToggleButton large = PageLarge = SizeToggle("\uE8A9", L.T("Large cards"));
		// Their size, the slider beside them and Ctrl+wheel: LibraryCards.cs, wired in Attach.
		sizes.Children.Add(small);
		sizes.Children.Add(large);
		Grid.SetColumn(sizes, 2);
		head.Children.Add(sizes);
		Grid.SetRow(head, 1);
		Page.Children.Add(head);

		var tags = new Grid { Padding = new Thickness(16, 0, 16, 10), ColumnSpacing = 10 };
		tags.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		tags.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		tags.Children.Add(new TextBlock { Text = L.T("TAGS"), FontSize = 11, FontWeight = FontWeights.SemiBold, CharacterSpacing = 80, Foreground = Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center });
		var chipScroll = new ScrollViewer { Content = TagChips, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollMode = ScrollMode.Disabled };
		Grid.SetColumn(chipScroll, 1);
		tags.Children.Add(chipScroll);
		Grid.SetRow(tags, 2);
		Page.Children.Add(tags);

		var style = new Style(typeof(GridViewItem));
		if (Application.Current.Resources.TryGetValue("DefaultGridViewItemStyle", out object? baseStyle) && baseStyle is Style b)
		{
			style.BasedOn = b;
		}
		style.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(0, 0, 10, 10)));
		style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0)));
		style.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(0)));
		// A tile with no picture (.., a folder) fills its cell like a card.
		style.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
		style.Setters.Add(new Setter(Control.VerticalContentAlignmentProperty, VerticalAlignment.Stretch));
		Cards.ItemContainerStyle = style;
		Cards.ItemTemplate = (DataTemplate)XamlReader.Load(CardTemplate);
		Cards.ItemsPanel = (ItemsPanelTemplate)XamlReader.Load("<ItemsPanelTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\"><ItemsWrapGrid Orientation=\"Horizontal\" ItemWidth=\"194\" ItemHeight=\"200\"/></ItemsPanelTemplate>");
		Cards.ContainerContentChanging += (_, e) => Guard("card", () => Fill(e));
		Cards.SelectionChanged += (_, _) => Guard("card selected", () => Select(Cards.SelectedItem as Item));
		Cards.DoubleTapped += (_, e) => Guard("card double-click", () => { if ((e.OriginalSource as FrameworkElement)?.DataContext is Item i) { Activate(i); } });
		Cards.KeyDown += (_, e) => Guard("card key", () => CardKey(e));
		Cards.RightTapped += (_, e) => Guard("card menu", () => CardMenu(e));
		Cards.DragItemsStarting += (_, e) => Guard("card drag", () =>
		{
			_dragged = e.Items.OfType<Item>().FirstOrDefault(i => i.Kind == "prefab");
			if (_dragged == null)
			{
				e.Cancel = true;
				return;
			}
			e.Data.SetText(_dragged.Name);
			e.Data.RequestedOperation = DataPackageOperation.Copy;
			LibraryDrag.Begin("prefab", PrefabKey(_dragged.Path), _dragged.Name);
		});
		Cards.DragItemsCompleted += (_, _) =>
		{
			_dragged = null;
			LibraryDrag.End();
		};
		Grid.SetRow(Cards, 3);
		Page.Children.Add(Cards);
		Empty.Children.Add(new FontIcon { Glyph = "", FontSize = 34, Foreground = Brush("TextTertiaryBrush") });
		Empty.Children.Add(EmptyTitle);
		EmptyText.Foreground = Brush("TextSecondaryBrush");
		Empty.Children.Add(EmptyText);
		EmptyAction.Click += (_, _) => Guard("empty action", EmptyClicked);
		Empty.Children.Add(EmptyAction);
		Grid.SetRow(Empty, 3);
		Page.Children.Add(Empty);
	}

	private const string CardTemplate =
		"<DataTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\">" +
		"<Grid><Grid.RowDefinitions><RowDefinition Height=\"*\"/><RowDefinition Height=\"46\"/></Grid.RowDefinitions>" +
		"<Grid><StackPanel VerticalAlignment=\"Center\" HorizontalAlignment=\"Center\" Spacing=\"4\"><FontIcon FontSize=\"26\"/><TextBlock FontSize=\"11\" HorizontalAlignment=\"Center\"/></StackPanel>" +
		"<Image Stretch=\"UniformToFill\"/>" +
		"<Border HorizontalAlignment=\"Left\" VerticalAlignment=\"Top\" Margin=\"6\" Padding=\"5,1,5,2\"><TextBlock FontSize=\"9\" FontWeight=\"SemiBold\" CharacterSpacing=\"80\" Foreground=\"White\"/></Border></Grid>" +
		"<StackPanel Grid.Row=\"1\" Padding=\"9,6,9,6\" Spacing=\"1\"><TextBlock FontSize=\"12\" TextTrimming=\"CharacterEllipsis\"/><TextBlock FontSize=\"11\" TextTrimming=\"CharacterEllipsis\"/></StackPanel>" +
		"</Grid></DataTemplate>";

	private static void Fill(ContainerContentChangingEventArgs e)
	{
		if (e.InRecycleQueue || e.ItemContainer.ContentTemplateRoot is not Grid card || e.Item is not Item item)
		{
			return;
		}
		card.DataContext = item;
		card.Background = Brush("CardBackgroundBrush");
		var thumb = (Grid)card.Children[0];
		thumb.Background = Brush("ThumbBackgroundBrush");
		var placeholder = (StackPanel)thumb.Children[0];
		var image = (Image)thumb.Children[1];
		var badge = (Border)thumb.Children[2];
		var lines = (StackPanel)card.Children[1];
		string? picture = item.Kind == "prefab" ? item.Thumbnail : null;
		image.Source = picture != null ? new BitmapImage { UriSource = new Uri(picture), CreateOptions = BitmapCreateOptions.IgnoreImageCache, DecodePixelWidth = 232 } : null;
		image.Stretch = Stretch.UniformToFill;
		placeholder.Visibility = picture == null ? Visibility.Visible : Visibility.Collapsed;
		var glyph = (FontIcon)placeholder.Children[0];
		var hint = (TextBlock)placeholder.Children[1];
		glyph.Glyph = item.Kind switch { "up" => "", "folder" => "", _ => "" };
		glyph.FontSize = item.Kind == "prefab" ? 26 : 44;
		glyph.Foreground = item.Kind == "folder" ? new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xE8, 0xC4, 0x6A)) : Brush("TextTertiaryBrush");
		hint.Text = item.Kind == "prefab" ? L.T("No preview yet") : "";
		hint.Foreground = Brush("TextTertiaryBrush");
		badge.Visibility = item.Kind == "prefab" ? Visibility.Visible : Visibility.Collapsed;
		badge.Background = new SolidColorBrush(PrefabColour);
		((TextBlock)badge.Child).Text = L.T("PREFAB");
		var name = (TextBlock)lines.Children[0];
		var detail = (TextBlock)lines.Children[1];
		name.Text = item.Name;
		name.Foreground = Brush("TextPrimaryBrush");
		detail.Foreground = Brush("TextTertiaryBrush");
		detail.Text = item.Kind switch
		{
			"up" => L.T("Up one folder · Backspace"),
			"folder" => item.Items == 1 ? L.T("Folder · 1 prefab") : L.F("Folder · {0} prefabs", item.Items),
			_ => (Search.Text.Trim().Length > 0 || ChosenTags.Count > 0 || _view != "folder") && item.Folder.Length > 0 ? item.Folder + " · " + Objects(item.Items) : Objects(item.Items),
		};
		ToolTipService.SetToolTip(card, item.Kind == "prefab" ? Tip(item) : item.Kind == "up" ? L.T("Back to the parent folder") : Shown(System.IO.Path.GetRelativePath(Root, item.Path.TrimEnd(System.IO.Path.DirectorySeparatorChar))));
		AutomationName(card, item.Name);
	}

	private static string Tip(Item i) => string.Join("\n", new[] { i.Name, i.Contents, i.Description, i.Tags.Length > 0 ? string.Join(" ", i.Tags.Select(t => "#" + t)) : "" }.Where(s => s.Length > 0));

	private static string Objects(int n) => n == 1 ? L.T("1 object") : L.F("{0} objects", n);

	// ---- Showing the page, opening a folder, filling the cards ---------------------------------------------------------------

	private static void Show(bool on)
	{
		_shown = on;
		// Laid over Studio's navigation, results, sounds and effects pages and details panel, whose visibility stays Studio's.
		Page.Visibility = Details.Visibility = LeftBar.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
		Canvas.SetZIndex(Page, 10);
		Canvas.SetZIndex(Details, 10);
		Canvas.SetZIndex(LeftBar, 10);
		if (on && _tab != "prefabs")
		{
			_tab = "prefabs";
			UpdateTabs();
			LibraryDock.Relayout();
		}
	}

	private static void Open(string folder)
	{
		_folder = folder;
		Enter("folder");
		for (string f = System.IO.Path.GetDirectoryName(folder) ?? ""; f.Length > 0; f = System.IO.Path.GetDirectoryName(f) ?? "")
		{
			Expanded.Add(f);
		}
		FillNav();
		Refresh(null);
		StudioLog.Info(Part, "My prefabs: folder " + (folder.Length == 0 ? "root" : folder));
	}

	private static void OpenView(string view)
	{
		if (view == "folder")
		{
			Open(_folder);
			return;
		}
		Enter(view);
		FillNav();
		Refresh(null);
		StudioLog.Info(Part, "My prefabs: " + view);
	}

	private static void Enter(string view)
	{
		bool first = !_shown;
		_view = view;
		ChosenTags.Clear();
		Show(true);
		if (first)
		{
			Load();
		}
	}

		private static void Refresh(string? keepPath)
	{
		string[] terms = Search.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
		bool filtering = terms.Length > 0 || ChosenTags.Count > 0;
		bool folderView = _view == "folder";
		IEnumerable<Item> prefabs = _view switch
		{
			"recent" => RecentItems(),
			"all" => _all,
			_ => _all.Where(i => filtering ? Under(i, _folder) : i.Folder.Equals(_folder, StringComparison.OrdinalIgnoreCase)),
		};
		prefabs = prefabs.Where(i => ChosenTags.All(t => i.Tags.Contains(t, StringComparer.OrdinalIgnoreCase))
			&& terms.All(t => t.StartsWith('#') ? i.Tags.Any(g => g.StartsWith(t[1..], StringComparison.OrdinalIgnoreCase)) : i.Name.Contains(t, StringComparison.OrdinalIgnoreCase) || i.Folder.Contains(t, StringComparison.OrdinalIgnoreCase) || i.Description.Contains(t, StringComparison.OrdinalIgnoreCase)));
		prefabs = _view == "recent" && Sort.SelectedIndex == 0 ? prefabs : Sort.SelectedIndex switch
		{
			1 => prefabs.OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase),
			2 => prefabs.OrderByDescending(i => i.Items),
			_ => prefabs.OrderByDescending(i => i.Saved),
		};
		var list = new List<Item>();
		if (!filtering && folderView)
		{
			if (_folder.Length > 0)
			{
				list.Add(new Item { Kind = "up", Name = "..", Path = System.IO.Path.GetDirectoryName(_folder) ?? "" });
			}
			list.AddRange(FoldersIn(_folder).Select(FolderItem));
		}
		List<Item> found = prefabs.ToList();
		int folders = list.Count(i => i.Kind == "folder");
		list.AddRange(found);
		Cards.ItemsSource = list;
		Title.Text = _view switch { "all" => L.T("All prefabs"), "recent" => L.T("Recent"), _ => _folder.Length == 0 ? L.T("My prefabs") : System.IO.Path.GetFileName(_folder) };
		string what = (folders == 0 ? "" : (folders == 1 ? L.T("1 folder") : L.F("{0} folders", folders)) + ", ") + (found.Count == 1 ? L.T("1 prefab") : L.F("{0} prefabs", found.Count));
		Count.Text = folderView ? what + " · " + Shown(_folder) : what;
		FillTags();
		bool none = _all.Count == 0;
		Empty.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
		EmptyTitle.Text = none ? L.T("No prefab yet") : filtering ? L.T("No prefab matches") : L.T("This folder is empty");
		EmptyText.Text = none ? L.T("Select objects in the world, then Save the selection as a prefab… to keep them as a prefab you can place again in any project.")
			: filtering ? L.T("Nothing here has this name, folder or tag.") : L.T("Save the selection as a prefab… files a prefab here; Move to… brings one in.");
		EmptyAction.Content = none || !filtering ? L.T("Save the selection as a prefab…") : L.T("Clear the search and tags");
		Item? keep = keepPath == null ? null : list.FirstOrDefault(i => i.Path.Equals(keepPath, StringComparison.OrdinalIgnoreCase));
		Cards.SelectedItem = keep;
		Select(keep);
	}

	private static void EmptyClicked()
	{
		if (_all.Count == 0 || (Search.Text.Length == 0 && ChosenTags.Count == 0))
		{
			_ = SaveSelection();
			return;
		}
		ChosenTags.Clear();
		Search.Text = "";
		Refresh(null);
	}

	// The tags of the open folder and its subfolders as chips, most used first; a chip filters the cards, several narrow it.
	private static void FillTags()
	{
		TagChips.Children.Clear();
		var counts = _all.Where(i => _view != "folder" || Under(i, _folder)).SelectMany(i => i.Tags.Distinct(StringComparer.OrdinalIgnoreCase))
			.GroupBy(t => t, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase).ToList();
		if (counts.Count == 0)
		{
			TagChips.Children.Add(new TextBlock { Text = L.T("No tag here yet: add some in the right panel."), FontSize = 12, Foreground = Brush("TextTertiaryBrush"), VerticalAlignment = VerticalAlignment.Center });
			return;
		}
		foreach (var g in counts)
		{
			string tag = g.Key;
			var chip = new ToggleButton
			{
				IsChecked = ChosenTags.Contains(tag),
				Height = 26,
				Padding = new Thickness(8, 0, 8, 0),
				CornerRadius = new CornerRadius(0),
				FontSize = 12,
				Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { new TextBlock { Text = "#" + tag }, new TextBlock { Text = g.Count().ToString(L.Culture), Foreground = Brush("TextTertiaryBrush") } } },
			};
			ToolTipService.SetToolTip(chip, L.F("Only the prefabs tagged #{0}", tag));
			chip.Click += (_, _) => Guard("tag chip", () =>
			{
				if (chip.IsChecked == true)
				{
					ChosenTags.Add(tag);
				}
				else
				{
					ChosenTags.Remove(tag);
				}
				Refresh(_selected?.Path);
			});
			TagChips.Children.Add(chip);
		}
	}

	private static void Activate(Item item)
	{
		switch (item.Kind)
		{
			case "up":
				if (item.Path.Length == 0)
				{
					OpenView("all");
				}
				else
				{
					Open(item.Path);
				}
				break;
			case "folder":
				Open(item.Folder);
				break;
			default:
				Place(item, inFront: true);
				break;
		}
	}

	private static void CardKey(KeyRoutedEventArgs e)
	{
		Item? item = Cards.SelectedItem as Item;
		switch (e.Key)
		{
			case VirtualKey.Enter when item != null:
				Activate(item);
				break;
			case VirtualKey.Back when _view == "folder" && _folder.Length > 0:
				string up = System.IO.Path.GetDirectoryName(_folder) ?? "";
				if (up.Length == 0)
				{
					OpenView("all");
				}
				else
				{
					Open(up);
				}
				break;
			case VirtualKey.F2 when item is { Kind: "prefab" or "folder" }:
				_ = Rename(item);
				break;
			case VirtualKey.Delete when item is { Kind: "prefab" or "folder" }:
				_ = Delete(item);
				break;
			case VirtualKey.M when item is { Kind: "prefab" }:
				MoveMenu(item).ShowAt(Cards.ContainerFromItem(item) as FrameworkElement ?? Cards);
				break;
			default:
				return;
		}
		e.Handled = true;
	}

	private static void CardMenu(RightTappedRoutedEventArgs e)
	{
		if ((e.OriginalSource as FrameworkElement)?.DataContext is not Item { Kind: "prefab" or "folder" } item)
		{
			return;
		}
		Cards.SelectedItem = item;
		var menu = new MenuFlyout();
		if (item.Kind == "prefab")
		{
			menu.Items.Add(MenuItem("", L.T("Place (click in the world)"), () => Place(item, inFront: false)));
			menu.Items.Add(MenuItem("", L.T("Place in front of me"), () => Place(item, inFront: true)));
			menu.Items.Add(new MenuFlyoutSeparator());
			var move = new MenuFlyoutSubItem { Text = L.T("Move to…"), Icon = new FontIcon { Glyph = "" } };
			foreach (MenuFlyoutItemBase i in MoveItems(item))
			{
				move.Items.Add(i);
			}
			menu.Items.Add(move);
			var anchor = e.OriginalSource as FrameworkElement ?? Cards;
			menu.Items.Add(MenuItem("\uE8B7", L.T("File in a collection…"), () => LibraryCollections.ShowFileFlyout(new[] { new LibraryDrag.Ref("prefab", PrefabKey(item.Path), item.Name) }, anchor)));
		}
		else
		{
			menu.Items.Add(MenuItem("", L.T("Open"), () => Open(item.Folder)));
		}
		menu.Items.Add(MenuItem("", L.T("Rename…"), () => _ = Rename(item)));
		menu.Items.Add(MenuItem("", L.T("Show in Explorer"), () => ShowFile(item)));
		menu.Items.Add(MenuItem("", L.T("Delete"), () => _ = Delete(item)));
		menu.ShowAt(e.OriginalSource as FrameworkElement ?? Cards, e.GetPosition(e.OriginalSource as UIElement));
		e.Handled = true;
	}

	// ---- The right panel: the Library's own layout, a prefab's facts and actions ------------------------------------------

	private static readonly Image Preview = new() { Stretch = Stretch.Uniform, Margin = new Thickness(12) };

	private static readonly TextBlock PreviewHint = new() { FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center };

	private static readonly Border KindBadge = new() { Padding = new Thickness(6, 1, 6, 2), VerticalAlignment = VerticalAlignment.Center };

	private static readonly TextBlock Where = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };

	private static readonly TextBlock DetailName = new() { FontSize = 20, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };

	private static readonly TextBlock DetailInfo = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };

	private static readonly TextBox DetailPath = new() { IsReadOnly = true, FontSize = 11, TextWrapping = TextWrapping.Wrap };

	private static readonly StackPanel DetailTags = new() { Orientation = Orientation.Horizontal, Spacing = 6 };

	private static readonly StackPanel Actions = new() { Spacing = 6 };

	private static readonly StackPanel DetailBody = new() { Spacing = 12, Padding = new Thickness(0, 0, 0, 16) };

	private static readonly TextBlock NoneSelected = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(24) };

	private static void BuildDetails()
	{
		if (Details.Child != null)
		{
			return;
		}
		Details.Background = Brush("SidebarBackgroundBrush");
		Details.BorderBrush = Brush("HairlineBrush");
		Details.BorderThickness = new Thickness(1, 0, 0, 0);
		var previewBox = new Grid { Height = 280, Background = Brush("ThumbBackgroundBrush") };
		previewBox.Children.Add(Preview);
		PreviewHint.Foreground = Brush("TextTertiaryBrush");
		previewBox.Children.Add(PreviewHint);
		DetailBody.Children.Add(previewBox);
		var facts = new StackPanel { Padding = new Thickness(16, 0, 16, 0), Spacing = 6 };
		KindBadge.Background = new SolidColorBrush(PrefabColour);
		KindBadge.Child = new TextBlock { Text = L.T("PREFAB"), FontSize = 10, FontWeight = FontWeights.SemiBold, CharacterSpacing = 80, Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 255, 255, 255)) };
		Where.Foreground = Brush("TextSecondaryBrush");
		facts.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { KindBadge, Where } });
		facts.Children.Add(DetailName);
		DetailInfo.Foreground = Brush("TextSecondaryBrush");
		facts.Children.Add(DetailInfo);
		var pathRow = new Grid { ColumnSpacing = 4 };
		pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		if (Application.Current.Resources.TryGetValue("MonoFont", out object? mono) && mono is FontFamily family)
		{
			DetailPath.FontFamily = family;
		}
		pathRow.Children.Add(DetailPath);
		var copy = new Button { Content = new FontIcon { Glyph = "", FontSize = 14 }, Width = 32, Height = 32, VerticalAlignment = VerticalAlignment.Top, Padding = new Thickness(0) };
		Tip(copy, L.T("Copy the path"));
		copy.Click += (_, _) => Guard("copy path", () =>
		{
			var data = new DataPackage();
			data.SetText(DetailPath.Text);
			Clipboard.SetContent(data);
		});
		Grid.SetColumn(copy, 1);
		pathRow.Children.Add(copy);
		facts.Children.Add(pathRow);
		facts.Children.Add(new ScrollViewer { Content = DetailTags, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollMode = ScrollMode.Disabled });
		DetailBody.Children.Add(facts);
		Actions.Padding = new Thickness(16, 0, 16, 0);
		DetailBody.Children.Add(Actions);
		NoneSelected.Foreground = Brush("TextTertiaryBrush");
		var stack = new Grid();
		stack.Children.Add(new ScrollViewer { Content = DetailBody, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
		stack.Children.Add(NoneSelected);
		Details.Child = stack;
	}

	private static void Select(Item? item)
	{
		_selected = item;
		bool any = item is { Kind: "prefab" or "folder" };
		DetailBody.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
		NoneSelected.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
		NoneSelected.Text = _all.Count == 0 ? L.T("Your saved prefabs show here.") : L.T("Select a prefab to see it here. Double-click or Enter places it in front of the camera.");
		if (!any)
		{
			return;
		}
		bool prefab = item!.Kind == "prefab";
		Preview.Source = prefab && item.Thumbnail != null ? new BitmapImage { UriSource = new Uri(item.Thumbnail), CreateOptions = BitmapCreateOptions.IgnoreImageCache, DecodePixelWidth = 640 } : null;
		PreviewHint.Text = prefab ? item.Thumbnail == null ? L.T("No preview yet: the Add panel's Prefabs draws one") : "" : L.T("Folder");
		KindBadge.Visibility = prefab ? Visibility.Visible : Visibility.Collapsed;
		Where.Text = Shown(prefab ? item.Folder : System.IO.Path.GetDirectoryName(item.Folder) ?? "");
		DetailName.Text = item.Name;
		DetailInfo.Text = prefab
			? Objects(item.Items) + (item.Contents.Length > 0 ? " · " + item.Contents : "") + (item.Saved != default ? "\n" + L.F("saved {0}", item.Saved.LocalDateTime.ToString("g", L.Culture)) : "") + (item.Description.Length > 0 ? "\n" + item.Description : "")
			: item.Items == 1 ? L.T("Folder · 1 prefab") : L.F("Folder · {0} prefabs", item.Items);
		DetailPath.Text = prefab ? System.IO.Path.GetRelativePath(System.IO.Path.GetDirectoryName(Root)!, item.Path) : item.Path;
		DetailTags.Visibility = prefab ? Visibility.Visible : Visibility.Collapsed;
		FillDetailTags(item);
		FillActions(item);
	}

	private static void FillDetailTags(Item item)
	{
		DetailTags.Children.Clear();
		if (item.Kind != "prefab")
		{
			return;
		}
		foreach (string tag in item.Tags)
		{
			string t = tag;
			var remove = new Button { Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { new TextBlock { Text = "#" + t }, new FontIcon { Glyph = "", FontSize = 9 } } }, Height = 26, Padding = new Thickness(8, 0, 8, 0), CornerRadius = new CornerRadius(0), FontSize = 12 };
			Tip(remove, L.F("Remove the tag #{0}", t));
			remove.Click += (_, _) => Guard("remove tag", () => SetTags(item, item.Tags.Where(x => !x.Equals(t, StringComparison.OrdinalIgnoreCase)).ToArray()));
			DetailTags.Children.Add(remove);
		}
		var box = new TextBox { PlaceholderText = L.T("tag, then Enter"), Width = 180 };
		var add = new Button { Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { new FontIcon { Glyph = "", FontSize = 10 }, new TextBlock { Text = L.T("tag") } } }, Height = 26, Padding = new Thickness(8, 0, 8, 0), CornerRadius = new CornerRadius(0), FontSize = 12, Flyout = new Flyout { Content = box } };
		Tip(add, L.T("Add a tag: the chips above the cards and the search (#tag) find it"));
		box.KeyDown += (_, e) => Guard("add tag", () =>
		{
			if (e.Key != VirtualKey.Enter)
			{
				return;
			}
			string tag = box.Text.Trim().TrimStart('#').Replace(' ', '_');
			if (tag.Length > 0 && !item.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase))
			{
				SetTags(item, item.Tags.Append(tag).ToArray());
			}
			add.Flyout.Hide();
			e.Handled = true;
		});
		DetailTags.Children.Add(add);
	}

	private static void FillActions(Item item)
	{
		Actions.Children.Clear();
		if (item.Kind == "folder")
		{
			Actions.Children.Add(Action("", L.T("Open"), "Enter", () => Open(item.Folder), accent: true));
			Actions.Children.Add(Pair(Action("", L.T("Rename"), "F2", () => _ = Rename(item)), Action("", L.T("Delete"), "Del", () => _ = Delete(item), danger: true)));
			return;
		}
		Actions.Children.Add(Action("", L.T("Place in the world"), L.T("click where it goes"), () => Place(item, inFront: false), accent: true));
		Actions.Children.Add(Action("", L.T("Place in front of me"), "Enter", () => Place(item, inFront: true)));
		var group = new CheckBox { IsChecked = PrefabGroup.Enabled, Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { new TextBlock { Text = L.T("Place as a linked group") }, new TextBlock { Text = L.T("named after it, moved as one"), FontSize = 12, Foreground = Brush("TextTertiaryBrush"), VerticalAlignment = VerticalAlignment.Center } } } };
		Tip(group, L.T("The prefab's objects arrive as a new linked group named after it, selected and moved as one"));
		group.Click += (_, _) => Guard("place in a group", () => PrefabGroup.Enabled = group.IsChecked == true);
		Actions.Children.Add(group);
		Button move = Action("", L.T("Move to…"), "M", () => { });
		move.Flyout = MoveMenu(item);
		Actions.Children.Add(Pair(move, Action("", L.T("Rename"), "F2", () => _ = Rename(item))));
		Actions.Children.Add(Pair(Action("", L.T("Show in Explorer"), "", () => ShowFile(item)), Action("", L.T("Delete"), "Del", () => _ = Delete(item), danger: true)));
	}

	private static Button Action(string glyph, string text, string key, System.Action act, bool accent = false, bool danger = false)
	{
		var grid = new Grid { ColumnSpacing = 10 };
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		grid.Children.Add(new FontIcon { Glyph = glyph, FontSize = 14 });
		var label = new TextBlock { Text = text };
		Grid.SetColumn(label, 1);
		grid.Children.Add(label);
		var hint = new TextBlock { Text = key, FontSize = 11, Opacity = 0.7, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
		Grid.SetColumn(hint, 2);
		grid.Children.Add(hint);
		var b = new Button { Content = grid, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, CornerRadius = new CornerRadius(0), Padding = new Thickness(10, 8, 10, 8) };
		if (accent && Application.Current.Resources.TryGetValue("AccentButtonStyle", out object? s) && s is Style style)
		{
			b.Style = style;
			b.HorizontalAlignment = HorizontalAlignment.Stretch;
			b.HorizontalContentAlignment = HorizontalAlignment.Stretch;
			b.CornerRadius = new CornerRadius(0);
		}
		if (danger)
		{
			grid.Children[0].SetValue(IconElement.ForegroundProperty, Brush("DangerBrush"));
			label.Foreground = Brush("DangerBrush");
		}
		AutomationName(b, text);
		b.Click += (_, _) => Guard(text, act);
		return b;
	}

	private static Grid Pair(FrameworkElement left, FrameworkElement right)
	{
		var grid = new Grid { ColumnSpacing = 6 };
		grid.ColumnDefinitions.Add(new ColumnDefinition());
		grid.ColumnDefinitions.Add(new ColumnDefinition());
		grid.Children.Add(left);
		Grid.SetColumn(right, 1);
		grid.Children.Add(right);
		return grid;
	}

	// ---- Actions through Studio's own code ------------------------------------------------------------------------------

	// MainWindow.PlacePrefabCard(card, inFront), as a double-click in Add ▸ Prefabs does; PrefabFolders.Open arms the group.
	private static void Place(Item item, bool inFront)
	{
		_studio!.Window.PlacePrefabCard(Card(item), inFront);
		Used(item);
		StudioLog.Info(Part, $"prefab {item.Name} placed {(inFront ? "in front of the camera" : "by a click in the world")}");
		if (!inFront)
		{
			(_studio.Window.ViewportFocus as Control)?.Focus(FocusState.Programmatic);
		}
	}

	// ---- For the Collections tab (LibraryCollections.cs) ---------------------------------------------------------------

	// A prefab's key in a collection: its path under My prefabs' root, so the root may move with Studio's state folder.
	internal static string PrefabKey(string path) => System.IO.Path.GetRelativePath(Root, path);

	private static Item? FindPrefab(string key)
	{
		string path = System.IO.Path.GetFullPath(System.IO.Path.Combine(Root, key));
		return _all.FirstOrDefault(i => i.Kind == "prefab" && string.Equals(i.Path, path, StringComparison.OrdinalIgnoreCase));
	}

	// A prefab file's own tags (its "tags" array), shown beside the collection's tags.
	internal static string[] PrefabTags(string key) => FindPrefab(key)?.Tags ?? Array.Empty<string>();

	internal static (string Name, string Detail, string? Picture)? PrefabInfo(string key) =>
		FindPrefab(key) is { } i ? (i.Name, i.Folder.Length > 0 ? i.Folder + " · " + Objects(i.Items) : Objects(i.Items), i.Thumbnail) : null;

	internal static void PlacePrefab(string key)
	{
		if (FindPrefab(key) is { } i)
		{
			Place(i, true);
		}
		else
		{
			StudioLog.Warn(Part, $"prefab {key} not placed: it is no longer in My prefabs");
		}
	}

	// A prefab card of another tab dragged towards the 3D view: its drop there places the prefab, as from My prefabs.
	internal static void DragPrefab(string? key) => _dragged = key == null ? null : FindPrefab(key);

	// The prefab files were read again (a save, a rename, a delete, a change on disk).
	internal static event Action? PrefabsChanged;

	// Every prefab file: its key and its disk folder under My prefabs' root ("" at the root).
	internal static List<(string Key, string Folder)> PrefabKeys() => _all.Where(i => i.Kind == "prefab").Select(i => (PrefabKey(i.Path), i.Folder)).ToList();

	// The My prefabs tab is hidden once Collections holds the prefabs; its page stays for the check steps.
	internal static void HideTab(string id)
	{
		if (TabButtons.TryGetValue(id, out Button? b))
		{
			b.Visibility = Visibility.Collapsed;
		}
	}

	// Renames a prefab's file in its disk folder; the new key, or null when nothing changed.
	internal static async Task<string?> RenamePrefab(string key)
	{
		if (FindPrefab(key) is not { } item)
		{
			return null;
		}
		string? name = await Ask(L.T("Rename the prefab"), L.T("Name"), item.Name, L.T("Rename"));
		if (name is not { Length: > 0 } || name == item.Name)
		{
			return null;
		}
		string keep;
		try
		{
			keep = PrefabLibrary.Rename(item.Path, item.Folder.Length == 0 ? name : string.Join(PrefabFolders.Separator, item.Folder.Split(System.IO.Path.DirectorySeparatorChar).Append(name)));
		}
		catch (Exception ex)
		{
			await Tell(L.T("Not renamed"), ex.Message);
			return null;
		}
		StudioLog.Info(Part, $"prefab {item.Name} renamed {name}");
		string renamed = PrefabKey(keep);
		Load();
		return renamed;
	}

	// Deletes a prefab's file and picture, after Studio's own confirmation; true once the file is gone.
	internal static async Task<bool> DeletePrefab(string key)
	{
		if (FindPrefab(key) is not { } item)
		{
			return false;
		}
		await Delete(item);
		return !File.Exists(item.Path);
	}

	internal static void ShowPrefabFile(string key)
	{
		if (FindPrefab(key) is { } item)
		{
			ShowFile(item);
		}
	}

	internal static Task SaveSelectionAsPrefab() => SaveSelection();

	private static PrefabCard Card(Item item) =>
		new(new PrefabLibrary.Entry(item.Name, item.Description, item.Saved, item.Items, item.Path, item.Thumbnail, item.Contents));

	private static async Task SaveSelection()
	{
		StudioBridge studio = _studio ?? LibraryDock.Studio ?? throw new InvalidOperationException("Studio's main window is not attached");
		// MainWindow.SavePrefab files a bare name into PrefabFolders' open folder.
		PrefabFolders.CurrentFolder = _folder;
		await studio.Window.SavePrefab(null);
		if (_studio != null)
		{
			Reload();
		}
	}

	// Studio's own dialog, filed into the folder last opened in My prefabs. Called by render/LinkedGroups.ObjectMenu.
	public static MenuFlyout SelectionMenu(MenuFlyout menu, StudioSession session)
	{
		try
		{
			if (session.SelectedObjects() is not System.Collections.ICollection { Count: > 0 })
			{
				return menu;
			}
			var save = new MenuFlyoutItem { Text = L.T("Save as prefab…"), Icon = new FontIcon { Glyph = "\uE74E" } };
			save.Click += (_, _) => Guard("save as prefab", () => _ = SaveSelection());
			menu.Items.Add(new MenuFlyoutSeparator());
			menu.Items.Add(save);
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "selection menu: Save as prefab not added", ex);
		}
		return menu;
	}

	private static MenuFlyout MoveMenu(Item item)
	{
		var menu = new MenuFlyout();
		foreach (MenuFlyoutItemBase i in MoveItems(item))
		{
			menu.Items.Add(i);
		}
		return menu;
	}

	private static IEnumerable<MenuFlyoutItemBase> MoveItems(Item item)
	{
		var all = new List<string> { "" };
		void Walk(string f)
		{
			foreach (string sub in FoldersIn(f))
			{
				all.Add(sub);
				Walk(sub);
			}
		}
		Walk("");
		foreach (string folder in all)
		{
			string f = folder;
			yield return new MenuFlyoutItem { Text = f.Length == 0 ? L.T("My prefabs") : new string(' ', 3 * f.Count(c => c == System.IO.Path.DirectorySeparatorChar)) + "   " + System.IO.Path.GetFileName(f), IsEnabled = !f.Equals(item.Folder, StringComparison.OrdinalIgnoreCase), Icon = new FontIcon { Glyph = f.Length == 0 ? "" : "" } }.Clicked(() => Move(item, f));
		}
		yield return new MenuFlyoutSeparator();
		yield return new MenuFlyoutItem { Text = L.T("New folder…"), Icon = new FontIcon { Glyph = "" } }.Clicked(() => _ = NewFolderFor(item));
	}

	// PrefabLibrary.Rename takes "Folder / Name" to file a prefab in a folder (PrefabFolders.cs).
	private static void Move(Item item, string folder)
	{
		string to = folder.Length == 0 ? item.Name : string.Join(PrefabFolders.Separator, folder.Split(System.IO.Path.DirectorySeparatorChar).Append(item.Name));
		string path = PrefabLibrary.Rename(item.Path, to);
		StudioLog.Info(Part, $"prefab {item.Name} moved to {(folder.Length == 0 ? "the root" : folder)}");
		Load();
		FillNav();
		Refresh(path);
	}

	private static async Task NewFolderFor(Item item)
	{
		string? name = await Ask(L.T("New folder"), L.T("Name"), "", L.T("Move"));
		if (name is { Length: > 0 })
		{
			Move(item, System.IO.Path.Combine(_folder, name.Trim()));
		}
	}

	private static async Task Rename(Item item)
	{
		string? name = await Ask(item.Kind == "folder" ? L.T("Rename the folder") : L.T("Rename the prefab"), L.T("Name"), item.Name, L.T("Rename"));
		if (name is not { Length: > 0 } || name == item.Name)
		{
			return;
		}
		string keep;
		try
		{
			keep = item.Kind == "folder"
				? PrefabLibrary.Rename(item.Path, name)
				: PrefabLibrary.Rename(item.Path, item.Folder.Length == 0 ? name : string.Join(PrefabFolders.Separator, item.Folder.Split(System.IO.Path.DirectorySeparatorChar).Append(name)));
		}
		catch (Exception ex)
		{
			await Tell(L.T("Not renamed"), ex.Message);
			return;
		}
		StudioLog.Info(Part, $"{item.Kind} {item.Name} renamed {name}");
		if (item.Kind == "folder")
		{
			Renamed(item.Folder, System.IO.Path.GetRelativePath(Root, keep.TrimEnd(System.IO.Path.DirectorySeparatorChar)));
		}
		Load();
		FillNav();
		Refresh(keep);
	}

	private static async Task Delete(Item item)
	{
		if (item.Kind == "folder" && item.Items > 0)
		{
			await Tell(L.T("Not deleted"), L.T("This folder still holds prefabs: move or delete them first."));
			return;
		}
		if (item.Kind == "folder" && FoldersIn(item.Folder).Any())
		{
			await Tell(L.T("Not deleted"), L.T("This folder still holds other folders: delete them first."));
			return;
		}
		var dialog = new ContentDialog
		{
			XamlRoot = Page.XamlRoot,
			Title = item.Kind == "folder" ? L.T("Delete the folder?") : L.T("Delete the prefab?"),
			Content = new TextBlock
			{
				Text = item.Kind == "folder"
					? L.F("The folder {0} is deleted. It holds no prefab.", item.Name)
					: L.F("{0} is deleted from your prefabs, with its file and its picture. Copies already placed in projects stay.", item.Name),
				TextWrapping = TextWrapping.Wrap,
			},
			PrimaryButtonText = L.T("Delete"),
			CloseButtonText = L.T("Cancel"),
			DefaultButton = ContentDialogButton.Close,
		};
		if (await dialog.ShowAsync() != ContentDialogResult.Primary)
		{
			return;
		}
		try
		{
			PrefabLibrary.Delete(item.Path);
		}
		catch (Exception ex)
		{
			StudioLog.Warn(Part, $"{item.Kind} {item.Name} not deleted: {ex.Message}");
			await Tell(L.T("Not deleted"), ex.Message);
			return;
		}
		StudioLog.Info(Part, $"{item.Kind} {item.Name} deleted");
		Load();
		FillNav();
		Refresh(null);
	}

	private static void ShowFile(Item item)
	{
		string path = item.Kind == "folder" ? item.Path.TrimEnd(System.IO.Path.DirectorySeparatorChar) : item.Path;
		string explorer = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
		var psi = new ProcessStartInfo(explorer) { UseShellExecute = false };
		psi.ArgumentList.Add("/select," + path);
		Process.Start(psi);
	}

	// The prefab file's "tags" array, the only thing written here; the rest of the file stays as Studio wrote it.
	private static void SetTags(Item item, string[] tags)
	{
		JsonNode node = JsonNode.Parse(File.ReadAllText(item.Path)) ?? throw new InvalidDataException("empty prefab file");
		node["tags"] = new JsonArray(tags.Select(t => (JsonNode?)JsonValue.Create(t)).ToArray());
		string tmp = item.Path + ".tmp";
		File.WriteAllText(tmp, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
		File.Move(tmp, item.Path, overwrite: true);
		item.Tags = tags;
		StudioLog.Info(Part, $"prefab {item.Name} tags: {string.Join(" ", tags.Select(t => "#" + t))}");
		FillTags();
		Select(item);
	}

	private static async Task<string?> Ask(string title, string header, string text, string primary)
	{
		var box = new TextBox { Header = header, Text = text, SelectionStart = 0, SelectionLength = text.Length, MinWidth = 320 };
		var dialog = new ContentDialog { XamlRoot = Page.XamlRoot, Title = title, Content = box, PrimaryButtonText = primary, CloseButtonText = L.T("Cancel"), DefaultButton = ContentDialogButton.Primary };
		return await dialog.ShowAsync() == ContentDialogResult.Primary ? box.Text.Trim() : null;
	}

	private static async Task Tell(string title, string text)
	{
		await new ContentDialog { XamlRoot = Page.XamlRoot, Title = title, Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, CloseButtonText = L.T("OK") }.ShowAsync();
	}

	// ---- Dragging a prefab card into the 3D view --------------------------------------------------------------------------

	private static void HookDrop()
	{
		if (_dropHooked || _studio!.Window.Viewport is not UIElement viewport)
		{
			return;
		}
		_dropHooked = true;
		viewport.AllowDrop = true;
		viewport.DragOver += (_, e) => Guard("prefab drag over", () =>
		{
			if (_dragged != null)
			{
				e.AcceptedOperation = DataPackageOperation.Copy;
				e.DragUIOverride.Caption = L.F("Place {0} here", _dragged.Name);
				e.DragUIOverride.IsGlyphVisible = false;
			}
		});
		viewport.Drop += (_, e) => Guard("prefab drop", () =>
		{
			if (_dragged is not { } item)
			{
				return;
			}
			_dragged = null;
			DropAt(item, e.GetPosition(viewport));
		});
	}

	// Places a prefab where the 3D view shows the point (in the view's own coordinates), as a drop does.
	private static void DropAt(Item item, Windows.Foundation.Point at)
	{
		{
			ViewportController? controller = _studio!.Window._viewport;
			if (controller == null)
			{
				StudioLog.Warn(Part, $"prefab {item.Name} not dropped: the 3D view is not ready");
				return;
			}
			StudioSession session = controller.Session!;
			System.Numerics.Vector3 point = session.PlacementPoint(controller.ToPixels(at), controller.ViewportPixels);
			PrefabCard card = Card(item);
			PrefabGroup.Arm(card);
			StudioSession.Prefab prefab = PrefabLibrary.Load(item.Path);
			PlacementTransform transform = PlacementTransform.Identity with { Position = point };
			// PlacePrefab returns null when the document refuses the batch (its reason in session.Error), an empty list when
			// the prefab holds nothing.
			if (session.PlacePrefab(prefab, transform, true) is not { Count: > 0 } placed)
			{
				string why = session.Error is { Length: > 0 } error ? error : "the prefab holds no object";
				StudioLog.Warn(Part, $"prefab {item.Name} not dropped: {why}");
				return;
			}
			Used(item);
			StudioLog.Info(Part, $"prefab {item.Name} dropped in the world: {placed.Count} object(s)");
			(_studio.Window.ViewportFocus as Control)?.Focus(FocusState.Programmatic);
		}
	}

	// The drop's own code on card <index>, at the 3D view's centre, without moving the user's mouse.
	internal static void CheckDrop(int index)
	{
		if (index < 0 || index >= Cards.Items.Count || Cards.Items[index] is not Item item || _studio!.Window.Viewport is not FrameworkElement viewport)
		{
			StudioLog.Warn(Part, "check drop: no card " + index + " or no 3D view");
			return;
		}
		DropAt(item, new Windows.Foundation.Point(viewport.ActualWidth / 2, viewport.ActualHeight / 2));
	}

	// ---- Check steps (LibraryDock's NCWE_DOCK_STEPS) -----------------------------------------------------------------

	internal static void CheckOpen(string folder)
	{
		if (folder is "all" or "recent" or "")
		{
			OpenView(folder.Length == 0 ? "all" : folder);
		}
		else
		{
			Open(folder);
		}
	}

	internal static void CheckTab(string tab) => SetTab(tab);

	internal static void CheckSelect(int index)
	{
		if (index >= 0 && index < Cards.Items.Count)
		{
			Cards.SelectedIndex = index;
		}
	}

	internal static void CheckSearch(string text) => Search.Text = text;

	internal static void CheckTag(string tag)
	{
		ChosenTags.Add(tag);
		Refresh(_selected?.Path);
	}

	// The folder's row of the tree takes the focus, then its key handler gets F2, as from the keyboard.
	internal static void CheckNavKey(string folder)
	{
		Open(folder);
		(Nav.ContainerFromIndex(Nav.SelectedIndex) as Control)?.Focus(FocusState.Keyboard);
		StudioLog.Info(Part, $"check navkey: F2 handled {NavKey(VirtualKey.F2)}");
	}

	internal static void CheckDelete(string folder) => _ = Delete(FolderItem(folder));

	// A check-only source tab, to see AddSource's shell before a real source uses it.
	internal static void CheckSource(string name)
	{
		string id = "check-" + name;
		AddSource(id, "\uE7B8", name, "Check source " + name, () => new Grid
		{
			Children = { new TextBlock { Text = "Source page " + name + ", built for this LibraryWindow", HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, FontSize = 16 } },
		}, "Check hint of source " + name);
		ShowSource(id);
		RenderMenu.Later(() => StudioLog.Info(Part, $"check source: {id} shown {SourceShown(id)}, status line \"{(_lib?.StatusText)?.Text}\""), TimeSpan.FromMilliseconds(400));
	}

	// Studio's selection menu as the 3D view's right-click builds it (render/ViewportMenus), with this part's entry, at
	// the 3D view's centre: what a right-click on the selection shows.
	internal static void CheckSelectionMenu()
	{
		MainWindow window = (_studio ?? LibraryDock.Studio)!.Window;
		if (ViewportMenus.Selection(window) is not { } picked)
		{
			StudioLog.Warn(Part, "check selmenu: nothing selected");
			return;
		}
		StudioSession session = picked.Session;
		if (picked.Row == null || picked.Ids.Count == 0)
		{
			StudioLog.Warn(Part, "check selmenu: nothing selected");
			return;
		}
		MenuFlyout flyout = window.ObjectMenu(session, picked.Row, picked.Ids);
		bool hooked = flyout.Items.OfType<MenuFlyoutItem>().Any(i => i.Text == L.T("Save as prefab…"));
		StudioLog.Info(Part, $"check selmenu: Save as prefab… already in Studio's ObjectMenu {hooked}");
		if (!hooked)
		{
			SelectionMenu(flyout, session);
		}
		if (window.ViewportArea is FrameworkElement area)
		{
			flyout.ShowAt(area, new FlyoutShowOptions { Position = new Windows.Foundation.Point(area.ActualWidth / 2, area.ActualHeight / 2) });
		}
	}

	// A real drag, as a hand makes it: the cursor presses on the card, moves in steps to the 3D view's centre and
	// releases there. Only while this Studio holds the foreground, so no other window gets the press.
	internal static void CheckDrag(int index)
	{
		IntPtr window = GetForegroundWindow();
		GetWindowThreadProcessId(window, out uint pid);
		if (pid != (uint)Environment.ProcessId)
		{
			StudioLog.Warn(Part, $"check drag: another process ({pid}) holds the foreground, no drag");
			return;
		}
		if (Cards.ContainerFromIndex(index) is not FrameworkElement card || _studio!.Window.Viewport is not FrameworkElement viewport)
		{
			StudioLog.Warn(Part, "check drag: no card " + index + " or no 3D view");
			return;
		}
		(int X, int Y) Screen(FrameworkElement e)
		{
			Windows.Foundation.Point at = e.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(e.ActualWidth / 2, e.ActualHeight / 2));
			double scale = e.XamlRoot.RasterizationScale;
			var origin = new NativePoint();
			ClientToScreen(window, ref origin);
			return (origin.X + (int)(at.X * scale), origin.Y + (int)(at.Y * scale));
		}
		(int x0, int y0) = Screen(card);
		(int x1, int y1) = Screen(viewport);
		StudioLog.Info(Part, $"check drag: card {index} at {x0},{y0} to the 3D view at {x1},{y1}");
		SetCursorPos(x0, y0);
		mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero);
		for (int i = 1; i <= 12; i++)
		{
			int step = i;
			RenderMenu.Later(() => SetCursorPos(x0 + (x1 - x0) * step / 12, y0 + (y1 - y0) * step / 12), TimeSpan.FromMilliseconds(60 * step));
		}
		RenderMenu.Later(() =>
		{
			mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero);
			StudioLog.Info(Part, "check drag: released over the 3D view");
		}, TimeSpan.FromMilliseconds(60 * 12 + 300));
	}

	// Check step dragtab:<card>:<tab>: a real drag from a card of Studio's Assets page onto a tab, held there a second, then
	// on into that tab's page and released at its centre. The log says whether the tab opened and the drag reached its page.
	// Check step dropprobe:<tab>: for a drag made by hand, the log says when a drag reaches that tab's page and where it is
	// dropped there. The page keeps accepting drops for the rest of the run.
	internal static void CheckDropProbe(string tab)
	{
		FrameworkElement? page = tab == "prefabs" ? Page : SourcePages.GetValueOrDefault(tab);
		if (page == null)
		{
			StudioLog.Warn(Part, "check dropprobe: no page for the " + tab + " tab");
			return;
		}
		bool over = false;
		page.AllowDrop = true;
		page.DragOver += (_, e) =>
		{
			e.AcceptedOperation = DataPackageOperation.Copy;
			if (!over)
			{
				over = true;
				int dragged = LibraryWindow.Dragged.Count;
				StudioLog.Info(Part, $"check dropprobe: a drag reached the {tab} page, Studio drags {dragged} card(s)");
			}
		};
		page.DragLeave += (_, _) => over = false;
		page.Drop += (_, e) =>
		{
			over = false;
			Windows.Foundation.Point at = e.GetPosition(page);
			StudioLog.Info(Part, $"check dropprobe: dropped on the {tab} page at {at.X:0},{at.Y:0}");
		};
		StudioLog.Info(Part, "check dropprobe: listening on the " + tab + " page");
	}

	internal static void CheckDragTab(int index, string tab, bool fronted = false)
	{
		IntPtr window = GetForegroundWindow();
		GetWindowThreadProcessId(window, out uint pid);
		if (pid != (uint)Environment.ProcessId && !fronted)
		{
			// A test Studio started in the background may not take the foreground: an Alt tap lifts Windows' foreground
			// lock for the next SetForegroundWindow, as a key a hand presses would.
			keybd_event(0x12, 0, 0, UIntPtr.Zero);
			keybd_event(0x12, 0, 2, UIntPtr.Zero);
			bool ok = SetForegroundWindow(Process.GetCurrentProcess().MainWindowHandle);
			StudioLog.Info(Part, $"check dragtab: process {pid} held the foreground, taken back: {ok}");
			RenderMenu.Later(() => CheckDragTab(index, tab, true), TimeSpan.FromMilliseconds(400));
			return;
		}
		if (pid != (uint)Environment.ProcessId)
		{
			StudioLog.Warn(Part, $"check dragtab: another process ({pid}) holds the foreground, no drag");
			return;
		}
		FrameworkElement? page = tab == "prefabs" ? Page : SourcePages.GetValueOrDefault(tab);
		if (_lib!.Cards.ContainerFromIndex(index) is not FrameworkElement card || !TabButtons.TryGetValue(tab, out Button? button) || page == null)
		{
			StudioLog.Warn(Part, $"check dragtab: no Assets card {index}, no tab {tab} or no page for it");
			return;
		}
		(int X, int Y) Screen(FrameworkElement e)
		{
			Windows.Foundation.Point at = e.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(e.ActualWidth / 2, e.ActualHeight / 2));
			double scale = e.XamlRoot.RasterizationScale;
			var origin = new NativePoint();
			ClientToScreen(window, ref origin);
			return (origin.X + (int)(at.X * scale), origin.Y + (int)(at.Y * scale));
		}
		bool reached = false;
		bool allowed = page.AllowDrop;
		DragEventHandler probe = (_, e) =>
		{
			if (!reached)
			{
				reached = true;
				StudioLog.Info(Part, "check dragtab: the drag reached the " + tab + " page");
			}
		};
		page.AllowDrop = true;
		page.DragOver += probe;
		(int x0, int y0) = Screen(card);
		(int x1, int y1) = Screen(button);
		StudioLog.Info(Part, $"check dragtab: Assets card {index} at {x0},{y0} to the {tab} tab at {x1},{y1}");
		SetCursorPos(x0, y0);
		mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero);
		// The card is grabbed on the spot first: a few small moves while pressed start the drag, as a hand does.
		for (int i = 1; i <= 4; i++)
		{
			int step = i;
			RenderMenu.Later(() => SetCursorPos(x0 + 4 * step, y0 + 2 * step), TimeSpan.FromMilliseconds(60 * step));
		}
		RenderMenu.Later(() =>
		{
			int grabbed = LibraryWindow.Dragged.Count;
			StudioLog.Info(Part, $"check dragtab: card grabbed, Studio drags {grabbed} card(s)");
		}, TimeSpan.FromMilliseconds(300));
		for (int i = 1; i <= 12; i++)
		{
			int step = i;
			RenderMenu.Later(() => SetCursorPos(x0 + 16 + (x1 - x0 - 16) * step / 12, y0 + 8 + (y1 - y0 - 8) * step / 12), TimeSpan.FromMilliseconds(300 + 60 * step));
		}
		// Held on the tab for a second, with a one-pixel wobble as a hand makes, then on into the page.
		for (int i = 0; i < 5; i++)
		{
			int dx = i % 2;
			RenderMenu.Later(() => SetCursorPos(x1 + dx, y1), TimeSpan.FromMilliseconds(1020 + 200 * i));
		}
		RenderMenu.Later(() =>
		{
			int dragged = LibraryWindow.Dragged.Count;
			StudioLog.Info(Part, $"check dragtab: after the hold the open tab is {_tab}, Studio drags {dragged} card(s)");
			(int x2, int y2) = Screen(page);
			for (int i = 1; i <= 8; i++)
			{
				int step = i;
				RenderMenu.Later(() => SetCursorPos(x1 + (x2 - x1) * step / 8, y1 + (y2 - y1) * step / 8), TimeSpan.FromMilliseconds(60 * step));
			}
			RenderMenu.Later(() =>
			{
				mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero);
				page.DragOver -= probe;
				page.AllowDrop = allowed;
				StudioLog.Info(Part, $"check dragtab: released over the {tab} page, drag reached it: {reached}");
			}, TimeSpan.FromMilliseconds(60 * 8 + 400));
		}, TimeSpan.FromMilliseconds(2100));
	}

	[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
	private struct NativePoint
	{
		public int X;
		public int Y;
	}

	[System.Runtime.InteropServices.DllImport("user32.dll")]
	private static extern IntPtr GetForegroundWindow();

	[System.Runtime.InteropServices.DllImport("user32.dll")]
	private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);

	[System.Runtime.InteropServices.DllImport("user32.dll")]
	private static extern bool ClientToScreen(IntPtr window, ref NativePoint point);

	[System.Runtime.InteropServices.DllImport("user32.dll")]
	private static extern bool SetForegroundWindow(IntPtr window);

	[System.Runtime.InteropServices.DllImport("user32.dll")]
	private static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);

	[System.Runtime.InteropServices.DllImport("user32.dll")]
	private static extern bool SetCursorPos(int x, int y);

	[System.Runtime.InteropServices.DllImport("user32.dll")]
	private static extern void mouse_event(uint flags, int dx, int dy, int data, UIntPtr extra);

	internal static void CheckCloseDialog()
	{
		foreach (Popup popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(Page.XamlRoot))
		{
			if (popup.Child is ContentDialog dialog)
			{
				dialog.Hide();
			}
		}
	}

	// ---- Small helpers ------------------------------------------------------------------------------------------------------

	private static ToggleButton SizeToggle(string glyph, string tip)
	{
		var b = new ToggleButton { Content = new FontIcon { Glyph = glyph, FontSize = 13 }, Width = 32, Height = 28, Padding = new Thickness(0), CornerRadius = new CornerRadius(0) };
		Tip(b, tip);
		return b;
	}

	private static Button IconText(string glyph, string text, string tip)
	{
		var b = new Button { Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { new FontIcon { Glyph = glyph, FontSize = 14 }, new TextBlock { Text = text } } }, CornerRadius = new CornerRadius(0), Padding = new Thickness(10, 0, 10, 0) };
		Tip(b, tip);
		return b;
	}

	private static MenuFlyoutItem MenuItem(string glyph, string text, System.Action act) => new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } }.Clicked(act);

	private static MenuFlyoutItem Clicked(this MenuFlyoutItem item, System.Action act)
	{
		item.Click += (_, _) => Guard(item.Text, act);
		return item;
	}

	private static void Tip(FrameworkElement e, string tip)
	{
		ToolTipService.SetToolTip(e, tip);
		AutomationName(e, tip);
	}

	private static void AutomationName(FrameworkElement e, string name) => Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(e, name);

	private static Brush Brush(string key) => (Brush)Application.Current.Resources[key];

	private static void Guard(string what, System.Action action)
	{
		try
		{
			action();
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, what + " failed", ex is TargetInvocationException { InnerException: { } inner } ? inner : ex);
		}
	}
}
