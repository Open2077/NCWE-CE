// SPDX-License-Identifier: GPL-3.0-only
// The Library's Materials tab. Browse the materials without
// typing: Recent, Favourites, This mesh, This project, Your bank, and the game's material files (.mi, .mt, .remt) by
// folder. The results are sphere cards (the card size of the other tabs, LibraryCards), filtered by the search field.
// A card is dragged onto a slot row of the Inspector or onto a mesh in the 3D view by Studio's own material drag
// (MainWindow.DragMaterialFrom), so it is tried on while it hovers and put on in one undo step. A click shows it in
// the details column (the shared preview view and its details), a double-click opens the preview window, Enter puts
// it on the slot open in the Inspector. Under 240 px of height the details fold into a one-line strip.
// The page is built once per LibraryWindow (LibraryPrefabs.AddSource): the docked and the floating Library each have
// one. Recent and favourites are kept in studio-materials-library.json in the state folder.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using NCWE.Core;
using NCWE.Formats;
using Windows.System;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

internal static partial class MaterialSheet
{
	internal static MaterialStudio? Studio => _m;

	// What the Materials tab puts a material on: the selected meshes and the slot open in the sheet.
	internal static (string[] Ids, string? Slot, bool Editable, MeshReference? Mesh, string Reason) Target => (_ids, _openSlot, _editable, _mesh, _reason);

	// The project's (1), the bank's (2) and the selected mesh's (3) materials, as Studio's picker lists them.
	internal static List<PickerChoice> LibraryChoices(StudioSession s, int filter)
	{
		if (filter == 3 && _mesh == null)
		{
			return new List<PickerChoice>();
		}
		MeshReference mesh = _mesh ?? new MeshReference(0, "");
		return Sections(s, mesh, filter == 3 ? _m!.MaterialInfos : Array.Empty<MeshMaterialInfo>(), "", filter).SelectMany(x => x.Items).Where(c => !c.IsRestore).ToList();
	}

	internal static MaterialPreviewMesh? MeshRequestFor(string slot)
	{
		if (_ids.Length == 0 || _mesh == null || _m == null)
		{
			return null;
		}
		IReadOnlyList<MeshMaterialInfo> infos = _m.MaterialInfos;
		int index = infos.ToList().FindIndex(i => i.Slot == slot);
		return index < 0 ? null : PreviewMeshes.Request(_ids[0], index, _mesh, infos[index].Material?.Key);
	}

	internal static PickerChoice? GameChoice(StudioSession s, string path) => GameChoices(s, path).FirstOrDefault(c => string.Equals(c.GamePath, path, StringComparison.OrdinalIgnoreCase));
}

internal static class MaterialLibrary
{
	private const string Part = "materials";

	internal sealed class Store
	{
		public List<string> Recent { get; set; } = new();

		public List<string> Favorites { get; set; } = new();
	}

	private static readonly string StorePath = StudioState.Setting("studio-materials-library.json");

	private static Store? _store;

	private static MaterialStudio? _m;

	// The game's material files, read once off the UI thread (every archive entry is looked at).
	private static Task<List<string>>? _gameFiles;

	private static readonly List<MaterialBrowser> Pages = new();

	internal static Store Data => _store ??= Load();

	// The first open page, for the check steps.
	internal static MaterialBrowser? FirstPage => Pages.FirstOrDefault();

	public static void Attach(MaterialStudio m)
	{
		_m = m;
		PreviewMeshes.Attach(() => m.Session is { } s ? MaterialStudio.Index(s) : null);
		LibraryPrefabs.AddSource("materials", "", L.T("Materials"), L.T("Materials: browse them, preview them, drag one onto a slot or a mesh"), () =>
		{
			var page = new MaterialBrowser(m);
			Pages.Add(page);
			page.Root.Unloaded += (_, _) => Pages.Remove(page);
			return page.Root;
		}, L.T("Drag a card onto a slot or a mesh · Enter: put it on the open slot · Space or double-click: preview · F: frame the preview"));
	}

	public static void InspectorChanged()
	{
		foreach (MaterialBrowser page in Pages.ToList())
		{
			MaterialDetails.Guard("inspector changed", page.InspectorChanged);
		}
	}

	public static Task<List<string>> GameFiles(StudioSession s)
	{
		if (_gameFiles == null || _gameFiles.IsFaulted)
		{
			GameArchiveIndex? index = MaterialStudio.Index(s);
			_gameFiles = index == null
				? Task.FromResult(new List<string>())
				: Task.Run(() =>
				{
					var files = index.MaterialFiles("", int.MaxValue).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
					StudioLog.Info(Part, $"materials tab: {files.Count} game material files");
					return files;
				});
		}
		return _gameFiles;
	}

	public static bool IsFavorite(string key) => Data.Favorites.Contains(key);

	public static void SetFavorite(string key, bool on)
	{
		Data.Favorites.Remove(key);
		if (on)
		{
			Data.Favorites.Insert(0, key);
		}
		Save();
		foreach (MaterialBrowser page in Pages)
		{
			page.FavoritesChanged();
		}
	}

	public static void Used(string key)
	{
		Data.Recent.Remove(key);
		Data.Recent.Insert(0, key);
		if (Data.Recent.Count > 40)
		{
			Data.Recent.RemoveRange(40, Data.Recent.Count - 40);
		}
		Save();
	}

	private static Store Load()
	{
		try
		{
			if (File.Exists(StorePath))
			{
				return JsonSerializer.Deserialize<Store>(File.ReadAllText(StorePath)) ?? new Store();
			}
		}
		catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
		{
			StudioLog.Warn(Part, "materials tab: recent and favourites not read: " + ex.Message);
		}
		return new Store();
	}

