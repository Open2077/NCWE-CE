// SPDX-License-Identifier: GPL-3.0-only
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using NCWE.Core;
using NCWE.Studio.Session;
using NCWE.Studio.Viewport;

namespace NCWE.Studio;

// The construction mode's tool bar: what builds a house, side by side, over the view. Each button
// uses the editor's own tools; the view itself is StudioSession.Construction.
public sealed partial class MainWindow
{
    private bool _walkedBefore;

    private void ToggleConstruction()
    {
        if (Session is not { } s || _viewport is null) return;
        if (s.Constructing) { s.SetPullArmed(false); if (_viewport.Tool == EditorTool.Place) SetTool(EditorTool.Select); }
        // Walking keeps the eye at a person's height: the mode flies.
        else if (_viewport.Navigation == NavigationMode.Walk) { _walkedBefore = true; SetNavigation(NavigationMode.Fly); }
        s.ToggleConstruction();
        if (!s.Constructing && _walkedBefore) { _walkedBefore = false; SetNavigation(NavigationMode.Walk); }
        UpdateConstructionBar(s);
    }

    // Once a frame: the bar follows the keys, the menus and the automation too.
    private void UpdateConstructionBar(StudioSession s)
    {
        var shown = s.Constructing ? Visibility.Visible : Visibility.Collapsed;
        if (ConstructionBar.Visibility != shown) ConstructionBar.Visibility = shown;
        if (_viewport is not { } v) return;
        UpdateDrawBar(s);
        if (s.WorkFloor is not { } under) return;
        string floor = Loc.F("Floor {0} m", under.Level.ToString("0.00", System.Globalization.CultureInfo.CurrentCulture));
        if (ConstructionText.Text != floor) ConstructionText.Text = floor;
        static void Check(ToggleButton button, bool on) { if (button.IsChecked != on) button.IsChecked = on; }
        Check(BuildSelect, v.Tool == EditorTool.Select && !s.PullArmed && !s.FloorArmed); Check(BuildWalls, v.Tool == EditorTool.Place && s.DrawsWalls); Check(BuildPull, s.PullArmed); Check(BuildFloor, s.FloorArmed); Check(BuildRoof, s.ShowsRoof);
        Check(BuildSnap, v.Snap); Check(BuildHints, _settings.CursorHints);
        Check(WallsFull, _settings.ConstructionWalls == WallView.Full); Check(WallsFront, _settings.ConstructionWalls == WallView.Front); Check(WallsLow, _settings.ConstructionWalls == WallView.Low);
        if (BuildDelete.IsEnabled != s.Selected is not null) BuildDelete.IsEnabled = s.Selected is not null;
    }

    private void OnConstructionView(object sender, RoutedEventArgs e) => ToggleConstruction();
    private void OnBuildRoof(object sender, RoutedEventArgs e) => Session?.SetRoof(!Session.ShowsRoof);
    private void OnBuildFloor(object sender, RoutedEventArgs e)
    {
        if (Session is not { } s) return;
        bool on = !s.FloorArmed; if (on) SetTool(EditorTool.Select);
        s.SetFloorArmed(on);
    }

    // What a wall piece on the cursor draws, over the tool bar: read from the settings, so that T and F show too.
    private bool _drawBarUpdating;
    private IReadOnlyList<int> _drawLengths = [];
    private void UpdateDrawBar(StudioSession s)
    {
        var shown = s.DrawsWalls ? Visibility.Visible : Visibility.Collapsed;
        if (DrawBar.Visibility != shown) DrawBar.Visibility = shown;
        if (shown == Visibility.Collapsed) return;
        _drawBarUpdating = true;
        string Metres(float m) => m.ToString("0.##", System.Globalization.CultureInfo.CurrentCulture);
        var lengths = s.KitLengths;
        if (!lengths.SequenceEqual(_drawLengths) || DrawLengthBox.Items.Count == 0)
        {
            _drawLengths = lengths; DrawLengthBox.Items.Clear();
            DrawLengthBox.Items.Add(Loc.F("Mixed: {0} m", string.Join(" + ", lengths.Select(l => Metres(l / 100f)))));
            foreach (int l in lengths) DrawLengthBox.Items.Add(Loc.F("Only {0} m", Metres(l / 100f)));
        }
        int length = Math.Max(0, _drawLengths.ToList().IndexOf(_settings.DrawLength) + 1); if (DrawLengthBox.SelectedIndex != length) DrawLengthBox.SelectedIndex = length;
        if (DrawWithBox.SelectedIndex != _settings.DrawSurfaces) DrawWithBox.SelectedIndex = _settings.DrawSurfaces;
        foreach (var (button, shape) in new[] { (DrawRoom, DrawShape.Room), (DrawWall, DrawShape.Wall), (DrawAround, DrawShape.Around), (DrawChain, DrawShape.Chain) }) { bool on = _settings.DrawShape == (int)shape; if (button.IsChecked != on) button.IsChecked = on; }
        double height = Math.Round(s.DrawHeight, 2); if (DrawHeightBox.FocusState == FocusState.Unfocused && DrawHeightBox.Value != height) DrawHeightBox.Value = height;
        var own = _settings.DrawHeight > 0 ? Visibility.Visible : Visibility.Collapsed; if (DrawHeightReset.Visibility != own) DrawHeightReset.Visibility = own;
        if (DrawInheritCheck.IsChecked != _settings.DrawInherit) DrawInheritCheck.IsChecked = _settings.DrawInherit;
        _drawBarUpdating = false;
    }

