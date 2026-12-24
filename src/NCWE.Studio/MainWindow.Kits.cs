// SPDX-License-Identifier: GPL-3.0-only
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NCWE.Core;
using NCWE.Core.MeshEditing;
using NCWE.Formats;
using NCWE.Studio.Session;

namespace NCWE.Studio;

// The Add tab's building catalog, by category. Walls, floors and ceilings are what rooms are made of: one
// card for each look the game has, whatever the sizes (BuildCatalog); a wall goes on the cursor to draw
// with, a floor or a ceiling is what the rooms drawn from then on get. Doors, windows, stairs and the
// rest are placed one by one, as is the furniture, by room and kind (FurnitureCatalog). The user's own
// pieces (BuildShelf) come first in their category. A search also points to the other categories.
public sealed partial class MainWindow
{
    // Key: a category of BuildShelf; the game's walls are told apart by Walls (0 inside, 1 outside, 2 with windows).
    private sealed record KitTab(string Key, string Label, int Walls = -1, bool Mine = false, FurnitureRoom? Room = null) { public override string ToString() => Label; }
    private sealed record KindChoice(FurnitureKind? Kind, string Label) { public override string ToString() => Label; }
    private sealed record FurnitureCard(FurnitureKind Kind, LibraryItem Card);
    // What a search can point to: a category, or a kind of furniture in its room. Items: name and path.
    private sealed record KitPlace(KitTab Tab, FurnitureKind? Kind, string Title, string[] Names, (string Name, string Path)[] Items);
    private const int Suggestions = 6;

    private const string AllMine = "*";
    private readonly Dictionary<string, LibraryItem> _kitCards = new(StringComparer.Ordinal);
    private readonly Dictionary<LibraryItem, BuildShelf.Entry> _ownCards = [];
    private Dictionary<BuildCatalog.Part, List<LibraryItem>>? _partCards;
    private BuildShelf? _buildShelf;
    private BuildShelf Shelf => _buildShelf ??= BuildShelf.Load();
    private bool _kitSyncing;
    private List<FurnitureCard>? _furnitureCards;
    private List<KitPlace>? _kitPlaces;
    // The kind the room tab is narrowed to; kept while on that tab only.
    private FurnitureKind? _kitKind;
    private KitTab? _kitKindTab;
    private int _kitSearch;

    private static string CategoryLabel(string key) => key switch
    {
        "Wall" => Loc.T("Walls"), "Floor" => Loc.T("Floor tiles"), "Ceiling" => Loc.T("Ceiling tiles"), "Door" => Loc.T("Doors"), "Window" => Loc.T("Windows"), "Stairs" => Loc.T("Stairs and ladders"),
        "Column" => Loc.T("Columns"), "Railing" => Loc.T("Railings and fences"), "Roof" => Loc.T("Roofs and awnings"), "Trim" => Loc.T("Trims and beams"), _ => key
    };

    private KitTab Tab => KitFilter.SelectedItem as KitTab ?? KitTabs()[0];
    private static BuildCatalog.Kind? KindOf(string category) => Enum.TryParse<BuildCatalog.Kind>(category, out var kind) ? kind : null;

    private List<KitTab> KitTabs() =>
    [
        new("Wall", Loc.T("Walls, inside"), 0), new("Wall", Loc.T("Walls, outside"), 1), new("Wall", Loc.T("Walls with windows"), 2),
        .. BuildShelf.Known.Skip(1).Select(k => new KitTab(k, CategoryLabel(k))),
        .. Enum.GetValues<FurnitureRoom>().Select(r => new KitTab("Furniture:" + r, Loc.F("Furniture: {0}", RoomLabel(r)), Room: r)),
        new(AllMine, Loc.T("All my pieces"), Mine: true), .. Shelf.Categories.Select(c => new KitTab(c, c, Mine: true))
    ];

    private void FillKitFilter(Func<KitTab, bool>? choose = null)
    {
        var tabs = KitTabs(); var before = KitFilter.SelectedItem as KitTab;
        _kitSyncing = true;
        KitFilter.ItemsSource = tabs;
        KitFilter.SelectedItem = (choose is null ? null : tabs.FirstOrDefault(choose)) ?? tabs.FirstOrDefault(t => t == before) ?? tabs[0];
        _kitSyncing = false;
    }

    private void ShowKitCatalog(string kind)
    {
        // On the tab of the wall in use; else indoor walls.
        int walls = BuildCatalog.Of(_settings.DrawKit) is { Style: var used } ? used.Windows ? 2 : used.Outside ? 1 : 0 : 0;
        if (_addCategory == "Kits") AddSearch.Text = "";
        FillKitFilter(t => kind switch { "Floors" => t.Key == "Floor", "Ceilings" => t.Key == "Ceiling", "Walls" => t.Walls == walls, _ => t.Key == kind });
        ShowAddCategory("Kits");
    }