	private static void Save()
	{
		try
		{
			Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
			string tmp = StorePath + ".tmp";
			File.WriteAllText(tmp, JsonSerializer.Serialize(_store));
			File.Move(tmp, StorePath, overwrite: true);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			StudioLog.Warn(Part, "materials tab: recent and favourites not saved: " + ex.Message);
		}
	}
}

// One material of the results.
internal sealed class MaterialItem
{
	public required string Key;

	public required string Name;

	public required string Detail;

	public required string Glyph;

	public required Func<PickerChoice?> Choice;

	public string? Path;

	private PickerChoice? _choice;

	private SurfaceMaterial? _surface;

	private bool _read;

	public PickerChoice? Resolved => _choice ??= Choice();

	public SurfaceMaterial? Surface
	{
		get
		{
			if (!_read)
			{
				_read = true;
				try
				{
					_surface = Resolved?.Surface();
				}
				catch (Exception ex)
				{
					StudioLog.Warn("materials", $"materials tab: {Name} not read: {ex.Message}");
				}
			}
			return _surface;
		}
	}
}

// One row of the tree.
internal sealed class MaterialNode
{
	public required string Id;

	public required string Text;

	public string Glyph = "";

	public int Depth;

	public string Count = "";

	// A game folder: its path, its children computed when it opens.
	public string? Folder;

	public bool Expandable, Expanded;
}

internal sealed class MaterialBrowser
{
	private const string Part = "materials";

	private readonly MaterialStudio _m;

	private readonly ListView _tree = new() { SelectionMode = ListViewSelectionMode.Single, Padding = new Thickness(0, 6, 0, 6) };

	private readonly List<MaterialNode> _nodes = new();

	private readonly TextBox _search = new() { PlaceholderText = L.T("Filter the materials…"), Height = 30, MinWidth = 160 };

