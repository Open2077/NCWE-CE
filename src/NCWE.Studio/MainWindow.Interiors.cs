// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NCWE.Core;
using NCWE.Formats;
using NCWE.Studio.Session;
using NCWE.Studio.Viewport;

namespace NCWE.Studio;

// The Interiors layer's panel (Inspector): adding zones and the project's zones; and the
// selected zone's settings: how it sounds (preset, room tone, reverb, how much of the city it
// shuts out), its air (its own fog instead of the weather's) and whether it is an interior.
public sealed partial class MainWindow
{
    private (long Revision, long Selection, int Zones)? _interiorShown;

    private void UpdateInteriorPanel(StudioSession s)
    {
        bool on = s.Layer == StudioSession.EditLayer.Interior;
        InteriorPanel.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (!on) return;
        if (_tab == "Inspector" && s.Selected is null) InspectorEmpty.Visibility = Visibility.Collapsed;
        var zones = s.InteriorZones.OrderBy(z => z.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        var clearings = s.PlantClearingZones.OrderBy(z => z.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        var key = (s.Document.Revision, s.SelectionVersion, zones.Length + clearings.Length);
        if (key == _interiorShown) return;
        _interiorShown = key;
        var panel = InteriorPanelContent.Children; panel.Clear();
        panel.Add(new TextBlock
        {
            Style = (Style)Application.Current.Resources["HintStyle"], TextWrapping = TextWrapping.Wrap,
            Text = Loc.T("A zone is a box in which the game takes you for inside: the city is turned down, a room tone and its reverb are heard, and the weather's fog stays out. Cover each room, a little into the walls. Click a zone to select it, 2 / 3 / 4 move, turn or resize it, Del deletes it.")
        });
        panel.Add(ActionButton("", Loc.T("Add a zone in front of the view"), (_, _) => { if (s.AddInteriorZoneAt(FrontOfCamera(s)) is not null) SetTool(EditorTool.Scale); },
            Loc.T("A box of 8 x 8 x 3.2 m standing where you look: size it to the room")));
        panel.Add(ActionButton("", Loc.T("Add a zone around the selection"), (_, _) =>
        {
            if (s.AddInteriorZoneAroundSelection() is not null) SetTool(EditorTool.Scale);
        }, Loc.T("Select the walls or the floor of a room in the Scene layer, then choose this layer (the selection is kept): the zone takes their box")));
        panel.Add(Caption(zones.Length == 0 ? Loc.T("No zone in this project yet.") : Loc.F("{0} zone{1} in this project:", zones.Length, zones.Length == 1 ? "" : "s")));
        foreach (var zone in zones)
        {
            var settings = zone.Properties.Interior ?? new InteriorSettings();
            var row = new Button { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(8, 5, 8, 5) };
            var text = new StackPanel { Spacing = 1 };
            text.Children.Add(new TextBlock { Text = zone.Name, FontSize = 12, FontWeight = s.SelectedIds.Contains(zone.Id) ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal });
            text.Children.Add(new TextBlock { Text = StudioSession.DescribeInterior(settings, zone.Transform.Scale), FontSize = 11, Foreground = (Brush)Application.Current.Resources["TextTertiaryBrush"], TextWrapping = TextWrapping.Wrap });
            row.Content = text;
            string id = zone.Id;
            row.Click += (_, _) => s.Select(id);
            row.DoubleTapped += (_, _) => { s.Select(id); s.FrameSelection(); };
            ToolTipService.SetToolTip(row, Loc.T("Click selects it; double-click goes to it"));
            panel.Add(row);
        }
        // Plant clearings: boxes of the same layer that take the game's plants and litter out.
        panel.Add(Caption(Loc.T("Plant clearings")));
        panel.Add(new TextBlock
        {
            Style = (Style)Application.Current.Resources["HintStyle"], TextWrapping = TextWrapping.Wrap,
            Text = Loc.T("The game's plants, litter and debris (cardboard, newspapers, leaves) standing inside a clearing are left out at export, piece by piece; the rest stays. Works on streets and indoors.")
        });
        panel.Add(ActionButton("", Loc.T("Add a plant clearing in front of the view"), (_, _) => { if (s.AddPlantClearingAt(FrontOfCamera(s)) is not null) SetTool(EditorTool.Scale); },
            Loc.T("A box of 4 x 4 x 3 m standing where you look: size it over the pieces to take out")));
        foreach (var clearing in clearings)
        {
            var row = new Button { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(8, 5, 8, 5) };
            var text = new StackPanel { Spacing = 1 };
            text.Children.Add(new TextBlock { Text = clearing.Name, FontSize = 12, FontWeight = s.SelectedIds.Contains(clearing.Id) ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal });
            text.Children.Add(new TextBlock { Text = StudioSession.DescribePlantClearing(clearing.Transform.Scale), FontSize = 11, Foreground = (Brush)Application.Current.Resources["TextTertiaryBrush"], TextWrapping = TextWrapping.Wrap });
            row.Content = text;
            string id = clearing.Id;
            row.Click += (_, _) => s.Select(id);
            row.DoubleTapped += (_, _) => { s.Select(id); s.FrameSelection(); };
            ToolTipService.SetToolTip(row, Loc.T("Click selects it; double-click goes to it"));
            panel.Add(row);
        }
    }

    // Inspector: the selected zone.
    private void InteriorInspector(StudioSession s, ScenePlacement selected)
    {
        if (selected.Element is not { } element || element.Properties.Interior is not { } zone) return;
        var properties = element.Properties;
        CollisionSelectionHeader.Text = Loc.T("Interior zone");
        var size = Vector3.Abs(element.Transform.Scale);
        CollisionInspector.Children.Add(Caption(Loc.F("{0:0.#} × {1:0.#} × {2:0.#} m, from its base up. Move, turn and resize it with the gizmo (2 / 3 / 4).", size.X, size.Y, size.Z)));
        void Commit(InteriorSettings next, string undo)
        {
            if (next != zone) { s.UpdateSelectedElement(properties with { Interior = next }, undo); _inspected = null; }
        }

        // --- Sound ---
        var sound = new ToggleSwitch { Header = Loc.T("Sound: a room tone, its reverb, the city turned down"), IsOn = zone.Sound, OnContent = Loc.T("On"), OffContent = Loc.T("Off") };
        sound.Toggled += (_, _) => Commit(zone with { Sound = sound.IsOn }, Loc.T("Edit interior zone"));
        CollisionInspector.Children.Add(sound);
        if (zone.Sound)
        {
            var (heardTone, heardReverb) = InteriorNodes.Heard(zone);
            var presets = new List<(string Id, string Label)> { ("", Loc.T("None (set the reverb and the room tone yourself)")) };
            presets.AddRange(InteriorSettings.Presets.Select(p => (p.Id, Loc.T(p.Label))));
            if (zone.Preset.Length > 0 && presets.All(p => p.Id != zone.Preset)) presets.Add((zone.Preset, zone.Preset));
            CollisionInspector.Children.Add(Choice(Loc.T("Kind of room (the game's preset)"), presets, zone.Preset,
                id => Commit(zone with { Preset = id, RoomTone = "", Reverb = "" }, Loc.T("Change the kind of room"))));

            var reverbs = new List<(string Id, string Label)> { ("", Loc.F("The preset's ({0})", heardReverb.Replace("revb_", "").Replace('_', ' '))) };
            reverbs.AddRange(InteriorSettings.Reverbs.Select(r => (r.Id, Loc.T(r.Label))));
            if (zone.Reverb.Length > 0 && reverbs.All(r => r.Id != zone.Reverb)) reverbs.Add((zone.Reverb, zone.Reverb));
            CollisionInspector.Children.Add(Choice(Loc.T("Reverb"), reverbs, zone.Reverb, id => Commit(zone with { Reverb = id }, Loc.T("Change the reverb"))));

            var tone = new TextBox { Header = Loc.T("Room tone (a game sound event; empty: the preset's)"), Text = zone.RoomTone, PlaceholderText = heardTone.Length > 0 ? heardTone : Loc.T("none") };
            tone.LostFocus += (_, _) => { if (tone.Text.Trim() != zone.RoomTone) Commit(zone with { RoomTone = tone.Text.Trim() }, Loc.T("Change the room tone")); };
            tone.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { e.Handled = true; ViewportFocus.Focus(FocusState.Programmatic); } };
            CollisionInspector.Children.Add(tone);
            var tones = new ComboBox { Header = Loc.T("Pick a room tone of the game"), HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = Loc.T("Reading the game's sounds…") };
            _ = FillRoomTones(s, tones, zone.RoomTone);
            tones.SelectionChanged += (_, _) => { if (tones.SelectedItem is string picked && picked != zone.RoomTone) Commit(zone with { RoomTone = picked }, Loc.T("Change the room tone")); };
            CollisionInspector.Children.Add(tones);
            if (heardTone.Length > 0)
                CollisionInspector.Children.Add(ActionButton("", Loc.T("Listen to the room tone"), (_, _) => _ = ListenGameEventAsync(heardTone),
                    Loc.T("Plays the recording as it is: the game adds the reverb and turns the city down around it (click again to stop)")));

            var isolation = new Slider { Header = Loc.F("City shut out: {0:0} %", zone.Isolation * 100), Minimum = 0, Maximum = 100, StepFrequency = 1, Value = zone.Isolation * 100, IsThumbToolTipEnabled = false };
            isolation.ValueChanged += (_, e) => isolation.Header = Loc.F("City shut out: {0:0} %", e.NewValue);
            void CommitIsolation() { float value = (float)Math.Round(isolation.Value) / 100; if (MathF.Abs(value - zone.Isolation) > .004f) Commit(zone with { Isolation = value }, Loc.T("Change the isolation")); }
            isolation.PointerCaptureLost += (_, _) => CommitIsolation();
            isolation.LostFocus += (_, _) => CommitIsolation();
            CollisionInspector.Children.Add(isolation);
            CollisionInspector.Children.Add(Caption(Loc.T("The game's closed rooms use 95 to 100 %, half-open places (a porch, a garage with its door open) 30 to 50 %.")));

            var priority = new NumberBox { Header = Loc.T("Priority (where zones overlap, the highest is heard)"), Value = zone.Priority, Minimum = 0, Maximum = 100, SmallChange = 1, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
            priority.ValueChanged += (_, e) => { if (!double.IsNaN(e.NewValue) && (int)e.NewValue != zone.Priority) Commit(zone with { Priority = (int)Math.Clamp(e.NewValue, 0, 100) }, Loc.T("Change the priority")); };
            CollisionInspector.Children.Add(priority);
        }

        // --- Air ---
        var air = new ToggleSwitch { Header = Loc.T("Air: its own fog, the weather's stays out"), IsOn = zone.Air, OnContent = Loc.T("On"), OffContent = Loc.T("Off") };
        air.Toggled += (_, _) => Commit(zone with { Air = air.IsOn }, Loc.T("Edit interior zone"));
        CollisionInspector.Children.Add(air);
        if (zone.Air)
        {
            // (Shown rounded: a float of 0.01 reads 0.009999999776 as a double.)
            var density = new NumberBox { Header = Loc.T("Fog inside (0: none, 0.01: clear air, 0.1: hazy)"), Value = Math.Round((double)zone.FogDensity, 5), Minimum = 0, Maximum = 100, SmallChange = .005, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
            density.ValueChanged += (_, e) => { if (!double.IsNaN(e.NewValue) && MathF.Abs((float)e.NewValue - zone.FogDensity) > 1e-5f) Commit(zone with { FogDensity = (float)Math.Clamp(e.NewValue, 0, 100) }, Loc.T("Change the fog")); };
            CollisionInspector.Children.Add(density);
        }

        // --- Interior ---
        var flag = new ToggleSwitch { Header = Loc.T("Interior: the game treats the place as inside"), IsOn = zone.Interior, OnContent = Loc.T("On"), OffContent = Loc.T("Off") };
        flag.Toggled += (_, _) => Commit(zone with { Interior = flag.IsOn }, Loc.T("Edit interior zone"));
        CollisionInspector.Children.Add(flag);

        CollisionInspector.Children.Add(Caption(Loc.T("Exported as the game's own nodes (an ambience area, an absolute fog volume, an interior area). Studio does not play the result: listen and look in the game.")));
        CollisionInspector.Children.Add(ActionButton("", Loc.T("Delete this zone"), (_, _) => s.DeleteSelected()));
    }

    // A list of named choices; the first is the empty one.
    private static ComboBox Choice(string header, List<(string Id, string Label)> options, string current, Action<string> commit)
    {
        var box = new ComboBox { Header = header, HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var (id, label) in options) box.Items.Add(new ComboBoxItem { Content = label, Tag = id });
        box.SelectedIndex = Math.Max(0, options.FindIndex(o => o.Id == current));
        box.SelectionChanged += (_, _) => { if (box.SelectedItem is ComboBoxItem { Tag: string id } && id != current) commit(id); };
        return box;
    }

    // The game's room tones (amb_int_roomtone_*), once its sounds are read.
    private async Task FillRoomTones(StudioSession s, ComboBox box, string current)
    {
        if (await s.GameSoundsAsync() is not { } sounds) { box.PlaceholderText = s.GameSoundsError; return; }
        var names = sounds.Events.Where(e => e.Playable && e.Name.StartsWith("amb_int_roomtone", StringComparison.Ordinal)).Select(e => e.Name).Order(StringComparer.Ordinal).ToList();
        box.PlaceholderText = Loc.F("{0} room tones", names.Count);
        box.ItemsSource = names;
        if (names.Contains(current)) box.SelectedItem = current;
    }
}