    private void OnKitFilter(object sender, SelectionChangedEventArgs e) { if (!_kitSyncing && AddGrid is not null && _addCategory == "Kits") { _addChosen = null; RefreshAddContent(); } }

    private void OnKitKindFilter(object sender, SelectionChangedEventArgs e)
    {
        if (_kitSyncing || _addCategory != "Kits" || KitKindFilter.SelectedItem is not KindChoice choice) return;
        _kitKind = choice.Kind; _addChosen = null;
        RefreshAddContent();
    }

    private static string RoomLabel(FurnitureRoom room) => Loc.T(FurnitureCatalog.Label(room));
    private static string KindLabel(FurnitureKind kind) => Loc.T(FurnitureCatalog.Label(kind));

    // Every piece of furniture of the game, by kind, whole ones before parts.
    private List<FurnitureCard> Furniture(StudioSession s) => _furnitureCards ??= (s.Index?.Meshes ?? []).DistinctBy(m => m.Hash)
        .Select(m => (Mesh: m, Kind: FurnitureCatalog.Of(m.Path))).Where(m => m.Kind is not null)
        .Select(m => new FurnitureCard(m.Kind!.Value, new LibraryItem(m.Mesh, false, "Furniture") { Name = BuildCatalog.TitleOf(m.Mesh.Path), BadgeVisibility = Visibility.Collapsed }))
        .OrderBy(c => c.Kind).ThenBy(c => FurnitureCatalog.IsPart(c.Card.Resource.Path)).ThenBy(c => c.Card.Name, StringComparer.OrdinalIgnoreCase).ToList();

    // The box that narrows a room to one kind.
    private void FillKitKinds(StudioSession s, KitTab tab)
    {
        if (tab != _kitKindTab) { _kitKind = null; _kitKindTab = tab; }
        KitKindFilter.Visibility = tab.Room is null ? Visibility.Collapsed : Visibility.Visible;
        if (tab.Room is not { } room) return;
        var kinds = Furniture(s).Where(c => FurnitureCatalog.Rooms(c.Kind).Contains(room)).GroupBy(c => c.Kind).ToArray();
        if (!kinds.Any(g => g.Key == _kitKind)) _kitKind = null;
        KindChoice[] choices = [new(null, Loc.T("Everything")), .. kinds.Select(g => new KindChoice(g.Key, $"{KindLabel(g.Key)} ({g.Count()})"))];
        _kitSyncing = true;
        if (KitKindFilter.ItemsSource is not KindChoice[] before || !before.SequenceEqual(choices)) KitKindFilter.ItemsSource = choices;
        KitKindFilter.SelectedItem = choices.First(c => c.Kind == _kitKind);
        _kitSyncing = false;
    }

