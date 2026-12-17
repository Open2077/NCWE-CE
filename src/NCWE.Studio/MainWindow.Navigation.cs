// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using NCWE.Core.Navigation;
using NCWE.Studio.Session;
using NCWE.Studio.Viewport;

namespace NCWE.Studio;

// The Navigation layer's panel (Inspector): which mesh is shown and how, the zones that change it
// (added on the surface at the centre of the view, listed, rebuilt), and the selected zone: what
// it does, to whom, its size and turn.
public sealed partial class MainWindow
{
    private (NavAgent Agent, float Range, long Revision, long Zones, (int, int, int) Stats, bool Busy, int Waiting, int Loading, string? Error, bool Xray, bool Triangles, bool Dim)? _navigationShown;
    private (string? Id, long Revision, long Version)? _navZoneShown;
    private bool _syncingNavigation, _navLegendBuilt;

    private void OnNavigationMenu(object sender, RoutedEventArgs e) { if (Session is { } s) s.ShowNavigation = NavigationMenu.IsChecked; }

    internal void SetNavigationOverlay(bool on)
    {
        NavigationMenu.IsChecked = on;
        if (Session is { } s) s.ShowNavigation = on;
    }

    private void UpdateNavigationPanel(StudioSession s)
    {
        bool on = s.Layer == StudioSession.EditLayer.Navigation;
        NavigationPanel.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (!on) return;
        if (_tab == "Inspector") InspectorEmpty.Visibility = Visibility.Collapsed;
        if (!_navLegendBuilt) { _navLegendBuilt = true; BuildNavigationLegend(); }
        var key = (s.NavigationAgent, s.NavigationRange, s.Document.Revision, s.NavZoneVersion, s.NavigationStats, s.NavigationBusy, s.NavigationWaiting, s.NavigationLoading, s.NavigationError, s.NavigationXray, s.ShowNavigationTriangles, s.DimWorld);
        if (key != _navigationShown)
        {
            _navigationShown = key;
            _syncingNavigation = true;
            try
            {
                NavPeopleButton.IsChecked = s.NavigationAgent == NavAgent.Human; NavVehiclesButton.IsChecked = s.NavigationAgent == NavAgent.Vehicle;
                NavRangeSlider.Value = s.NavigationRange; NavRangeText.Text = $"{s.NavigationRange:0} m";
                NavTrianglesBox.IsChecked = s.ShowNavigationTriangles; NavXrayBox.IsChecked = s.NavigationXray; NavDimBox.IsChecked = s.DimWorld;
                var (tiles, triangles, changed) = s.NavigationStats;
                string text = Loc.F("{0} tile{1} shown · {2:N0} triangles · {3} changed by the project.", tiles, tiles == 1 ? "" : "s", triangles, changed);
                if (s.NavigationLoading > 0) text += " " + Loc.T("Reading the game's navigation...");
                if (s.NavigationBusy) text += " " + Loc.F("Working out {0} tile{1}...", s.NavigationWaiting, s.NavigationWaiting == 1 ? "" : "s");
                if (s.NavigationError is { } error) text += " " + Loc.F("Last error: {0}", error);
                NavStats.Text = text;
                BuildNavZoneRows(s);
            }
            finally { _syncingNavigation = false; }
        }
        var zone = s.Document.NavZones.GetValueOrDefault(s.SelectedNavZoneId ?? "");
        var zoneKey = (zone?.Id, s.Document.Revision, s.NavZoneVersion);
        if (zoneKey == _navZoneShown) return;
        _navZoneShown = zoneKey;
        NavZoneSection.Visibility = zone is null ? Visibility.Collapsed : Visibility.Visible;
        NavZoneInspector.Children.Clear();
        if (zone is not null) BuildNavZoneInspector(s, zone);
    }

    private void OnNavAgent(object sender, RoutedEventArgs e)
    {
        if (Session is not { } s || sender is not FrameworkElement { Tag: string tag } || !Enum.TryParse<NavAgent>(tag, out var agent)) return;
        s.NavigationAgent = agent; _navigationShown = null;
    }

