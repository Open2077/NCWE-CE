// SPDX-License-Identifier: GPL-3.0-only
// The Library's Collections tab, the user's own filing over the game's assets, the
// user's prefabs and the decals, in one place, in the spirit of Eagle.
// A collection item is a reference, never a copy: { kind, key }, the key being the archive path of a game asset or
// decal, a prefab's path under My prefabs, or "own:<id>" for the user's own decal. Folders form a tree; one item may sit
// in any number of folders, or in none (unfiled). Deleting a folder never deletes an item, a prefab or a game file.
// The folders show only in this tab. A card from any tab is filed by dropping it on the tab's name (unfiled, at the
// root), or by holding it there until the tab opens, then dropping it on a folder of the tree.
// Kept in studio-collections.json in Studio's state folder (StudioState: %LOCALAPPDATA%\NCWE, or the copy's
// --state-dir), written through a temporary file.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using NCWE.Core;
using NCWE.Render;

namespace NCWE.Studio;

// What a drag started in the Library carries, whatever tab it started in: Studio's asset cards, My prefabs, the decals,
// the Collections tab itself. Set when the drag starts, cleared when it ends.
internal static class LibraryDrag
{
	internal sealed record Ref(string Kind, string Key, string Name, string Appearance = "");

	internal static IReadOnlyList<Ref> Current { get; private set; } = Array.Empty<Ref>();

	internal static void Begin(IReadOnlyList<Ref> refs) => Current = refs;

	internal static void Begin(string kind, string key, string name) => Current = new[] { new Ref(kind, key, name) };

	internal static void End() => Current = Array.Empty<Ref>();

	// The dragged card's own picture would cover half the screen: every Library drop target shows a small caption instead.
	internal static void Small(DragEventArgs e, string? caption = null)
	{
		if (Current.Count == 0)
		{
			return;
		}
		e.DragUIOverride.IsContentVisible = false;
		if (caption != null)
		{
			e.DragUIOverride.Caption = caption;
		}
		else if (string.IsNullOrEmpty(e.DragUIOverride.Caption))
		{
			e.DragUIOverride.Caption = Current.Count == 1 ? Current[0].Name : L.F("{0} items", Current.Count);
		}
	}
}

internal static class LibraryCollections
{
	private const string Part = "library-collections";

	private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

	internal const string TabId = "collections";

	// ---- The store ----------------------------------------------------------------------------------------------------------

	internal sealed class Folder
	{
		public string Id { get; set; } = "";

		public string Name { get; set; } = "";

		public string Parent { get; set; } = "";

		// A colour tag, #RRGGBB, as the Outliner's folders have; null for none.
		public string? Color { get; set; }
	}

	internal sealed class Entry
	{
		public string Kind { get; set; } = "";

		public string Key { get; set; } = "";

		public string Appearance { get; set; } = "";

		public List<string> Folders { get; set; } = new();

		public DateTimeOffset Added { get; set; }

		// The user's own words on the item; a prefab file's own tags are read from the file beside them.
		public List<string> Tags { get; set; } = new();
	}

	internal sealed class Store
	{
		public int Version { get; set; } = 1;

		public List<Folder> Folders { get; set; } = new();

		public List<Entry> Items { get; set; } = new();

		public List<string> Recent { get; set; } = new();
	}

	private static string StorePath => StudioState.Setting("studio-collections.json");

	private static Store? _store;

	internal static Store Data => _store ??= Load();

	private static Store Load()
	{
		try
		{
			if (File.Exists(StorePath))
			{
				Store s = JsonSerializer.Deserialize<Store>(File.ReadAllText(StorePath)) ?? new Store();
				StudioLog.Info(Part, $"collections read: {s.Folders.Count} folders, {s.Items.Count} items");
				return s;
			}
		}
		catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
		{
			StudioLog.Warn(Part, "collections not read, an empty set is used and the file is left as it is: " + ex.Message);
			_readOnly = true;
		}
		return new Store();
	}

	// A file that could not be read is never overwritten: the user's filing stays on disk for a fix by hand.
	private static bool _readOnly;

	private static void Save()
	{
		if (_readOnly)
		{
			StudioLog.Warn(Part, "collections not saved: the file on disk could not be read, it is kept as it is");
			return;
		}
		try
		{
			Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
			string tmp = StorePath + ".tmp";
			File.WriteAllText(tmp, JsonSerializer.Serialize(Data, new JsonSerializerOptions { WriteIndented = true }));
			File.Move(tmp, StorePath, overwrite: true);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			StudioLog.Warn(Part, "collections not saved: " + ex.Message);
		}
	}

	private static Entry? Find(string kind, string key) =>
		Data.Items.FirstOrDefault(i => i.Kind == kind && string.Equals(i.Key, key, StringComparison.OrdinalIgnoreCase));

	// Files refs into a folder, or unfiled at the root when folder is "". An item already kept only gains the folder.
	internal static int FileInto(IReadOnlyList<LibraryDrag.Ref> refs, string folder)
	{
		int added = 0;
		foreach (LibraryDrag.Ref r in refs)
		{
			Entry? e = Find(r.Kind, r.Key);
			if (e == null)
			{
				e = new Entry { Kind = r.Kind, Key = r.Key, Appearance = r.Appearance, Added = DateTimeOffset.Now };
				Data.Items.Add(e);
				added++;
			}
			if (folder.Length > 0 && !e.Folders.Contains(folder))
			{
				e.Folders.Add(folder);
				added++;
			}
		}
		Save();
		return added;
	}

	private static Folder NewFolder(string name, string parent)
	{
		var f = new Folder { Id = Guid.NewGuid().ToString("N"), Name = name, Parent = parent };
		Data.Folders.Add(f);
		Save();
		return f;
	}

	// The folder and its subfolders go; their items stay, in their other folders or unfiled.
	private static void DeleteFolder(string id)
	{
		var gone = new HashSet<string> { id };
		for (bool more = true; more;)
		{
			more = false;
			foreach (Folder f in Data.Folders.Where(f => gone.Contains(f.Parent) && !gone.Contains(f.Id)).ToList())
			{
				gone.Add(f.Id);
				more = true;
			}
		}
		Data.Folders.RemoveAll(f => gone.Contains(f.Id));
		foreach (Entry e in Data.Items)
		{
			e.Folders.RemoveAll(gone.Contains);
		}
		Save();
	}

	private static Brush FolderBrush(string id) =>
		Data.Folders.FirstOrDefault(f => f.Id == id)?.Color is { } hex && Hex(hex) is { } colour ? new SolidColorBrush(colour) : new SolidColorBrush(FolderColour);

	private static Windows.UI.Color? Hex(string hex)
	{
		if (hex.Length != 7 || hex[0] != '#' || !uint.TryParse(hex.AsSpan(1), System.Globalization.NumberStyles.HexNumber, null, out uint rgb))
		{
			return null;
		}
		return Windows.UI.Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
	}

	private static string FolderName(string id) => id.Length == 0 ? L.T("Collections") : Data.Folders.FirstOrDefault(f => f.Id == id)?.Name ?? "?";

	// ---- Studio's side: the asset catalogue, its thumbnails, placing an asset ------------------------------------------------

	private static StudioBridge? _studio;

	private static LibraryWindow? _lib;

	private static Dictionary<string, LibraryItem>? _assets;

	private static int _assetCount = -1;

	// Studio's own LibraryItem for an archive path, from the catalogue its Library window loaded.
	private static LibraryItem? Asset(string key)
	{
		if (_lib?._all is not { } all)
		{
			return null;
		}
		if (_assets == null || all.Count != _assetCount)
		{
			_assets = new Dictionary<string, LibraryItem>(all.Count, StringComparer.OrdinalIgnoreCase);
			foreach (LibraryItem item in all)
			{
				_assets[item.Key] = item;
			}
			_assetCount = all.Count;
		}
		return _assets.GetValueOrDefault(key);
	}

	// Studio's thumbnail queue for a Library item.
	private static void ThumbnailCall(string method, object item)
	{
		if (_lib?._thumbnails is not { } service || item is not LibraryItem asset)
		{
			return;
		}
		if (method == "Request")
		{
			service.Request(asset);
		}
		else
		{
			service.Forget(asset);
		}
	}

	private static void PlaceAsset(object item, string appearance)
	{
		if (_lib?._main is not { } main || item is not LibraryItem asset)
		{
			StudioLog.Warn(Part, "asset not placed: no Library window or not a Library item");
			return;
		}
		string? placed = main.PlaceFromLibrary(asset.Resource, asset.IsEntity, appearance, true, null);
		Status(placed ?? L.T("Nothing was placed"));
		StudioLog.Info(Part, $"asset {asset.Name} placed in front of the camera: {placed ?? "nothing"}");
	}