    private async void ShowKits(StudioSession s)
    {
        if (KitFilter.ItemsSource is null) FillKitFilter();
        var tab = Tab; var kind = KindOf(tab.Key); var before = _addChosen;
        var terms = AddSearch.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        bool Wanted(string name, string path) => terms.All(t => name.Contains(t, StringComparison.OrdinalIgnoreCase) || path.Contains(t, StringComparison.OrdinalIgnoreCase));
        var cards = new List<LibraryItem>(); int all = 0;
        void Offer(LibraryItem card, string words) { all++; if (Wanted(card.Name, words)) cards.Add(card); }
        FillKitKinds(s, tab);

        foreach (var entry in Shelf.Pieces.Where(p => tab.Key == AllMine || p.Category == tab.Key)) if (OwnCard(s, entry) is { } card) Offer(card, entry.Path);
        if (kind is { } drawn)
        {
            foreach (var style in BuildCatalog.Styles)
                if (style.Kind == drawn && (drawn != BuildCatalog.Kind.Wall || tab.Walls == (style.Windows ? 2 : style.Outside ? 1 : 0)) && KitCard(s, style) is { } card) Offer(card, style.Key);
        }
        else if (tab.Room is { } room)
        {
            foreach (var item in Furniture(s))
                if (FurnitureCatalog.Rooms(item.Kind).Contains(room) && (_kitKind is null || item.Kind == _kitKind)) Offer(item.Card, item.Card.Resource.Path);
        }
        else if (Enum.TryParse<BuildCatalog.Part>(tab.Key, out var part) && !tab.Mine)
        {
            // The doors that open first.
            if (part == BuildCatalog.Part.Door)
            {
                var doors = _doorCards ??= DoorCards(await PropCatalog(s));
                if (_addCategory != "Kits" || Tab != tab) return;
                foreach (var card in doors) Offer(card, card.Resource.Path);
            }
            foreach (var card in Parts(s).GetValueOrDefault(part) ?? []) Offer(card, card.Resource.Path);
        }
        string used = drawnNow(kind);
        _addChosen = before is not null && cards.Contains(before) ? before
            : used.Length > 0 && BuildCatalog.Of(used) is { Style: var now } ? cards.FirstOrDefault(c => string.Equals(c.Resource.Path, used, StringComparison.OrdinalIgnoreCase)) ?? (_kitCards.TryGetValue(now.Key, out var chosen) && cards.Contains(chosen) ? chosen : null) : null;
        AddGrid.Show(cards, all == 0 && tab.Mine ? Loc.T("Nothing here yet.\nSelect objects on the map, of the game or yours, and press + above (or right-click them: Add to the building catalog).") : Loc.T("Nothing has this name."), _addChosen);
        AddCount.Text = kind switch
        {
            BuildCatalog.Kind.Wall => Loc.F("{0} of {1} looks · choose one, then drag on the floor · those with most sizes first", cards.Count, all),
            not null => Loc.F("{0} of {1} looks · the rooms you draw get the one you choose", cards.Count, all),
            _ => Loc.F("{0} of {1} pieces · choose one, then click in the world · whole ones first, corners and ends last", cards.Count, all)
        };
        // The one in use, with the colour it is used in.
        if (_addChosen is { } shown && !ReferenceEquals(shown, before))
        {
            _addAppearance = kind switch { BuildCatalog.Kind.Wall => _settings.DrawKitLook, BuildCatalog.Kind.Floor => _settings.DrawFloorLook, BuildCatalog.Kind.Ceiling => _settings.DrawCeilingLook, _ => "" };
            AddAppearanceBox.ItemsSource = null;
            _ = LoadKitLooks(s, shown);
        }
        UpdateKitChoice();
        SuggestKits(s, tab, terms, cards.Count);

        string drawnNow(BuildCatalog.Kind? of) => of switch { BuildCatalog.Kind.Wall => _settings.DrawKit, BuildCatalog.Kind.Floor => _settings.DrawFloor, BuildCatalog.Kind.Ceiling => _settings.DrawCeiling, _ => "" };
    }

    // --- Search across the catalog -------------------------------------------------------------------

    private async Task<List<KitPlace>> KitPlaces(StudioSession s)
    {
        if (_kitPlaces is not null) return _kitPlaces;
        var doors = _doorCards ??= DoorCards(_propCatalog ??= await s.AssetCatalog());
        var places = new List<KitPlace>();
        static (string, string) Item(LibraryItem c) => (c.Name, c.Resource.Path);
        foreach (var tab in KitTabs().Where(t => t.Key != AllMine))
        {
            var mine = Shelf.Pieces.Where(p => p.Category == tab.Key).Select(p => (p.Name, p.Path));
            if (tab.Room is { } room)
            {
                var inside = Furniture(s).Where(c => FurnitureCatalog.Rooms(c.Kind).Contains(room)).ToArray();
                places.Add(new(tab, null, RoomLabel(room), [RoomLabel(room), FurnitureCatalog.Label(room)], [.. inside.Select(c => Item(c.Card))]));
                // A kind is listed once, under the room it is mostly found in.
                foreach (var g in inside.Where(c => FurnitureCatalog.Rooms(c.Kind)[0] == room).GroupBy(c => c.Kind))
                    places.Add(new(tab, g.Key, $"{RoomLabel(room)} ▸ {KindLabel(g.Key)}", [KindLabel(g.Key), FurnitureCatalog.Label(g.Key)], [.. g.Select(c => Item(c.Card))]));
                continue;
            }
            IEnumerable<(string, string)> game = KindOf(tab.Key) is { } drawn
                ? BuildCatalog.Styles.Where(t => t.Kind == drawn && (drawn != BuildCatalog.Kind.Wall || tab.Walls == (t.Windows ? 2 : t.Outside ? 1 : 0)) && KitCard(s, t) is not null).Select(t => (t.Name, t.Key))
                : Enum.TryParse<BuildCatalog.Part>(tab.Key, out var part) && !tab.Mine ? (part == BuildCatalog.Part.Door ? doors : []).Concat(Parts(s).GetValueOrDefault(part) ?? []).Select(Item) : [];
            // The English name of a category of the game is found too.
            string[] names = tab.Mine ? [tab.Label] : [tab.Label, tab.Walls switch { 0 => "Walls inside", 1 => "Walls outside", 2 => "Walls with windows", _ => tab.Key }];
            places.Add(new(tab, null, tab.Label, names, [.. mine, .. game]));
        }
        return _kitPlaces = places;
    }

