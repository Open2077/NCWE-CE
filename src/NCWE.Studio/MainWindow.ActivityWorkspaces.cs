// SPDX-License-Identifier: GPL-3.0-only
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NCWE.Core;
using NCWE.Studio.Session;
using NCWE.Studio.Viewport;

namespace NCWE.Studio;

public sealed partial class MainWindow
{
    private bool _activityGuidesReady, _nifWorkspaceSync;
    private object? _nifWorkspaceVersion;
    private string? _nifWorkspaceSelection;
    private long _nifWorkspaceSelectionVersion = -1;
    private string? _populationGuideResident;
    private Guid _populationGuideProject;
    private (int Entry, int Phase, int Period) _populationGuideSchedule;

    private static Grid ActivityHeading(string glyph, string title)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); row.ColumnDefinitions.Add(new());
        row.Children.Add(new FontIcon { Glyph = glyph, FontSize = 15, Foreground = (Brush)Application.Current.Resources["AccentBrush"] });
        var text = new TextBlock { Text = Loc.T(title), FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        Grid.SetColumn(text, 1); row.Children.Add(text);
        return row;
    }
    private static Border ActivityCard(string glyph, string title, string description, params UIElement[] actions)
    {
        var content = new StackPanel { Spacing = 9 };
        content.Children.Add(ActivityHeading(glyph, title));
        if (description.Length > 0) content.Children.Add(PopHint(description));
        foreach (var action in actions) content.Children.Add(action);
        return new Border { Padding = new Thickness(12), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
            Background = (Brush)Application.Current.Resources["HeaderBackgroundBrush"], BorderBrush = (Brush)Application.Current.Resources["HairlineBrush"], Child = content };
    }
    private Button ActivityButton(string glyph, string label, Action action, bool primary = false)
    {
        var button = PopButton(label, action);
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); row.ColumnDefinitions.Add(new());
        row.Children.Add(new FontIcon { Glyph = glyph, FontSize = 14 });
        var text = new TextBlock { Text = Loc.T(label), TextWrapping = TextWrapping.Wrap };
        Grid.SetColumn(text, 1); row.Children.Add(text);
        button.Content = row;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        AutomationProperties.SetName(button, Loc.T(label));
        if (primary) button.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        return button;
    }
    private Expander ActivityDetails(string title, UIElement content, bool expanded = false)
    {
        var group = new Expander { Header = ActivityHeading(title.StartsWith("1") ? "\uE716" : title.StartsWith("2") ? "\uE787" : title.StartsWith("3") ? "\uE71B" : "\uE713", title), Content = content, IsExpanded = expanded,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(group, Loc.T(title));
        return group;
    }
    private void EnsureActivityGuides()
    {
        if (_activityGuidesReady) return;
        _activityGuidesReady = true;
        NifStartContent.Children.Add(ActivityCard("\uE768", "Actions for the player",
            "NIF adds actions that V can use: sit, drink coffee, shower or watch TV. Place an interaction marker, connect any required props, then check its animation.",
            ActivityButton("\uE710", "Create an interaction", () => NifWorkspaceTabs.SelectedItem = NifCreateTab, true)));
        NifStartContent.Children.Add(ActivityCard("\uE8B7", "Your first interaction",
            "1. Choose Chair for a simple start.\n2. Click where V should sit, then move or rotate the marker to align the body.\n3. Preview the animation and export the world to try it in-game.",
            ActivityButton("\uE768", "Start with a chair", () => { NifTypeChoice.SelectedIndex = Array.FindIndex(NifCatalog.Types.ToArray(), t => t.Id == "chair"); NifWorkspaceTabs.SelectedItem = NifCreateTab; })));
        NifStartContent.Children.Add(ActivityCard("\uE7F4", "Interactions with objects",
            "Coffee, showers and similar actions need linked objects. Placement helpers can position the interaction and its props together and connect them for you.",
            ActivityButton("\uE8A5", "Use a placement helper…", () => OnNifHelpers(this, new()))));
        NifStartContent.Children.Add(ActivityCard("\uE716", "Looking for characters?",
            "Use Population for NPCs and their daily activities. NIF interactions are used by the player.",
            ActivityButton("\uE716", "Open Population", () => ShowTab("Population"))));

        PopulationStartContent.Children.Add(ActivityCard("\uE716", "Bring a place to life",
            "A character is who appears. An activity point (workspot) is where an animation happens. A routine (community) connects characters to activities and times of day.",
            ActivityButton("\uE710", "Start with a character", () => OpenPopulationLibrary("Npc"), true)));
        PopulationStartContent.Children.Add(ActivityCard("\uE768", "Build a simple routine",
            "1. Place a character.\n2. Create an activity point near a chair, counter or other suitable place.\n3. Connect the character to that activity, then choose a time of day.",
            ActivityButton("\uE768", "Create an activity point", () => OpenPopulationLibrary("Workspot"))));
        PopulationStartContent.Children.Add(ActivityCard("\uE8F1", "Work with the city",
            "You can also select the city's existing activity icons. Use the activity filter if nearby icons overlap. Selecting a marker opens its settings here.",
            ActivityButton("\uE721", "Browse nearby population", () => { PopulationCityToggle.IsChecked = true; _populationSceneRevision = -1; PopulationWorkspaceTabs.SelectedItem = PopulationProjectTab; })));
        PopulationStartContent.Children.Add(ActivityCard("\uE902", "Manage pedestrians",
            "Crowd routes control passing pedestrians. Profiles choose their mix and density; exclusion areas keep them out of a place.",
            ActivityButton("\uE8FD", "Edit pedestrian routes", () => OnPopulationRoutes(this, new())),
            ActivityButton("\uE713", "Crowd profiles", () => PopulationWorkspaceTabs.SelectedItem = PopulationProfilesTab),
            ActivityButton("\uE710", "Draw crowd exclusion", () => OpenPopulationLibrary("Crowd"))));
        PopulationStartContent.Children.Add(ActivityCard("\uE768", "Looking for player actions?",
            "Use NIF when you want V to sit, drink or interact with apartment objects.",
            ActivityButton("\uE768", "Open NIF", () => ShowTab("NIF"))));
        CrowdQuickActions.Children.Add(ActivityButton("\uE8FD", "Edit pedestrian routes", () => OnPopulationRoutes(this, new())));
        CrowdQuickActions.Children.Add(ActivityButton("\uE710", "Draw crowd exclusion", () => OpenPopulationLibrary("Crowd")));

        NifCreateIntro.Children.Add(ActivityCard("\uE710", "1 · Choose an action",
            "This creates an interaction marker. The marker is the animation's starting position; it does not add furniture."));
        NifTypeChoice.ItemsSource = NifCatalog.Types.Select(t => Loc.T(t.Name)).ToArray();
        NifTypeChoice.SelectedIndex = Array.FindIndex(NifCatalog.Types.ToArray(), t => t.Id == "chair");
        NifCreateActions.Children.Add(ActivityButton("\uE707", "Place in the scene", PlaceChosenNif, true));
        NifCreateActions.Children.Add(ActivityButton("\uE8A5", "Use a placement helper…", () => OnNifHelpers(this, new())));
        NifCreateActions.Children.Add(PopHint("Click the ground to place the marker. Edit opens after placement. Escape cancels."));
        NifEmptyContent.Children.Add(ActivityCard("\uE7C3", "Select an interaction to continue",
            "Click an interaction icon in the scene, or choose one in Project. Its position, linked props and animation preview will appear here.",
            ActivityButton("\uE710", "Create an interaction", () => NifWorkspaceTabs.SelectedItem = NifCreateTab),
            ActivityButton("\uE8B7", "Project", () => NifWorkspaceTabs.SelectedItem = NifProjectTab)));
        NifProjectActions.Children.Add(ActivityCard("\uE74E", "Try it in the game",
            "Export ArchiveXL to include the world and NIF interactions together. Install NIF and its dependencies, install the exported files, then restart the game. The editor preview checks placement; it does not run the full interaction.",
            ActivityButton("\uEDE1", "Export ArchiveXL", () => OnExport(this, new()), true)));
        var files = new StackPanel { Spacing = 8 };
        files.Children.Add(PopHint("NIF JSON contains interaction settings only. Use the full world export when your project also adds furniture or other objects."));
        files.Children.Add(ActivityButton("\uE8B5", "Import NIF…", () => OnImportNif(this, new())));
        files.Children.Add(ActivityButton("\uEDE1", "Export NIF project…", () => OnExportNif(this, new())));
        NifProjectActions.Children.Add(ActivityDetails("Advanced file tools", files));
    }
    private void OpenPopulationLibrary(string category)
    {
        ShowTab("Population");
        OnActivityCancel(this, new());
        PopulationViewportFilter.SelectedIndex = 0;
        PopulationCategory.SelectedItem = PopulationCategory.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == category);
        PopulationWorkspaceTabs.SelectedItem = PopulationLibraryTab;
    }
    private void OnActivityCancel(object sender, RoutedEventArgs e)
    {
        Session?.CancelPopulationLink(); Session?.ArmElement(null); SetTool(EditorTool.Select);
    }
    private void OnNifWorkspace(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (NifStartContent is null || NifCreateContent is null || NifEditContent is null || NifProjectContent is null) return;
        string? tab = sender.SelectedItem?.Tag as string;
        NifStartContent.Visibility = tab == "Start" ? Visibility.Visible : Visibility.Collapsed;
        NifCreateContent.Visibility = tab == "Create" ? Visibility.Visible : Visibility.Collapsed;
        NifEditContent.Visibility = tab == "Edit" ? Visibility.Visible : Visibility.Collapsed;
        NifProjectContent.Visibility = tab == "Project" ? Visibility.Visible : Visibility.Collapsed;
        if (tab == "Edit") EnterPopulationViewport();
        sender.SelectedItem?.StartBringIntoView();
    }
    private void OnNifTypeChoice(object sender, SelectionChangedEventArgs e)
    {
        if (NifRequirements is null || NifTypeChoice.SelectedIndex < 0) return;
        var type = NifCatalog.Types[NifTypeChoice.SelectedIndex];
        var fields = type.Fields.Where(f => f.Kind == "reference").ToArray();
        NifRequirements.Text = fields.Length == 0 ? Loc.T("No object links required. Position the marker and use the preview to align it with your scenery.")
            : Loc.F("Objects to connect: {0}. You will choose them in Edit after placement.", string.Join(", ", fields.Select(f => Loc.T(f.Label))));
    }
    private void PlaceChosenNif()
    {
        if (Session is not { } s || NifTypeChoice.SelectedIndex < 0) return;
        EnterPopulationViewport();
        var type = NifCatalog.Types[NifTypeChoice.SelectedIndex];
        SetTool(EditorTool.Element); s.ArmElement(new(Loc.T(type.Name), new(ElementKind.NativeInteraction) { Interaction = new(type.Id) }));
    }
    private void UpdateNifWorkspace(StudioSession s)
    {
        EnsureActivityGuides();
        bool placing = s.ArmedElement?.Properties.Interaction is not null;
        NifTaskBar.Visibility = placing ? Visibility.Visible : Visibility.Collapsed;
        if (placing) NifTaskText.Text = Loc.F("Click in the world to place {0}. Esc to stop.", s.ArmedElement!.Name);
        var selected = s.Selected;
        bool nif = selected?.ElementProperties?.Interaction is not null;
        NifEmptyContent.Visibility = nif ? Visibility.Collapsed : Visibility.Visible;
        if (s.SelectionVersion != _nifWorkspaceSelectionVersion)
        {
            _nifWorkspaceSelectionVersion = s.SelectionVersion;
            if (nif && selected!.Id != _nifWorkspaceSelection) NifWorkspaceTabs.SelectedItem = NifEditTab;
            _nifWorkspaceSelection = selected?.Id;
        }
        var key = (selected?.Id, selected?.ElementProperties, selected?.Transform, s.SelectionVersion, s.Elements, s.Document.Project.Changes.Added);
        if (!Equals(_nifWorkspaceVersion, key))
        {
            _nifWorkspaceVersion = key;
            ShowNifSettings(s, selected);
            _nifWorkspaceSync = true;
            NifProjectList.ItemsSource = s.Elements.Values.Where(e => e.Properties.Interaction is not null).Select(e => new PopulationRow(e.Id, Loc.T(NifCatalog.Get(e.Properties.Interaction!.Type).Name) + " · " + e.Name)).ToArray();
            NifProjectList.SelectedItem = NifProjectList.Items.OfType<PopulationRow>().FirstOrDefault(r => r.Id == selected?.Id);
            _nifWorkspaceSync = false;
            NifProjectEmpty.Visibility = NifProjectList.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        UpdatePuppetPanel(s);
    }
    private void OnNifProjectSelection(object sender, SelectionChangedEventArgs e)
    {
        if (!_nifWorkspaceSync && NifProjectList.SelectedItem is PopulationRow row && Session is { } s)
        { s.Select(row.Id); NifWorkspaceTabs.SelectedItem = NifEditTab; }
    }
    private void CreateActivityForResident(string id)
    {
        if (Session is not { } s) return;
        _populationGuideResident = id; _populationGuideProject = s.Document.Project.Id;
        _populationGuideSchedule = s.Document.TryGetObject(id)?.ElementProperties?.Community is not null ? (_populationEntry, _populationPhase, _populationPeriod) : (0, 0, 0);
        OpenPopulationLibrary("Workspot");
    }
    private void ConnectGuidedActivity(StudioSession s, string activity)
    {
        if (_populationGuideResident is not { } resident || s.Document.Project.Id != _populationGuideProject) return;
        string community = s.Document.AssignPopulationWorkspot(resident, activity, _populationGuideSchedule.Entry, _populationGuideSchedule.Phase, _populationGuideSchedule.Period);
        _populationGuideResident = null;
        s.Select(community);
    }
}
