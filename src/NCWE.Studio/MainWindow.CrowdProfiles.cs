// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NCWE.Core;
using NCWE.Formats;

namespace NCWE.Studio;

public sealed partial class MainWindow
{
    private object? _crowdProfilesVersion;
    private bool _crowdProfilesSync;
    private int _crowdProfilePeriod;
    private readonly Dictionary<(string Profile, string Section), bool> _crowdProfileSections = new();
    private sealed record CrowdProfileRow(CrowdProfile Profile, string Label, bool Editable)
    { public override string ToString() => Label; }

    private void OnCrowdProfileSearch(object sender, TextChangedEventArgs e) { if (CrowdProfileList is not null) RefreshCrowdProfiles(); }
    private void OnCrowdProfileSelection(object sender, SelectionChangedEventArgs e)
    { if (!_crowdProfilesSync) { _crowdProfilePeriod = 0; BuildCrowdProfileEditor(); } }

    private void RefreshCrowdProfiles()
    {
        if (Session is not { } s || CrowdProfileList is null) return;
        _crowdProfilesVersion = s.Document.Project.Changes.CrowdProfiles;
        string? selected = (CrowdProfileList.SelectedItem as CrowdProfileRow)?.Profile.Id;
        string query = CrowdProfileSearch.Text.Trim();
        var project = s.Document.Project.Changes.CrowdProfiles;
        var rows = project.Values.OrderBy(p => p.Name).Select(p => new CrowdProfileRow(p, "★ " + p.Name, true))
            .Concat(s.NativeCrowdProfiles.Where(p => p.Kind == "Pedestrian" && !project.ContainsKey(p.Profile.Id)).Select(p => new CrowdProfileRow(p.Profile, p.Label, false)))
            .Where(p => p.Label.Contains(query, StringComparison.OrdinalIgnoreCase) || p.Profile.Periods.Any(t => t.Characters.Any(c => c.Record.Contains(query, StringComparison.OrdinalIgnoreCase))))
            .ToArray();
        _crowdProfilesSync = true;
        CrowdProfileList.ItemsSource = rows;
        CrowdProfileList.SelectedItem = rows.FirstOrDefault(p => p.Profile.Id == selected) ?? rows.FirstOrDefault();
        _crowdProfilesSync = false;
        BuildCrowdProfileEditor();
    }