    // Buttons under the search box: categories the words name, and where else there are hits when there are few here.
    private async void SuggestKits(StudioSession s, KitTab tab, string[] terms, int shown)
    {
        int asked = ++_kitSearch;
        if (terms.Length == 0) { KitSuggestions.Children.Clear(); return; }
        var places = await KitPlaces(s);
        if (asked != _kitSearch) return;
        var kind = _kitKind;
        var found = await Task.Run(() =>
        {
            bool Has((string Name, string Path) item) => terms.All(t => item.Name.Contains(t, StringComparison.OrdinalIgnoreCase) || item.Path.Contains(t, StringComparison.OrdinalIgnoreCase));
            var others = places.Where(p => p.Items.Length > 0 && !(p.Tab == tab && p.Kind == kind)).ToArray();
            var named = others.Where(p => p.Names.Any(n => FurnitureCatalog.Names(terms, n))).Select(p => (Place: p, Named: true, Count: p.Items.Length)).ToList();
            if (shown < Suggestions)
                // Whole rooms would repeat their kinds.
                named.AddRange(others.Where(p => (p.Tab.Room is null || p.Kind is not null) && named.All(n => n.Place != p))
                    .Select(p => (Place: p, Named: false, Count: p.Items.Count(Has))).Where(p => p.Count > 0).OrderByDescending(p => p.Count));
            return named.Take(Suggestions).ToArray();
        });
        if (asked != _kitSearch || _addCategory != "Kits") return;
        KitSuggestions.Children.Clear();
        foreach (var (place, named, count) in found)
        {
            var button = new Button { Content = $"{place.Title} ({count})", FontSize = 12, Padding = new Thickness(8, 2, 8, 3), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
            button.Click += (_, _) => OpenKitPlace(place, named);
            KitSuggestions.Children.Add(button);
        }
    }

    // The words stay when they were found among the pieces; they go when they were the category's name.
    private void OpenKitPlace(KitPlace place, bool named)
    {
        FillKitFilter(t => t == place.Tab);
        _kitKindTab = place.Tab; _kitKind = place.Kind; _addChosen = null;
        if (named) AddSearch.Text = "";
        RefreshAddContent();
    }

    private LibraryItem? KitCard(StudioSession s, BuildCatalog.Style style)
    {
        if (_kitCards.TryGetValue(style.Key, out var card)) return card;
        // Not in this game's archives: the expansion is not installed.
        if (s.Resource(style.Shown.Path) is not { } resource) return null;
        return _kitCards[style.Key] = new LibraryItem(resource, false, "Architecture") { Name = style.Name, BadgeVisibility = Visibility.Collapsed };
    }

    private LibraryItem? OwnCard(StudioSession s, BuildShelf.Entry entry)
    {
        if (_ownCards.FirstOrDefault(c => c.Value == entry).Key is { } known) return known;
        if (s.Resource(entry.Path) is not { } resource) return null;
        var card = new LibraryItem(resource, entry.IsEntity, "Architecture") { Name = entry.Name, BadgeVisibility = Visibility.Collapsed };
        _ownCards[card] = entry;
        return card;
    }

    // Every piece of the game that is not a wall, floor or ceiling of the catalog.
    private Dictionary<BuildCatalog.Part, List<LibraryItem>> Parts(StudioSession s) => _partCards ??= (s.Index?.Meshes ?? []).DistinctBy(m => m.Hash)
        .Select(m => (Mesh: m, Part: BuildCatalog.PartOf(m.Path))).Where(m => m.Part is not null && BuildCatalog.Of(m.Mesh.Path) is null)
        .Select(m => (m.Part, Card: new LibraryItem(m.Mesh, false, "Architecture") { Name = BuildCatalog.TitleOf(m.Mesh.Path) + (BuildCatalog.RiseOf(m.Mesh.Path) is { } rise ? " · " + Loc.F("goes up {0} m", rise.ToString("0.#", System.Globalization.CultureInfo.CurrentCulture)) : ""), BadgeVisibility = Visibility.Collapsed }))
        .GroupBy(m => m.Part!.Value, m => m.Card).ToDictionary(g => g.Key, g => g.OrderBy(c => g.Key == BuildCatalog.Part.Stairs && BuildCatalog.RiseOf(c.Resource.Path) is null).ThenBy(c => BuildCatalog.IsFragment(c.Resource.Path)).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList());

    private void ChooseKit(LibraryItem? item)
    {
        if (item is null || Session is not { } s) return;
        bool again = ReferenceEquals(_addChosen, item);
        _addChosen = item;
        var own = _ownCards.GetValueOrDefault(item);
        if (!again) { _addAppearance = own?.Look ?? ""; AddAppearanceBox.ItemsSource = null; }
        ArmKit(s, item, own);
        UpdateKitChoice();
        if (!again) _ = LoadKitLooks(s, item);
    }

    // What the card is for: a wall to draw with, the floor or ceiling of the rooms, or a piece to place.
    private void ArmKit(StudioSession s, LibraryItem item, BuildShelf.Entry? own)
    {
        string category = own?.Category ?? Tab.Key;
        if (Dress(s, item, category)) return;
        if (KindOf(category) is { } kind && BuildCatalog.Of(item.Resource.Path) is { Style: var style } && style.Kind == kind)
        {
            if (kind == BuildCatalog.Kind.Wall)
            {
                s.SetPullArmed(false);
                PlaceFromLibrary(item.Resource, false, _addAppearance, false);
                s.Status = Loc.T("Drag on the floor to draw. The bar says what: a room, a wall, or walls around a floor. The cards change the look of the wall.");
                return;
            }
            // Choosing a floor means wanting one.
            bool floor = kind == BuildCatalog.Kind.Floor;
            s.SetDraw(surfaces: Math.Max(_settings.DrawSurfaces, floor ? 1 : 2), floor: floor ? item.Resource.Path : null, ceiling: floor ? null : item.Resource.Path,
                floorLook: floor ? _addAppearance : null, ceilingLook: floor ? null : _addAppearance);
            if (!s.DrawsWalls) ArmLastWall(s);
            s.Status = Loc.F("The rooms you draw get this: {0}.", item.Name);
            return;
        }
        s.SetPullArmed(false);
        PlaceFromLibrary(item.Resource, item.IsEntity, _addAppearance, false);
        // The category says what its name may not.
        if (category is "Door" or "Window") s.SetBuildAs(category == "Door" ? WallPieceKind.Door : WallPieceKind.Window);
    }

    // The colours it comes in.
    private async Task LoadKitLooks(StudioSession s, LibraryItem item)
    {
        try
        {
            var facts = item.IsEntity ? await s.AssetFactsAsync(item.Resource.Path) : null;
            IReadOnlyList<string> looks = facts is not null ? facts.Appearances : s.Index is { } index ? await Task.Run(() => index.MeshAppearances(item.Resource.Hash)) : [];
            if (!ReferenceEquals(_addChosen, item) || _addCategory != "Kits") return;
            if (looks.Count > 1)
            {
                _kitSyncing = true;
                AddAppearanceBox.ItemsSource = looks.ToList();
                AddAppearanceBox.SelectedItem = looks.Contains(_addAppearance) ? _addAppearance : facts?.DefaultAppearance ?? (looks.Contains("default") ? "default" : looks[0]);
                _kitSyncing = false;
            }
            UpdateKitChoice();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or InvalidOperationException or OperationCanceledException) { }
        finally { _kitSyncing = false; }
    }

    // Another colour chosen in the box: the piece in use changes to it.
    private void KitLookChanged()
    {
        if (_kitSyncing || _addCategory != "Kits" || AddAppearanceBox.SelectedItem is not string || _addChosen is not { } item || Session is not { } s) return;
        ArmKit(s, item, _ownCards.GetValueOrDefault(item));
    }

    // The wall drawn with last, on the cursor; the first time a common one.
    private void ArmLastWall(StudioSession s)
    {
        if (s.Resource(_settings.DrawKit) is { } wall) PlaceFromLibrary(wall, false, _settings.DrawKitLook, false);
        else if (s.Resource(new StudioSettings().DrawKit) is { } common) PlaceFromLibrary(common, false, "default", false);
    }

    private void UpdateKitChoice()
    {
        if (_addCategory != "Kits") return;
        var kind = KindOf(Tab.Key);
        AddPlaceButtons.Visibility = RoadActions.Visibility = CustomActions.Visibility = Visibility.Collapsed;
        KitMatchButton.Visibility = kind is not null && (kind == BuildCatalog.Kind.Floor ? _settings.DrawFloor : kind == BuildCatalog.Kind.Ceiling ? _settings.DrawCeiling : "").Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        AddAppearanceBox.Visibility = _addChosen is not null && AddAppearanceBox.ItemsSource is List<string> { Count: > 1 } ? Visibility.Visible : Visibility.Collapsed;
        if (_addChosen is not { } item) { AddSelectionBar.Visibility = Visibility.Collapsed; return; }
        AddSelectionBar.Visibility = Visibility.Visible;
        static string Sizes(IEnumerable<float> sizes) => string.Join(" · ", sizes.Select(v => v.ToString("0.##", System.Globalization.CultureInfo.CurrentCulture)));
        AddSelectionName.Text = item.Name;
        string category = _ownCards.GetValueOrDefault(item)?.Category ?? Tab.Key; var wanted = KindOf(category);
        var style = wanted is null ? null : BuildCatalog.Of(item.Resource.Path) is { Style: var found } && found.Kind == wanted ? found : null;
        AddSelectionDetail.Text = style is { Kind: BuildCatalog.Kind.Wall } ? Loc.F("Pieces of {0} m, {1} m high. Drag on the floor to draw with them.", Sizes(style.Lengths), Sizes(style.Heights))
            : style is not null ? Loc.F("Tiles of {0} m. The rooms you draw get them.", string.Join(" · ", style.Pieces.OrderBy(p => p.Length * p.Width).Select(p => $"{p.Length:0}×{p.Width:0}").Distinct()))
            : wanted is BuildCatalog.Kind.Wall ? Loc.T("Its shape is not a straight run of wall that starts at the floor: placed one by one, rooms are not drawn with it.")
            : wanted is not null ? Loc.T("It does not measure whole metres: placed one by one, rooms are not drawn with it.")
            : category is "Door" or "Window" ? Loc.T("Point at a wall: it opens for the piece. Click to place.") : Loc.T("Click in the world to place it. Z and C turn it, the wheel lifts it.");
    }

    private void OnKitMatch(object sender, RoutedEventArgs e)
    {
        if (Session is not { } s) return;
        if (KindOf(Tab.Key) == BuildCatalog.Kind.Floor) s.SetDraw(floor: ""); else s.SetDraw(ceiling: "");
        _addChosen = null;
        RefreshAddContent();
    }

    // --- The user's own pieces ----------------------------------------------------------------------

    // The + button: what is selected on the map, into a category.
    private void OnKitAdd(object sender, RoutedEventArgs e)
    {
        if (Session is not { } s || sender is not FrameworkElement button) return;
        if (s.CatalogPieces(s.SelectedIds) is not { Count: > 0 } pieces) { s.Status = Loc.T("Select on the map the objects to keep in your catalog: of the game or yours."); return; }
        var menu = new MenuFlyout();
        menu.Items.Add(new MenuFlyoutItem { Text = pieces.Count == 1 ? Loc.F("Add {0} to:", BuildCatalog.TitleOf(pieces[0].Path)) : Loc.F("Add {0} pieces to:", pieces.Count), IsEnabled = false });
        FillCategories(menu.Items, category => KeepPieces(s, pieces, category), Tab is { Key: not AllMine } tab ? tab.Key : null);
        menu.ShowAt(button);
    }

    // For the objects' own menu.
    private MenuFlyoutSubItem CatalogMenu(StudioSession s, IReadOnlyList<string> ids)
    {
        var sub = new MenuFlyoutSubItem { Text = Loc.T("Add to the building catalog"), Icon = new FontIcon { Glyph = "\uE80F" } };
        FillCategories(sub.Items, category => KeepPieces(s, s.CatalogPieces(ids), category), null);
        return sub;
    }

    // Every category, the current one first, and a new one.
    private void FillCategories(IList<MenuFlyoutItemBase> items, Action<string> chosen, string? first)
    {
        foreach (string category in BuildShelf.Known.Concat(Shelf.Categories).OrderBy(c => c != first)) items.Add(new MenuFlyoutItem { Text = CategoryLabel(category) }.With(() => chosen(category)));
        items.Add(new MenuFlyoutSeparator());
        items.Add(new MenuFlyoutItem { Text = Loc.T("New category…"), Icon = new FontIcon { Glyph = "\uE710" } }.With(async () =>
        {
            if (await AskCatalogName(Loc.T("New category"), "") is { } text && NamedCategory(text) is { } category) chosen(category);
        }));
    }

    // The name as typed, or a category there is by the name it is shown with.
    private string? NamedCategory(string text) => BuildShelf.Known.FirstOrDefault(k => CategoryLabel(k).Equals(text.Trim(), StringComparison.CurrentCultureIgnoreCase)) ?? Shelf.CategoryNamed(text);

    private async Task<string?> AskCatalogName(string title, string now)
    {
        var box = new TextBox { Text = now, SelectionStart = 0, SelectionLength = now.Length, MinWidth = 300, MaxLength = BuildShelf.LongestName };
        var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, Title = title, Content = box, PrimaryButtonText = Loc.T("OK"), CloseButtonText = Loc.T("Cancel"), DefaultButton = ContentDialogButton.Primary };
        return await dialog.ShowAsync() == ContentDialogResult.Primary && box.Text.Trim() is { Length: > 0 } name ? name : null;
    }

