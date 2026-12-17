// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.Windows.Storage.Pickers;
using NCWE.Core;
using NCWE.Export;
using NCWE.Studio.Session;
using NCWE.Studio.Viewport;
using Windows.ApplicationModel.DataTransfer;

namespace NCWE.Studio;

public sealed partial class MainWindow
{
    private string? _nodeReferenceId;
    private readonly Dictionary<(object Index, string Id), string> _nodeReferenceCache = [];
    private readonly HashSet<(object Index, string Id)> _nodeReferencePending = [];

    private async void ShowNodeReference(StudioSession s, ScenePlacement? selected)
    {
        bool editable = selected?.Added is not null || selected?.Element is { Properties.Kind: not (ElementKind.NativeInteraction or ElementKind.CustomSound or ElementKind.Interior or ElementKind.Zone) };
        bool source = selected?.Original is { QuestPrefabRef: not 0 };
        _nodeReferenceId = editable || source ? selected!.Id : null;
        NodeReferenceSection.Visibility = _nodeReferenceId is null ? Visibility.Collapsed : Visibility.Visible;
        if (_nodeReferenceId is null) return;
        NodeReferenceBox.IsReadOnly = !editable || s.SelectedIds.Count != 1;
        GenerateNodeReferenceButton.IsEnabled = !NodeReferenceBox.IsReadOnly;
        if (editable)
        {
            NodeReferenceBox.Text = NodeReferences.Of(s.Document.Project, selected!.Id);
            NodeReferenceNote.Text = Loc.T("Unique reference for this prop. NIF resolves it after native export and a game restart.");
            return;
        }
        NodeReferenceBox.Text = $"0x{selected!.Original!.QuestPrefabRef:x16}";
        NodeReferenceNote.Text = Loc.T("Existing game reference (read-only).");
        if (s.Index is not { } index) return;
        var key = ((object)index, selected.Id);
        if (_nodeReferenceCache.TryGetValue(key, out var cached)) { NodeReferenceBox.Text = cached; return; }
        if (!_nodeReferencePending.Add(key)) return;
        try
        {
            var reference = await Task.Run(() => index.ReadNodeReference(selected.Original.Source));
            string value = reference ?? $"0x{selected.Original.QuestPrefabRef:x16}";
            _nodeReferenceCache[key] = value;
            if (Session == s && _nodeReferenceId == selected.Id)
            {
                NodeReferenceBox.Text = value;
                if (reference is null) NodeReferenceNote.Text = Loc.T("The sector exposes only the reference hash; its original text is unavailable.");
            }
        }
        catch (Exception ex) { if (Session == s && _nodeReferenceId == selected.Id) NodeReferenceNote.Text = ex.Message; }
        finally { _nodeReferencePending.Remove(key); }
    }
    private void OnNodeReferenceCommit(object sender, RoutedEventArgs e)
    {
        if (!_updatingInspector && !NodeReferenceBox.IsReadOnly && Session is { } s && s.SelectedId == _nodeReferenceId
            && NodeReferenceBox.Text.Trim() != NodeReferences.Of(s.Document.Project, _nodeReferenceId!))
            s.SetSelectedNodeReference(NodeReferenceBox.Text);
    }
    private void OnNodeReferenceKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter) { OnNodeReferenceCommit(sender, e); e.Handled = true; }
    }
    private void OnGenerateNodeReference(object sender, RoutedEventArgs e)
    {
        if (Session is { Selected: { } selected } s) s.SetSelectedNodeReference(NodeReferences.Generated(s.Document.Project.Id, selected.Id, selected.Name));
    }
    private void OnCopyNodeReference(object sender, RoutedEventArgs e) => CopyNifText(NodeReferenceBox.Text);
    private static void CopyNifText(string text) { var data = new DataPackage(); data.SetText(text); Clipboard.SetContent(data); }

    private async void OnAddNif(object sender, RoutedEventArgs e)
    {
        if (Session is not { } s) return;
        var choice = new ComboBox { ItemsSource = NifCatalog.Types.Select(t => Loc.T(t.Name)).ToArray(), SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(new TextBlock { Text = Loc.T("Choose an interaction, then click its animation position in the viewport. NIF and its dependencies must be installed to play it in-game."), TextWrapping = TextWrapping.Wrap, MaxWidth = 420 });
        content.Children.Add(choice);
        var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, Title = Loc.T("Native interaction (NIF)"), Content = content, PrimaryButtonText = Loc.T("Place"), CloseButtonText = Loc.T("Cancel") };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || Session != s) return;
        var type = NifCatalog.Types[choice.SelectedIndex];
        SetTool(EditorTool.Element); s.ArmElement(new(type.Name, new(ElementKind.NativeInteraction) { Interaction = new(type.Id) }));
    }

    private async void OnNifHelpers(object sender, RoutedEventArgs e)
    {
        if (Session is not { } s) return;
        try
        {
            string? path = null;
            if (s.Index is { } index)
            {
                string folder = System.IO.Path.Combine(index.GameDirectory, "bin/x64/plugins/cyber_engine_tweaks/mods/entSpawner/data/favorite");
                if (Directory.Exists(folder)) path = Directory.EnumerateFiles(folder, "NIF_*.json").Order(StringComparer.Ordinal).LastOrDefault();
            }
            path ??= await PickFile(PickerLocationId.Downloads, [".json"]);
            if (path is null || Session != s) return;
            var helpers = NifPlacementHelper.Read(await File.ReadAllTextAsync(path));
            if (helpers.Length == 0) throw new InvalidDataException("No supported NIF placement helper in this favorites file.");
            var choice = new ComboBox { ItemsSource = helpers.Select(h => h.Name).ToArray(), SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
            var content = new StackPanel { Spacing = 12 };
            content.Children.Add(new TextBlock { Text = Loc.T("The helper places the interaction and its props together, assigns their NodeRefs and links them. Keep the group together when moving or rotating it."), TextWrapping = TextWrapping.Wrap, MaxWidth = 420 });
            content.Children.Add(choice);
            var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, Title = Loc.T("NIF placement helpers"), Content = content, PrimaryButtonText = Loc.T("Place group"), CloseButtonText = Loc.T("Cancel") };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || Session != s) return;
            var helper = helpers[choice.SelectedIndex];
            SetTool(EditorTool.Element); s.ArmElement(new(helper.Name, new(ElementKind.NativeInteraction) { Interaction = new(helper.Type) }) { NifHelper = helper });
        }
        catch (Exception ex) { s.Error = ex.Message; }
    }

    private async void OnImportNif(object sender, RoutedEventArgs e)
    {
        if (Session is not { } s) return;
        try { if (await PickFile(PickerLocationId.DocumentsLibrary, [".json"]) is { } path && Session == s) s.ImportNif(await File.ReadAllTextAsync(path)); }
        catch (Exception ex) { s.Error = ex.Message; }
    }
    private async void OnExportNif(object sender, RoutedEventArgs e)
    {
        if (Session is not { } s) return;
        try
        {
            if (await PickSaveFile(PickerLocationId.DocumentsLibrary, $"ncwe_{s.Document.Project.Id:N}", "NIF project", [".json"]) is not { } path || Session != s) return;
            NifExporter.Write(s.Document.Project, path);
            s.Status = Loc.T("NIF project exported. The full ArchiveXL export includes this file and the props together.");
        }
        catch (Exception ex) { s.Error = ex.Message; }
    }

    private sealed record NifPropChoice(string Id, string Name) { public override string ToString() => Name; }
    private readonly Dictionary<(string Id, string Title), bool> _nifFolds = [];
    private void ShowNifSettings(StudioSession s, ScenePlacement? selected)
    {
        var nif = selected?.ElementProperties?.Interaction;
        NifSection.Visibility = nif is null ? Visibility.Collapsed : Visibility.Visible;
        NifSettingsPanel.Children.Clear();
        if (nif is null || selected?.Element is not { } element) return;
        NifSection.Header = selected.Name;
        string id = selected.Id; var type = NifCatalog.Get(nif.Type); var settings = nif.Settings();
        var panel = NifSettingsPanel;
        void Apply(Func<NifInteraction, NifInteraction> change)
        {
            if (s.SelectedId != id || s.SelectedElementProperties is not { Interaction: { } current } props) return;
            try { s.UpdateSelectedElement(props with { Interaction = change(current) }, "Edit NIF interaction"); }
            catch (Exception ex) { s.Error = ex.Message; }
        }
        void Group(string title, Action build, bool expanded = false)
        {
            var parent = panel; panel = new StackPanel { Spacing = 8 };
            build(); var content = panel; panel = parent;
            var key = (id, title);
            var group = ActivityDetails(title, content, _nifFolds.GetValueOrDefault(key, expanded));
            group.Expanding += (_, _) => _nifFolds[key] = true;
            group.Collapsed += (_, _) => _nifFolds[key] = false;
            panel.Children.Add(group);
        }
        void Number(string label, double value, double min, double max, Action<double> change)
        {
            var box = new NumberBox { Header = Loc.T(label), Value = value, Minimum = min, Maximum = max, SmallChange = .1, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
            box.ValueChanged += (_, e) => { if (s.SelectedId == id && double.IsFinite(e.NewValue) && e.NewValue != value) change(e.NewValue); };
            panel.Children.Add(box);
        }
        var name = new TextBox { Header = Loc.T("Name"), Text = selected.Name };
        name.LostFocus += (_, _) => { if (s.SelectedId == id && name.Text.Trim() != selected.Name) s.RenameSelectedElement(name.Text.Trim()); };
        panel.Children.Add(name);
        var move = ActivityButton("\uE7C2", "Move", () => SetTool(EditorTool.Move));
        var rotate = ActivityButton("\uE7AD", "Rotate", () => SetTool(EditorTool.Rotate));
        var tools = new Grid { ColumnSpacing = 6 };
        tools.ColumnDefinitions.Add(new()); tools.ColumnDefinitions.Add(new()); tools.Children.Add(move); Grid.SetColumn(rotate, 1); tools.Children.Add(rotate);
        panel.Children.Add(ActivityCard("\uE707", "1 · Position the interaction",
            type.Workspot ? "Move the marker to the animation's starting point. Rotate its arrow to choose the facing direction. Check the body against your furniture in the preview below."
                : "Move the marker to where the player should see the interaction prompt.", tools));
        if (type.Workspot) panel.Children.Add(ActivityButton("\uE768", "Check the animation", () => { PuppetSection.IsExpanded = true; PuppetSection.StartBringIntoView(); }));
        if (nif.ObjectLinks.Count > 0)
            panel.Children.Add(ActivityButton("\uE71B", "Select interaction and linked objects", () => s.SelectMany(nif.ObjectLinks.Values.Where(link => s.Document.TryGetObject(link) is { Deleted: false }).Append(id).Distinct().ToArray())));
        if (s.SelectedIds.Count > 1) panel.Children.Add(PopHint("Move or rotate this selection together to keep the interaction aligned with its props."));
        Group("Exact position and rotation", () => {
            var t = selected.Transform; var angles = EulerAngles.FromQuaternion(t.Rotation);
            Number("X", t.Position.X, -16000, 16000, value => s.SetTransform(t with { Position = t.Position with { X = (float)value } }));
            Number("Y", t.Position.Y, -16000, 16000, value => s.SetTransform(t with { Position = t.Position with { Y = (float)value } }));
            Number("Z", t.Position.Z, -16000, 16000, value => s.SetTransform(t with { Position = t.Position with { Z = (float)value } }));
            Number("Yaw", angles.Yaw, -360, 360, value => s.SetTransform(t with { Rotation = (angles with { Yaw = (float)value }).ToQuaternion() }));
            Number("Pitch", angles.Pitch, -360, 360, value => s.SetTransform(t with { Rotation = (angles with { Pitch = (float)value }).ToQuaternion() }));
            Number("Roll", angles.Roll, -360, 360, value => s.SetTransform(t with { Rotation = (angles with { Roll = (float)value }).ToQuaternion() }));
        });
        if (type.Fields.Any(f => f.Kind != "reference")) Group("Action options", () => {
            foreach (var field in type.Fields.Where(f => f.Kind != "reference"))
            {
                if (field.Kind == "boolean")
                {
                    var box = new CheckBox { Content = Loc.T(field.Label), IsChecked = settings[field.Key]!.GetValue<bool>() };
                    box.Click += (_, _) => Apply(n => n.WithSetting(field.Key, JsonValue.Create(box.IsChecked == true))); panel.Children.Add(box);
                }
                else if (field.Kind == "choice")
                {
                    int initial = settings[field.Key]!.GetValue<int>() - (int)field.Min;
                    var box = new ComboBox { Header = Loc.T(field.Label), ItemsSource = field.Choices!.Select(Loc.T).ToArray(), SelectedIndex = initial, HorizontalAlignment = HorizontalAlignment.Stretch };
                    box.SelectionChanged += (_, _) => { if (box.SelectedIndex >= 0 && box.SelectedIndex != initial) Apply(n => n.WithSetting(field.Key, JsonValue.Create(box.SelectedIndex + (int)field.Min))); };
                    panel.Children.Add(box);
                }
                else Number(field.Label, settings[field.Key]!.GetValue<double>(), field.Min, field.Max, v => Apply(n => n.WithSetting(field.Key, JsonValue.Create(v))));
            }
        }, true);
        var references = type.Fields.Where(f => f.Kind == "reference" && (f.When is null || settings[f.When]?.GetValue<bool>() == true)).ToArray();
        if (references.Length > 0) Group("2 · Connect the objects", () => {
            panel.Children.Add(PopHint("Choose the actual objects this action will use. Studio connects their unique references for you. Add missing furniture from Add, then return here."));
            foreach (var field in references)
            {
                nif.ObjectLinks.TryGetValue(field.Key, out var linked);
                var choices = new[] { new NifPropChoice("", Loc.T("Choose a project object…")) }.Concat(s.Document.Project.Changes.Added.Values.Select(a => new NifPropChoice(a.Id, a.Name)))
                    .Concat(s.Elements.Values.Where(e => e.Properties.Kind is ElementKind.Entity or ElementKind.Door).Select(e => new NifPropChoice(e.Id, e.Name))).ToArray();
                var combo = new ComboBox { Header = Loc.T(field.Label), ItemsSource = choices, SelectedItem = choices.FirstOrDefault(c => c.Id == linked) ?? choices[0], HorizontalAlignment = HorizontalAlignment.Stretch };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(combo, "NifProp_" + field.Key);
                combo.SelectionChanged += (_, _) => {
                    if (s.SelectedId != id || combo.SelectedItem is not NifPropChoice choice) return;
                    try { if (choice.Id.Length > 0) s.Document.LinkNifProp(id, field.Key, choice.Id); else Apply(n => n.WithSetting(field.Key, JsonValue.Create(""))); }
                    catch (Exception ex) { s.Error = ex.Message; }
                };
                panel.Children.Add(combo);
                string external = settings[field.Key]?.GetValue<string>() ?? "";
                bool found = linked is not null && s.Document.TryGetObject(linked) is { Deleted: false };
                panel.Children.Add(PopHint(found ? "Connected" : external.Length > 0 ? "Using an external object reference." : field.Required ? "Required: choose an object before export." : "Optional"));
            }
        }, true);
        else panel.Children.Add(ActivityCard("\uE73E", "Object links complete", type.Workspot
            ? "This action needs no linked objects with its current options. Continue with the animation preview."
            : "This action has no character animation. Position the prompt, then review the export."));
        Group("Prompt and interaction range", () => {
            panel.Children.Add(PopHint("The prompt is the icon the player sees in-game. Visibility range controls when it appears; interaction range controls how close V must be to use it."));
            Number("Icon visibility range (m)", nif.IconRange, .01, 1000, v => Apply(n => n with { IconRange = (float)v }));
            Number("Interaction range (m)", nif.InteractionRange, .01, 1000, v => Apply(n => n with { InteractionRange = (float)v }));
            Number("Interaction angle (degrees)", nif.InteractionAngle, .01, 180, v => Apply(n => n with { InteractionAngle = (float)v }));
            Number("Icon offset X (m)", nif.IconOffset.X, -1000, 1000, v => Apply(n => n with { IconOffset = n.IconOffset with { X = (float)v } }));
            Number("Icon offset Y (m)", nif.IconOffset.Y, -1000, 1000, v => Apply(n => n with { IconOffset = n.IconOffset with { Y = (float)v } }));
            Number("Icon offset Z (m)", nif.IconOffset.Z, -1000, 1000, v => Apply(n => n with { IconOffset = n.IconOffset with { Z = (float)v } }));
        });
        Group("Technical references", () => {
            panel.Children.Add(PopHint("A NodeRef is an object's unique address in the game. Studio manages project references automatically; you only need these fields for advanced links."));
            foreach (var field in references)
            {
                string value = nif.ObjectLinks.TryGetValue(field.Key, out var linked) ? NodeReferences.Of(s.Document.Project, linked) : settings[field.Key]?.GetValue<string>() ?? "";
                var text = new TextBox { Header = Loc.T(field.Label) + " · NodeRef", Text = value, PlaceholderText = "$/mod/#prop", MaxLength = 250 };
                text.LostFocus += (_, _) => { if (text.Text.Trim() != value) Apply(n => n.WithSetting(field.Key, JsonValue.Create(text.Text.Trim()))); };
                panel.Children.Add(text);
            }
            if (type.Workspot) panel.Children.Add(ActivityButton("\uE8C8", "Copy workspot transform", () => {
                if (s.Selected?.Element is not { } current || current.Id != id) return;
                var p = current.Transform.Position; var a = EulerAngles.FromQuaternion(current.Transform.Rotation);
                CopyNifText(new JsonObject {
                    ["workspotPosition"] = new JsonObject { ["x"] = p.X, ["y"] = p.Y, ["z"] = p.Z },
                    ["workspotRotation"] = new JsonObject { ["roll"] = a.Roll, ["pitch"] = a.Pitch, ["yaw"] = a.Yaw }
                }.ToJsonString(new() { WriteIndented = true }));
            }));
        });
        panel.Children.Add(ActivityButton("\uEDE1", "Review and export", () => NifWorkspaceTabs.SelectedItem = NifProjectTab));
    }
}
