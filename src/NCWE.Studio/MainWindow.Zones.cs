// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NCWE.Core;
using NCWE.Studio.Session;
using NCWE.Studio.Viewport;

namespace NCWE.Studio;

// The Zones layer's panel (Inspector): adding zones, which of the game's zones are shown, the
// project's zones and the game's zones around the view; and the selected zone's settings: what
// it forbids the player, the walking pace, vehicles, the police, or a security area's type.
public sealed partial class MainWindow
{
    private (long Revision, long Selection, int Project, int Game, int CellX, int CellY, int Filters)? _zoneShown;
    private double _zonePanelNext;

    private void UpdateZonePanel(StudioSession s)
    {
        bool on = s.Layer == StudioSession.EditLayer.Zone;
        ZonePanel.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (!on) return;
        if (_tab == "Inspector" && s.Selected is null) InspectorEmpty.Visibility = Visibility.Collapsed;
        // The game's zones follow the view: the list is made again as it moves, twice a second at most.
        double now = Environment.TickCount64 / 1000d;
        var eye = Coordinates.ViewToGame(s.Camera.Eye);
        var near = s.ZonesInRange();
        int filters = (s.ShowGameRuleZones ? 1 : 0) | (s.ShowGameSecurityZones ? 2 : 0) | (s.ShowGameOtherZones ? 4 : 0);
        (long Revision, long Selection, int Project, int Game, int CellX, int CellY, int Filters) key =
            (s.Document.Revision, s.SelectionVersion, near.Count(z => !z.Game), near.Count(z => z.Game), (int)MathF.Floor(eye.X / 25), (int)MathF.Floor(eye.Y / 25), filters);
        if (key == _zoneShown) return;
        if (_zoneShown is { } before && before.Revision == key.Revision && before.Selection == key.Selection && before.Filters == key.Filters && now < _zonePanelNext) return;
        _zoneShown = key; _zonePanelNext = now + .5;
        var panel = ZonePanelContent.Children; panel.Clear();
        panel.Add(new TextBlock
        {
            Style = (Style)Application.Current.Resources["HintStyle"], TextWrapping = TextWrapping.Wrap,
            Text = Loc.T("A zone changes what the player may do inside it: weapons put away, no running, no jumping, no vehicle… The game's own zones are drawn with yours: violet for rules, green, amber and red for safe, restricted and dangerous security areas. Click a zone to select it; Del deletes it, 2 / 3 / 4 move, turn or resize it, and the Inspector changes what it does.")
        });
        panel.Add(ActionButton("", Loc.T("Add a safe zone in front of the view"), (_, _) => { if (s.AddZoneAt(FrontOfCamera(s)) is not null) SetTool(EditorTool.Scale); },
            Loc.T("A box of 10 x 10 x 4 m where weapons stay put away: size it, then tick what it forbids")));
        panel.Add(ActionButton("", Loc.T("Add a zone around the selection"), (_, _) => { if (s.AddZoneAroundSelection() is not null) SetTool(EditorTool.Scale); },
            Loc.T("Select the walls or the floor of a place in the Scene layer, then choose this layer (the selection is kept): the zone takes their box")));
        panel.Add(ActionButton("", Loc.T("Add a security area"), (_, _) => { if (s.AddZoneAt(FrontOfCamera(s), new ZoneSettings { Kind = ZoneKind.Security, Security = SecurityAreaKind.Safe }) is not null) SetTool(EditorTool.Scale); },
            Loc.T("The game's own kind of safe, restricted or dangerous area, with its security system")));
        panel.Add(ActionButton("", Loc.T("Add a police-free area"), (_, _) => { if (s.AddZoneAt(FrontOfCamera(s), new ZoneSettings { Kind = ZoneKind.PoliceFree }) is not null) SetTool(EditorTool.Scale); },
            Loc.T("Where the police does not come")));

        panel.Add(Caption(Loc.T("The game's zones shown:")));
        CheckBox Filter(string text, bool value, Action<bool> set, Vector4 color)
        {
            var box = new CheckBox { IsChecked = value, MinWidth = 0, Content = Swatch(color, text) };
            box.Click += (_, _) => { set(box.IsChecked == true); _zoneShown = null; };
            return box;
        }
        panel.Add(Filter(Loc.T("Rules for the player (no weapons, walking…)"), s.ShowGameRuleZones, v => s.ShowGameRuleZones = v, new ZoneSettings().Color));
        panel.Add(Filter(Loc.T("Security areas (safe, restricted, dangerous)"), s.ShowGameSecurityZones, v => s.ShowGameSecurityZones = v, new ZoneSettings { Kind = ZoneKind.Security, Security = SecurityAreaKind.Restricted }.Color));
        panel.Add(Filter(Loc.T("The others (vehicles, police, plain interiors)"), s.ShowGameOtherZones, v => s.ShowGameOtherZones = v, new ZoneSettings { Kind = ZoneKind.PoliceFree }.Color));

        void Rows(IEnumerable<StudioSession.ZoneView> zones)
        {
            foreach (var zone in zones)
            {
                var row = new Button { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(8, 5, 8, 5) };
                var text = new StackPanel { Spacing = 1 };
                string name = s.ZoneName(zone);
                var head = Swatch(zone.Zone.Color, name.Length > 0 ? name : Loc.T("Zone"));
                if (s.SelectedIds.Contains(zone.Id) && head.Children[1] is TextBlock title) title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                text.Children.Add(head);
                text.Children.Add(new TextBlock { Text = StudioSession.DescribeZone(zone.Zone, zone.Transform.Scale), FontSize = 11, Foreground = (Brush)Application.Current.Resources["TextTertiaryBrush"], TextWrapping = TextWrapping.Wrap });
                row.Content = text;
                string id = zone.Id;
                row.Click += (_, _) => s.Select(id);
                row.DoubleTapped += (_, _) => { s.Select(id); s.FrameSelection(); };
                ToolTipService.SetToolTip(row, Loc.T("Click selects it; double-click goes to it"));
                panel.Add(row);
            }
        }
        var mine = s.ProjectZones.OrderBy(z => z.Name, StringComparer.CurrentCultureIgnoreCase).Select(z => new StudioSession.ZoneView(z.Id, z.Name, z.Properties.Zone ?? new ZoneSettings(), z.Transform, false)).ToArray();
        panel.Add(Caption(mine.Length == 0 ? Loc.T("No zone in this project yet.") : Loc.F("{0} zone{1} in this project:", mine.Length, mine.Length == 1 ? "" : "s")));
        Rows(mine);
        var game = near.Where(z => z.Game).OrderBy(z => Vector3.DistanceSquared(Vector3.Transform(z.Zone.Centre, z.Transform.GameMatrix), eye)).ToArray();
        panel.Add(Caption(game.Length == 0 ? Loc.F("No zone of the game shown within {0:0} m of the view.", s.ZoneRange) : Loc.F("{0} zone{1} of the game within {2:0} m, the nearest first:", game.Length, game.Length == 1 ? "" : "s", s.ZoneRange)));
        Rows(game.Take(40));
        if (game.Length > 40) panel.Add(Caption(Loc.F("… and {0} more: move closer, or click them in the view.", game.Length - 40)));
    }