    internal int KeepPieces(StudioSession s, IReadOnlyList<(string Path, string Look, float[]? Box)> pieces, string category, string? name = null)
    {
        if (pieces.Count == 0) { s.Status = Loc.T("None of these is a mesh or an entity of the game."); return 0; }
        var entries = pieces.Select(p => new BuildShelf.Entry(p.Path, p.Look, category, name ?? s.CustomMeshes.List().FirstOrDefault(c => string.Equals(c.MeshPath, p.Path, StringComparison.OrdinalIgnoreCase))?.Name ?? BuildCatalog.TitleOf(p.Path)) { Box = p.Box }).ToArray();
        int added = 0;
        if (!ChangeShelf(s, shelf => added = shelf.Add(entries))) return 0;
        int drawn = KindOf(category) is null ? 0 : entries.Count(e => BuildCatalog.Of(e.Path) is { Style.Kind: var kind } && kind == KindOf(category));
        s.Status = added == 0 ? Loc.F("Already in “{0}”.", CategoryLabel(category)) : KindOf(category) is not null && drawn < entries.Length
            ? Loc.F("{0} added to “{1}”. {2} can only be placed one by one: rooms are not drawn with them.", added, CategoryLabel(category), entries.Length - drawn) : Loc.F("{0} added to “{1}”.", added, CategoryLabel(category));
        return added;
    }