    private void OnNavRange(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncingNavigation || Session is not { } s || NavRangeText is null) return;
        s.NavigationRange = (float)e.NewValue; NavRangeText.Text = $"{e.NewValue:0} m";
    }

    private void OnNavDisplay(object sender, RoutedEventArgs e)
    {
        if (_syncingNavigation || Session is not { } s) return;
        s.ShowNavigationTriangles = NavTrianglesBox.IsChecked == true; s.NavigationXray = NavXrayBox.IsChecked == true; s.DimWorld = NavDimBox.IsChecked == true;
        s.NavigationDisplayVersion++;
    }

    private void OnAddNavZone(object sender, RoutedEventArgs e)
    {
        if (Session is not { } s || sender is not FrameworkElement { Tag: string tag } || !Enum.TryParse<NavZoneKind>(tag, out var kind)) return;
        SetLayer(StudioSession.EditLayer.Navigation);
        if (s.AddNavZoneAt(kind, FrontOfCamera(s)) is not null) SetTool(EditorTool.Move);
    }

    private void OnNavZonesFromChanges(object sender, RoutedEventArgs e) => Session?.AddNavZonesForChanges();
    private void OnNavRebuildAll(object sender, RoutedEventArgs e) => Session?.RebuildNavigation();

    // One row per zone: its colour, name and what it does; a click selects it, the arrow goes to it.
    private void BuildNavZoneRows(StudioSession s)
    {
        NavZoneRows.Children.Clear();
        foreach (var zone in s.Document.NavZones.Values.OrderBy(z => z.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var row = new Grid { ColumnSpacing = 4 };
            row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            content.Children.Add(new Border { Width = 14, Height = 10, CornerRadius = new CornerRadius(2), VerticalAlignment = VerticalAlignment.Center, Background = Brush(StudioSession.NavZoneColor(zone.Kind)) });
            content.Children.Add(new TextBlock { Text = zone.Name, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
            content.Children.Add(new TextBlock { Text = StudioSession.NavZoneKindName(zone.Kind), FontSize = 11, Foreground = (Brush)Application.Current.Resources["TextTertiaryBrush"], VerticalAlignment = VerticalAlignment.Center });
            var select = new ToggleButton { Content = content, IsChecked = zone.Id == s.SelectedNavZoneId, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(8, 4, 8, 4) };
            string id = zone.Id;
            select.Click += (_, _) => { s.SelectNavZone(id); _navigationShown = null; };
            var go = new Button { Content = new FontIcon { Glyph = "", FontSize = 12 }, Padding = new Thickness(6, 4, 6, 4) };
            ToolTipService.SetToolTip(go, Loc.T("Go to this zone"));
            go.Click += (_, _) => { s.SelectNavZone(id); s.FrameNavZone(id); _navigationShown = null; };
            Grid.SetColumn(go, 1);
            row.Children.Add(select); row.Children.Add(go);
            NavZoneRows.Children.Add(row);
        }
    }

    private void BuildNavZoneInspector(StudioSession s, NavZone zone)
    {
        var name = new TextBox { Text = zone.Name, Header = Loc.T("Name") };
        name.LostFocus += (_, _) => { if (name.Text.Trim().Length > 0 && name.Text.Trim() != zone.Name) s.UpdateNavZone(zone with { Name = name.Text.Trim() }, Loc.T("Rename navigation zone")); };
        NavZoneInspector.Children.Add(name);

        var kinds = Enum.GetValues<NavZoneKind>();
        var kind = new ComboBox { Header = Loc.T("What it does"), HorizontalAlignment = HorizontalAlignment.Stretch, ItemsSource = kinds.Select(StudioSession.NavZoneKindName).ToArray(), SelectedIndex = Array.IndexOf(kinds, zone.Kind) };
        kind.SelectionChanged += (_, _) => { if (kind.SelectedIndex >= 0 && kinds[kind.SelectedIndex] != zone.Kind) s.UpdateNavZone(zone with { Kind = kinds[kind.SelectedIndex] }, Loc.T("Change navigation zone")); };
        NavZoneInspector.Children.Add(kind);
        NavZoneInspector.Children.Add(Caption(zone.Kind switch
        {
            NavZoneKind.Rebuild => Loc.T("The navigation in the box is made again from the collision: the game's, yours, your roads and the ground as you sculpted it. Meshes without collision do not count. Rebuild it again after you change what stands there."),
            NavZoneKind.Block => Loc.T("The navigation in the box is removed: nobody finds a way through."),
            NavZoneKind.Walkable => Loc.T("The bottom of the box becomes ground, whatever stands there: lay it on the surface characters should walk on."),
            _ => Loc.T("The navigation in the box keeps its shape and changes kind: characters prefer pavements, vehicles roads.")
        }));

        if (zone.Kind is NavZoneKind.Walkable or NavZoneKind.Area)
        {
            var areas = NavZone.WalkableAreas;
            var area = new ComboBox { Header = Loc.T("Kind of ground"), HorizontalAlignment = HorizontalAlignment.Stretch, ItemsSource = areas.Select(StudioSession.NavAreaName).ToArray(), SelectedIndex = Math.Max(0, areas.ToList().IndexOf(zone.Area)) };
            area.SelectionChanged += (_, _) => { if (area.SelectedIndex >= 0 && areas[area.SelectedIndex] != zone.Area) s.UpdateNavZone(zone with { Area = areas[area.SelectedIndex] }, Loc.T("Change navigation zone")); };
            NavZoneInspector.Children.Add(area);
        }

        var agents = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        var people = new CheckBox { Content = Loc.T("People"), IsChecked = zone.For(NavAgent.Human), MinWidth = 0 };
        var vehicles = new CheckBox { Content = Loc.T("Vehicles"), IsChecked = zone.For(NavAgent.Vehicle), MinWidth = 0 };
        void Agents()
        {
            var next = (people.IsChecked == true ? NavAgents.Human : NavAgents.None) | (vehicles.IsChecked == true ? NavAgents.Vehicle : NavAgents.None);
            // A zone applies to someone: unticking the last one switches to the other.
            if (next == NavAgents.None) next = zone.Agents == NavAgents.Human ? NavAgents.Vehicle : NavAgents.Human;
            if (next != zone.Agents) s.UpdateNavZone(zone with { Agents = next }, Loc.T("Change navigation zone")); else _navZoneShown = null;
        }
        people.Click += (_, _) => Agents(); vehicles.Click += (_, _) => Agents();
        agents.Children.Add(new TextBlock { Text = Loc.T("Applies to"), Style = (Style)Application.Current.Resources["PropLabelStyle"], VerticalAlignment = VerticalAlignment.Center });
        agents.Children.Add(people); agents.Children.Add(vehicles);
        NavZoneInspector.Children.Add(agents);

        NavZoneInspector.Children.Add(NumberRow([Loc.T("Width X"), Loc.T("Depth Y"), Loc.T("Height Z")], [zone.Size.X, zone.Size.Y, zone.Size.Z], NavZone.MinimumSize,
            v => s.UpdateNavZone(zone with { Size = new(v[0], v[1], v[2]) }, Loc.T("Resize navigation zone"))));
        NavZoneInspector.Children.Add(NumberRow([Loc.T("Centre X"), Loc.T("Centre Y"), Loc.T("Centre Z")], [zone.Position.X, zone.Position.Y, zone.Position.Z], -1e6,
            v => s.UpdateNavZone(zone with { Position = new(v[0], v[1], v[2]) }, Loc.T("Move navigation zone"))));
        NavZoneInspector.Children.Add(NumberRow([Loc.T("Turn (degrees)")], [zone.Yaw], -360, v => s.UpdateNavZone(zone with { Yaw = v[0] }, Loc.T("Turn navigation zone"))));

        if (zone.Kind == NavZoneKind.Rebuild)
            NavZoneInspector.Children.Add(ActionButton("", Loc.T("Rebuild this zone now"), (_, _) => s.RebuildNavigation(zone.Id), Loc.T("Works its navigation out again from the collision as it is now")));
        NavZoneInspector.Children.Add(ActionButton("", Loc.T("Delete this zone"), (_, _) => s.DeleteNavZones([zone.Id])));
    }

    private void BuildNavigationLegend()
    {
        foreach (var area in new[] { NavArea.Regular, NavArea.Road, NavArea.Pavement, NavArea.Terrain, NavArea.Stairs, NavArea.Crouchable, NavArea.Drones })
            NavLegend.Children.Add(KeyRow(StudioSession.NavAreaColor(area), StudioSession.NavAreaName(area), Loc.T("Ground of that kind")));
        NavLegend.Children.Add(KeyRow(new(1f, 1f, 1f, 1), Loc.T("Outline"), Loc.T("Where the walkable ground ends")));
        NavLegend.Children.Add(KeyRow(new(1f, .6f, .15f, 1), Loc.T("Changed tile"), Loc.T("A square of 32.4 m the project changes: the export writes it")));
        NavLegend.Children.Add(KeyRow(StudioSession.NavAreaColor(NavArea.Jump), Loc.T("Links"), Loc.T("Doors, ladders, jumps and elevators between two places of the mesh")));
        foreach (var kind in Enum.GetValues<NavZoneKind>())
            NavLegend.Children.Add(KeyRow(StudioSession.NavZoneColor(kind), StudioSession.NavZoneKindName(kind), Loc.T("A navigation zone of the project")));
    }
}