	private readonly TextBlock _crumb = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };

	private readonly TextBlock _count = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };

	private readonly GridView _cards = new() { SelectionMode = ListViewSelectionMode.Single, Padding = new Thickness(12, 0, 4, 12), IsItemClickEnabled = false, CanDragItems = false };

	private readonly ListView _list = new() { SelectionMode = ListViewSelectionMode.Single, Visibility = Visibility.Collapsed, Padding = new Thickness(6, 0, 6, 8) };

	private readonly StackPanel _sizes = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

	private readonly ToggleButton _cardsMode = new() { Content = new FontIcon { Glyph = "", FontSize = 13 }, Width = 30, Height = 30, Padding = new Thickness(0), IsChecked = true };

	private readonly ToggleButton _listMode = new() { Content = new FontIcon { Glyph = "", FontSize = 13 }, Width = 30, Height = 30, Padding = new Thickness(0) };

	private readonly TextBlock _empty = new() { FontSize = 13, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new Thickness(24), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };

	private readonly Grid _detailsColumn = new();

	private readonly MaterialStage _stage;

	private readonly ScrollViewer _details = new() { HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

	private readonly Grid _strip = new() { Height = 40, ColumnSpacing = 8, Padding = new Thickness(12, 0, 12, 0), Visibility = Visibility.Collapsed };

	private readonly TextBlock _stripName = new() { FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };

	private readonly Button _stripApply = new() { Height = 32 };

	private readonly ColumnDefinition _detailsWidth = new() { Width = new GridLength(320) };

	private readonly ColumnDefinition _treeWidth = new() { Width = new GridLength(220) };

	private readonly object _owner = new();

	private readonly DispatcherTimer _searchDelay = new() { Interval = TimeSpan.FromMilliseconds(200) };

	private List<MaterialItem> _all = new();

	private MaterialItem? _selected;

	private string _node = "";

	private int _fill;

	public Grid Root { get; } = new();

	public MaterialBrowser(MaterialStudio m)
	{
		_m = m;
		_stage = new MaterialStage(m);
		Build();
		BuildTree();
		// The selected mesh's own materials when a mesh is selected, else the game.
		Select(MaterialSheet.Target.Mesh != null ? "mesh" : "game");
		Strip();
	}

	private StudioSession? Session => _m.Session;

	// ---- Layout -------------------------------------------------------------------------------------

	private void Build()
	{
		Root.ColumnDefinitions.Add(_treeWidth);
		Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		Root.ColumnDefinitions.Add(_detailsWidth);

		// The tree, in the Library's navigation look.
		var treeBorder = new Border { Child = _tree, BorderBrush = MaterialDetails.Brush("HairlineBrush"), BorderThickness = new Thickness(0, 0, 1, 0) };
		if (Application.Current.Resources.TryGetValue("NavListStyle", out object? nav) && nav is Style navStyle)
		{
			_tree.Style = navStyle;
		}
		_tree.ItemTemplate = (DataTemplate)XamlReader.Load(NodeTemplate);
		_tree.ContainerContentChanging += (_, e) => MaterialDetails.Guard("tree row", () => FillNode(e));
		_tree.SelectionChanged += (_, _) => MaterialDetails.Guard("tree select", () =>
		{
			if (_tree.SelectedItem is MaterialNode n && n.Id != _node)
			{
				Select(n.Id);
			}
		});
		_tree.KeyDown += (_, e) => MaterialDetails.Guard("tree key", () =>
		{
			if (_tree.SelectedItem is MaterialNode n && n.Expandable && (e.Key == VirtualKey.Right && !n.Expanded || e.Key == VirtualKey.Left && n.Expanded))
			{
				Toggle(n);
				e.Handled = true;
			}
		});
		Root.Children.Add(treeBorder);

		// The results: search, crumb and count, cards or list.
		var results = new Grid();
		results.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		results.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		results.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
		results.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		var bar = new Grid { Padding = new Thickness(12, 8, 8, 6), ColumnSpacing = 6 };
		bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		bar.Children.Add(_search);
		Grid.SetColumn(_sizes, 1);
		bar.Children.Add(_sizes);
		// The game holds 11 000 material files: the filter runs 200 ms after the last key, not on every key.
		_searchDelay.Tick += (_, _) => MaterialDetails.Guard("search", () => { _searchDelay.Stop(); Filter(); });
		_search.TextChanged += (_, _) => { _searchDelay.Stop(); _searchDelay.Start(); };
		ToolTipService.SetToolTip(_cardsMode, L.T("Cards"));
		ToolTipService.SetToolTip(_listMode, L.T("List"));
		_cardsMode.Click += (_, _) => MaterialDetails.Guard("cards", () => Mode(cards: true));
		_listMode.Click += (_, _) => MaterialDetails.Guard("list", () => Mode(cards: false));
		var crumbRow = new Grid { Padding = new Thickness(12, 0, 8, 6), ColumnSpacing = 8 };
		crumbRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		crumbRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		crumbRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		crumbRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		_crumb.Foreground = MaterialDetails.Brush("TextSecondaryBrush");
		_count.Foreground = MaterialDetails.Brush("TextSecondaryBrush");
		crumbRow.Children.Add(_crumb);
		Grid.SetColumn(_count, 1);
		crumbRow.Children.Add(_count);
		Grid.SetColumn(_cardsMode, 2);
		crumbRow.Children.Add(_cardsMode);
		Grid.SetColumn(_listMode, 3);
		crumbRow.Children.Add(_listMode);
		Grid.SetRow(crumbRow, 1);
		results.Children.Add(bar);
		results.Children.Add(crumbRow);

		var style = new Style(typeof(GridViewItem));
		if (Application.Current.Resources.TryGetValue("DefaultGridViewItemStyle", out object? baseStyle) && baseStyle is Style b)
		{
			style.BasedOn = b;
		}
		style.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(0, 0, 10, 10)));
		style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0)));
		style.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(0)));
		_cards.ItemContainerStyle = style;
		_cards.ItemTemplate = (DataTemplate)XamlReader.Load(CardTemplate);
		_cards.ItemsPanel = (ItemsPanelTemplate)XamlReader.Load("<ItemsPanelTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\"><ItemsWrapGrid Orientation=\"Horizontal\" ItemWidth=\"150\" ItemHeight=\"164\"/></ItemsPanelTemplate>");
		_cards.ContainerContentChanging += (_, e) => MaterialDetails.Guard("card", () => FillCard(e));
		_cards.SelectionChanged += (_, _) => MaterialDetails.Guard("card select", () => Choose(_cards.SelectedItem as MaterialItem));
		_cards.DoubleTapped += (_, _) => MaterialDetails.Guard("card double-click", OpenWindow);
		_cards.KeyDown += (_, e) => MaterialDetails.Guard("card key", () => Key(e));
		LibraryCards.Wire(_cards, _sizes, null, null);
		_list.ItemTemplate = (DataTemplate)XamlReader.Load(ListTemplate);
		_list.ContainerContentChanging += (_, e) => MaterialDetails.Guard("list row", () => FillRow(e));
		_list.SelectionChanged += (_, _) => MaterialDetails.Guard("list select", () => Choose(_list.SelectedItem as MaterialItem));
		_list.DoubleTapped += (_, _) => MaterialDetails.Guard("list double-click", OpenWindow);
		_list.KeyDown += (_, e) => MaterialDetails.Guard("list key", () => Key(e));
		Grid.SetRow(_cards, 2);
		Grid.SetRow(_list, 2);
		Grid.SetRow(_empty, 2);
		_empty.Foreground = MaterialDetails.Brush("TextSecondaryBrush");
		results.Children.Add(_cards);
		results.Children.Add(_list);
		results.Children.Add(_empty);

		// The strip of a short Library: name, preview, put on.
		_strip.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		_strip.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		_strip.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		_strip.BorderBrush = MaterialDetails.Brush("HairlineBrush");
		_strip.BorderThickness = new Thickness(0, 1, 0, 0);
		_strip.Children.Add(_stripName);
		var stripPreview = new Button { Content = new FontIcon { Glyph = "", FontSize = 13 }, Height = 28 };
		ToolTipService.SetToolTip(stripPreview, L.T("Preview (double-click)"));
		stripPreview.Click += (_, _) => MaterialDetails.Guard("strip preview", OpenWindow);
		Grid.SetColumn(stripPreview, 1);
		_strip.Children.Add(stripPreview);
		if (Application.Current.Resources.TryGetValue("AccentButtonStyle", out object? accent) && accent is Style accentStyle)
		{
			_stripApply.Style = accentStyle;
		}
		_stripApply.Click += (_, _) => MaterialDetails.Guard("strip put on", Apply);
		Grid.SetColumn(_stripApply, 2);
		_strip.Children.Add(_stripApply);
		Grid.SetRow(_strip, 3);
		results.Children.Add(_strip);
		Grid.SetColumn(results, 1);
		Root.Children.Add(results);

		// The details column: the shared view, then the details.
		_detailsColumn.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		_detailsColumn.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
		_detailsColumn.BorderBrush = MaterialDetails.Brush("HairlineBrush");
		_detailsColumn.BorderThickness = new Thickness(1, 0, 0, 0);
		_detailsColumn.Children.Add(_stage.Root);
		Grid.SetRow(_details, 1);
		_detailsColumn.Children.Add(_details);
		Grid.SetColumn(_detailsColumn, 2);
		Root.Children.Add(_detailsColumn);
		_stage.Changed += () => MaterialDetails.Guard("details", Details);

		Root.SizeChanged += (_, e) => MaterialDetails.Guard("materials tab size", () => Layout(e.NewSize));
	}

	// Tall: the view over the details. Low (the docked Library's usual height): the view alone, square, and the strip
	// under the results carries the name and the put-on. Narrow or very low: no view, the strip alone.
	private void Layout(Windows.Foundation.Size size)
	{
		bool view = size.Width >= 760 && size.Height >= 160;
		bool low = size.Height < 360;
		_treeWidth.Width = new GridLength(size.Width < 1000 ? 190 : 230);
		double column = !view ? 0 : low ? Math.Clamp(size.Height, 180, 340) : (size.Width < 1200 ? 260 : 340);
		_detailsWidth.Width = new GridLength(column);
		_detailsColumn.Visibility = view ? Visibility.Visible : Visibility.Collapsed;
		_details.Visibility = view && !low ? Visibility.Visible : Visibility.Collapsed;
		_strip.Visibility = view && !low ? Visibility.Collapsed : Visibility.Visible;
		_stage.Root.Height = !view ? 0 : low ? size.Height : Math.Min(column - 1, size.Height * 0.55);
	}

	private void Mode(bool cards)
	{
		_cardsMode.IsChecked = cards;
		_listMode.IsChecked = !cards;
		_cards.Visibility = cards ? Visibility.Visible : Visibility.Collapsed;
		_list.Visibility = cards ? Visibility.Collapsed : Visibility.Visible;
		_sizes.Visibility = cards ? Visibility.Visible : Visibility.Collapsed;
	}

	// ---- The tree -----------------------------------------------------------------------------------

	private const string NodeTemplate =
		"<DataTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\">" +
		"<Grid Height=\"30\" ColumnSpacing=\"8\" Padding=\"0,0,14,0\"><Grid.ColumnDefinitions><ColumnDefinition Width=\"Auto\"/><ColumnDefinition Width=\"18\"/><ColumnDefinition Width=\"*\"/><ColumnDefinition Width=\"Auto\"/></Grid.ColumnDefinitions>" +
		"<FontIcon FontSize=\"8\" Width=\"14\"/><FontIcon Grid.Column=\"1\" FontSize=\"14\"/><TextBlock Grid.Column=\"2\" VerticalAlignment=\"Center\" TextTrimming=\"CharacterEllipsis\"/>" +
		"<TextBlock Grid.Column=\"3\" FontSize=\"11\" VerticalAlignment=\"Center\"/></Grid></DataTemplate>";

	private void BuildTree()
	{
		_nodes.Clear();
		_nodes.Add(new MaterialNode { Id = "recent", Text = L.T("Recent"), Glyph = "" });
		_nodes.Add(new MaterialNode { Id = "favorites", Text = L.T("Favourites"), Glyph = "" });
		_nodes.Add(new MaterialNode { Id = "mesh", Text = L.T("This mesh"), Glyph = Glyphs.Mesh });
		_nodes.Add(new MaterialNode { Id = "project", Text = L.T("This project"), Glyph = Glyphs.Project });
		_nodes.Add(new MaterialNode { Id = "bank", Text = L.T("Your bank"), Glyph = Glyphs.Bank });
		_nodes.Add(new MaterialNode { Id = "game", Text = L.T("The game"), Glyph = Glyphs.Game, Folder = "", Expandable = true });
		Counts();
		ShowNodes();
	}

	private void ShowNodes()
	{
		string? keep = (_tree.SelectedItem as MaterialNode)?.Id ?? _node;
		_tree.ItemsSource = null;
		_tree.ItemsSource = _nodes.ToList();
		_tree.SelectedItem = _nodes.FirstOrDefault(n => n.Id == keep);
	}

	private void FillNode(ContainerContentChangingEventArgs e)
	{
		if (e.InRecycleQueue || e.ItemContainer.ContentTemplateRoot is not Grid row || e.Item is not MaterialNode n)
		{
			return;
		}
		row.Margin = new Thickness(n.Depth * 14, 0, 0, 0);
		var chevron = (FontIcon)row.Children[0];
		chevron.Glyph = n.Expandable ? (n.Expanded ? "" : "") : "";
		chevron.Foreground = MaterialDetails.Brush("TextTertiaryBrush");
		chevron.Tapped -= ChevronTapped;
		chevron.Tapped += ChevronTapped;
		chevron.Tag = n;
		var glyph = (FontIcon)row.Children[1];
		glyph.Glyph = n.Glyph;
		glyph.Foreground = MaterialDetails.Brush("TextSecondaryBrush");
		((TextBlock)row.Children[2]).Text = n.Text;
		var count = (TextBlock)row.Children[3];
		count.Text = n.Count;
		count.Foreground = MaterialDetails.Brush("TextSecondaryBrush");
		ToolTipService.SetToolTip(row, n.Folder is { Length: > 0 } f ? f : n.Text);
	}

	private void ChevronTapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
	{
		if (((FrameworkElement)sender).Tag is MaterialNode n)
		{
			MaterialDetails.Guard("tree chevron", () => Toggle(n));
			e.Handled = true;
		}
	}

	// A game folder opens on its sub-folders, which are read from the game's material files.
	private async void Toggle(MaterialNode n)
	{
		try
		{
			if (Session is not { } s)
			{
				return;
			}
			int at = _nodes.IndexOf(n);
			if (n.Expanded)
			{
				int end = at + 1;
				while (end < _nodes.Count && _nodes[end].Depth > n.Depth)
				{
					end++;
				}
				_nodes.RemoveRange(at + 1, end - at - 1);
				n.Expanded = false;
			}
			else
			{
				List<string> files = await MaterialLibrary.GameFiles(s);
				string prefix = n.Folder!.Length == 0 ? "" : n.Folder + "\\";
				var children = files.Where(p => p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
					.Select(p => p.Substring(prefix.Length))
					.Where(rest => rest.Contains('\\'))
					.GroupBy(rest => rest[..rest.IndexOf('\\')], StringComparer.OrdinalIgnoreCase)
					.Select(g => new MaterialNode
					{
						Id = "game:" + prefix + g.Key,
						Text = g.Key,
						Folder = prefix + g.Key,
						Depth = n.Depth + 1,
						Count = g.Count().ToString("N0", L.Culture),
						Expandable = g.Any(r => r.IndexOf('\\', g.Key.Length + 1) >= 0),
					})
					.OrderBy(c => c.Text, StringComparer.OrdinalIgnoreCase)
					.ToList();
				_nodes.InsertRange(at + 1, children);
				n.Expanded = true;
			}
			ShowNodes();
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "materials tab: a folder of the game did not open", ex);
		}
	}

	private async void Counts()
	{
		try
		{
			if (Session is not { } s)
			{
				return;
			}
			Set("recent", MaterialLibrary.Data.Recent.Count);
			Set("favorites", MaterialLibrary.Data.Favorites.Count);
			Set("mesh", MaterialSheet.LibraryChoices(s, 3).Count);
			Set("project", MaterialSheet.LibraryChoices(s, 1).Count);
			Set("bank", MaterialSheet.LibraryChoices(s, 2).Count);
			List<string> files = await MaterialLibrary.GameFiles(s);
			Set("game", files.Count);
			ShowNodes();
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "materials tab: counts not read", ex);
		}

		void Set(string id, int count)
		{
			if (_nodes.FirstOrDefault(n => n.Id == id) is { } n)
			{
				n.Count = count.ToString("N0", L.Culture);
			}
		}
	}

	public void InspectorChanged()
	{
		if (Session is not { } s)
		{
			return;
		}
		if (_nodes.FirstOrDefault(n => n.Id == "mesh") is { } mesh)
		{
			mesh.Count = MaterialSheet.LibraryChoices(s, 3).Count.ToString("N0", L.Culture);
		}
		ShowNodes();
		if (_node is "mesh" or "project" or "bank")
		{
			Select(_node);
		}
		Strip();
		Details();
	}

	public void FavoritesChanged()
	{
		if (_nodes.FirstOrDefault(n => n.Id == "favorites") is { } fav)
		{
			fav.Count = MaterialLibrary.Data.Favorites.Count.ToString("N0", L.Culture);
		}
		ShowNodes();
		if (_node == "favorites")
		{
			Select("favorites");
		}
	}

	// ---- Results ------------------------------------------------------------------------------------

	private async void Select(string id)
	{
		int fill = ++_fill;
		try
		{
			_node = id;
			if (Session is not { } s)
			{
				Show(new List<MaterialItem>(), L.T("Open a world: the materials come from the game and the project."));
				return;
			}
			MaterialNode? node = _nodes.FirstOrDefault(n => n.Id == id);
			_crumb.Text = node?.Folder is { Length: > 0 } folder ? L.T("The game") + " › " + folder.Replace("\\", " › ") : node?.Text ?? "";
			List<MaterialItem> items;
			string empty;
			switch (id)
			{
				case "recent":
					items = await FromKeys(s, MaterialLibrary.Data.Recent);
					empty = L.T("The materials you put on from here show up here.");
					break;
				case "favorites":
					items = await FromKeys(s, MaterialLibrary.Data.Favorites);
					empty = L.T("Nothing here yet: “Add to favourites” under a material's preview.");
					break;
				case "mesh":
					items = Picker(s, 3, Glyphs.Mesh, "mesh");
					empty = L.T("Select a mesh in the 3D view: its own materials show up here.");
					break;
				case "project":
					items = Picker(s, 1, Glyphs.Project, "project");
					empty = L.T("This project has no material of its own yet.");
					break;
				case "bank":
					items = Picker(s, 2, Glyphs.Bank, "bank");
					empty = L.T("Your bank is empty: “Add to bank” in a material's sheet keeps one for every project.");
					break;
				default:
					List<string> files = await MaterialLibrary.GameFiles(s);
					string prefix = node?.Folder is { Length: > 0 } f ? f + "\\" : "";
					items = files.Where(p => p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && (prefix.Length == 0 || p.IndexOf('\\', prefix.Length) < 0 || _search.Text.Length > 0))
						.Select(p => Game(s, p)).ToList();
					empty = prefix.Length == 0 ? L.T("Open a folder of the game, or type a name.") : L.T("No material file directly in this folder: open a sub-folder.");
					if (prefix.Length == 0 && _search.Text.Length == 0)
					{
						items.Clear();
					}
					break;
			}
			if (fill != _fill)
			{
				return;
			}
			_all = items;
			_emptyText = empty;
			Filter();
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "materials tab: " + id + " not listed", ex);
			Show(new List<MaterialItem>(), L.T("This list could not be read: the log says why."));
		}
	}

	private string _emptyText = "";

	private void Filter()
	{
		string q = _search.Text.Trim();
		List<MaterialItem> shown;
		if (q.Length == 0)
		{
			shown = _all;
		}
		else if (_node.StartsWith("game", StringComparison.Ordinal) && Session is { } s)
		{
			// In the game: the whole folder searched, sub-folders included.
			MaterialNode? node = _nodes.FirstOrDefault(n => n.Id == _node);
			string prefix = node?.Folder is { Length: > 0 } f ? f + "\\" : "";
			string[] terms = q.Split(' ', StringSplitOptions.RemoveEmptyEntries);
			shown = (MaterialLibrary.GameFiles(s).IsCompletedSuccessfully ? MaterialLibrary.GameFiles(s).Result : new List<string>())
				.Where(p => p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && terms.All(t => p.Contains(t, StringComparison.OrdinalIgnoreCase)))
				.Take(600).Select(p => Game(s, p)).ToList();
		}
		else
		{
			string[] terms = q.Split(' ', StringSplitOptions.RemoveEmptyEntries);
			shown = _all.Where(i => terms.All(t => i.Name.Contains(t, StringComparison.CurrentCultureIgnoreCase) || i.Detail.Contains(t, StringComparison.CurrentCultureIgnoreCase))).ToList();
		}
		Show(shown, q.Length > 0 ? L.F("Nothing matches “{0}”.", q) : _emptyText);
	}

	private void Show(List<MaterialItem> items, string empty)
	{
		_cards.ItemsSource = items;
		_list.ItemsSource = items;
		_count.Text = L.F("{0} material(s)", items.Count.ToString("N0", L.Culture));
		_empty.Text = empty;
		_empty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
		if (items.Count > 0 && (_selected == null || !items.Contains(_selected)))
		{
			_cards.SelectedIndex = 0;
		}
		StudioLog.Info(Part, $"materials tab: {_node} lists {items.Count} material(s)");
	}

	private List<MaterialItem> Picker(StudioSession s, int filter, string glyph, string kind) =>
		MaterialSheet.LibraryChoices(s, filter).Select(c => new MaterialItem
		{
			Key = c.ProjectId != null ? "project:" + c.ProjectId : c.BankId != null ? "bank:" + c.BankId : c.GamePath != null ? "game:" + c.GamePath : $"own:{c.OwnSlot?.Mesh:x16}:{c.OwnSlot?.Slot}",
			Name = c.Name,
			Detail = c.Detail,
			Glyph = glyph,
			Choice = () => c,
			Path = c.GamePath,
		}).ToList();

	private static MaterialItem Game(StudioSession s, string path) => new()
	{
		Key = "game:" + path,
		Name = System.IO.Path.GetFileNameWithoutExtension(path),
		Detail = System.IO.Path.GetDirectoryName(path)?.Split('\\').LastOrDefault() ?? "",
		Glyph = path.EndsWith(".mi", StringComparison.OrdinalIgnoreCase) ? Glyphs.Document : Glyphs.Shader,
		Path = path,
		Choice = () => MaterialSheet.GameChoice(s, path),
	};

	private async Task<List<MaterialItem>> FromKeys(StudioSession s, List<string> keys)
	{
		var project = MaterialSheet.LibraryChoices(s, 1);
		var bank = MaterialSheet.LibraryChoices(s, 2);
		var items = new List<MaterialItem>();
		foreach (string key in keys)
		{
			if (key.StartsWith("game:", StringComparison.Ordinal))
			{
				items.Add(Game(s, key[5..]));
			}
			else if (key.StartsWith("project:", StringComparison.Ordinal) && project.FirstOrDefault(c => "project:" + c.ProjectId == key) is { } p)
			{
				items.Add(new MaterialItem { Key = key, Name = p.Name, Detail = p.Detail, Glyph = Glyphs.Project, Choice = () => p });
			}
			else if (key.StartsWith("bank:", StringComparison.Ordinal) && bank.FirstOrDefault(c => "bank:" + c.BankId == key) is { } b)
			{
				items.Add(new MaterialItem { Key = key, Name = b.Name, Detail = b.Detail, Glyph = Glyphs.Bank, Choice = () => b });
			}
		}
		await Task.CompletedTask;
		return items;
	}

	// ---- Cards and rows -----------------------------------------------------------------------------

	private const string CardTemplate =
		"<DataTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\">" +
		"<Grid><Grid.RowDefinitions><RowDefinition Height=\"*\"/><RowDefinition Height=\"46\"/></Grid.RowDefinitions>" +
		"<Grid><FontIcon FontSize=\"26\" HorizontalAlignment=\"Center\" VerticalAlignment=\"Center\"/><Image Stretch=\"Uniform\" Margin=\"6\"/>" +
		"<FontIcon FontSize=\"12\" HorizontalAlignment=\"Right\" VerticalAlignment=\"Top\" Margin=\"6\"/></Grid>" +
		"<StackPanel Grid.Row=\"1\" Padding=\"9,6,9,6\" Spacing=\"1\"><TextBlock FontSize=\"12\" FontFamily=\"Cascadia Mono, Consolas\" TextTrimming=\"CharacterEllipsis\"/>" +
		"<StackPanel Orientation=\"Horizontal\" Spacing=\"5\"><FontIcon FontSize=\"11\"/><TextBlock FontSize=\"11\" TextTrimming=\"CharacterEllipsis\"/></StackPanel></StackPanel>" +
		"</Grid></DataTemplate>";

	private const string ListTemplate =
		"<DataTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\">" +
		"<Grid Height=\"42\" ColumnSpacing=\"10\"><Grid.ColumnDefinitions><ColumnDefinition Width=\"34\"/><ColumnDefinition Width=\"2*\"/><ColumnDefinition Width=\"*\"/></Grid.ColumnDefinitions>" +
		"<Image Width=\"34\" Height=\"34\"/><TextBlock Grid.Column=\"1\" FontSize=\"12.5\" FontFamily=\"Cascadia Mono, Consolas\" VerticalAlignment=\"Center\" TextTrimming=\"CharacterEllipsis\"/>" +
		"<TextBlock Grid.Column=\"2\" FontSize=\"12\" VerticalAlignment=\"Center\" TextTrimming=\"CharacterEllipsis\"/></Grid></DataTemplate>";

	private void FillCard(ContainerContentChangingEventArgs e)
	{
		if (e.InRecycleQueue || e.ItemContainer.ContentTemplateRoot is not Grid card || e.Item is not MaterialItem item)
		{
			return;
		}
		card.Background = MaterialDetails.Brush("CardBackgroundBrush");
		var thumb = (Grid)card.Children[0];
		thumb.Background = MaterialDetails.Brush("ThumbBackgroundBrush");
		var glyph = (FontIcon)thumb.Children[0];
		glyph.Glyph = item.Glyph;
		glyph.Foreground = MaterialDetails.Brush("TextTertiaryBrush");
		var image = (Image)thumb.Children[1];
		image.Source = null;
		var star = (FontIcon)thumb.Children[2];
		star.Glyph = MaterialLibrary.IsFavorite(item.Key) ? "" : "";
		star.Foreground = MaterialSheet.Hex("#E8C15A");
		var lines = (StackPanel)card.Children[1];
		((TextBlock)lines.Children[0]).Text = item.Name;
		var kind = (StackPanel)lines.Children[1];
		((FontIcon)kind.Children[0]).Glyph = item.Glyph;
		((FontIcon)kind.Children[0]).Foreground = MaterialDetails.Brush("TextSecondaryBrush");
		((TextBlock)kind.Children[1]).Text = item.Detail;
		((TextBlock)kind.Children[1]).Foreground = MaterialDetails.Brush("TextSecondaryBrush");
		ToolTipService.SetToolTip(card, item.Path ?? (item.Name + "\n" + item.Detail));
		Sphere(item, image, 160);
		Draggable(card, item);
	}

	private void FillRow(ContainerContentChangingEventArgs e)
	{
		if (e.InRecycleQueue || e.ItemContainer.ContentTemplateRoot is not Grid row || e.Item is not MaterialItem item)
		{
			return;
		}
		var image = (Image)row.Children[0];
		image.Source = null;
		((TextBlock)row.Children[1]).Text = item.Name;
		var detail = (TextBlock)row.Children[2];
		detail.Text = item.Path != null ? System.IO.Path.GetDirectoryName(item.Path) ?? "" : item.Detail;
		detail.Foreground = MaterialDetails.Brush("TextSecondaryBrush");
		ToolTipService.SetToolTip(row, item.Path ?? (item.Name + "\n" + item.Detail));
		Sphere(item, image, 64);
		Draggable(row, item);
	}

	// The card's sphere, drawn when the card is realized (the list is virtualized).
	private void Sphere(MaterialItem item, Image image, int size)
	{
		if (Session is not { } s)
		{
			return;
		}
		RenderMenu.Later(() => MaterialDetails.Guard("card sphere", () =>
		{
			if (item.Surface is { } surface)
			{
				MaterialSpheres.Shared(_m, s).Card(image, surface, size, b =>
				{
					if (image.DataContext is null || ReferenceEquals(image.DataContext, item))
					{
						image.Source = b;
					}
				});
			}
		}));
		image.DataContext = item;
	}

	// Studio's own material drag, as MainWindow.DragMaterialFrom wires it, with the choice read when the drag starts (a
	// recycled card shows another material than the one it was wired for): _draggedMaterial set, the drop taken by the
	// sheet's slot rows and by the 3D view, the trial ended when the drop completes.
	private void Draggable(FrameworkElement card, MaterialItem item)
	{
		card.Tag = item;
		if (card.CanDrag)
		{
			return;
		}
		card.CanDrag = true;
		card.DragStarting += (_, e) => MaterialDetails.Guard("drag", () =>
		{
			if (card.Tag is not MaterialItem dragged || dragged.Resolved is not { } choice || Session is not { } s)
			{
				e.Cancel = true;
				return;
			}
			MaterialDrag.Begin(_m, choice.Raw, dragged.Surface);
			e.Data.SetText(choice.Name);
			e.Data.RequestedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy;
			MaterialLibrary.Used(dragged.Key);
			StudioLog.Info(Part, "materials tab: drag " + dragged.Name);
		});
		card.DropCompleted += (_, _) => MaterialDetails.Guard("drop completed", () =>
		{
			if (Session is { } s)
			{
				MaterialDrag.End(_m, s);
			}
		});
	}

	private void Key(Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
	{
		if (e.Key == VirtualKey.Enter)
		{
			Apply();
			e.Handled = true;
		}
		else if (e.Key == VirtualKey.Space)
		{
			OpenWindow();
			e.Handled = true;
		}
	}

	// ---- The chosen material ------------------------------------------------------------------------

	private void Choose(MaterialItem? item)
	{
		if (item == null)
		{
			return;
		}
		_selected = item;
		if (_list.SelectedItem != item)
		{
			_list.SelectedItem = item;
		}
		if (_cards.SelectedItem != item)
		{
			_cards.SelectedItem = item;
		}
		if (item.Surface is { } surface)
		{
			bool own = item.Key.StartsWith("own:", StringComparison.Ordinal);
			_stage.Show(surface, item.Name, own, own && item.Resolved?.OwnSlot is { } slot ? MaterialSheet.MeshRequestFor(slot.Slot) : null);
			MaterialPreviewWindow.Follow(Subject(item, surface));
		}
		else
		{
			_stage.Show(null, item.Name);
		}
		Details();
		Strip();
	}

	private void Details()
	{
		if (_selected?.Surface is { } surface)
		{
			_details.Content = MaterialDetails.Build(_m, Subject(_selected, surface), _stage, compact: true);
		}
		else
		{
			_details.Content = null;
		}
	}

	private void Strip()
	{
		_stripName.Text = _selected?.Name ?? "";
		ToolTipService.SetToolTip(_stripName, _selected?.Name);
		(string? text, Action? apply, string? why) = Target();
		_stripApply.Content = text ?? L.T("Put it on");
		_stripApply.IsEnabled = apply != null;
		_stripApply.Visibility = _selected != null ? Visibility.Visible : Visibility.Collapsed;
		ToolTipService.SetToolTip(_stripApply, apply != null ? text : why);
	}

	private PreviewSubject Subject(MaterialItem item, SurfaceMaterial surface)
	{
		(string? text, Action? apply, string? why) = Target();
		string kind = surface.Kind == SurfaceKind.Multilayer ? L.F("Multilayer · {0} layers", surface.Layers.Length) : MaterialStudio.KindText(surface);
		return new PreviewSubject(surface, item.Name, kind, item.Path)
		{
			ApplyText = text,
			Apply = apply,
			ApplyWhyNot = why,
			OnMesh = item.Key.StartsWith("own:", StringComparison.Ordinal),
			Mesh = item.Key.StartsWith("own:", StringComparison.Ordinal) && item.Resolved?.OwnSlot is { } slot ? MaterialSheet.MeshRequestFor(slot.Slot) : null,
			FavoriteKey = item.Key.StartsWith("own:", StringComparison.Ordinal) ? null : item.Key,
		};
	}

	// The put-on of the chosen material: on the slot open in the Inspector's sheet.
	private (string? Text, Action? Apply, string? WhyNot) Target()
	{
		(string[] ids, string? slot, bool editable, _, string reason) = MaterialSheet.Target;
		if (_selected == null)
		{
			return (null, null, null);
		}
		if (ids.Length == 0)
		{
			return (L.T("Put it on"), null, L.T("Select a mesh in the 3D view, then open one of its slots in the Inspector"));
		}
		if (!editable)
		{
			return (L.T("Put it on"), null, reason);
		}
		if (slot == null)
		{
			return (L.T("Put it on"), null, L.T("Open a slot in the Inspector's Materials section: the material goes on it"));
		}
		return (L.F("Put it on {0}", slot), Apply, null);
	}

	private void Apply()
	{
		(string[] ids, string? slot, bool editable, _, _) = MaterialSheet.Target;
		if (_selected?.Resolved is not { } choice || Session is not { } s || ids.Length == 0 || slot == null || !editable)
		{
			return;
		}
		_m.Applied(s, _m.ApplyChoice(s, ids, slot, choice.Raw));
		MaterialLibrary.Used(_selected.Key);
		StudioLog.Info(Part, $"materials tab: {_selected.Name} put on {slot}");
	}

	// ---- Check steps (MaterialChecks) ---------------------------------------------------------------

	internal void CheckNode(string id)
	{
		_tree.SelectedItem = _nodes.FirstOrDefault(n => n.Id == id);
		if (_tree.SelectedItem == null)
		{
			Select(id);
		}
		StudioLog.Info(Part, $"check lib-node {id}: shown {_node}");
	}

	internal void CheckExpand(string id)
	{
		if (_nodes.FirstOrDefault(n => n.Id == id) is { Expandable: true, Expanded: false } n)
		{
			Toggle(n);
		}
		StudioLog.Info(Part, $"check lib-expand {id}: {_nodes.Count} rows");
	}

	internal void CheckSearch(string text)
	{
		_search.Text = text;
		StudioLog.Info(Part, $"check lib-search {text}");
	}

	internal void CheckCard(int index)
	{
		if (_cards.ItemsSource is List<MaterialItem> items && index < items.Count)
		{
			_cards.SelectedIndex = index;
			StudioLog.Info(Part, $"check lib-card {index}: {items[index].Name}, surface {(items[index].Surface != null ? items[index].Surface!.Kind.ToString() : "none")}");
		}
	}

	internal void CheckMode(bool list) => Mode(!list);

	internal void CheckApply()
	{
		(string? text, Action? apply, string? why) = Target();
		StudioLog.Info(Part, $"check lib-apply: {(apply != null ? text : "refused: " + why)}");
		apply?.Invoke();
	}

	internal void CheckWindow()
	{
		OpenWindow();
		StudioLog.Info(Part, $"check lib-window: {_selected?.Name ?? "nothing chosen"}, window {(MaterialPreviewWindow.IsOpen ? "open" : "not open")}");
	}

	private void OpenWindow()
	{
		if (_selected?.Surface is { } surface)
		{
			MaterialPreviewWindow.Show(_m, Subject(_selected, surface));
		}
	}
}

// MainWindow's material drag state (MW: MaterialSlots, _draggedMaterial and _materialDragOwner), set by reflection.
internal static class MaterialDrag
{
	private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

	public static void Begin(MaterialStudio m, object choice, SurfaceMaterial? surface)
	{
		MainWindow window = m.Bridge.Window;
		// No Library item rides with this drag.
		LibraryWindow.BeginDrag(Array.Empty<LibraryItem>());
		window._draggedMaterial = new MainWindow.MaterialDrag((MainWindow.MaterialChoice)choice, surface);
	}

	public static void End(MaterialStudio m, StudioSession session)
	{
		MainWindow window = m.Bridge.Window;
		window._draggedMaterial = null;
		MaterialStudio.EndTrial(session, m.DragOwner);
	}
}