	// Studio's 3D view places what LibraryWindow.Dragged holds when a drag is dropped on it.
	private static void StudioDrag(IReadOnlyList<object> items)
	{
		if (_lib == null)
		{
			return;
		}
		LibraryWindow.BeginDrag(items.Cast<LibraryItem>().ToList());
	}

	private static void Status(string text)
	{
		if (_lib?.StatusText is TextBlock status)
		{
			status.Text = text;
		}
	}

	private static async Task<string?> AskName(string title, string initial, string action)
	{
		if (_lib == null)
		{
			StudioLog.Warn(Part, "Studio's name dialog not shown: no Library window");
			return null;
		}
		string? name = await _lib.AskName(title, initial, action);
		return string.IsNullOrWhiteSpace(name) ? null : name.Trim();
	}

	// ---- Attaching ----------------------------------------------------------------------------------------------------------

	private static readonly List<Page> Pages = new();

	private static bool _sourceAdded, _mainHooked, _prefabsHooked;

	// Every prefab file is kept in the collections: a new one arrives in the collection folder of its disk folder, made
	// the first time (one folder per level, found by name under its parent), or unfiled when it sits at the root.
	private static void SyncPrefabs()
	{
		int added = 0;
		foreach ((string key, string disk) in LibraryPrefabs.PrefabKeys())
		{
			if (Find("prefab", key) != null)
			{
				continue;
			}
			var e = new Entry { Kind = "prefab", Key = key, Added = DateTimeOffset.Now };
			string parent = "";
			foreach (string name in disk.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
			{
				parent = (Data.Folders.FirstOrDefault(f => f.Parent == parent && string.Equals(f.Name, name, StringComparison.CurrentCultureIgnoreCase))
					?? AddFolder(name, parent)).Id;
			}
			if (parent.Length > 0)
			{
				e.Folders.Add(parent);
			}
			Data.Items.Add(e);
			added++;
		}
		if (added > 0)
		{
			Save();
			StudioLog.Info(Part, $"{added} prefab(s) of My prefabs kept in the collections");
			foreach (Page p in Pages)
			{
				p.Refresh();
			}
		}
	}

	private static Folder AddFolder(string name, string parent)
	{
		var f = new Folder { Id = Guid.NewGuid().ToString("N"), Name = name, Parent = parent };
		Data.Folders.Add(f);
		return f;
	}

	internal static void Attach(StudioBridge studio, LibraryWindow lib)
	{
		try
		{
			_studio = studio;
			_lib = lib;
			_assets = null;
			// Studio's asset cards: what their drag carries, for the tab and the folders.
			if (lib.Cards is GridView cards)
			{
				cards.DragItemsStarting += (_, e) => Guard("asset drag", () =>
				{
					LibraryDrag.Begin(e.Items.OfType<LibraryItem>().Select(i => new LibraryDrag.Ref("asset", i.Key, i.Name ?? "", lib.AppearanceFor(i))).ToList());
				});
				cards.DragItemsCompleted += (_, _) => LibraryDrag.End();
				var wired = new HashSet<SelectorItem>();
				cards.ContainerContentChanging += (_, e) =>
				{
					if (!e.InRecycleQueue && wired.Add(e.ItemContainer))
					{
						e.ItemContainer.RightTapped += (_, r) =>
						{
							try
							{
								AssetCardMenu(lib, cards, r);
							}
							catch (Exception ex)
							{
								// Not handled: the right-click goes on to Studio's own menu.
								StudioLog.Error(Part, "the asset card menu failed: Studio's own opens", ex);
							}
						};
					}
				};
			}
			// Every drop target of the Library and of the 3D view shows the small caption, not the card's picture.
			if (lib.Content is UIElement libRoot)
			{
				libRoot.AddHandler(UIElement.DragOverEvent, new DragEventHandler((_, e) => LibraryDrag.Small(e)), true);
			}
			if (!_mainHooked && (studio.Window as Window)?.Content is UIElement mainRoot)
			{
				_mainHooked = true;
				mainRoot.AddHandler(UIElement.DragOverEvent, new DragEventHandler((_, e) => LibraryDrag.Small(e)), true);
			}
			if (!_sourceAdded)
			{
				_sourceAdded = true;
				LibraryPrefabs.AddSource(TabId, "", L.T("Collections"), L.T("Your collections: game assets, prefabs and decals filed in your own folders"), () =>
				{
					var page = new Page();
					Pages.Add(page);
					page.Root.Unloaded += (_, _) => Pages.Remove(page);
					return page.Root;
				}, L.T("Drop a card on the Collections tab to keep it unfiled · hold it there to open the tab, then drop it on a folder · double-click or Enter: place in front"));
				LibraryPrefabs.TabDrops[TabId] = () => Guard("tab drop", () => FileDragged(""));
				LibraryPrefabs.TabChanged += tab => Guard("tab changed", () =>
				{
					if (tab == TabId)
					{
						foreach (Page p in Pages)
						{
							p.Refresh();
						}
					}
				});
			}
			if (!_prefabsHooked)
			{
				_prefabsHooked = true;
				LibraryPrefabs.PrefabsChanged += () => Guard("prefabs sync", SyncPrefabs);
			}
			SyncPrefabs();
			LibraryPrefabs.HideTab("prefabs");
			StudioLog.Info(Part, $"collections attached: {Data.Folders.Count} folders, {Data.Items.Count} items in {StorePath}");
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "collections not attached: the Library has no Collections tab", ex);
		}
	}

	// The current drag into a folder ("" unfiled), from a drop on a tree row or on the tab.
	private static void FileDragged(string folder)
	{
		IReadOnlyList<LibraryDrag.Ref> refs = LibraryDrag.Current;
		if (refs.Count == 0)
		{
			return;
		}
		int changed = FileInto(refs, folder);
		string what = refs.Count == 1 ? refs[0].Name : L.F("{0} items", refs.Count);
		Status(changed == 0 ? L.F("{0} was already in {1}", what, FolderName(folder)) : L.F("{0} filed in {1}", what, FolderName(folder)));
		StudioLog.Info(Part, $"{refs.Count} item(s) filed in {(folder.Length == 0 ? "the root" : FolderName(folder))}, {changed} change(s)");
		foreach (Page p in Pages)
		{
			p.Refresh();
		}
	}