    private void OnDrawShape(object sender, RoutedEventArgs e) { if (sender is FrameworkElement { Tag: string tag }) Session?.SetDraw(shape: Enum.Parse<DrawShape>(tag)); }
    private void OnDrawInherit(object sender, RoutedEventArgs e) { _settings.DrawInherit = !_settings.DrawInherit; _settings.Save(); }
    private void OnBuildHints(object sender, RoutedEventArgs e) { _settings.CursorHints = !_settings.CursorHints; _settings.Save(); }
    private void OnDrawLength(object sender, SelectionChangedEventArgs e) { if (!_drawBarUpdating && DrawLengthBox.SelectedIndex is >= 0 and var i) Session?.SetDraw(length: i == 0 ? 0 : _drawLengths[i - 1]); }
    private void OnDrawWith(object sender, SelectionChangedEventArgs e) { if (!_drawBarUpdating && DrawWithBox.SelectedIndex is >= 0 and var i) Session?.SetDraw(surfaces: i); }
    private void OnDrawHeight(NumberBox sender, NumberBoxValueChangedEventArgs e) { if (!_drawBarUpdating) Session?.SetDraw(height: double.IsNaN(e.NewValue) ? 0 : (float)e.NewValue); }
    private void OnDrawHeightReset(object sender, RoutedEventArgs e) => Session?.SetDraw(height: 0);
    private void OnWallView(object sender, RoutedEventArgs e) { if (sender is FrameworkElement { Tag: string tag }) Session?.SetWalls(Enum.Parse<WallView>(tag)); }
    private void OnBuildSelect(object sender, RoutedEventArgs e) { Session?.SetPullArmed(false); SetTool(EditorTool.Select); }
    private void OnBuildSnap(object sender, RoutedEventArgs e) { SnapButton.IsChecked = BuildSnap.IsChecked; OnSnapToggle(SnapButton, e); }

    // The Add tab on the pieces a button stands for.
    private void OnBuildCatalog(object sender, RoutedEventArgs e) { if (sender is FrameworkElement { Tag: string tag }) ShowBuildCatalog(tag); }

    internal void ShowBuildCatalog(string kind)
    {
        if (Session is not { } s) return;
        s.SetPullArmed(false);
        if (kind == "Doors") ShowAddCategory("Door");
        else if (kind is "Walls" or "Floors" or "Ceilings") ShowKitCatalog(kind);
        else if (kind == "Windows") ShowKitCatalog("Window");
        // By the room it belongs to; the list beside the search has the other rooms.
        else if (kind == "Furniture") ShowKitCatalog("Furniture:Living");
        else ShowKitCatalog(kind);
        // The wall used last is on the cursor at once; another card changes the look.
        if (kind is "Walls" or "Floors" or "Ceilings" && !s.DrawsWalls) ArmLastWall(s);
        s.Status = kind == "Walls" ? Loc.T("Drag on the floor to draw. The bar says what: a room, a wall, or walls around a floor. The cards change the look of the wall.")
            : kind is "Floors" or "Ceilings" ? Loc.T("Choose a look: the rooms you draw get it.")
            : Loc.T("Choose a piece, then click where it goes.");
    }
}
