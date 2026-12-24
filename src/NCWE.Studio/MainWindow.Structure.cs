// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NCWE.Core;
using NCWE.Studio.Session;
using NCWE.Studio.Viewport;

namespace NCWE.Studio;

// The bar beside a wall, a room, a door or a window picked in the construction mode. What it does is
// StudioSession.Structure; the looks come from the catalog, whose cards change what is selected meanwhile.
public sealed partial class MainWindow
{
    // The catalog's cards go to what is selected: to its walls, floor or ceiling, or in the place of a door or window.
    private (StructureKind Of, BuildCatalog.Kind? Kind)? _dressing;
    private StudioSession.Structure? _barFor;
    private bool _barUpdating;

    // Once a frame.
    private void UpdateStructureBar(StudioSession s)
    {
        var now = s.Picked;
        if (now is null || _dressing is { } dressed && dressed.Of != now.Kind) _dressing = null;
        var at = now is null || _viewport is not { } v || v.IsLooking ? null : s.StructureAnchor(v.ViewportPixels);
        if (at is not { } anchor || _viewport is null) { if (StructureBar.Visibility != Visibility.Collapsed) StructureBar.Visibility = Visibility.Collapsed; return; }
        if (StructureBar.Visibility != Visibility.Visible) StructureBar.Visibility = Visibility.Visible;
        if (!ReferenceEquals(now, _barFor))
        {
            _barFor = now; bool opening = now!.Kind == StructureKind.Opening;
            StructureName.Text = now.Kind switch { StructureKind.Room => Loc.T("Room"), StructureKind.Wall => Loc.T("Wall"), _ => WallFitName(s, now.Ids[0]) };
            StructureHeight.Visibility = StructureHeightLabel.Visibility = StructureFinish.Visibility = opening ? Visibility.Collapsed : Visibility.Visible;
            StructureLook.Visibility = opening ? Visibility.Collapsed : Visibility.Visible; StructureExchange.Visibility = opening ? Visibility.Visible : Visibility.Collapsed;
            StructureSplit.Visibility = now.Kind == StructureKind.Room ? Visibility.Visible : Visibility.Collapsed;
            StructureSelectRoom.Visibility = now.Kind == StructureKind.Room ? Visibility.Collapsed : Visibility.Visible;
        }
        double tall = Math.Round(now!.Top - now.Level, 2);
        if (StructureHeight.FocusState == FocusState.Unfocused && StructureHeight.Value != tall) { _barUpdating = true; StructureHeight.Value = tall; _barUpdating = false; }
        if (StructurePaste.IsEnabled != s.HasFinish) StructurePaste.IsEnabled = s.HasFinish;
        // Over what is selected, within the view.
        double scale = Viewport.ActualWidth / Math.Max(1, _viewport.ViewportPixels.X), wide = StructureBar.ActualWidth, high = StructureBar.ActualHeight;
        double x = Math.Clamp(anchor.X * scale - wide / 2, 8, Math.Max(8, Viewport.ActualWidth - wide - 8)), y = Math.Clamp(anchor.Y * scale - high - 28, 56, Math.Max(56, Viewport.ActualHeight - high - 130));
        if (Math.Abs(StructureBar.Margin.Left - x) > .5 || Math.Abs(StructureBar.Margin.Top - y) > .5) StructureBar.Margin = new(x, y, 0, 0);
    }

    private static string WallFitName(StudioSession s, string id) => s.Document.TryGetObject(id) is { } piece && NCWE.Core.MeshEditing.WallFit.KindOf(piece.Mesh?.Path ?? piece.Element?.Properties.Resource ?? "") == NCWE.Core.MeshEditing.WallPieceKind.Window ? Loc.T("Window") : Loc.T("Door");

    private void OnStructureMove(object sender, RoutedEventArgs e) => SetTool(EditorTool.Move);
    private void OnStructureTurn(object sender, RoutedEventArgs e) => Session?.TurnStructure(90);
    private void OnStructureCopy(object sender, RoutedEventArgs e) => Session?.DuplicateStructure();
    private void OnStructureDelete(object sender, RoutedEventArgs e) => Session?.DeleteStructure();
    private void OnStructureCopyFinish(object sender, RoutedEventArgs e) => Session?.CopyFinish();
    private async void OnStructurePaste(object sender, RoutedEventArgs e) { if (Session is { } s) await s.PasteFinish(); }
    private async void OnStructureKeep(object sender, RoutedEventArgs e) => await SavePrefab();
    private async void OnStructureHeight(NumberBox sender, NumberBoxValueChangedEventArgs e)
    {
        if (_barUpdating || Session is not { Picked: not null } s || double.IsNaN(e.NewValue)) return;
        await s.SetStructureHeight((float)e.NewValue); _barFor = null;
    }