    // Inspector: the selected zone (one of the project's, or one of the game's).
    private void ZoneInspector(StudioSession s, ScenePlacement selected)
    {
        if (selected.ElementProperties is not { Kind: ElementKind.Zone, Zone: { } zone }) return;
        bool game = selected.Element is null;
        // A copy of a game zone keeps its kind (its node's): only a zone made here can change it.
        bool copy = game || selected.Element?.Template is not null;
        CollisionSelectionHeader.Text = zone.Kind switch { ZoneKind.Security => Loc.T("Security area"), ZoneKind.PoliceFree => Loc.T("Police-free area"), _ => Loc.T("Zone") } + (game ? " · " + Loc.T("game") : "");
        var add = CollisionInspector.Children;
        add.Add(Caption(StudioSession.DescribeZone(zone, selected.Transform.Scale)));
        if (game)
            add.Add(Caption(Loc.T("This zone is the game's. Del removes it from the game; moving it moves it. Changing what it does makes a copy in your project that replaces it (Ctrl+Z brings the original back).")));
        void Commit(ZoneSettings next, string undo)
        {
            if (next != zone) { s.SetSelectedZone(next, null, undo); _inspected = null; _zoneShown = null; }
        }
        ToggleSwitch Switch(string header, bool value, Func<bool, ZoneSettings> change, string undo)
        {
            var box = new ToggleSwitch { Header = header, IsOn = value, OnContent = Loc.T("On"), OffContent = Loc.T("Off") };
            box.Toggled += (_, _) => { if (box.IsOn != value) Commit(change(box.IsOn), undo); };
            return box;
        }

        if (!copy)
            add.Add(Choice(Loc.T("Kind of zone"),
            [
                ("Rules", Loc.T("Rules for the player (weapons, running, vehicles…)")), ("Security", Loc.T("Security area (safe, restricted, dangerous)")), ("PoliceFree", Loc.T("Police-free area"))
            ], zone.Kind.ToString(), id => Commit(zone with { Kind = Enum.Parse<ZoneKind>(id) }, Loc.T("Change the kind of zone"))));

        switch (zone.Kind)
        {
            case ZoneKind.Rules: RulesInspector(zone, Commit, Switch); break;
            case ZoneKind.Security:
            {
                add.Add(Choice(Loc.T("What the area is"),
                [
                    ("Safe", Loc.T("Safe: weapons are put away, nobody fights")), ("Restricted", Loc.T("Restricted: being seen inside is trespassing")),
                    ("Dangerous", Loc.T("Dangerous: its guards attack on sight")), ("Disabled", Loc.T("Disabled: the area does nothing"))
                ], zone.Security.ToString(), id => Commit(zone with { Security = Enum.Parse<SecurityAreaKind>(id) }, Loc.T("Change the security area"))));
                var levels = ZoneSettings.AccessLevels.Select((name, i) => (i.ToString(System.Globalization.CultureInfo.InvariantCulture), i == 0 ? Loc.T("None") : i == 1 ? Loc.T("Local") : Loc.F("Level {0}", i - 2))).ToList();
                add.Add(Choice(Loc.T("Clearance asked for"), levels, zone.AccessLevel.ToString(System.Globalization.CultureInfo.InvariantCulture), id => Commit(zone with { AccessLevel = int.Parse(id, System.Globalization.CultureInfo.InvariantCulture) }, Loc.T("Change the clearance"))));
                add.Add(Caption(game || copy
                    ? Loc.T("A changed game area keeps its place in the game's security: the same security system above it, the same guards, cameras and turrets below.")
                    : Loc.T("A new area comes with its own security system, as the game's lone safe areas do. It has no guards: restricted and dangerous only matter where the game's characters belong to it.")));
                break;
            }
            default:
                add.Add(Caption(Loc.T("The police does not come into this area. It has no other setting.")));
                break;
        }
        if (zone.Kind != ZoneKind.PoliceFree)
            add.Add(Switch(Loc.T("Active (off: kept in the game, but it does nothing)"), zone.Enabled, on => zone with { Enabled = on }, Loc.T("Switch the zone")));
        ShapeInspector(s, selected, zone, Commit);
        add.Add(Caption(zone.Kind == ZoneKind.Security
            ? Loc.T("Exported as the game's own security area device, with its entry in the world's device graph and its state. Studio does not play the result: try it in the game.")
            : Loc.T("Exported as the game's own area node. Studio does not play the result: try it in the game.")));
        add.Add(ActionButton("", game ? Loc.T("Delete this zone from the game") : Loc.T("Delete this zone"), (_, _) => s.DeleteSelected()));
    }

