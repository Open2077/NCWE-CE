// SPDX-License-Identifier: GPL-3.0-only
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using NCWE.Core;
using NCWE.Studio.Session;
using NCWE.Studio.Viewport;

namespace NCWE.Studio;

public sealed partial class MainWindow
{
    private ElementProperties? _shownSpawnPoint;
    private string? _shownSpawnPointId;

    private void OnPlaceSpawnPoint(object sender, RoutedEventArgs e)
    {
        if (Session is not { } s) return;
        SetTool(EditorTool.Element);
        s.ArmElement(new StudioSession.ElementStamp(Loc.T("Spawn point"), ElementProperties.Preset(ElementKind.SpawnPoint)));
        UpdateAddSelection();
    }

    private void OnElementPlaced(StudioSession.ElementStamp stamp)
    {
        // A spawn point places once: back to Move, so the marker is dragged into place
        // instead of the next click adding another one.
        if (stamp.Properties.Kind == ElementKind.SpawnPoint) SetTool(EditorTool.Move);
    }

    private void ShowSpawnPointEditor(StudioSession session, ScenePlacement? selected)
    {
        var p = selected?.ElementProperties;
        bool show = p?.Kind == ElementKind.SpawnPoint;
        SpawnPointSection.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show) { _shownSpawnPoint = null; _shownSpawnPointId = null; return; }
        SpawnPointEditor.IsHitTestVisible = selected!.CanEdit && !selected.Deleted && !session.Document.ReadOnly;
        if (p == _shownSpawnPoint && selected.Id == _shownSpawnPointId) return;
        _shownSpawnPoint = p; _shownSpawnPointId = selected.Id;
        SpawnPointEditor.Children.Clear();
        var settings = p!.SpawnPoint ?? new SpawnPointSettings();
        var id = selected.Id;

        void Apply(Func<SpawnPointSettings, SpawnPointSettings> change, string undoName = "Edit spawn point")
        {
            if (Session is not { Selected: { } item } s || item.Id != id || item.ElementProperties is not { } current) return;
            var next = change(current.SpawnPoint ?? new SpawnPointSettings());
            if (!s.UpdateSelectedElement(current with { SpawnPoint = next }, Loc.T(undoName))) return;
            _shownSpawnPoint = null; _shownSpawnPointId = null;
            ShowSpawnPointEditor(s, s.Selected);   // the tag list changed shape: rebuild the section now
        }

        SpawnPointEditor.Children.Add(new TextBlock
        {
            Text = Loc.T("Exported as worldStaticMarkerNode (worldSpawnPointMarker) in an AlwaysLoaded sector. Use the gizmo to position and rotate (+Y faces forward)."),
            Style = (Style)Application.Current.Resources["HintStyle"],
            TextWrapping = TextWrapping.Wrap
        });

        // Tag input row + list of current tags with remove buttons.
        var addRow = new Grid { ColumnSpacing = 6 };
        addRow.ColumnDefinitions.Add(new ColumnDefinition());
        addRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var tagBox = new TextBox { PlaceholderText = Loc.T("Tag, e.g. q000_spwn_start") };
        void AddTag()
        {
            var text = tagBox.Text.Trim();
            if (text.Length == 0) return;
            Apply(sp => sp with { Tags = (sp.Tags.IsDefault ? [] : sp.Tags).Add(text) }, "Add spawn tag");
        }
        tagBox.KeyDown += (_, args) => { if (args.Key == Windows.System.VirtualKey.Enter) { AddTag(); args.Handled = true; } };
        var addBtn = new Button { Content = Loc.T("Add") };
        addBtn.Click += (_, _) => AddTag();
        Grid.SetColumn(addBtn, 1);
        addRow.Children.Add(tagBox);
        addRow.Children.Add(addBtn);
        SpawnPointEditor.Children.Add(addRow);

        if (!settings.Tags.IsDefaultOrEmpty)
        {
            var list = new StackPanel { Spacing = 4 };
            foreach (var tag in settings.Tags)
            {
                string captured = tag;
                var row = new Grid { ColumnSpacing = 6 };
                row.ColumnDefinitions.Add(new ColumnDefinition());
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var label = new TextBlock { Text = captured, FontFamily = (Microsoft.UI.Xaml.Media.FontFamily)Application.Current.Resources["MonoFont"], FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
                var remove = new Button { Content = "×", Padding = new Thickness(6, 2, 6, 2), MinWidth = 28 };
                ToolTipService.SetToolTip(remove, Loc.F("Remove tag {0}", captured));
                remove.Click += (_, _) => Apply(sp => sp with { Tags = sp.Tags.RemoveAll(t => string.Equals(t, captured, StringComparison.Ordinal)) }, "Remove spawn tag");
                Grid.SetColumn(remove, 1);
                row.Children.Add(label);
                row.Children.Add(remove);
                list.Children.Add(row);
            }
            SpawnPointEditor.Children.Add(list);
        }

        var enabledBox = new CheckBox { Content = Loc.T("Enabled"), IsChecked = settings.Enabled };
        enabledBox.Click += (_, _) => Apply(sp => sp with { Enabled = enabledBox.IsChecked == true }, "Toggle spawn point");
        SpawnPointEditor.Children.Add(enabledBox);
    }
}