    private void OnStructureSplit(object sender, RoutedEventArgs e)
    {
        if (Session is not { Picked: { Room: { } room } } s || sender is not Button button) return;
        if (room.Dividers.Count == 0) { s.ShowSplits(); return; }
        var menu = new MenuFlyout(); var part = new MenuFlyoutItem { Text = Loc.T("Part it again…") }; var join = new MenuFlyoutItem { Text = Loc.T("Join it with what it was parted from") };
        part.Click += (_, _) => s.ShowSplits(); join.Click += (_, _) => s.JoinRoom();
        menu.Items.Add(join); menu.Items.Add(part); menu.ShowAt(button);
    }

    private void OnStructureRoom(object sender, RoutedEventArgs e)
    {
        if (Session is not { Picked: { } now } s) return;
        if (!s.RoomOf(now)) s.Error = Loc.T("The walls here do not close a room.");
    }

    // Looks and colours of its walls, floor and ceiling.
    private async void OnStructureLook(object sender, RoutedEventArgs e)
    {
        if (Session is not { Picked: { } now } s || sender is not Button button) return;
        var menu = new MenuFlyout();
        foreach (var (kind, label) in new[] { (BuildCatalog.Kind.Wall, Loc.T("Walls")), (BuildCatalog.Kind.Floor, Loc.T("Floor")), (BuildCatalog.Kind.Ceiling, Loc.T("Ceiling")) })
        {
            if (s.LookOf(kind) is not { } look) continue;
            var pick = new MenuFlyoutItem { Text = Loc.F("{0}: another look…", label) };
            pick.Click += (_, _) => { _dressing = (now.Kind, kind); ShowKitCatalog(kind == BuildCatalog.Kind.Wall ? "Walls" : kind == BuildCatalog.Kind.Floor ? "Floors" : "Ceilings"); s.Status = Loc.T("Choose a card: what is selected changes to it."); };
            menu.Items.Add(pick);
            var colours = await s.LooksOf(look);
            if (colours.Count < 2) continue;
            var sub = new MenuFlyoutSubItem { Text = Loc.F("{0}: colour", label) };
            foreach (string colour in colours)
            {
                var item = new RadioMenuFlyoutItem { Text = colour, GroupName = kind.ToString(), IsChecked = colour == (look.Appearance.Length == 0 ? "default" : look.Appearance) };
                item.Click += (_, _) => s.Recolour(kind, colour);
                sub.Items.Add(item);
            }
            menu.Items.Add(sub);
        }
        menu.ShowAt(button);
    }

    private void OnStructureExchange(object sender, RoutedEventArgs e)
    {
        if (Session is not { Picked: { Kind: StructureKind.Opening } now } s) return;
        bool window = WallFitName(s, now.Ids[0]) == Loc.T("Window");
        _dressing = (StructureKind.Opening, null); ShowKitCatalog(window ? "Window" : "Door");
        s.Status = Loc.T("Choose a card: it takes the place of the one selected, and the opening gets its size.");
    }

    // For automation: as a card of the catalog does it.
    internal async Task<bool> Exchange(string id, string path, string look)
    {
        if (Session is not { } s || s.Resource(path) is not { } resource) return false;
        PlaceFromLibrary(resource, path.EndsWith(".ent", StringComparison.OrdinalIgnoreCase), look, false);
        if (WallFitName(s, id) == Loc.T("Window")) s.SetBuildAs(NCWE.Core.MeshEditing.WallPieceKind.Window); else s.SetBuildAs(NCWE.Core.MeshEditing.WallPieceKind.Door);
        bool done = await s.ExchangeOpening(id);
        SetTool(EditorTool.Select); if (!done) s.Select(id);
        return done;
    }

    // A card of the catalog while something is being dressed. False: the card is used as always.
    private bool Dress(StudioSession s, LibraryItem item, string category)
    {
        if (_dressing is not { } dressing || s.Picked is not { } now || now.Kind != dressing.Of) return false;
        if (dressing.Kind is { } kind) { if (KindOf(category) != kind) return false; _ = change(kind); return true; }
        if (category is not ("Door" or "Window")) return false;
        _ = exchange(now.Ids[0]); return true;

        async Task change(BuildCatalog.Kind of)
        {
            if (!await s.Restyle(of, new(item.Resource.Hash, item.Resource.Path, _addAppearance.Length == 0 ? "default" : _addAppearance)) && s.Error.Length > 0) s.Status = s.Error;
        }
        async Task exchange(string id)
        {
            PlaceFromLibrary(item.Resource, item.IsEntity, _addAppearance, false); s.SetBuildAs(category == "Door" ? NCWE.Core.MeshEditing.WallPieceKind.Door : NCWE.Core.MeshEditing.WallPieceKind.Window);
            bool done = await s.ExchangeOpening(id);
            SetTool(EditorTool.Select); _dressing = (StructureKind.Opening, null);
            if (!done) s.Select(id);
        }
    }
}
