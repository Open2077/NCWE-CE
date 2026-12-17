// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NCWE.Core;
using NCWE.Formats;
using NCWE.Studio.Session;
using NCWE.Studio.Viewport;

namespace NCWE.Studio;

public sealed partial class MainWindow
{
    private PopulationCatalog? _populationCatalog;
    private GameArchiveIndex? _populationCatalogIndex;
    private CancellationTokenSource? _populationCatalogCancel;
    private object? _populationSceneVersion, _populationEditorProperties;
    private long _populationSceneRevision = -1;
    private string? _populationEditorId;
    private bool _populationSync;
    private int _populationEntry, _populationPhase, _populationPeriod;
    private TextBlock? _populationPreviewStatus;
    private ComboBox? _populationPreviewChoices;
    private object? _populationPreviewOptions;
    private string? _populationLane;
    private TrafficLaneState? _populationLaneState;
    private StackPanel? _populationForm;
    private PlacementTransform? _populationEditorTransform;
    private string? _populationPreviewSpot;
    private StackPanel PopulationFields => _populationForm ?? PopulationEditor;
    private sealed record PopulationRow(string Id, string Label) { public override string ToString() => Label; }
    private sealed record PopulationLibraryRow(object Asset, string Label, string Glyph) { public override string ToString() => Label; }
    private object? PopulationAsset => (PopulationLibrary.SelectedItem as PopulationLibraryRow)?.Asset;
    private string PopulationCategoryId => (PopulationCategory.SelectedItem as ComboBoxItem)?.Tag as string ?? "Npc";