    private void BuildCrowdProfileEditor()
    {
        CrowdProfileEditor.Children.Clear();
        if (Session is not { } s || CrowdProfileList.SelectedItem is not CrowdProfileRow row) return;
        var profile = row.Profile; string id = profile.Id;
        StackPanel fields = CrowdProfileEditor;
        void Details(string title, Action build)
        {
            var parent = fields;
            fields = new StackPanel { Spacing = 8 };
            build();
            var section = ActivityDetails(title, fields, _crowdProfileSections.GetValueOrDefault((id, title)));
            section.Expanding += (_, _) => _crowdProfileSections[(id, title)] = true;
            section.Collapsed += (_, _) => _crowdProfileSections[(id, title)] = false;
            fields = parent;
            fields.Children.Add(section);
        }
        void Update(Func<CrowdProfile, CrowdProfile> change)
        {
            if ((CrowdProfileList.SelectedItem as CrowdProfileRow)?.Profile.Id != id || Session != s) return;
            try { s.Document.UpdateCrowdProfile(change(s.Document.Project.Changes.CrowdProfiles.GetValueOrDefault(id) ?? profile)); }
            catch (Exception ex) { s.Error = ex.Message; }
        }
        void Button(string text, Action action) => fields.Children.Add(ActivityButton("\uE8FD", text, () => { try { action(); } catch (Exception ex) { s.Error = ex.Message; } }));
        if (s.SelectedLaneState is { IsPavement: true })
            Button("Assign to selected route", () => s.AssignCrowdProfile((uint)(profile.SourceIndex ?? profile.TemplateIndex), row.Editable ? id : null));
        Button("Duplicate as project profile", () => {
            var copy = profile with { Id = "crowd:" + Guid.NewGuid().ToString("N"), Name = profile.Name + " " + Loc.T("Copy"),
                TemplateIndex = profile.SourceIndex ?? profile.TemplateIndex, SourceIndex = null };
            s.Document.UpdateCrowdProfile(copy); RefreshCrowdProfiles();
            CrowdProfileList.SelectedItem = CrowdProfileList.Items.OfType<CrowdProfileRow>().First(p => p.Profile.Id == copy.Id);
        });
        if (!row.Editable)
        {
            CrowdProfileEditor.Children.Add(PopHint("Duplicate a profile to customize only your routes. Editing a city profile affects every route that uses it."));
            Button("Edit city profile", () => s.Document.UpdateCrowdProfile(profile));
        }
        else
        {
            var name = new TextBox { Header = Loc.T("Name"), Text = profile.Name };
            name.LostFocus += (_, _) => { if (name.Text.Trim() != profile.Name) Update(p => p with { Name = name.Text.Trim() }); };
            CrowdProfileEditor.Children.Add(name);
            Button(profile.SourceIndex.HasValue ? "Revert city profile" : "Remove profile", () => s.Document.RemoveCrowdProfile(id));
        }
        var time = new ComboBox { Header = Loc.T("Time of day"), ItemsSource = CrowdLaneSettings.Hours.Select(Loc.T).ToArray(), SelectedIndex = _crowdProfilePeriod, HorizontalAlignment = HorizontalAlignment.Stretch };
        time.SelectionChanged += (_, _) => { if (time.SelectedIndex >= 0 && time.SelectedIndex != _crowdProfilePeriod) { _crowdProfilePeriod = time.SelectedIndex; BuildCrowdProfileEditor(); } };
        CrowdProfileEditor.Children.Add(time);
        int period = _crowdProfilePeriod; var settings = profile.Periods[period];
        void Period(Func<CrowdProfilePeriod, CrowdProfilePeriod> change) => Update(p => p with { Periods = p.Periods.SetItem(period, change(p.Periods[period])) });
        void Number(string title, float value, float maximum, Action<float> changed)
        {
            var control = new NumberBox { Header = Loc.T(title), Value = Math.Round(value, 4), Minimum = 0, Maximum = maximum, IsEnabled = row.Editable, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
            control.ValueChanged += (_, args) => { if (double.IsFinite(args.NewValue) && (float)args.NewValue != value) changed((float)args.NewValue); };
            fields.Children.Add(control);
        }
        void Check(string title, bool value, Action<bool> changed)
        {
            var control = new CheckBox { Content = Loc.T(title), IsChecked = value, IsEnabled = row.Editable };
            control.Click += (_, _) => changed(control.IsChecked == true); fields.Children.Add(control);
        }
        fields.Children.Add(PopHint("Density controls how busy the route is. Workspot usage ranges from 0 to 1: higher values let more pedestrians use nearby activities. The game still limits the crowd size."));
        Number("Density multiplier", settings.Density, 1000, value => Period(p => p with { Density = value }));
        Number("Workspot usage", settings.WorkspotsUsage, 1, value => Period(p => p with { WorkspotsUsage = value }));
        if (row.Editable) Button("Copy this period to all hours", () => Update(p => p with { Periods = [settings, settings, settings, settings] }));
        Details("Character pool", () => Pool(false, settings.Characters));
        Details("Reduced character pool", () => Pool(true, settings.ReducedCharacters));
        Details("Advanced", () => {
            Check("Override regional density", settings.Override, value => Period(p => p with { Override = value }));
            Check("Use density preset", settings.UseDensityPreset, value => Period(p => p with { UseDensityPreset = value }));
            if (settings.UseDensityPreset)
            {
                var preset = new TextBox { Header = Loc.T("Density preset"), Text = settings.DensityPreset, IsEnabled = row.Editable };
                preset.LostFocus += (_, _) => { if (preset.Text.Trim() != settings.DensityPreset) Period(p => p with { DensityPreset = preset.Text.Trim() }); };
                fields.Children.Add(preset);
            }
        });

        void Pool(bool reduced, ImmutableArray<CrowdCharacter> characters)
        {
            fields.Children.Add(PopHint("These characters can appear on the route. A higher weight makes a character more likely than the others; it is not a fixed number of people."));
            for (int i = 0; i < characters.Length; i++)
            {
                int at = i; var c = characters[i];
                var grid = new Grid { ColumnSpacing = 4 }; grid.ColumnDefinitions.Add(new()); grid.ColumnDefinitions.Add(new() { Width = new GridLength(88) }); grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                var record = new TextBlock { Text = c.Record.Length > 0 ? c.Record.Replace("Character.", "") : Loc.T("Empty native entry"), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
                var weight = new NumberBox { Value = c.Weight, Minimum = 0, Maximum = 100000, IsEnabled = row.Editable };
                weight.ValueChanged += (_, args) => { if (double.IsFinite(args.NewValue) && (float)args.NewValue != c.Weight) Period(p => reduced
                    ? p with { ReducedCharacters = p.ReducedCharacters.SetItem(at, c with { Weight = (float)args.NewValue }) }
                    : p with { Characters = p.Characters.SetItem(at, c with { Weight = (float)args.NewValue }) }); };
                grid.Children.Add(record); Grid.SetColumn(weight, 1); grid.Children.Add(weight);
                if (row.Editable)
                {
                    var remove = PopButton("×", () => Period(p => reduced ? p with { ReducedCharacters = p.ReducedCharacters.RemoveAt(at) } : p with { Characters = p.Characters.RemoveAt(at) }));
                    Grid.SetColumn(remove, 2); grid.Children.Add(remove);
                }
                fields.Children.Add(grid);
            }
            if (!row.Editable) return;
            var search = new AutoSuggestBox { PlaceholderText = Loc.T("Add character…") };
            search.TextChanged += (_, args) => { if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput) search.ItemsSource = _populationCatalog?.Characters.Where(c => c.Record.Contains(search.Text, StringComparison.OrdinalIgnoreCase)).Take(50).ToArray(); };
            search.SuggestionChosen += (_, args) => { if (args.SelectedItem is PopulationCharacter c) search.Text = c.Record; };
            fields.Children.Add(search);
            Button(reduced ? "Add reduced character" : "Add crowd character", () => {
                PopulationRules.Record(search.Text.Trim());
                var c = new CrowdCharacter(search.Text.Trim()); c.Validated();
                Period(p => reduced ? p with { ReducedCharacters = p.ReducedCharacters.Add(c) } : p with { Characters = p.Characters.Add(c) });
            });
        }
    }
}