    // What a rules zone forbids, group by group; then the walking pace, the interior flag, vehicles and the police.
    private void RulesInspector(ZoneSettings zone, Action<ZoneSettings, string> commit, Func<string, bool, Func<bool, ZoneSettings>, string, ToggleSwitch> toggle)
    {
        var add = CollisionInspector.Children;
        var held = zone.Restrictions.ToHashSet(StringComparer.Ordinal);
        foreach (var group in ZoneSettings.KnownRestrictions.GroupBy(r => r.Group))
        {
            add.Add(new TextBlock { Text = Loc.T(group.Key), FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 0) });
            foreach (var (id, _, label) in group)
            {
                var box = new CheckBox { IsChecked = held.Contains(id), MinWidth = 0, Content = new TextBlock { Text = Loc.T(label), TextWrapping = TextWrapping.Wrap, FontSize = 12 } };
                ToolTipService.SetToolTip(box, id);
                string record = id;
                box.Click += (_, _) => commit(zone with { Restrictions = box.IsChecked == true ? zone.Restrictions.Add(record) : zone.Restrictions.Remove(record) }, Loc.T("Change the zone's rules"));
                add.Add(box);
            }
        }
        // Records the list above does not name (a game zone's own, or typed here).
        var known = ZoneSettings.KnownRestrictions.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        string others = string.Join(", ", zone.Restrictions.Where(r => !known.Contains(r)));
        var other = new TextBox { Header = Loc.T("Other game restrictions (TweakDB records, separated by commas)"), Text = others, PlaceholderText = "GameplayRestriction.NoZooming" };
        other.LostFocus += (_, _) =>
        {
            if (other.Text.Trim() == others) return;
            var typed = other.Text.Split([',', ';', '\n', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(ZoneSettings.RestrictionId);
            commit(zone with { Restrictions = [.. zone.Restrictions.Where(known.Contains), .. typed] }, Loc.T("Change the zone's rules"));
        };
        other.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { e.Handled = true; ViewportFocus.Focus(FocusState.Programmatic); } };
        add.Add(other);

        add.Add(toggle(Loc.T("Walking pace of scenes: no running, no jumping, weapons lowered"), zone.ForceWalk, on => zone with { ForceWalk = on }, Loc.T("Change the zone's rules")));
        add.Add(toggle(Loc.T("Interior: the game treats the place as inside"), zone.Interior, on => zone with { Interior = on }, Loc.T("Change the zone's rules")));

        add.Add(toggle(Loc.T("Vehicles: rules for vehicles inside"), zone.Vehicles is not null, on => zone with { Vehicles = on ? new ZoneVehicles() : null }, Loc.T("Change the zone's vehicles")));
        if (zone.Vehicles is { } v)
        {
            var speed = new NumberBox { Header = Loc.T("Speed limit (the game's zones: 30 mostly, 5 to 20 in yards; 0: none)"), Value = v.SpeedLimit, Minimum = 0, Maximum = 500, SmallChange = 5, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
            speed.ValueChanged += (_, e) => { if (!double.IsNaN(e.NewValue) && MathF.Abs((float)e.NewValue - v.SpeedLimit) > .01f) commit(zone with { Vehicles = v with { SpeedLimit = (float)Math.Clamp(e.NewValue, 0, 500) } }, Loc.T("Change the zone's vehicles")); };
            add.Add(speed);
            CheckBox Flag(string text, bool value, Func<bool, ZoneVehicles> change)
            {
                var box = new CheckBox { IsChecked = value, MinWidth = 0, Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12 } };
                box.Click += (_, _) => commit(zone with { Vehicles = change(box.IsChecked == true) }, Loc.T("Change the zone's vehicles"));
                return box;
            }
            add.Add(Flag(Loc.T("The player gets off their vehicle on the way in"), v.Dismount, on => v with { Dismount = on }));
            add.Add(Flag(Loc.T("The player's vehicle can be called from inside"), v.Summoning, on => v with { Summoning = on }));
            add.Add(Flag(Loc.T("Traffic is kept out"), v.NoTraffic, on => v with { NoTraffic = on }));
        }

        add.Add(Choice(Loc.T("Police, when the player comes in"),
        [
            ("None", Loc.T("Nothing")), ("Deescalate", Loc.T("Calms down: the wanted level falls")), ("Clear", Loc.T("Forgets the player at once"))
        ], zone.Police.ToString(), id => commit(zone with { Police = Enum.Parse<ZonePolice>(id) }, Loc.T("Change the zone's police"))));
        if (zone.Police != ZonePolice.None)
            add.Add(Choice(Loc.T("When"),
            [
                ("Always", Loc.T("On foot or in a vehicle")), ("OnFoot", Loc.T("On foot only")), ("InVehicle", Loc.T("In a vehicle only"))
            ], zone.PoliceWhen.ToString(), id => commit(zone with { PoliceWhen = Enum.Parse<ZonePoliceWhen>(id) }, Loc.T("Change the zone's police"))));
    }