    private void UpdatePopulationPanel(StudioSession s)
    {
        EnsureActivityGuides();
        s.PopulationMode = true;
        PopulationOpenGameButton.Visibility = s.Index is null ? Visibility.Visible : Visibility.Collapsed;
        if (!ReferenceEquals(_crowdProfilesVersion, s.Document.Project.Changes.CrowdProfiles)) RefreshCrowdProfiles();
        if (_populationPreviewStatus is not null)
        {
            _populationPreviewStatus.Text = s.PuppetStatus + (s.PuppetDiagnostics.Length > 0 ? "\n" + s.PuppetDiagnostics[0] : "");
            if (_populationPreviewChoices is not null && !ReferenceEquals(_populationPreviewOptions, s.PuppetOptions))
            {
                _populationPreviewOptions = s.PuppetOptions;
                _populationPreviewChoices.ItemsSource = s.PuppetOptions.Select(o => o.Phase + " · " + o.Animation).ToArray();
                _populationPreviewChoices.SelectedIndex = Array.FindIndex(s.PuppetOptions, o => o.Id == s.PuppetOption?.Id);
            }
        }
        if (s.Index is { } index && index != _populationCatalogIndex) LoadPopulationCatalog(index);
        PopulationPlacementHint.Text = s.PopulationLinking is not null ? Loc.T("Click a workspot in the scene to assign it. Esc to cancel.")
            : s.ArmedElement is { } armed && PopulationRules.IsPopulation(armed.Properties.Kind) ? Loc.F("Click in the world to place {0}. Esc to stop.", armed.Name) : "";
        PopulationTaskText.Text = PopulationPlacementHint.Text;
        PopulationTaskBar.Visibility = PopulationTaskText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!ReferenceEquals(_populationSceneVersion, s.Elements) || _populationSceneRevision != s.Document.Revision)
        {
            _populationSceneVersion = s.Elements;
            _populationSceneRevision = s.Document.Revision;
            string query = PopulationSceneSearch.Text.Trim();
            var eye = Coordinates.ViewToGame(s.Camera.Eye);
            var elements = s.PopulationSceneObjects().Where(e => (PopulationCityToggle.IsChecked == true || e.Element is not null)
                && s.MatchesPopulationFilter(e.ElementProperties!.Kind)
                && (query.Length == 0 || e.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || e.ElementProperties!.Kind.ToString().Contains(query, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(e => Vector3.DistanceSquared(e.Transform.Position, eye)).ToArray();
            _populationSync = true;
            PopulationScene.ItemsSource = elements.Take(400).Select(e => new PopulationRow(e.Id, $"{(e.Element is null ? Loc.T("City") : Loc.T("Project"))} · {PopulationKindName(e.ElementProperties!.Kind)} · {e.Name}")).ToArray();
            PopulationScene.SelectedItem = PopulationScene.Items.OfType<PopulationRow>().FirstOrDefault(r => r.Id == s.SelectedId);
            _populationSync = false;
            PopulationSceneCount.Text = Loc.F("{0} NPCs · {1} workspots · {2} communities", elements.Count(e => e.ElementProperties!.Kind == ElementKind.NpcSpawner),
                elements.Count(e => e.ElementProperties!.Kind == ElementKind.Workspot), elements.Count(e => e.ElementProperties!.Kind == ElementKind.Community));
        }
        if (s.SelectedLane is { } laneId && s.SelectedLaneState is { } lane)
        {
            if (_populationLane != laneId || !ReferenceEquals(_populationLaneState, lane))
            {
                _populationLane = laneId; _populationLaneState = lane;
                _populationEditorId = null; _populationEditorProperties = null;
                BuildCrowdPopulationEditor(s, laneId, lane);
                PopulationWorkspaceTabs.SelectedItem = PopulationEditTab;
            }
            return;
        }
        _populationLane = null; _populationLaneState = null;
        var selected = s.Selected;
        if (_populationEditorId != selected?.Id || !ReferenceEquals(_populationEditorProperties, selected?.ElementProperties) || _populationEditorTransform != selected?.Transform)
        {
            if (_populationEditorId != selected?.Id)
            {
                _populationEntry = _populationPhase = _populationPeriod = 0;
                if (selected?.ElementProperties is { } selectedProperties && PopulationRules.IsPopulation(selectedProperties.Kind)) PopulationWorkspaceTabs.SelectedItem = PopulationEditTab;
            }
            _populationEditorId = selected?.Id; _populationEditorProperties = selected?.ElementProperties;
            _populationEditorTransform = selected?.Transform;
            BuildPopulationEditor(s, selected);
            _populationSync = true;
            PopulationScene.SelectedItem = PopulationScene.Items.OfType<PopulationRow>().FirstOrDefault(r => r.Id == s.SelectedId);
            _populationSync = false;
        }
    }

    private async void LoadPopulationCatalog(GameArchiveIndex index)
    {
        _populationCatalogCancel?.Cancel();
        var cancel = new CancellationTokenSource(); _populationCatalogCancel = cancel;
        _populationCatalogIndex = index; _populationCatalog = null;
        PopulationCatalogStatus.Text = Loc.T("Loading game characters and workspots…");
        try
        {
            if (Session is not { } session) return;
            await session.LoadPopulationDataAsync().WaitAsync(cancel.Token);
            if (cancel.IsCancellationRequested || Session?.Index != index) return;
            _populationCatalog = session.PopulationLibrary;
            RefreshPopulationLibrary();
            if (session.PopulationLibraryError.Length > 0) PopulationCatalogStatus.Text = session.PopulationLibraryError;
            RefreshCrowdProfiles();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!cancel.IsCancellationRequested) PopulationCatalogStatus.Text = ex.Message; }
        finally { cancel.Dispose(); if (_populationCatalogCancel == cancel) _populationCatalogCancel = null; }
    }

    private void OnPopulationCategory(object sender, SelectionChangedEventArgs e) { if (PopulationLibrary is not null) RefreshPopulationLibrary(); }
    private void OnPopulationWorkspace(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (PopulationLibrarySection is null || PopulationSceneSection is null || PopulationSelectionSection is null) return;
        string? tab = sender.SelectedItem?.Tag as string;
        if (tab == "Edit") EnterPopulationViewport();
        if (PopulationStartContent is not null) PopulationStartContent.Visibility = tab == "Start" ? Visibility.Visible : Visibility.Collapsed;
        if (PopulationViewOptions is not null) PopulationViewOptions.Visibility = tab is "Edit" or "Project" ? Visibility.Visible : Visibility.Collapsed;
        PopulationLibrarySection.Visibility = tab == "Library" ? Visibility.Visible : Visibility.Collapsed;
        PopulationSelectionSection.Visibility = tab == "Edit" ? Visibility.Visible : Visibility.Collapsed;
        PopulationSceneSection.Visibility = tab == "Project" ? Visibility.Visible : Visibility.Collapsed;
        if (PopulationProfilesSection is not null) PopulationProfilesSection.Visibility = tab == "Profiles" ? Visibility.Visible : Visibility.Collapsed;
        sender.SelectedItem?.StartBringIntoView();
    }
    private void EnterPopulationViewport()
    {
        if (Session is not { } s) return;
        if (s.Layer != StudioSession.EditLayer.Scene) SetLayer(StudioSession.EditLayer.Scene);
        if (_viewport?.Tool is not (EditorTool.Select or EditorTool.Move or EditorTool.Rotate or EditorTool.Scale)) SetTool(EditorTool.Select);
    }
    private void OnPopulationViewportFilter(object sender, SelectionChangedEventArgs e)
    {
        if (Session is not { } s) return;
        var tag = (PopulationViewportFilter.SelectedItem as ComboBoxItem)?.Tag as string;
        s.PopulationFilter = Enum.TryParse<ElementKind>(tag, out var kind) ? kind : null;
        _populationSceneRevision = -1;
    }
    private void OnPopulationViewportRange(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (Session is { } s && double.IsFinite(args.NewValue)) s.PopulationMarkerRange = (float)Math.Clamp(args.NewValue, 10, 150);
    }
    private void OnPopulationSearch(object sender, TextChangedEventArgs e) { if (PopulationLibrary is not null) RefreshPopulationLibrary(); }
    private void RefreshPopulationLibrary()
    {
        string category = PopulationCategoryId, query = PopulationSearch.Text.Trim();
        bool library = category is "Npc" or "Workspot";
        PopulationSearch.Visibility = PopulationLibrary.Visibility = PopulationAssetInfo.Visibility = library ? Visibility.Visible : Visibility.Collapsed;
        PopulationLibraryEmpty.Visibility = Visibility.Collapsed;
        PopulationCategoryHelp.Text = Loc.T(category switch {
            "Workspot" => "An activity point tells an NPC where to sit, stand or perform an animation. Place it first, then connect a character to it. It does not add furniture.",
            "Community" => "A routine groups residents and assigns their activities by time of day. Start with a character if you only need one resident; connecting an activity creates its routine for you.",
            "Crowd" => "An exclusion area keeps passing pedestrians out of a space. Place it, then resize its outline to cover the area.",
            _ => "Choose who should appear here. Place the character, then use Edit to give them an activity. NPC means a character controlled by the game."
        });
        PopulationCrowdTools.Visibility = category == "Crowd" ? Visibility.Visible : Visibility.Collapsed;
        PopulationPlaceButton.Content = Loc.T(category switch { "Workspot" => "Place workspot", "Community" => "Place community", "Crowd" => "Draw crowd exclusion", _ => "Place NPC" });
        if (!library)
        {
            PopulationCatalogStatus.Text = Loc.T(category == "Community" ? "A community assigns characters to activities by phase and time of day." : "Manage pedestrian routes and places where crowds must not spawn.");
            PopulationPlaceButton.IsEnabled = true;
            return;
        }
        IEnumerable<object> matches = category == "Workspot"
            ? _populationCatalog?.Workspots.Where(w => w.Path.Contains(query, StringComparison.OrdinalIgnoreCase)).Cast<object>() ?? []
            : _populationCatalog?.Characters.Where(c => c.Record.Contains(query, StringComparison.OrdinalIgnoreCase)).Cast<object>() ?? [];
        var items = matches.ToArray();
        PopulationLibraryEmpty.Visibility = _populationCatalog is not null && items.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        object? selected = PopulationAsset;
        var rows = items.Take(400).Select(asset => asset is PopulationWorkspot activity
            ? new PopulationLibraryRow(asset, string.Join(" · ", activity.Label.Split("__", StringSplitOptions.RemoveEmptyEntries)).Replace('_', ' '), "\uE768")
            : new PopulationLibraryRow(asset, ((PopulationCharacter)asset).Label.Replace('_', ' '), "\uE77B")).ToArray();
        PopulationLibrary.ItemsSource = rows;
        PopulationLibrary.SelectedItem = rows.FirstOrDefault(r => Equals(r.Asset, selected)) ?? rows.FirstOrDefault();
        if (_populationCatalog is not null) PopulationCatalogStatus.Text = items.Length > 400 ? Loc.F("{0} results · refine the search to see more", items.Length) : Loc.F("{0} results", items.Length);
        PopulationPlaceButton.IsEnabled = PopulationAsset is not null || category == "Npc" && query.StartsWith("Character.", StringComparison.Ordinal);
    }
    private void OnPopulationAsset(object sender, SelectionChangedEventArgs e)
    {
        if (PopulationAssetDetail is null) return;
        PopulationAssetDetail.Text = PopulationAsset switch { PopulationCharacter c => c.Record + "\n" + c.Template, PopulationWorkspot w => w.Path, _ => "" };
    }
    private void OnPopulationPlace(object sender, RoutedEventArgs e)
    {
        if (Session is not { } s) return;
        try
        {
            StudioSession.ElementStamp stamp;
            switch (PopulationCategoryId)
            {
                case "Workspot":
                    if (PopulationAsset is not PopulationWorkspot workspot) throw new InvalidOperationException("Choose a workspot from the library.");
                    stamp = new(workspot.Label, new(ElementKind.Workspot) { Resource = workspot.Path, Workspot = new() });
                    break;
                case "Community": stamp = new(Loc.T("Community"), new(ElementKind.Community) { Community = new() }); break;
                case "Crowd": stamp = new(Loc.T("Crowd exclusion"), new(ElementKind.CrowdExclusion) { CrowdExclusion = new() }) { Scale = new(10, 10, 4) }; break;
                default:
                    var character = PopulationAsset as PopulationCharacter;
                    string record = character?.Record ?? PopulationSearch.Text.Trim();
                    PopulationRules.Record(record);
                    stamp = new(character?.Label ?? record, new(ElementKind.NpcSpawner) { Npc = new() { CharacterRecord = record }, Appearance = character?.Appearance ?? "default" });
                    break;
            }
            s.CancelPopulationLink(); SetTool(EditorTool.Element); s.ArmElement(stamp);
        }
        catch (Exception ex) { s.Error = ex.Message; }
    }
    private void OnPopulationRoutes(object sender, RoutedEventArgs e)
    {
        if (Session is not { } s) return;
        s.TrafficRoads = false; s.TrafficPavements = true;
        s.TrafficDraw = new(TrafficLaneFlags.Pavement | TrafficLaneFlags.FromRoadSpline, 2, 5, false, true);
        SetTool(EditorTool.Traffic);
    }
    private void OnPopulationLinks(object sender, RoutedEventArgs e) { if (Session is { } s) s.ShowPopulationLinks = PopulationLinksToggle.IsChecked == true; }
    private void OnPopulationSceneSelection(object sender, SelectionChangedEventArgs e)
    {
        if (!_populationSync && PopulationScene.SelectedItem is PopulationRow row && Session is { } s) s.Select(row.Id);
    }

    private void PopulationUpdate(Func<ElementProperties, ElementProperties> change)
    {
        if (Session is not { } s || s.SelectedId != _populationEditorId || s.Selected?.ElementProperties is not { } properties) return;
        try { s.UpdateSelectedElement(change(properties), "Edit population"); }
        catch (Exception ex) { s.Error = ex.Message; }
    }
    private void OnPopulationSceneFilter(object sender, RoutedEventArgs e) => _populationSceneRevision = -1;
    private void OnPopulationSceneSearch(object sender, TextChangedEventArgs e) => _populationSceneRevision = -1;
    private static string PopulationKindName(ElementKind kind) => Loc.T(kind switch { ElementKind.NpcSpawner => "NPC", ElementKind.CrowdExclusion => "Crowd exclusion", _ => kind.ToString() });
    private void PopulationCommunityUpdate(Func<CommunitySettings, CommunitySettings> change) => PopulationUpdate(p => p with { Community = change(p.Community!) });
    private void PopulationEntryUpdate(Func<CommunityEntry, CommunityEntry> change) => PopulationCommunityUpdate(c => c with { Entries = c.Entries.SetItem(_populationEntry, change(c.Entries[_populationEntry])) });
    private void PopulationPhaseUpdate(Func<CommunityPhase, CommunityPhase> change) => PopulationEntryUpdate(e => e with { Phases = e.Phases.SetItem(_populationPhase, change(e.Phases[_populationPhase])) });
    private void PopulationPeriodUpdate(Func<CommunityPeriod, CommunityPeriod> change) => PopulationPhaseUpdate(p => p with { Periods = p.Periods.SetItem(_populationPeriod, change(p.Periods[_populationPeriod])) });

    private void BuildPopulationEditor(StudioSession s, ScenePlacement? selected)
    {
        PopulationEditor.Children.Clear();
        _populationPreviewStatus = null; _populationPreviewChoices = null; _populationPreviewOptions = null;
        if (selected?.ElementProperties is not { } p || !PopulationRules.IsPopulation(p.Kind))
        {
            PopulationSelectionSection.Header = Loc.T("Selection");
            PopulationFields.Children.Add(ActivityCard("\uE7C3", "Select a character or activity",
                "Click a colored icon in the scene, or choose an item in Scene. New here? Start with a character and follow the next-step cards.",
                ActivityButton("\uE710", "Start with a character", () => OpenPopulationLibrary("Npc"), true),
                ActivityButton("\uE8B7", "Browse nearby population", () => { PopulationCityToggle.IsChecked = true; _populationSceneRevision = -1; PopulationWorkspaceTabs.SelectedItem = PopulationProjectTab; })));
            return;
        }
        PopulationSelectionSection.Header = selected.Name;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        actions.Children.Add(ActivityButton("\uE707", "Focus", s.FrameSelection));
        actions.Children.Add(PopButton("Duplicate", s.DuplicateSelected));
        actions.Children.Add(PopButton("Delete", s.DeleteSelected));
        PopulationFields.Children.Add(actions);
        if (selected.Element is not null) PopText("Name", selected.Name, s.RenameSelectedElement);
        var transformTools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        transformTools.Children.Add(ActivityButton("\uE7C2", "Move", () => SetTool(EditorTool.Move)));
        transformTools.Children.Add(ActivityButton("\uE7AD", "Rotate", () => SetTool(EditorTool.Rotate)));
        PopulationFields.Children.Add(transformTools);
        if (p.Kind == ElementKind.CrowdExclusion) PopulationFields.Children.Add(PopButton("Resize area", () => SetTool(EditorTool.Scale)));
        switch (p.Kind)
        {
            case ElementKind.NpcSpawner:
                if (s.PopulationCharacter(p.Npc!.CharacterRecord) is { } character)
                    PopChoice("Available appearances", character.Appearances.ToArray(), character.Appearances.IndexOf(p.Appearance),
                        i => PopulationUpdate(p => p with { Appearance = character.Appearances[i] }));
                else if (s.PopulationLibrary is not null) PopulationFields.Children.Add(PopHint("This record is not in the loaded character library. Check its spelling and capitalization, or provide its custom game data."));
                PopCheck("Spawn on start", p.Npc.SpawnOnStart, value => PopulationUpdate(p => p with { Npc = p.Npc! with { SpawnOnStart = value } }));
                PopulationFields.Children.Add(ActivityCard("\uE71B", "Next: give this character an activity",
                    "Connect an activity to create this character's daily routine. You can choose an existing activity point or place a new one.",
                    ActivityButton("\uE710", "Create an activity for this character", () => CreateActivityForResident(selected.Id), true),
                    ActivityButton("\uE71B", "Assign activity in scene", () => { SetTool(EditorTool.Select); s.BeginPopulationLink(selected.Id); })));
                PopGroup("Advanced spawn settings", () => {
                    PopulationFields.Children.Add(PopHint("The character record identifies a character from the game library. Keep the value chosen during creation unless you want to replace them."));
                    PopText("Character record", p.Npc!.CharacterRecord, value => PopulationUpdate(p => p with { Npc = p.Npc! with { CharacterRecord = value } }));
                    PopText("Appearance", p.Appearance, value => PopulationUpdate(p => p with { Appearance = value }));
                    PopPolicy("Always spawned", p.Npc.AlwaysSpawned, value => PopulationUpdate(p => p with { Npc = p.Npc! with { AlwaysSpawned = value } }));
                    PopPolicy("Spawn in view", p.Npc.SpawnInView, value => PopulationUpdate(p => p with { Npc = p.Npc! with { SpawnInView = value } }));
                });
                break;
            case ElementKind.Workspot:
                PopulationFields.Children.Add(ActivityCard("\uE768", "An activity needs a character",
                    "This marker defines an animation and its position. It does not create an NPC by itself. Select a character or routine to assign it."));
                if (_populationGuideProject == s.Document.Project.Id && _populationGuideResident is { } resident && s.Document.TryGetObject(resident) is { Deleted: false } guidedResident)
                    PopulationFields.Children.Add(ActivityCard("\uE71B", Loc.F("Connect to {0}", guidedResident.Name),
                        "Both pieces are ready. Connect them to create the routine, then adjust its time of day.",
                        ActivityButton("\uE71B", "Connect character and activity", () => ConnectGuidedActivity(s, selected.Id), true)));
                PopCheck("Enabled", p.Workspot!.Enabled, value => PopulationUpdate(p => p with { Workspot = p.Workspot! with { Enabled = value } }));
                PopGroup("Check the animation", () => BuildPopulationPreview(s), true);
                PopGroup("Activity settings", () => {
                PopText("Workspot resource", p.Resource, value => PopulationUpdate(p => p with { Resource = value }));
                PopChoice("Body rig", Enum.GetNames<WorkspotBody>(), (int)p.Workspot!.Body, i => PopulationUpdate(p => p with { Workspot = p.Workspot! with { Body = (WorkspotBody)i } }));
                PopText("Markings (comma separated)", string.Join(", ", p.Workspot.Markings), value => PopulationUpdate(p => p with { Workspot = p.Workspot! with { Markings = PopNames(value) } }));
                PopCheck("Infinite activity", p.Workspot.Infinite, value => PopulationUpdate(p => p with { Workspot = p.Workspot! with { Infinite = value } }));
                PopCheck("Static workspot", p.Workspot.Static, value => PopulationUpdate(p => p with { Workspot = p.Workspot! with { Static = value } }));
                PopCheck("Snap to ground", p.Workspot.SnapToGround, value => PopulationUpdate(p => p with { Workspot = p.Workspot! with { SnapToGround = value } }));
                PopCheck("Disable bumps", p.Workspot.DisableBumps, value => PopulationUpdate(p => p with { Workspot = p.Workspot! with { DisableBumps = value } }));
                PopText("Look-at NodeRef", p.Workspot.LookAtNodeRef, value => PopulationUpdate(p => p with { Workspot = p.Workspot! with { LookAtNodeRef = value } }));
                });
                PopGroup("Advanced", () => {
                    var masters = s.Elements.Values.Where(e => e.Id != selected.Id && e.Properties.Kind == ElementKind.Workspot).OrderBy(e => e.Name).ToArray();
                    PopChoice("Master workspot", [Loc.T("None"), .. masters.Select(e => e.Name)], Array.FindIndex(masters, e => e.Id == p.Workspot.MasterSpotId) + 1,
                        i => PopulationUpdate(p => p with { Workspot = p.Workspot! with { MasterSpotId = i == 0 ? "" : masters[i - 1].Id, MasterNodeRef = "" } }));
                    PopText("External master NodeRef", p.Workspot.MasterNodeRef, value => PopulationUpdate(p => p with { Workspot = p.Workspot! with { MasterNodeRef = value, MasterSpotId = "" } }));
                    PopCheck("Enabled when master occupied", p.Workspot.EnabledWhenMasterOccupied, value => PopulationUpdate(p => p with { Workspot = p.Workspot! with { EnabledWhenMasterOccupied = value } }));
                    PopCheck("Use clipping space", p.Workspot.UseClippingSpace, value => PopulationUpdate(p => p with { Workspot = p.Workspot! with { UseClippingSpace = value } }));
                    PopNumber("Clipping orientation", p.Workspot.ClippingSpaceOrientation, -360, 360, value => PopulationUpdate(p => p with { Workspot = p.Workspot! with { ClippingSpaceOrientation = (float)value } }));
                    PopNumber("Clipping range", p.Workspot.ClippingSpaceRange, 0, 1000, value => PopulationUpdate(p => p with { Workspot = p.Workspot! with { ClippingSpaceRange = (float)value } }));
                    PopCheck("Use crowd whitelist", p.Workspot.UseCrowdWhitelist, value => PopulationUpdate(p => p with { Workspot = p.Workspot! with { UseCrowdWhitelist = value } }));
                    PopText("Crowd whitelist", string.Join(", ", p.Workspot.CrowdWhitelist), value => PopulationUpdate(p => p with { Workspot = p.Workspot! with { CrowdWhitelist = PopNames(value) } }));
                    PopCheck("Use crowd blacklist", p.Workspot.UseCrowdBlacklist, value => PopulationUpdate(p => p with { Workspot = p.Workspot! with { UseCrowdBlacklist = value } }));
                    PopText("Crowd blacklist", string.Join(", ", p.Workspot.CrowdBlacklist), value => PopulationUpdate(p => p with { Workspot = p.Workspot! with { CrowdBlacklist = PopNames(value) } }));
                });
                foreach (var owner in s.Elements.Values.Where(e => e.Properties.Community?.Entries.SelectMany(e => e.Phases).SelectMany(p => p.Periods).Any(t => t.SpotIds.Contains(selected.Id)) == true))
                    PopulationFields.Children.Add(PopButton(Loc.F("Community: {0}", owner.Name), () => s.Select(owner.Id)));
                break;
            case ElementKind.Community: BuildCommunityEditor(s, selected, p.Community!); break;
            case ElementKind.CrowdExclusion:
                PopCheck("Enabled", p.CrowdExclusion!.Enabled, value => PopulationUpdate(p => p with { CrowdExclusion = p.CrowdExclusion! with { Enabled = value } }));
                PopCheck("For blockade", p.CrowdExclusion.ForBlockade, value => PopulationUpdate(p => p with { CrowdExclusion = p.CrowdExclusion! with { ForBlockade = value } }));
                PopulationFields.Children.Add(PopHint("Move, rotate and scale the outlined volume to cover the place where pedestrians must not spawn."));
                break;
        }
        PopGroup("Technical references", () => {
            PopulationFields.Children.Add(PopHint("A NodeRef is an object's unique address in the game. Studio manages project references automatically; you only need these fields for advanced links."));
            if (selected.Element?.ReplacesNativePopulation == true || selected.Original?.PopulationId is > 0)
                PopulationFields.Children.Add(new TextBox { Header = Loc.T("NodeRef"), IsReadOnly = true, Text = $"NodeRef.x{(selected.Element?.NativePopulationId ?? selected.Original!.PopulationId):X}" });
            else if (selected.Element is not null) PopText("NodeRef", NodeReferences.Of(s.Document.Project, selected.Id), value => s.SetSelectedNodeReference(value));
        });
        if (selected.Original is not null) PopulationFields.Children.Add(PopHint("Editing these settings creates a project replacement and preserves its native links. Duplicate creates an independent copy."));
        PopGroup("Transform", () => {
            var t = selected.Transform; var angles = EulerAngles.FromQuaternion(t.Rotation);
            PopNumber("X", t.Position.X, -16000, 16000, value => s.SetTransform(t with { Position = t.Position with { X = (float)value } }));
            PopNumber("Y", t.Position.Y, -16000, 16000, value => s.SetTransform(t with { Position = t.Position with { Y = (float)value } }));
            PopNumber("Z", t.Position.Z, -16000, 16000, value => s.SetTransform(t with { Position = t.Position with { Z = (float)value } }));
            PopNumber("Yaw", angles.Yaw, -360, 360, value => s.SetTransform(t with { Rotation = (angles with { Yaw = (float)value }).ToQuaternion() }));
            PopNumber("Pitch", angles.Pitch, -360, 360, value => s.SetTransform(t with { Rotation = (angles with { Pitch = (float)value }).ToQuaternion() }));
            PopNumber("Roll", angles.Roll, -360, 360, value => s.SetTransform(t with { Rotation = (angles with { Roll = (float)value }).ToQuaternion() }));
        });
    }

    private void BuildCommunityEditor(StudioSession s, ScenePlacement selected, CommunitySettings community)
    {
        PopulationFields.Children.Add(ActivityCard("\uE902", "A daily routine",
            "Choose who lives here, when they appear and which activities they use. One resident with one time period is enough to get started."));
        PopulationFields.Children.Add(ActivityButton("\uE710", "Add resident entry…", AddPopulationEntry, community.Entries.Length == 0));
        if (community.Entries.Length == 0) return;
        _populationEntry = Math.Clamp(_populationEntry, 0, community.Entries.Length - 1);
        var entry = community.Entries[_populationEntry];
        _populationPhase = Math.Clamp(_populationPhase, 0, entry.Phases.Length - 1);
        var phase = entry.Phases[_populationPhase];
        _populationPeriod = Math.Clamp(_populationPeriod, 0, phase.Periods.Length - 1);
        var period = phase.Periods[_populationPeriod];
        var previewSpots = s.PopulationActivitySpots(period);
        if (_populationPreviewSpot is null || !previewSpots.Contains(_populationPreviewSpot)) _populationPreviewSpot = previewSpots.FirstOrDefault();
        s.PreviewPopulationActivity(selected.Id, _populationEntry, _populationPhase, _populationPeriod, _populationPreviewSpot);
        PopGroup("1 · Choose a resident", () => {
            PopChoice("Resident entry", community.Entries.Select(e => e.Name).ToArray(), _populationEntry, i => { _populationEntry = i; _populationPhase = _populationPeriod = 0; _populationEditorProperties = null; });
            PopText("Entry name", entry.Name, value => PopulationEntryUpdate(e => e with { Name = value }));
            PopText("Character record", entry.CharacterRecord, value => PopulationEntryUpdate(e => e with { CharacterRecord = value }));
            PopulationFields.Children.Add(PopHint("The character record identifies a character from the game library. Keep the value chosen during creation unless you want to replace them."));
            PopText("Appearances (comma separated)", string.Join(", ", phase.Appearances), value => PopulationPhaseUpdate(p => p with { Appearances = PopNames(value) }));
        }, true);
        PopGroup("2 · Set the time", () => {
            PopChoice("Schedule", phase.Periods.Select(p => $"{PopulationHour(p.Hour)} · {p.Quantity} NPC").ToArray(), _populationPeriod, i => { _populationPeriod = i; _populationEditorProperties = null; });
            PopulationFields.Children.Add(PopHint("Each period starts at its chosen time and lasts until the next one. A count of zero means this resident is absent during that period."));
            PopChoice("Start time", PopulationRules.Hours.Select(PopulationHour).ToArray(), PopulationRules.Hours.IndexOf(period.Hour), i => PopulationPeriodUpdate(p => p with { Hour = PopulationRules.Hours[i] }));
            PopNumber("NPC count", period.Quantity, 0, 65535, value => PopulationPeriodUpdate(p => p with { Quantity = (int)value }));
            if (phase.Periods.Length < PopulationRules.Hours.Length) PopulationFields.Children.Add(ActivityButton("\uE710", "Add time period", () => PopulationPhaseUpdate(p => p with {
                Periods = p.Periods.Add(new() { Hour = PopulationRules.Hours.First(h => p.Periods.All(t => t.Hour != h)) }) })));
            if (phase.Periods.Length > 1) PopulationFields.Children.Add(PopButton("Remove time period", () => PopulationPhaseUpdate(p => p with { Periods = p.Periods.RemoveAt(_populationPeriod) })));
        }, true);
        PopGroup("3 · Assign activities", () => {
            PopulationFields.Children.Add(PopHint("Connect an activity point to tell this resident what to do. Use the preview to check the animation's position against the scenery."));
            PopulationFields.Children.Add(ActivityButton("\uE71B", "Assign workspot in scene", () => { SetTool(EditorTool.Select); s.BeginPopulationLink(selected.Id, _populationEntry, _populationPhase, _populationPeriod); }, previewSpots.Length == 0));
            PopulationFields.Children.Add(ActivityButton("\uE710", "Create an activity for this character", () => CreateActivityForResident(selected.Id)));
            foreach (string id in previewSpots.Take(20))
            {
                var row = new Grid { ColumnSpacing = 6 };
                row.ColumnDefinitions.Add(new()); row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                row.Children.Add(ActivityButton("\uE707", s.Document.TryGetObject(id)?.Name ?? Loc.T("Missing workspot"), () => { s.Select(id); s.FrameSelection(); }));
                if (period.SpotIds.Contains(id))
                {
                    var remove = PopButton("Remove", () => PopulationPeriodUpdate(p => p with { SpotIds = p.SpotIds.Remove(id) }));
                    Grid.SetColumn(remove, 1); row.Children.Add(remove);
                }
                PopulationFields.Children.Add(row);
            }
            PopulationFields.Children.Add(PopHint(Loc.F("{0} workspots resolved for this schedule", previewSpots.Length)));
            PopCheck("Visit workspots in sequence", period.Sequence, value => PopulationPeriodUpdate(p => p with { Sequence = value }));
        }, true);
        if (previewSpots.Length > 0 && period.Quantity > 0) PopGroup("Resident activity preview", () => {
            PopulationFields.Children.Add(PopHint("This previews one resident's animation. The game controls their movement, schedule and spawning after export."));
            PopChoice("Preview workspot", previewSpots.Select(id => s.Document.GetObject(id).Name).ToArray(), Array.IndexOf(previewSpots, _populationPreviewSpot), i => {
                _populationPreviewSpot = previewSpots[i];
                s.PreviewPopulationActivity(selected.Id, _populationEntry, _populationPhase, _populationPeriod, _populationPreviewSpot);
            });
            BuildPopulationPreview(s, true);
        });
        PopGroup("Advanced routine settings", () => {
            PopulationFields.Children.Add(PopHint("A phase is an alternative set of schedules for the same resident. Keep the default phase for a simple daily routine."));
            PopChoice("Edit phase", entry.Phases.Select(p => p.Name).ToArray(), _populationPhase, i => { _populationPhase = i; _populationPeriod = 0; _populationEditorProperties = null; });
            PopChoice("Initial phase", entry.Phases.Select(p => p.Name).ToArray(), entry.Phases.Select(p => p.Name).ToList().IndexOf(entry.InitialPhase), i => PopulationEntryUpdate(e => e with { InitialPhase = e.Phases[i].Name }));
            PopulationFields.Children.Add(PopButton("Add phase", () => PopulationEntryUpdate(e => e with { Phases = e.Phases.Add(new() { Name = UniquePopulationName("phase", e.Phases.Select(p => p.Name)) }) })));
            PopText("Phase name", phase.Name, value => PopulationEntryUpdate(e => e with { InitialPhase = e.InitialPhase == e.Phases[_populationPhase].Name ? value : e.InitialPhase,
                Phases = e.Phases.SetItem(_populationPhase, e.Phases[_populationPhase] with { Name = value }) }));
            if (entry.Phases.Length > 1) PopulationFields.Children.Add(PopButton("Remove phase", () => PopulationEntryUpdate(e => {
                string removed = e.Phases[_populationPhase].Name; var phases = e.Phases.RemoveAt(_populationPhase);
                return e with { Phases = phases, InitialPhase = e.InitialPhase == removed ? phases[0].Name : e.InitialPhase };
            })));
            PopCheck("Active on start", entry.ActiveOnStart, value => PopulationEntryUpdate(e => e with { ActiveOnStart = value }));
            PopPolicy("Always spawned", phase.AlwaysSpawned, value => PopulationPhaseUpdate(p => p with { AlwaysSpawned = value }));
            PopNumber("Streaming distance (m)", community.StreamingDistance, 1, 10000, value => PopulationCommunityUpdate(c => c with { StreamingDistance = (float)value }));
            PopText("Match markings", string.Join(", ", period.Markings), value => PopulationPeriodUpdate(p => p with { Markings = PopNames(value) }));
            PopText("External workspot NodeRefs", string.Join(", ", period.ExternalSpotRefs), value => PopulationPeriodUpdate(p => p with { ExternalSpotRefs = PopNames(value) }));
            PopulationFields.Children.Add(PopButton("Remove resident entry", () => PopulationCommunityUpdate(c => c with { Entries = c.Entries.RemoveAt(_populationEntry) })));
        });
    }

    private async void AddPopulationEntry()
    {
        if (Session is not { } s || s.SelectedId is not { } id) return;
        var chosen = PopulationAsset as PopulationCharacter;
        var record = new AutoSuggestBox { Header = Loc.T("Character record"), PlaceholderText = Loc.T("Search characters or activities…"), Text = chosen?.Record ?? "" };
        var appearance = new TextBox { Header = Loc.T("Appearance"), Text = "default" };
        record.TextChanged += (_, args) => {
            if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
                record.ItemsSource = _populationCatalog?.Characters.Where(c => c.Record.Contains(record.Text, StringComparison.OrdinalIgnoreCase)).Take(80).ToArray();
        };
        record.SuggestionChosen += (_, args) => { if (args.SelectedItem is PopulationCharacter character) { record.Text = character.Record; appearance.Text = character.Appearance; } };
        var content = new StackPanel { Spacing = 8 }; content.Children.Add(record); content.Children.Add(appearance);
        var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, Title = Loc.T("Add resident entry"), Content = content,
            PrimaryButtonText = Loc.T("Add"), CloseButtonText = Loc.T("Cancel") };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || Session != s || s.SelectedId != id) return;
        PopulationCommunityUpdate(c => c with { Entries = c.Entries.Add(new() { Name = UniquePopulationName("resident", c.Entries.Select(e => e.Name)),
            CharacterRecord = record.Text.Trim(), Phases = [new() { Appearances = [appearance.Text.Trim().Length > 0 ? appearance.Text.Trim() : "default"] }] }) });
    }

    private static string UniquePopulationName(string stem, IEnumerable<string> used)
    {
        var names = used.ToHashSet(StringComparer.Ordinal);
        for (int i = 1; ; i++) if (!names.Contains(stem + i)) return stem + i;
    }
    private static string PopulationHour(string hour) => hour.StartsWith('_') ? hour == "_12_00___Noon" ? "12:00" : hour.TrimStart('_').Replace('_', ':') : Loc.T(hour);
    private static ImmutableArray<string> PopNames(string text) => [.. text.Split([',', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
    private static TextBlock PopHint(string text) => new() { Text = Loc.T(text), TextWrapping = TextWrapping.Wrap, Opacity = .75, FontSize = 12 };
    private Button PopButton(string label, Action action)
    {
        var button = new Button { Content = Loc.T(label), HorizontalAlignment = HorizontalAlignment.Stretch };
        button.Click += (_, _) => { try { action(); } catch (Exception ex) { if (Session is { } s) s.Error = ex.Message; } };
        return button;
    }
    private void PopText(string label, string value, Action<string> changed)
    {
        string? owner = _populationEditorId;
        var box = new TextBox { Header = Loc.T(label), Text = value, HorizontalAlignment = HorizontalAlignment.Stretch };
        box.LostFocus += (_, _) => { if (Session?.SelectedId == owner && _populationEditorId == owner && box.Text.Trim() != value) changed(box.Text.Trim()); };
        PopulationFields.Children.Add(box);
    }
    private void PopNumber(string label, double value, double min, double max, Action<double> changed)
    {
        string? owner = _populationEditorId;
        var box = new NumberBox { Header = Loc.T(label), Value = value, Minimum = min, Maximum = max, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        box.ValueChanged += (_, args) => { if (Session?.SelectedId == owner && _populationEditorId == owner && double.IsFinite(args.NewValue) && args.NewValue != value) changed(args.NewValue); };
        PopulationFields.Children.Add(box);
    }
    private void PopCheck(string label, bool value, Action<bool> changed)
    {
        var box = new CheckBox { Content = Loc.T(label), IsChecked = value };
        box.Click += (_, _) => changed(box.IsChecked == true); PopulationFields.Children.Add(box);
    }
    private void PopChoice(string label, string[] values, int selected, Action<int> changed)
    {
        var box = new ComboBox { Header = Loc.T(label), ItemsSource = values, SelectedIndex = selected, HorizontalAlignment = HorizontalAlignment.Stretch };
        box.SelectionChanged += (_, _) => { if (box.SelectedIndex >= 0 && box.SelectedIndex != selected) changed(box.SelectedIndex); };
        PopulationFields.Children.Add(box);
    }
    private readonly Dictionary<(string? Id, string Title), bool> _populationFolds = [];
    private void PopGroup(string title, Action build, bool expanded = false)
    {
        var parent = PopulationFields; var previous = _populationForm;
        var content = new StackPanel { Spacing = 8 };
        _populationForm = content;
        try { build(); } finally { _populationForm = previous; }
        var key = (_populationEditorId, title);
        var group = ActivityDetails(title, content, _populationFolds.GetValueOrDefault(key, expanded));
        group.Expanding += (_, _) => _populationFolds[key] = true;
        group.Collapsed += (_, _) => _populationFolds[key] = false;
        parent.Children.Add(group);
    }
    private void PopPolicy(string label, PopulationOverride value, Action<PopulationOverride> changed) =>
        PopChoice(label, [Loc.T("Game default"), Loc.T("Yes"), Loc.T("No")], (int)value, i => changed((PopulationOverride)i));

    private void BuildPopulationPreview(StudioSession s, bool resident = false)
    {
        PopCheck("Animation preview", s.PuppetEnabled, enabled => s.PuppetEnabled = enabled);
        if (!resident) PopChoice("Preview body", [Loc.T("Male"), Loc.T("Female")], (int)s.PuppetBody, i => s.PuppetBody = (NCWE.Formats.Puppets.PuppetBody)i);
        _populationPreviewStatus = PopHint(s.PuppetStatus); PopulationFields.Children.Add(_populationPreviewStatus);
        _populationPreviewChoices = new ComboBox { Header = Loc.T("Animation"), HorizontalAlignment = HorizontalAlignment.Stretch };
        _populationPreviewChoices.SelectionChanged += (_, _) => {
            int i = _populationPreviewChoices?.SelectedIndex ?? -1;
            if (i >= 0 && i < s.PuppetOptions.Length && s.PuppetOption?.Id != s.PuppetOptions[i].Id) s.ChoosePuppetAnimation(s.PuppetOptions[i].Id);
        };
        PopulationFields.Children.Add(_populationPreviewChoices);
        var controls = new Grid { ColumnSpacing = 6, RowSpacing = 6 };
        controls.ColumnDefinitions.Add(new()); controls.ColumnDefinitions.Add(new());
        controls.RowDefinitions.Add(new()); controls.RowDefinitions.Add(new());
        controls.Children.Add(ActivityButton("\uE768", "Play", () => s.PuppetPlayback.Playing = true));
        var pause = ActivityButton("\uE769", "Pause", () => s.PuppetPlayback.Playing = false); Grid.SetColumn(pause, 1); controls.Children.Add(pause);
        var restart = ActivityButton("\uE72C", "Restart", () => { s.SeekPuppet(0); s.PuppetPlayback.Playing = true; }); Grid.SetRow(restart, 1); controls.Children.Add(restart);
        var focus = ActivityButton("\uE707", "Focus", s.FramePuppet); Grid.SetRow(focus, 1); Grid.SetColumn(focus, 1); controls.Children.Add(focus);
        PopulationFields.Children.Add(controls);
        PopCheck("Loop", s.PuppetPlayback.Loop, loop => s.PuppetPlayback.Loop = loop);
    }

    private void BuildCrowdPopulationEditor(StudioSession s, string laneId, TrafficLaneState lane)
    {
        PopulationEditor.Children.Clear(); _populationPreviewStatus = null; _populationPreviewChoices = null;
        PopulationSelectionSection.Header = Loc.T("Pedestrian population");
        PopulationFields.Children.Add(PopHint(laneId + " · " + lane.Length.ToString("0.0") + " m"));
        if (!lane.IsPavement)
        {
            PopulationFields.Children.Add(PopHint("Select a pedestrian route to edit its population.")); return;
        }
        PopulationFields.Children.Add(PopHint("Set the desired number of pedestrians along this route for each time of day. The game also applies its crowd budget."));
        PopulationFields.Children.Add(PopButton("Choose crowd profile", () => {
            PopulationWorkspaceTabs.SelectedItem = PopulationProfilesTab;
            RefreshCrowdProfiles();
        }));
        if (lane.Crowd is not { Fragments.Length: > 0 } crowd)
        {
            PopulationFields.Children.Add(PopHint("This route has no crowd profile. Connect it to a populated pedestrian route or assign a profile.")); return;
        }
        for (int i = 0; i < CrowdLaneSettings.Hours.Length; i++)
        {
            int period = i;
            PopNumber(CrowdLaneSettings.Hours[i], crowd.Slots(i), 0, 100000, value => { if (s.SelectedLane == laneId) s.SetCrowdSlots(period, (float)value); });
        }
        PopulationFields.Children.Add(PopButton("Clear pedestrian population", () => {
            if (s.SelectedLane != laneId) return;
            // Each period is independently editable. The bulk action is committed below as one undo.
            s.ClearSelectedCrowd();
        }));
        foreach (var fragment in crowd.Fragments)
            PopulationFields.Children.Add(PopHint(Loc.F("Profile {0} · {1:0}–{2:0}% of route", fragment.ProfileId is { } id ? s.Document.Project.Changes.CrowdProfiles.GetValueOrDefault(id)?.Name ?? id : fragment.Profile.ToString(), fragment.Start * 100, fragment.End * 100)));
    }
}