	internal static void Guard(string what, Action action)
	{
		try
		{
			action();
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, what + " failed", ex);
		}
	}

	private static Brush Brush(string key) => Application.Current.Resources.TryGetValue(key, out object? b) && b is Brush brush ? brush : new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));

	// A folder's path in the tree: its ancestors, then its name.
	internal static string Crumb(string id)
	{
		var names = new List<string>();
		for (Folder? f = Data.Folders.FirstOrDefault(x => x.Id == id); f != null; f = Data.Folders.FirstOrDefault(x => x.Id == f.Parent))
		{
			names.Insert(0, f.Name);
			if (names.Count > 16)
			{
				break;
			}
		}
		return string.Join(" ▸ ", names);
	}

	private sealed record Choice(string Id, string Text, string Glyph, string Count);

	// Opens under anchor: type to narrow the folders, Enter files into the first one shown, a click into the one clicked.
	// The recent folders come first while nothing is typed; a name that matches no folder offers to create it.
	internal static void ShowFileFlyout(IReadOnlyList<LibraryDrag.Ref> refs, FrameworkElement anchor)
	{
		if (refs.Count == 0)
		{
			return;
		}
		var search = new TextBox { PlaceholderText = L.T("Search a folder…"), Margin = new Thickness(0, 0, 0, 6) };
		var list = new ListView { SelectionMode = ListViewSelectionMode.Single, MaxHeight = 320, IsItemClickEnabled = true };
		list.ItemTemplate = (DataTemplate)XamlReader.Load(
			"<DataTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\">" +
			"<Grid Height=\"30\" ColumnSpacing=\"8\"><Grid.ColumnDefinitions><ColumnDefinition Width=\"18\"/><ColumnDefinition Width=\"*\"/><ColumnDefinition Width=\"Auto\"/></Grid.ColumnDefinitions>" +
			"<FontIcon FontSize=\"14\"/><TextBlock Grid.Column=\"1\" VerticalAlignment=\"Center\" TextTrimming=\"CharacterEllipsis\"/><TextBlock Grid.Column=\"2\" FontSize=\"11\" VerticalAlignment=\"Center\"/></Grid></DataTemplate>");
		list.ContainerContentChanging += (_, e) => Guard("file row", () =>
		{
			if (e.InRecycleQueue || e.ItemContainer.ContentTemplateRoot is not Grid row || e.Item is not Choice c)
			{
				return;
			}
			var glyph = (FontIcon)row.Children[0];
			glyph.Glyph = c.Glyph;
			glyph.Foreground = c.Id.Length > 0 && !c.Id.StartsWith("new:", StringComparison.Ordinal) ? FolderBrush(c.Id) : Brush("TextSecondaryBrush");
			((TextBlock)row.Children[1]).Text = c.Text;
			((TextBlock)row.Children[2]).Text = c.Count;
			((TextBlock)row.Children[2]).Foreground = Brush("TextTertiaryBrush");
		});
		var panel = new StackPanel { Width = 320 };
		panel.Children.Add(new TextBlock { Text = refs.Count == 1 ? L.F("File {0} in…", refs[0].Name) : L.F("File {0} items in…", refs.Count), FontSize = 12, Foreground = Brush("TextSecondaryBrush"), Margin = new Thickness(2, 0, 2, 6), TextTrimming = TextTrimming.CharacterEllipsis });
		panel.Children.Add(search);
		panel.Children.Add(list);
		var flyout = new Flyout { Content = panel, Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
		void Fill()
		{
			string[] terms = search.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
			var folders = Data.Folders
				.Select(f => (f, crumb: Crumb(f.Id)))
				.Where(x => terms.All(t => x.crumb.Contains(t, StringComparison.CurrentCultureIgnoreCase)))
				.OrderBy(x => terms.Length == 0 && Data.Recent.IndexOf(x.f.Id) is int r and >= 0 ? r : int.MaxValue)
				.ThenBy(x => x.crumb, StringComparer.CurrentCultureIgnoreCase)
				.Select(x => new Choice(x.f.Id, x.crumb, "\uE8B7", Data.Items.Count(i => i.Folders.Contains(x.f.Id)).ToString("N0", L.Culture)))
				.ToList();
			var choices = new List<Choice>();
			if (terms.Length == 0)
			{
				choices.Add(new Choice("", L.T("Keep it unfiled"), "\uE8F1", ""));
			}
			choices.AddRange(folders);
			string typed = search.Text.Trim();
			if (typed.Length > 0 && Data.Folders.All(f => !string.Equals(f.Name, typed, StringComparison.CurrentCultureIgnoreCase)))
			{
				choices.Add(new Choice("new:" + typed, L.F("New folder “{0}”", typed), "\uE8F4", ""));
			}
			list.ItemsSource = choices;
			list.SelectedIndex = choices.Count > 0 ? 0 : -1;
		}
		void Pick(Choice c)
		{
			string folder = c.Id;
			if (folder.StartsWith("new:", StringComparison.Ordinal))
			{
				folder = NewFolder(folder[4..], "").Id;
			}
			flyout.Hide();
			FileWith(refs, folder);
		}
		search.TextChanged += (_, _) => Guard("file search", Fill);
		search.KeyDown += (_, e) => Guard("file key", () =>
		{
			if (e.Key == VirtualKey.Enter && list.SelectedItem is Choice c)
			{
				Pick(c);
				e.Handled = true;
			}
			else if (e.Key is VirtualKey.Down or VirtualKey.Up && list.Items.Count > 0)
			{
				list.SelectedIndex = Math.Clamp(list.SelectedIndex + (e.Key == VirtualKey.Down ? 1 : -1), 0, list.Items.Count - 1);
				list.ScrollIntoView(list.SelectedItem);
				e.Handled = true;
			}
		});
		list.ItemClick += (_, e) => Guard("file pick", () =>
		{
			if (e.ClickedItem is Choice c)
			{
				Pick(c);
			}
		});
		flyout.Opened += (_, _) => search.Focus(FocusState.Programmatic);
		Fill();
		// Placed above or below the card by the room there, a flyout that shrinks while one types moves its search field:
		// the list keeps the height of its first fill.
		list.Height = Math.Clamp(list.Items.Count * 40 + 8, 48, 320);
		flyout.ShowAt(anchor);
	}

	// Files refs into a folder ("" unfiled) from a menu, keeps the folder among the recent ones, and says so.
	private static void FileWith(IReadOnlyList<LibraryDrag.Ref> refs, string folder)
	{
		if (folder.Length > 0)
		{
			Data.Recent.Remove(folder);
			Data.Recent.Insert(0, folder);
			if (Data.Recent.Count > 6)
			{
				Data.Recent.RemoveRange(6, Data.Recent.Count - 6);
			}
		}
		int changed = FileInto(refs, folder);
		string what = refs.Count == 1 ? refs[0].Name : L.F("{0} items", refs.Count);
		Status(changed == 0 ? L.F("{0} was already in {1}", what, FolderName(folder)) : L.F("{0} filed in {1}", what, FolderName(folder)));
		StudioLog.Info(Part, $"{refs.Count} item(s) filed in {(folder.Length == 0 ? "the root" : FolderName(folder))} from a menu, {changed} change(s)");
		foreach (Page p in Pages)
		{
			p.Refresh();
		}
	}

	// Studio's asset card menu is built and opened inside its own handler, where nothing can be added once it is open: the
	private static void AssetCardMenu(LibraryWindow lib, GridView cards, Microsoft.UI.Xaml.Input.RightTappedRoutedEventArgs e)
	{
		if ((e.OriginalSource as FrameworkElement)?.DataContext is not LibraryItem clicked)
		{
			return;
		}
		if (!cards.SelectedItems.Contains(clicked))
		{
			cards.SelectedItems.Clear();
			cards.SelectedItems.Add(clicked);
		}
		object? items = lib.Selection();
		List<LibraryItem> selected = (items as System.Collections.IEnumerable)?.Cast<LibraryItem>().ToList() ?? new List<LibraryItem> { clicked };
		var anchor = (FrameworkElement)e.OriginalSource;
		var menu = new MenuFlyout();
		void Add(string text, string glyph, Action action)
		{
			var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
			item.Click += (_, _) => Guard(text, action);
			menu.Items.Add(item);
		}
		Add(StudioText("Place in the world"), "\uE710", () => lib.Place(false));
		Add(StudioText("Place in front of the camera"), "\uE7B5", () => lib.Place(true));
		menu.Items.Add(new MenuFlyoutSeparator());
		var refs = selected.Select(i => new LibraryDrag.Ref("asset", i.Key, i.Name ?? "", lib.AppearanceFor(i))).ToList();
		Add(L.T("File in a collection…"), "\uE8B7", () => ShowFileFlyout(refs, anchor));
		// Studio's favourite folders, as its own menu has them.
		var store = lib._store;
		List<LibraryItem> typed = selected;
		if (store?.Folders is IEnumerable<string> folders)
		{
			var sub = new MenuFlyoutSubItem { Text = StudioText("Add to folder"), Icon = new FontIcon { Glyph = "\uE734" } };
			foreach (string folder in folders.ToList())
			{
				var item = new MenuFlyoutItem { Text = folder };
				item.Click += (_, _) => Guard("studio favourite", () => lib.SetFavorite(typed, true, folder));
				sub.Items.Add(item);
			}
			menu.Items.Add(sub);
			if (lib._scope is { Kind: "Folder", Value: string current })
			{
				Add(string.Format(StudioText("Remove from {0}"), current), "\uE74D", () =>
				{
					lib.SetFavorite(typed, false, current);
					lib.Refresh();
				});
			}
			else if (selected.Any(i => i.IsFavorite))
			{
				Add(StudioText("Remove from every folder"), "\uE74D", () => lib.SetFavorite(typed, false, null));
			}
		}
		menu.Items.Add(new MenuFlyoutSeparator());
		Add(StudioText("Show the same folder"), "\uE8B7", () => lib.OnSameFolder(lib, new RoutedEventArgs()));
		Add(StudioText("Copy path"), "\uE8C8", () => lib.OnCopyPath(lib, new RoutedEventArgs()));
		menu.ShowAt(anchor, e.GetPosition(anchor));
		e.Handled = true;
	}

	// A text in Studio's own language, by Studio's catalogue.
	private static string StudioText(string english) => Loc.T(english);

	// ---- Check steps --------------------------------------------------------------------------------------------------------

	// collnew:<name>: a folder at the root.
	internal static void CheckNewFolder(string name)
	{
		NewFolder(name, "");
		foreach (Page p in Pages)
		{
			p.Refresh();
		}
	}

	// colladd:<n>:<folder name>: Studio's first n assets, filed into that folder ("" unfiled).
	internal static void CheckAddAssets(int n, string folder)
	{
		if (_lib?._all is not { } all)
		{
			StudioLog.Warn(Part, "check colladd: Studio's catalogue is not loaded");
			return;
		}
		var refs = all.Take(n).Select(i => new LibraryDrag.Ref("asset", i.Key, i.Name ?? "")).ToList();
		FileInto(refs, Data.Folders.FirstOrDefault(f => f.Name == folder)?.Id ?? "");
		foreach (Page p in Pages)
		{
			p.Refresh();
		}
		StudioLog.Info(Part, $"check colladd: {refs.Count} assets filed into {(folder.Length == 0 ? "the root" : folder)}");
	}

	// colldecals:<n>:<folder name>: the decal page's first n decals, filed into that folder.
	internal static void CheckAddDecals(int n, string folder)
	{
		var refs = LibraryDecals.FirstKeys(n).Select(k => new LibraryDrag.Ref("decal", k.Key, k.Name)).ToList();
		FileInto(refs, Data.Folders.FirstOrDefault(f => f.Name == folder)?.Id ?? "");
		foreach (Page p in Pages)
		{
			p.Refresh();
		}
		StudioLog.Info(Part, $"check colldecals: {refs.Count} decals filed into {(folder.Length == 0 ? "the root" : folder)}");
	}

	// collcolour:<folder name>:<#RRGGBB or none>: that folder's colour tag.
	internal static void CheckColour(string name, string hex)
	{
		if (Data.Folders.FirstOrDefault(f => f.Name == name) is { } f)
		{
			f.Color = hex == "none" ? null : hex;
			Save();
			foreach (Page p in Pages)
			{
				p.Refresh();
			}
		}
	}

	// colltag:<n>:<tag>: the first n items get that tag.
	internal static void CheckTag(int n, string tag)
	{
		foreach (Entry e in Data.Items.Take(n).Where(e => !e.Tags.Contains(tag)))
		{
			e.Tags.Add(tag);
		}
		Save();
		foreach (Page p in Pages)
		{
			p.Refresh();
		}
	}

	internal static void CheckType(string text) => Pages.FirstOrDefault()?.CheckType(text);

	internal static void CheckPick(int index) => Pages.FirstOrDefault()?.CheckPick(index);

	internal static void CheckUntag(string tag) => Pages.FirstOrDefault()?.CheckUntag(tag);

	// collselect:<index>: that card of the open page selected, its details shown.
	internal static void CheckSelect(int index)
	{
		foreach (Page p in Pages)
		{
			p.Select(index);
		}
	}

	// collnode:<folder name or all or unfiled>: that row of the tree opened.
	internal static void CheckNode(string name)
	{
		string id = name is "all" or "unfiled" ? name : Data.Folders.FirstOrDefault(f => f.Name == name)?.Id ?? "all";
		foreach (Page p in Pages)
		{
			p.Open(id);
		}
	}

	// ---- The page -----------------------------------------------------------------------------------------------------------

	private sealed class Node
	{
		public required string Id; // "all", "unfiled" or a folder id

		public required string Text;

		public string Glyph = "";

		public int Depth;

		public int Count;
	}

	// One card: a collection item with what its kind tells of it.
	private sealed class Card
	{
		public required Entry Item;

		public string Name = "";

		public string Detail = "";

		public string Badge = "";

		public Windows.UI.Color BadgeColour;

		public LibraryItem? Asset;

		public string? Picture; // a prefab's or own decal's picture file

		public bool Missing;

		public Action? Unhook; // what the realised card must undo when it is recycled
	}

	private static readonly Windows.UI.Color PropColour = Windows.UI.Color.FromArgb(255, 0x2B, 0x5F, 0x9E);
	private static readonly Windows.UI.Color EntityColour = Windows.UI.Color.FromArgb(255, 0x6B, 0x4F, 0xA3);
	private static readonly Windows.UI.Color PrefabColour = Windows.UI.Color.FromArgb(255, 0x2A, 0x71, 0x50);
	private static readonly Windows.UI.Color DecalColour = Windows.UI.Color.FromArgb(255, 0x8A, 0x5A, 0x2B);
	private static readonly Windows.UI.Color FolderColour = Windows.UI.Color.FromArgb(255, 0xE8, 0xC4, 0x6A);

	private static Card Describe(Entry e)
	{
		var c = new Card { Item = e };
		switch (e.Kind)
		{
			case "asset":
				c.Asset = Asset(e.Key);
				if (c.Asset != null)
				{
					c.Name = c.Asset?.Name ?? Path.GetFileNameWithoutExtension(e.Key);
					c.Detail = c.Asset?.Detail ?? "";
					bool entity = c.Asset?.IsEntity == true;
					c.Badge = c.Asset?.KindLabel ?? "";
					c.BadgeColour = entity ? EntityColour : PropColour;
				}
				else
				{
					c.Name = Path.GetFileNameWithoutExtension(e.Key);
					c.Detail = L.T("Not in the game's catalogue");
					c.BadgeColour = PropColour;
					c.Missing = true;
				}
				break;
			case "prefab":
				c.Badge = L.T("PREFAB");
				c.BadgeColour = PrefabColour;
				if (LibraryPrefabs.PrefabInfo(e.Key) is { } p)
				{
					(c.Name, c.Detail, c.Picture) = p;
				}
				else
				{
					c.Name = Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(e.Key));
					c.Detail = L.T("Prefab not found");
					c.Missing = true;
				}
				break;
			case "decal":
				c.Badge = L.T("DECAL");
				c.BadgeColour = DecalColour;
				if (LibraryDecals.DecalInfo(e.Key) is { } d)
				{
					(c.Name, c.Detail, c.Picture) = d;
				}
				else
				{
					c.Name = e.Key;
					c.Detail = L.T("Decal not found");
					c.Missing = true;
				}
				break;
			default:
				c.Name = e.Key;
				c.Detail = e.Kind;
				c.Missing = true;
				break;
		}
		return c;
	}

	private static void Place(Card c)
	{
		switch (c.Item.Kind)
		{
			case "asset" when c.Asset != null:
				PlaceAsset(c.Asset, c.Item.Appearance);
				break;
			case "prefab":
				LibraryPrefabs.PlacePrefab(c.Item.Key);
				break;
			case "decal":
				LibraryDecals.PlaceDecal(c.Item.Key);
				break;
			default:
				Status(L.F("{0} cannot be placed: it is no longer found", c.Name));
				break;
		}
	}

	private const string NodeTemplate =
		"<DataTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\">" +
		"<Grid Height=\"30\" ColumnSpacing=\"8\" Padding=\"0,0,14,0\"><Grid.ColumnDefinitions><ColumnDefinition Width=\"18\"/><ColumnDefinition Width=\"*\"/><ColumnDefinition Width=\"Auto\"/></Grid.ColumnDefinitions>" +
		"<FontIcon FontSize=\"14\"/><TextBlock Grid.Column=\"1\" VerticalAlignment=\"Center\" TextTrimming=\"CharacterEllipsis\"/>" +
		"<TextBlock Grid.Column=\"2\" FontSize=\"11\" VerticalAlignment=\"Center\"/></Grid></DataTemplate>";

	private const string CardTemplate =
		"<DataTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\">" +
		"<Grid><Grid.RowDefinitions><RowDefinition Height=\"*\"/><RowDefinition Height=\"46\"/></Grid.RowDefinitions>" +
		"<Grid><StackPanel VerticalAlignment=\"Center\" HorizontalAlignment=\"Center\" Spacing=\"4\"><FontIcon FontSize=\"26\"/><TextBlock FontSize=\"11\" HorizontalAlignment=\"Center\"/></StackPanel>" +
		"<Image Stretch=\"UniformToFill\"/>" +
		"<Border HorizontalAlignment=\"Left\" VerticalAlignment=\"Top\" Margin=\"6\" Padding=\"5,1,5,2\"><TextBlock FontSize=\"9\" FontWeight=\"SemiBold\" CharacterSpacing=\"80\" Foreground=\"White\"/></Border></Grid>" +
		"<StackPanel Grid.Row=\"1\" Padding=\"9,6,9,6\" Spacing=\"1\"><TextBlock FontSize=\"12\" TextTrimming=\"CharacterEllipsis\"/><TextBlock FontSize=\"11\" TextTrimming=\"CharacterEllipsis\"/></StackPanel>" +
		"</Grid></DataTemplate>";

	private sealed class Page
	{
		public Grid Root { get; } = new();

		private readonly ListView _tree = new() { SelectionMode = ListViewSelectionMode.Single, Padding = new Thickness(0, 0, 0, 6), AllowDrop = true };

		private readonly List<Node> _nodes = new();

		private readonly TextBox _search = new() { PlaceholderText = L.T("Search your collections…"), Height = 30, MinWidth = 160 };

		private readonly StackPanel _kinds = new() { Orientation = Orientation.Horizontal, Spacing = 2 };

		private readonly TextBlock _title = new() { FontSize = 20, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };

		private readonly TextBlock _count = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };

		private readonly GridView _cards = new() { SelectionMode = ListViewSelectionMode.Single, Padding = new Thickness(16, 0, 8, 16), CanDragItems = true, IsItemClickEnabled = false };

		private readonly TextBlock _empty = new() { FontSize = 13, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new Thickness(24), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 420 };

		private readonly DispatcherTimer _searchDelay = new() { Interval = TimeSpan.FromMilliseconds(200) };

		// ---- The details pane: the selected card, its collections, its tags ----

		private readonly Grid _detailsPane = new() { Padding = new Thickness(16, 14, 16, 14), RowSpacing = 6 };

		private readonly Image _detailsPicture = new() { Stretch = Stretch.Uniform, Height = 150 };

		private readonly TextBlock _detailsName = new() { FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };

		private readonly TextBlock _detailsKind = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };

		private readonly WrapPanel _detailsFolders = new();

		private readonly WrapPanel _detailsTags = new();

		private readonly AutoSuggestBox _tagBox = new() { PlaceholderText = L.T("Add a tag…") };

		private readonly TextBlock _detailsHint = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };

		private Card? _shown;

		private sealed record TagChoice(string Tag, int Count, bool Create)
		{
			public override string ToString() => Create ? L.F("Create the tag “{0}”", Tag) : "#" + Tag + (Count > 0 ? "  ·  " + Count.ToString("N0", L.Culture) : "");
		}

		private void BuildDetails()
		{
			var stack = new StackPanel { Spacing = 8 };
			var pictureBox = new Grid { Background = Brush("ThumbBackgroundBrush"), Height = 150 };
			pictureBox.Children.Add(_detailsPicture);
			stack.Children.Add(pictureBox);
			_detailsName.Foreground = Brush("TextPrimaryBrush");
			_detailsKind.Foreground = Brush("TextTertiaryBrush");
			stack.Children.Add(_detailsName);
			stack.Children.Add(_detailsKind);
			stack.Children.Add(Section(L.T("COLLECTIONS")));
			stack.Children.Add(_detailsFolders);
			stack.Children.Add(Section(L.T("TAGS")));
			stack.Children.Add(_detailsTags);
			stack.Children.Add(_tagBox);
			_detailsHint.Foreground = Brush("TextTertiaryBrush");
			stack.Children.Add(_detailsHint);
			_tagBox.TextChanged += (s, e) => Guard("tag suggest", () =>
			{
				if (e.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
				{
					_tagBox.ItemsSource = TagChoices(_tagBox.Text);
				}
			});
			_tagBox.GotFocus += (_, _) => Guard("tag suggest", () =>
			{
				_tagBox.ItemsSource = TagChoices(_tagBox.Text);
				_tagBox.IsSuggestionListOpen = true;
			});
			_tagBox.QuerySubmitted += (_, e) => Guard("tag add", () => SubmitTag(e.ChosenSuggestion as TagChoice, e.QueryText));
			var scroll = new ScrollViewer { Content = stack, HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
			_detailsPane.Children.Add(scroll);
			var border = new Border { Child = _detailsPane, BorderBrush = Brush("HairlineBrush"), BorderThickness = new Thickness(1, 0, 0, 0), Background = Brush("SidebarBackgroundBrush") };
			Grid.SetColumn(border, 2);
			Root.Children.Add(border);
			_cards.SelectionChanged += (_, _) => Guard("card selected", () => ShowDetails(_cards.SelectedItem as Card));
			ShowDetails(null);
		}

		// The tag field's Enter or a click on a suggestion: the chosen tag, else the typed one, goes on the shown card.
		private void SubmitTag(TagChoice? chosen, string typed)
		{
			string? tag = chosen?.Tag ?? CleanTag(typed);
			if (tag is { Length: > 0 } && _shown is { } card)
			{
				AddTag(card, tag);
			}
			_tagBox.Text = "";
			_tagBox.ItemsSource = TagChoices("");
		}

		// Check steps: the tag field typed into, its suggestions open; one of them submitted; a tag removed.
		public void CheckType(string text)
		{
			_tagBox.Focus(FocusState.Programmatic);
			_tagBox.Text = text;
			List<TagChoice> choices = TagChoices(text);
			_tagBox.ItemsSource = choices;
			_tagBox.IsSuggestionListOpen = true;
			StudioLog.Info(Part, $"check colltype {text}: {string.Join(" | ", choices)}");
		}

		public void CheckPick(int index)
		{
			var choices = _tagBox.ItemsSource as List<TagChoice> ?? new List<TagChoice>();
			SubmitTag(index >= 0 && index < choices.Count ? choices[index] : null, _tagBox.Text);
			StudioLog.Info(Part, $"check colltagpick {index}: {(_shown == null ? "no card" : string.Join(" ", TagsOf(_shown.Item).Select(t => "#" + t)))}");
		}

		public void CheckUntag(string tag)
		{
			if (_shown is { } card)
			{
				RemoveTag(card, tag);
				StudioLog.Info(Part, $"check colluntag {tag}: {string.Join(" ", TagsOf(card.Item).Select(t => "#" + t))}");
			}
		}

		private static TextBlock Section(string text) => new() { Text = text, FontSize = 11, CharacterSpacing = 90, Foreground = Brush("TextTertiaryBrush"), Margin = new Thickness(0, 8, 0, 0) };

		// A typed tag: no leading #, spaces as _ (as a prefab file's tags), nothing when blank.
		private static string? CleanTag(string text)
		{
			string tag = text.Trim().TrimStart('#').Trim().Replace(' ', '_');
			return tag.Length == 0 ? null : tag;
		}

		// Every tag in use, the collections' own and the prefab files', with its count.
		private static Dictionary<string, int> AllTags()
		{
			var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
			foreach (Entry e in Data.Items)
			{
				foreach (string tag in TagsOf(e))
				{
					counts[tag] = counts.GetValueOrDefault(tag) + 1;
				}
			}
			return counts;
		}

		private static IEnumerable<string> TagsOf(Entry e) =>
			e.Kind == "prefab" ? e.Tags.Concat(LibraryPrefabs.PrefabTags(e.Key)).Distinct(StringComparer.OrdinalIgnoreCase) : e.Tags;

		// The tag field's suggestions: the existing tags holding the typed text, most used first, and the typed one to make.
		private List<TagChoice> TagChoices(string text)
		{
			string typed = CleanTag(text) ?? "";
			var have = _shown == null ? new HashSet<string>() : TagsOf(_shown.Item).ToHashSet(StringComparer.OrdinalIgnoreCase);
			Dictionary<string, int> all = AllTags();
			var choices = all.Where(kv => !have.Contains(kv.Key) && kv.Key.Contains(typed, StringComparison.CurrentCultureIgnoreCase))
				.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.CurrentCultureIgnoreCase)
				.Take(40).Select(kv => new TagChoice(kv.Key, kv.Value, false)).ToList();
			if (typed.Length > 0 && !all.ContainsKey(typed))
			{
				choices.Add(new TagChoice(typed, 0, true));
			}
			return choices;
		}

		private void AddTag(Card c, string tag)
		{
			if (!c.Item.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase))
			{
				c.Item.Tags.Add(tag);
				Save();
				StudioLog.Info(Part, $"tag {tag} added to {c.Item.Kind} {c.Item.Key}");
			}
			ShowDetails(c);
			FillTagChips();
		}

		private void RemoveTag(Card c, string tag)
		{
			c.Item.Tags.RemoveAll(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase));
			Save();
			ShowDetails(c);
			FillTagChips();
			if (_chosenTags.Count > 0)
			{
				Fill();
			}
		}

		private void ShowDetails(Card? c)
		{
			_shown = c;
			_detailsFolders.Children.Clear();
			_detailsTags.Children.Clear();
			_tagBox.Visibility = c == null ? Visibility.Collapsed : Visibility.Visible;
			if (c == null)
			{
				_detailsPicture.Source = null;
				_detailsName.Text = "";
				_detailsKind.Text = "";
				_detailsHint.Text = L.T("Select a card to see its collections and its tags.");
				return;
			}
			_detailsHint.Text = c.Item.Kind == "prefab" && LibraryPrefabs.PrefabTags(c.Item.Key).Length > 0 ? L.T("The prefab file's own tags are shown without ✕: they are changed in the prefab.") : "";
			_detailsName.Text = c.Name;
			_detailsKind.Text = (c.Badge.Length > 0 ? c.Badge + " · " : "") + c.Detail;
			_detailsPicture.Source = c.Asset != null ? c.Asset.Thumbnail
				: c.Picture != null ? new BitmapImage { UriSource = new Uri(c.Picture), DecodePixelWidth = 300 } : null;
			if (c.Item.Folders.Count == 0)
			{
				_detailsFolders.Children.Add(new TextBlock { Text = L.T("Unfiled"), FontSize = 12, Foreground = Brush("TextSecondaryBrush") });
			}
			foreach (string id in c.Item.Folders)
			{
				var chip = Chip(Crumb(id), "\uE8B7", FolderBrush(id), null);
				chip.Click += (_, _) => Guard("open folder", () => Open(id));
				_detailsFolders.Children.Add(chip);
			}
			var own = c.Item.Tags.ToHashSet(StringComparer.OrdinalIgnoreCase);
			foreach (string tag in TagsOf(c.Item).OrderBy(t => t, StringComparer.CurrentCultureIgnoreCase))
			{
				bool mine = own.Contains(tag);
				var chip = Chip("#" + tag, null, null, mine ? "\uE711" : null);
				if (mine)
				{
					ToolTipService.SetToolTip(chip, L.F("Remove the tag {0}", tag));
					chip.Click += (_, _) => Guard("tag remove", () => RemoveTag(c, tag));
				}
				_detailsTags.Children.Add(chip);
			}
		}

		private static Button Chip(string text, string? glyph, Brush? glyphBrush, string? trailing)
		{
			var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
			if (glyph != null)
			{
				content.Children.Add(new FontIcon { Glyph = glyph, FontSize = 12, Foreground = glyphBrush });
			}
			content.Children.Add(new TextBlock { Text = text, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
			if (trailing != null)
			{
				content.Children.Add(new FontIcon { Glyph = trailing, FontSize = 9, Foreground = Brush("TextTertiaryBrush") });
			}
			return new Button { Content = content, Height = 26, Padding = new Thickness(9, 0, 9, 0), Margin = new Thickness(0, 0, 6, 6), CornerRadius = new CornerRadius(13) };
		}

		// ---- The tag chips under the title: a chip on narrows the cards to that tag, several to all of them ----

		private readonly WrapPanel _tagChips = new() { Margin = new Thickness(18, 0, 16, 6) };

		private readonly HashSet<string> _chosenTags = new(StringComparer.OrdinalIgnoreCase);

		private void FillTagChips()
		{
			_tagChips.Children.Clear();
			Dictionary<string, int> all = AllTags();
			_chosenTags.RemoveWhere(t => !all.ContainsKey(t));
			foreach ((string tag, int count) in all.OrderByDescending(kv => _chosenTags.Contains(kv.Key)).ThenByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.CurrentCultureIgnoreCase).Take(24).Select(kv => (kv.Key, kv.Value)))
			{
				var chip = new ToggleButton { Content = "#" + tag + "  " + count.ToString("N0", L.Culture), IsChecked = _chosenTags.Contains(tag), Height = 26, FontSize = 12, Padding = new Thickness(9, 0, 9, 0), Margin = new Thickness(0, 0, 6, 6), CornerRadius = new CornerRadius(13) };
				chip.Click += (_, _) => Guard("tag filter", () =>
				{
					if (!_chosenTags.Remove(tag))
					{
						_chosenTags.Add(tag);
					}
					FillTagChips();
					Fill();
				});
				_tagChips.Children.Add(chip);
			}
			_tagChips.Visibility = _tagChips.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
		}

		private readonly HashSet<SelectorItem> _wired = new();

		private string _node = "all";

		private string _kind = "all";

		private bool _filling;

		public Page()
		{
			Build();
			Refresh();
		}

		private void Build()
		{
			Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(232) });
			Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
			Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(280) });
			Root.Background = Brush("ShellBackgroundBrush");

			var left = new Grid { Background = Brush("SidebarBackgroundBrush") };
			left.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
			left.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
			var header = new Grid { Padding = new Thickness(18, 14, 10, 4) };
			header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
			header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
			header.Children.Add(new TextBlock { Text = L.T("COLLECTIONS"), FontSize = 11, CharacterSpacing = 90, Foreground = Brush("TextTertiaryBrush"), VerticalAlignment = VerticalAlignment.Center });
			var add = new Button { Content = new FontIcon { Glyph = "", FontSize = 12 }, Width = 26, Height = 26, Padding = new Thickness(0), Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)), BorderThickness = new Thickness(0) };
			ToolTipService.SetToolTip(add, L.T("New folder"));
			add.Click += (_, _) => Guard("new folder", () => _ = Create(""));
			Grid.SetColumn(add, 1);
			header.Children.Add(add);
			left.Children.Add(header);
			if (Application.Current.Resources.TryGetValue("NavListStyle", out object? nav) && nav is Style navStyle)
			{
				_tree.Style = navStyle;
			}
			_tree.ItemTemplate = (DataTemplate)XamlReader.Load(NodeTemplate);
			_tree.ContainerContentChanging += (_, e) => Guard("tree row", () => FillNode(e));
			_tree.SelectionChanged += (_, _) => Guard("tree select", () =>
			{
				if (!_filling && _tree.SelectedItem is Node n && n.Id != _node)
				{
					Open(n.Id);
				}
			});
			Grid.SetRow(_tree, 1);
			left.Children.Add(_tree);
			Root.Children.Add(new Border { Child = left, BorderBrush = Brush("HairlineBrush"), BorderThickness = new Thickness(0, 0, 1, 0) });

			// The results: search and kinds, the title and its count, the cards.
			var results = new Grid();
			results.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
			results.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
			results.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
			results.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
			var bar = new Grid { Padding = new Thickness(16, 12, 16, 8), ColumnSpacing = 10 };
			bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
			bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
			bar.Children.Add(_search);
			Grid.SetColumn(_kinds, 1);
			bar.Children.Add(_kinds);
			foreach ((string id, string glyph, string text) in new[] { ("all", "\uE8A9", L.T("All")), ("asset", "\uE7B8", L.T("Assets")), ("prefab", "\uE81E", L.T("Prefabs")), ("decal", "\uEB9F", L.T("Decals")) })
			{
				var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { new FontIcon { Glyph = glyph, FontSize = 13 }, new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center } } };
				var b = new ToggleButton { Content = label, IsChecked = id == _kind, Height = 30, Padding = new Thickness(10, 0, 11, 0), Tag = id };
				b.Click += (_, _) => Guard("kind " + id, () =>
				{
					_kind = id;
					foreach (ToggleButton k in _kinds.Children.OfType<ToggleButton>())
					{
						k.IsChecked = (string)k.Tag == id;
					}
					Fill();
				});
				_kinds.Children.Add(b);
			}
			var save = new Button { Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { new FontIcon { Glyph = "\uE74E", FontSize = 13 }, new TextBlock { Text = L.T("Save the selection as a prefab") } } }, Height = 30, Margin = new Thickness(8, 0, 0, 0) };
			ToolTipService.SetToolTip(save, L.T("The objects selected in the world become a prefab, kept in the open folder"));
			save.Click += (_, _) => Guard("save the selection", () => _ = SaveSelection());
			_kinds.Children.Add(save);
			_searchDelay.Tick += (_, _) => Guard("search", () => { _searchDelay.Stop(); Fill(); });
			_search.TextChanged += (_, _) => { _searchDelay.Stop(); _searchDelay.Start(); };
			var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Padding = new Thickness(18, 2, 16, 10) };
			_title.Foreground = Brush("TextPrimaryBrush");
			_count.Foreground = Brush("TextTertiaryBrush");
			head.Children.Add(_title);
			head.Children.Add(_count);
			Grid.SetRow(head, 1);
			results.Children.Add(bar);
			results.Children.Add(head);

			var style = new Style(typeof(GridViewItem));
			if (Application.Current.Resources.TryGetValue("DefaultGridViewItemStyle", out object? baseStyle) && baseStyle is Style b0)
			{
				style.BasedOn = b0;
			}
			style.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(0, 0, 10, 10)));
			style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0)));
			style.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(0)));
			_cards.ItemContainerStyle = style;
			_cards.ItemTemplate = (DataTemplate)XamlReader.Load(CardTemplate);
			_cards.ContainerContentChanging += (_, e) => Guard("card", () => FillCard(e));
			_cards.DoubleTapped += (_, e) => Guard("card double-click", () =>
			{
				if ((e.OriginalSource as FrameworkElement)?.DataContext is Card c)
				{
					Place(c);
				}
			});
			_cards.KeyDown += (_, e) => Guard("card key", () =>
			{
				if (e.Key == VirtualKey.Enter && _cards.SelectedItem is Card c)
				{
					Place(c);
					e.Handled = true;
				}
				else if (e.Key == VirtualKey.Delete && _cards.SelectedItem is Card d)
				{
					Remove(d);
					e.Handled = true;
				}
			});
			_cards.RightTapped += (_, e) => Guard("card menu", () =>
			{
				if ((e.OriginalSource as FrameworkElement)?.DataContext is Card c)
				{
					_cards.SelectedItem = c;
					CardMenu(c).ShowAt(_cards, e.GetPosition(_cards));
					e.Handled = true;
				}
			});
			_cards.DragItemsStarting += (_, e) => Guard("card drag", () =>
			{
				List<Card> cards = e.Items.OfType<Card>().Where(c => !c.Missing).ToList();
				if (cards.Count == 0)
				{
					e.Cancel = true;
					return;
				}
				LibraryDrag.Begin(cards.Select(c => new LibraryDrag.Ref(c.Item.Kind, c.Item.Key, c.Name, c.Item.Appearance)).ToList());
				// Into the 3D view: each kind's own drop there places it.
				StudioDrag(cards.Where(c => c.Asset != null).Select(c => c.Asset!).ToList());
				LibraryPrefabs.DragPrefab(cards.FirstOrDefault(c => c.Item.Kind == "prefab")?.Item.Key);
				LibraryDecals.DragDecal(cards.FirstOrDefault(c => c.Item.Kind == "decal")?.Item.Key);
				e.Data.SetText(cards[0].Name);
				e.Data.RequestedOperation = DataPackageOperation.Copy;
			});
			_cards.DragItemsCompleted += (_, _) =>
			{
				LibraryDrag.End();
				LibraryPrefabs.DragPrefab(null);
				LibraryDecals.DragDecal(null);
			};
			LibraryCards.Wire(_cards, null, null, null);
			Grid.SetRow(_tagChips, 2);
			results.Children.Add(_tagChips);
			Grid.SetRow(_cards, 3);
			results.Children.Add(_cards);
			_empty.Foreground = Brush("TextSecondaryBrush");
			Grid.SetRow(_empty, 3);
			results.Children.Add(_empty);
			Grid.SetColumn(results, 1);
			Root.Children.Add(results);
			BuildDetails();
		}

		// ---- The tree ----

		public void Refresh()
		{
			FillTagChips();
			_filling = true;
			try
			{
				_nodes.Clear();
				_nodes.Add(new Node { Id = "all", Text = L.T("All"), Glyph = "", Count = Data.Items.Count });
				_nodes.Add(new Node { Id = "unfiled", Text = L.T("Unfiled"), Glyph = "", Count = Data.Items.Count(i => i.Folders.Count == 0) });
				void Add(string parent, int depth)
				{
					foreach (Folder f in Data.Folders.Where(f => f.Parent == parent).OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase))
					{
						_nodes.Add(new Node { Id = f.Id, Text = f.Name, Depth = depth, Count = Data.Items.Count(i => i.Folders.Contains(f.Id)) });
						Add(f.Id, depth + 1);
					}
				}
				Add("", 0);
				if (_nodes.All(n => n.Id != _node))
				{
					_node = "all";
				}
				_tree.ItemsSource = null;
				_tree.ItemsSource = _nodes;
				_tree.SelectedItem = _nodes.First(n => n.Id == _node);
			}
			finally
			{
				_filling = false;
			}
			Fill();
		}

		public void Select(int index)
		{
			if (index < _cards.Items.Count)
			{
				_cards.SelectedIndex = index;
			}
		}

		public void Open(string id)
		{
			_node = id;
			_filling = true;
			_tree.SelectedItem = _nodes.FirstOrDefault(n => n.Id == id);
			_filling = false;
			Fill();
		}

		private void FillNode(ContainerContentChangingEventArgs e)
		{
			if (e.InRecycleQueue || e.ItemContainer.ContentTemplateRoot is not Grid row || e.Item is not Node n)
			{
				return;
			}
			row.Margin = new Thickness(n.Depth * 16, 0, 0, 0);
			var glyph = (FontIcon)row.Children[0];
			glyph.Glyph = n.Glyph;
			glyph.Foreground = n.Id is "all" or "unfiled" ? Brush("TextSecondaryBrush") : FolderBrush(n.Id);
			((TextBlock)row.Children[1]).Text = n.Text;
			var count = (TextBlock)row.Children[2];
			count.Text = n.Count.ToString("N0", L.Culture);
			count.Foreground = Brush("TextTertiaryBrush");
			AutomationName(row, n.Text);
			// Each row container is a drop target, wired once: it files the dragged cards into its folder.
			SelectorItem container = e.ItemContainer;
			if (_wired.Add(container))
			{
				container.AllowDrop = true;
				container.DragOver += (_, d) => Guard("folder drag over", () =>
				{
					if (container.Content is Node target && LibraryDrag.Current.Count > 0)
					{
						d.AcceptedOperation = DataPackageOperation.Copy;
						LibraryDrag.Small(d, target.Id is "all" or "unfiled" ? L.T("Keep it unfiled") : L.F("File in {0}", target.Text));
						container.Background = Brush("AccentSoftBrush");
					}
				});
				container.DragLeave += (_, _) => container.ClearValue(Control.BackgroundProperty);
				container.Drop += (_, _) => Guard("folder drop", () =>
				{
					container.ClearValue(Control.BackgroundProperty);
					if (container.Content is Node target)
					{
						FileDragged(target.Id is "all" or "unfiled" ? "" : target.Id);
					}
				});
				container.RightTapped += (_, r) => Guard("folder menu", () =>
				{
					if (container.Content is Node target)
					{
						FolderMenu(target).ShowAt(container, r.GetPosition(container));
						r.Handled = true;
					}
				});
			}
		}

		private MenuFlyout FolderMenu(Node n)
		{
			var menu = new MenuFlyout();
			bool folder = n.Id is not ("all" or "unfiled");
			menu.Items.Add(Item(folder ? L.T("New subfolder…") : L.T("New folder…"), "", () => _ = Create(folder ? n.Id : "")));
			if (folder)
			{
				menu.Items.Add(Item(L.T("Rename…"), "", () => _ = Rename(n.Id)));
				var colours = new MenuFlyoutSubItem { Text = StudioText("Colour tag"), Icon = new FontIcon { Glyph = "\uE790" } };
				colours.Items.Add(Item(StudioText("None"), "\uE711", () => Colour(n.Id, null)));
				foreach ((string name, string hex) in NCWE.Core.ProjectOutliner.Palette)
				{
					var swatch = new MenuFlyoutItem { Text = StudioText(name), Icon = new FontIcon { Glyph = "\uEA3B", Foreground = Hex(hex) is { } c ? new SolidColorBrush(c) : null } };
					swatch.Click += (_, _) => Guard("folder colour", () => Colour(n.Id, hex));
					colours.Items.Add(swatch);
				}
				menu.Items.Add(colours);
				menu.Items.Add(new MenuFlyoutSeparator());
				menu.Items.Add(Item(L.T("Delete the folder (its items stay)"), "", () =>
				{
					string name = FolderName(n.Id);
					DeleteFolder(n.Id);
					Status(L.F("Folder {0} deleted: its items stay in the collections", name));
					StudioLog.Info(Part, $"folder {name} deleted");
					Refresh();
				}));
			}
			return menu;
		}

		private async Task Create(string parent)
		{
			if (await AskName(parent.Length == 0 ? L.T("New folder") : L.T("New subfolder"), "", "Create") is not { } name)
			{
				return;
			}
			Folder f = NewFolder(name, parent);
			StudioLog.Info(Part, $"folder {name} created{(parent.Length > 0 ? " in " + FolderName(parent) : "")}");
			Refresh();
			Open(f.Id);
		}

		private void Colour(string id, string? hex)
		{
			if (Data.Folders.FirstOrDefault(f => f.Id == id) is not { } f)
			{
				return;
			}
			f.Color = hex;
			Save();
			StudioLog.Info(Part, $"folder {f.Name} coloured {hex ?? "none"}");
			Refresh();
		}

		private async Task Rename(string id)
		{
			if (Data.Folders.FirstOrDefault(f => f.Id == id) is not { } f || await AskName(L.T("Rename the folder"), f.Name, "Rename") is not { } name)
			{
				return;
			}
			f.Name = name;
			Save();
			Refresh();
		}

		// ---- The cards ----

		private void Fill()
		{
			IEnumerable<Entry> items = _node switch
			{
				"all" => Data.Items,
				"unfiled" => Data.Items.Where(i => i.Folders.Count == 0),
				_ => Data.Items.Where(i => i.Folders.Contains(_node)),
			};
			if (_kind != "all")
			{
				items = items.Where(i => i.Kind == _kind);
			}
			if (_chosenTags.Count > 0)
			{
				items = items.Where(i => _chosenTags.All(t => TagsOf(i).Contains(t, StringComparer.OrdinalIgnoreCase)));
			}
			List<Card> cards = items.OrderByDescending(i => i.Added).Select(Describe).ToList();
			string[] terms = _search.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
			if (terms.Length > 0)
			{
				cards = cards.Where(c => terms.All(t => c.Name.Contains(t, StringComparison.OrdinalIgnoreCase) || c.Item.Key.Contains(t, StringComparison.OrdinalIgnoreCase)
					|| TagsOf(c.Item).Any(g => g.Contains(t.TrimStart('#'), StringComparison.OrdinalIgnoreCase)))).ToList();
			}
			_cards.ItemsSource = cards;
			_title.Text = _node switch { "all" => L.T("All"), "unfiled" => L.T("Unfiled"), _ => Crumb(_node) };
			int assets = cards.Count(c => c.Item.Kind == "asset"), prefabs = cards.Count(c => c.Item.Kind == "prefab"), decals = cards.Count(c => c.Item.Kind == "decal");
			_count.Text = cards.Count == 1 ? L.T("1 item") : L.F("{0} items · {1} assets, {2} prefabs, {3} decals", cards.Count, assets, prefabs, decals);
			_empty.Text = Data.Items.Count == 0
				? L.T("Nothing filed yet. Drag a card from Assets, My prefabs or the decals onto the Collections tab to keep it here, or hold it on the tab, then drop it on a folder.")
				: cards.Count == 0 ? L.T("Nothing here. Drop a card on this folder in the tree to file it.") : "";
			_empty.Visibility = _empty.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
		}

		private void FillCard(ContainerContentChangingEventArgs e)
		{
			if (e.ItemContainer.ContentTemplateRoot is not Grid card || e.Item is not Card c)
			{
				return;
			}
			var thumb = (Grid)card.Children[0];
			var placeholder = (StackPanel)thumb.Children[0];
			var image = (Image)thumb.Children[1];
			var badge = (Border)thumb.Children[2];
			if (e.InRecycleQueue)
			{
				c.Unhook?.Invoke();
				c.Unhook = null;
				image.Source = null;
				return;
			}
			c.Unhook?.Invoke();
			c.Unhook = null;
			card.DataContext = c;
			card.Background = Brush("CardBackgroundBrush");
			thumb.Background = Brush("ThumbBackgroundBrush");
			badge.Background = new SolidColorBrush(c.BadgeColour);
			((TextBlock)badge.Child).Text = c.Badge;
			badge.Visibility = c.Badge.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
			var glyph = (FontIcon)placeholder.Children[0];
			var hint = (TextBlock)placeholder.Children[1];
			glyph.Glyph = c.Missing ? "" : "";
			glyph.Foreground = Brush("TextTertiaryBrush");
			hint.Foreground = Brush("TextTertiaryBrush");
			hint.Text = c.Missing ? L.T("Not found") : "";
			image.Source = null;
			placeholder.Visibility = Visibility.Visible;
			var lines = (StackPanel)card.Children[1];
			((TextBlock)lines.Children[0]).Text = c.Name;
			((TextBlock)lines.Children[0]).Foreground = Brush(c.Missing ? "TextTertiaryBrush" : "TextPrimaryBrush");
			((TextBlock)lines.Children[1]).Text = c.Detail;
			((TextBlock)lines.Children[1]).Foreground = Brush("TextTertiaryBrush");
			string tags = string.Join(" ", TagsOf(c.Item).Select(g => "#" + g));
			ToolTipService.SetToolTip(card, c.Name + "\n" + c.Item.Key + (c.Item.Folders.Count > 0 ? "\n" + string.Join(", ", c.Item.Folders.Select(FolderName)) : "") + (tags.Length > 0 ? "\n" + tags : ""));
			AutomationName(card, c.Name);
			if (c.Asset is { } asset)
			{
				// Studio's own preview, drawn by its thumbnail service as for its Assets cards.
				void Show()
				{
					image.Source = (asset as LibraryItem)?.Thumbnail;
					placeholder.Visibility = image.Source == null ? Visibility.Visible : Visibility.Collapsed;
				}
				PropertyChangedEventHandler changed = (_, p) =>
				{
					if (p.PropertyName == "Thumbnail")
					{
						Guard("asset preview", Show);
					}
				};
				if (asset is INotifyPropertyChanged notify)
				{
					notify.PropertyChanged += changed;
				}
				ThumbnailCall("Request", asset);
				Show();
				c.Unhook = () =>
				{
					if (asset is INotifyPropertyChanged n)
					{
						n.PropertyChanged -= changed;
					}
					ThumbnailCall("Forget", asset);
				};
			}
			else if (c.Picture != null)
			{
				image.Source = new BitmapImage { UriSource = new Uri(c.Picture), CreateOptions = BitmapCreateOptions.IgnoreImageCache, DecodePixelWidth = 232 };
				placeholder.Visibility = Visibility.Collapsed;
			}
			else if (c.Item.Kind == "decal" && !c.Missing)
			{
				object? handle = LibraryDecals.PictureInto(c.Item.Key, image, () => placeholder.Visibility = Visibility.Collapsed);
				c.Unhook = () => LibraryDecals.Forget(handle);
			}
		}

		private MenuFlyout CardMenu(Card c)
		{
			var menu = new MenuFlyout();
			if (!c.Missing)
			{
				menu.Items.Add(Item(L.T("Place in front of the camera"), "", () => Place(c)));
			}
			menu.Items.Add(Item(L.T("File in a collection…"), "\uE8B7", () => ShowFileFlyout(new[] { new LibraryDrag.Ref(c.Item.Kind, c.Item.Key, c.Name, c.Item.Appearance) }, _cards.ContainerFromItem(c) as FrameworkElement ?? _cards)));
			menu.Items.Add(new MenuFlyoutSeparator());
			if (_node is not ("all" or "unfiled"))
			{
				menu.Items.Add(Item(L.F("Remove from {0}", FolderName(_node)), "", () =>
				{
					c.Item.Folders.Remove(_node);
					Save();
					Refresh();
				}));
			}
			if (c.Item.Kind == "prefab" && !c.Missing)
			{
				menu.Items.Add(new MenuFlyoutSeparator());
				menu.Items.Add(Item(L.T("Rename the prefab…"), "\uE8AC", () => _ = RenamePrefab(c)));
				menu.Items.Add(Item(L.T("Show in Explorer"), "\uEC50", () => LibraryPrefabs.ShowPrefabFile(c.Item.Key)));
				menu.Items.Add(Item(L.T("Delete the prefab file…"), "\uE74D", () => _ = DeletePrefab(c)));
			}
			else
			{
				menu.Items.Add(Item(L.T("Remove from the collections"), "\uE74D", () => Remove(c)));
			}
			return menu;
		}

		private async Task RenamePrefab(Card c)
		{
			if (await LibraryPrefabs.RenamePrefab(c.Item.Key) is { } key)
			{
				// The file's new key, for this item and for any other entry the reload made of it.
				Data.Items.RemoveAll(i => i != c.Item && i.Kind == "prefab" && string.Equals(i.Key, key, StringComparison.OrdinalIgnoreCase));
				c.Item.Key = key;
				Save();
				Refresh();
			}
		}

		private async Task DeletePrefab(Card c)
		{
			if (await LibraryPrefabs.DeletePrefab(c.Item.Key))
			{
				Data.Items.Remove(c.Item);
				Save();
				Status(L.F("{0} deleted, with its file", c.Name));
				Refresh();
			}
		}

		// Saves the selection in the world as a prefab (Studio's own dialog), filed in the open folder.
		private async Task SaveSelection()
		{
			var before = LibraryPrefabs.PrefabKeys().Select(p => p.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
			string folder = _node is "all" or "unfiled" ? "" : _node;
			await LibraryPrefabs.SaveSelectionAsPrefab();
			SyncPrefabs();
			foreach ((string key, _) in LibraryPrefabs.PrefabKeys().Where(p => !before.Contains(p.Key)))
			{
				if (folder.Length > 0 && Find("prefab", key) is { } e && !e.Folders.Contains(folder))
				{
					e.Folders.Add(folder);
				}
			}
			Save();
			Refresh();
		}

		private void Remove(Card c)
		{
			Data.Items.Remove(c.Item);
			Save();
			Status(L.F("{0} removed from the collections: the game file or the prefab stays", c.Name));
			StudioLog.Info(Part, $"{c.Item.Kind} {c.Item.Key} removed from the collections");
			Refresh();
		}

		private static MenuFlyoutItem Item(string text, string glyph, Action action)
		{
			var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
			item.Click += (_, _) => Guard(text, action);
			return item;
		}

		private static void AutomationName(UIElement e, string name) => Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(e, name);
	}
}