    // The zone's shape: a box sized by the gizmo, or an outline whose points and height are set here.
    private void ShapeInspector(StudioSession s, ScenePlacement selected, ZoneSettings zone, Action<ZoneSettings, string> commit)
    {
        var add = CollisionInspector.Children;
        add.Add(new TextBlock { Text = Loc.T("Shape"), FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 0) });
        if (zone.IsBox)
        {
            add.Add(Caption(Loc.T("A box, from its base up: move, turn and resize it with the gizmo (2 / 3 / 4).")));
            add.Add(ActionButton("", Loc.T("Give it an outline to shape"), (_, _) =>
            {
                // The box's own corners, in metres, under a scale of one: its points can then be moved.
                var size = Vector3.Abs(selected.Transform.Scale);
                var outline = ZoneSettings.Box.Select(p => new Vector3(p.X * size.X, p.Y * size.Y, 0)).ToImmutableArray();
                if (s.SetSelectedZone(zone with { Outline = outline, Height = size.Z }, selected.Transform with { Scale = Vector3.One }, Loc.T("Give the zone an outline"))) { _inspected = null; _zoneShown = null; }
            }, Loc.T("Its four corners become points you can move, add to or remove")));
            return;
        }
        add.Add(Caption(Loc.F("An outline of {0} points, in metres from the zone's origin.", zone.Outline.Length)));
        var height = new NumberBox { Header = Loc.T("Height (m)"), Value = Math.Round((double)zone.Height, 3), Minimum = .2, Maximum = ZoneSettings.MaxSize, SmallChange = .5, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        height.ValueChanged += (_, e) => { if (!double.IsNaN(e.NewValue) && MathF.Abs((float)e.NewValue - zone.Height) > 1e-3f) commit(zone with { Height = (float)Math.Clamp(e.NewValue, .2, ZoneSettings.MaxSize) }, Loc.T("Change the zone's height")); };
        add.Add(height);
        if (zone.Outline.Length <= 16)
        {
            for (int i = 0; i < zone.Outline.Length; i++)
            {
                int at = i; var point = zone.Outline[i];
                var row = new Grid { ColumnSpacing = 6 };
                row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                NumberBox Axis(double value, int column, Func<float, Vector3> moved)
                {
                    var box = new NumberBox { Value = Math.Round(value, 3), SmallChange = .5, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden, HorizontalAlignment = HorizontalAlignment.Stretch };
                    box.ValueChanged += (_, e) => { if (!double.IsNaN(e.NewValue) && Math.Abs(e.NewValue - value) > 1e-3) commit(zone with { Outline = zone.Outline.SetItem(at, moved((float)e.NewValue)) }, Loc.T("Move a point of the zone")); };
                    Grid.SetColumn(box, column); return box;
                }
                row.Children.Add(Axis(point.X, 0, x => point with { X = x })); row.Children.Add(Axis(point.Y, 1, y => point with { Y = y }));
                var remove = new Button { Content = new FontIcon { Glyph = "", FontSize = 12 }, Padding = new Thickness(6, 4, 6, 4), IsEnabled = zone.Outline.Length > 3 };
                ToolTipService.SetToolTip(remove, Loc.T("Remove this point"));
                remove.Click += (_, _) => commit(zone with { Outline = zone.Outline.RemoveAt(at) }, Loc.T("Remove a point of the zone"));
                Grid.SetColumn(remove, 2); row.Children.Add(remove);
                add.Add(row);
            }
            if (zone.Outline.Length < ZoneSettings.MaxPoints)
                add.Add(ActionButton("", Loc.T("Add a point"), (_, _) =>
                {
                    // Between the last point and the first.
                    var a = zone.Outline[^1]; var b = zone.Outline[0];
                    commit(zone with { Outline = zone.Outline.Add((a + b) / 2) }, Loc.T("Add a point to the zone"));
                }, Loc.T("A new point halfway between the last one and the first")));
        }
        else add.Add(Caption(Loc.T("Too many points to list: make it a box, or keep its outline and move the whole zone.")));
        add.Add(ActionButton("", Loc.T("Make it a box"), (_, _) => { if (s.MakeSelectedZoneBox()) { _inspected = null; _zoneShown = null; } },
            Loc.T("The box that holds the outline: sized with the gizmo afterwards")));
    }
}