    private bool ChangeShelf(StudioSession s, Action<BuildShelf> change)
    {
        try { change(Shelf); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { s.Error = ex.Message; return false; }
        foreach (var gone in _ownCards.Where(c => !Shelf.Pieces.Contains(c.Value)).Select(c => c.Key).ToArray()) _ownCards.Remove(gone);
        s.ForgetKits();
        _kitPlaces = null;
        if (KitFilter.ItemsSource is not null) FillKitFilter();
        if (_addCategory == "Kits") RefreshAddContent();
        return true;
    }

    // Right-click on a card.
    private MenuFlyout KitMenu(StudioSession s, LibraryItem item)
    {
        var menu = new MenuFlyout();
        if (!_ownCards.TryGetValue(item, out var entry))
        {
            var add = new MenuFlyoutSubItem { Text = Loc.T("Also keep it in"), Icon = new FontIcon { Glyph = "\uE710" } };
            string look = ReferenceEquals(_addChosen, item) && _addAppearance != "default" ? _addAppearance : "";
            FillCategories(add.Items, category => KeepPieces(s, [(item.Resource.Path, look, null)], category, item.Name), null);
            menu.Items.Add(add);
            return menu;
        }
        menu.Items.Add(Item(Loc.T("Rename…"), "\uE8AC", async () => { if (await AskCatalogName(Loc.T("Rename"), entry.Name) is { } name) ChangeShelf(s, shelf => shelf.Replace(entry, entry with { Name = name })); }));
        var move = new MenuFlyoutSubItem { Text = Loc.T("Move to"), Icon = new FontIcon { Glyph = "\uE8DE" } };
        FillCategories(move.Items, category => ChangeShelf(s, shelf => shelf.Replace(entry, entry with { Category = category })), null);
        menu.Items.Add(move);
        menu.Items.Add(Item(Loc.T("Remove from my catalog"), "\uE74D", () => ChangeShelf(s, shelf => shelf.Remove(entry))));
        return menu;
    }

    // Automation: the catalog read and changed.
    internal object BuildCatalogApi(StudioSession s, string action, string? category, IReadOnlyList<string> ids, string? asset, string? look, string? name, string? query, int limit, string? furnitureRoom, string? furnitureKind)
    {
        if (action == "list" && (furnitureRoom is not null || furnitureKind is not null)) return FurnitureList(s, furnitureRoom, furnitureKind, query, limit);
        string? into = category is null ? null : NamedCategory(category);
        switch (action)
        {
            case "add":
            {
                if (into is null) throw new ArgumentException("category: " + string.Join(", ", BuildShelf.Known) + ", or a name of your own");
                if (asset is not null && s.Resource(asset) is null) throw new FileNotFoundException("Not in the game archives: " + asset);
                var pieces = asset is null ? s.CatalogPieces(ids) : [(asset, look is null or "default" ? "" : look, null)];
                int added = KeepPieces(s, pieces, into, name);
                return new { ok = pieces.Count > 0, added, category = into, pieces = pieces.Select(p => new { path = p.Path, appearance = p.Look, draws_rooms = BuildCatalog.Of(p.Path) is { Style.Kind: var kind } && kind == KindOf(into) }).ToArray(), status = s.Status };
            }
            case "remove":
            {
                int before = Shelf.Pieces.Count;
                if (asset is null) { if (into is null || !Shelf.Categories.Contains(into)) throw new ArgumentException("asset, or a category of your own"); ChangeShelf(s, shelf => shelf.RemoveCategory(into)); }
                else foreach (var entry in Shelf.Pieces.Where(p => string.Equals(p.Path, asset, StringComparison.OrdinalIgnoreCase) && (into is null || p.Category == into) && (look is null || p.Look == (look == "default" ? "" : look))).ToArray()) ChangeShelf(s, shelf => shelf.Remove(entry));
                return new { ok = true, removed = before - Shelf.Pieces.Count };
            }
            case "list":
            {
                var terms = (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
                bool Wanted(string title, string path) => terms.All(t => title.Contains(t, StringComparison.OrdinalIgnoreCase) || path.Contains(t, StringComparison.OrdinalIgnoreCase));
                if (into is null) return new { ok = true, furniture = Enum.GetValues<FurnitureRoom>().Select(r => new { room = r.ToString(),
                    kinds = Furniture(s).Where(c => FurnitureCatalog.Rooms(c.Kind).Contains(r)).GroupBy(c => c.Kind).ToDictionary(g => g.Key.ToString(), g => g.Count()) }).ToArray(), categories = BuildShelf.Known.Concat(Shelf.Categories).Select(c => new { category = c, mine = Shelf.Pieces.Count(p => p.Category == c),
                    game = KindOf(c) is { } k ? BuildCatalog.Styles.Count(t => t.Kind == k) : Enum.TryParse<BuildCatalog.Part>(c, out var p2) ? Parts(s).GetValueOrDefault(p2)?.Count ?? 0 : 0 }).ToArray() };
                var mine = Shelf.Pieces.Where(p => p.Category == into && Wanted(p.Name, p.Path)).Select(p => new { path = p.Path, name = p.Name, appearance = p.Look, mine = true, lengths = p.Drawn is { } d ? new[] { d.Length } : [], heights = p.Drawn is { Height: > 0 } h ? new[] { h.Height } : [] });
                var game = KindOf(into) is { } kind
                    ? BuildCatalog.Styles.Where(t => t.Kind == kind && Wanted(t.Name, t.Key)).Select(t => new { path = t.Shown.Path, name = t.Name, appearance = "", mine = false, lengths = t.Lengths.ToArray(), heights = kind == BuildCatalog.Kind.Wall ? t.Heights.ToArray() : [] })
                    : Enum.TryParse<BuildCatalog.Part>(into, out var part) ? (Parts(s).GetValueOrDefault(part) ?? []).Where(c => Wanted(c.Name, c.Resource.Path)).Select(c => new { path = c.Resource.Path, name = c.Name, appearance = "", mine = false, lengths = Array.Empty<float>(), heights = Array.Empty<float>() }) : [];
                var found = mine.Concat(game).ToArray();
                return new { ok = true, category = into, total = found.Length, pieces = found.Take(Math.Clamp(limit, 1, 500)).ToArray() };
            }
            default: throw new ArgumentException("action: list, add or remove");
        }
    }

    // Furniture of a room, of a kind, or of a kind in a room.
    private object FurnitureList(StudioSession s, string? room, string? kind, string? query, int limit)
    {
        FurnitureRoom? inRoom = room is null ? null : Named<FurnitureRoom>(room, FurnitureCatalog.Label) ?? throw new ArgumentException("room: " + string.Join(", ", Enum.GetNames<FurnitureRoom>()));
        FurnitureKind? ofKind = kind is null ? null : Named<FurnitureKind>(kind, FurnitureCatalog.Label) ?? throw new ArgumentException("kind: " + string.Join(", ", Enum.GetNames<FurnitureKind>()));
        var terms = (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var found = Furniture(s).Where(c => (inRoom is null || FurnitureCatalog.Rooms(c.Kind).Contains(inRoom.Value)) && (ofKind is null || c.Kind == ofKind)
            && terms.All(t => c.Card.Name.Contains(t, StringComparison.OrdinalIgnoreCase) || c.Card.Resource.Path.Contains(t, StringComparison.OrdinalIgnoreCase))).ToArray();
        return new { ok = true, room = inRoom?.ToString(), kind = ofKind?.ToString(), total = found.Length, kinds = found.GroupBy(c => c.Kind).ToDictionary(g => g.Key.ToString(), g => g.Count()),
            pieces = found.Take(Math.Clamp(limit, 1, 500)).Select(c => new { path = c.Card.Resource.Path, name = c.Card.Name, kind = c.Kind.ToString() }).ToArray() };

        // By its name here or the one the interface shows in English.
        static T? Named<T>(string text, Func<T, string> label) where T : struct, Enum =>
            Enum.GetValues<T>().Where(v => v.ToString().Equals(text, StringComparison.OrdinalIgnoreCase) || label(v).Equals(text, StringComparison.OrdinalIgnoreCase)).Select(v => (T?)v).FirstOrDefault();
    }
}