// A panel that lays its children in rows, as many per row as fit (tag and folder chips).
internal sealed class WrapPanel : Panel
{
	protected override Windows.Foundation.Size MeasureOverride(Windows.Foundation.Size available)
	{
		double x = 0, y = 0, row = 0, width = 0;
		foreach (UIElement child in Children)
		{
			child.Measure(new Windows.Foundation.Size(available.Width, double.PositiveInfinity));
			Windows.Foundation.Size s = child.DesiredSize;
			if (x > 0 && x + s.Width > available.Width)
			{
				y += row;
				x = row = 0;
			}
			x += s.Width;
			row = Math.Max(row, s.Height);
			width = Math.Max(width, x);
		}
		return new Windows.Foundation.Size(double.IsInfinity(available.Width) ? width : available.Width, y + row);
	}

	protected override Windows.Foundation.Size ArrangeOverride(Windows.Foundation.Size final)
	{
		double x = 0, y = 0, row = 0;
		foreach (UIElement child in Children)
		{
			Windows.Foundation.Size s = child.DesiredSize;
			if (x > 0 && x + s.Width > final.Width)
			{
				y += row;
				x = row = 0;
			}
			child.Arrange(new Windows.Foundation.Rect(x, y, s.Width, s.Height));
			x += s.Width;
			row = Math.Max(row, s.Height);
		}
		return final;
	}
}
