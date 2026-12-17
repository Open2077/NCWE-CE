// SPDX-License-Identifier: GPL-3.0-only
using Microsoft.UI.Xaml;
using Microsoft.Windows.Storage.Pickers;

namespace NCWE.Studio;

// The UV editor beside the 3D view (UvEditor/UvEditorPane): Window ▸ UV editor (Ctrl+Shift+U), or
// the mesh edit panel's button, which starts editing the selected mesh when none is.
public sealed partial class MainWindow
{
    private bool _uvEditorWired;

    internal UvEditor.UvEditorPane UvPane => UvEditor;

    private void OnUvEditorMenu(object sender, RoutedEventArgs e) => SetUvEditorOpen(!UvEditor.IsOpen);

    private void OnOpenUvEditor(object sender, RoutedEventArgs e) => SetUvEditorOpen(true);

    internal bool SetUvEditorOpen(bool open)
    {
        if (_viewport is not { } v) return false;
        var s = v.Session;
        if (!_uvEditorWired)
        {
            _uvEditorWired = true;
            UvEditor.Session = () => _viewport?.Session;
            UvEditor.Closed = () => SetUvEditorOpen(false);
            UvEditor.PickImage = () => PickFile(PickerLocationId.PicturesLibrary, [".png", ".jpg", ".jpeg", ".tga", ".bmp", ".webp", ".tif", ".tiff"]);
            UvEditorSizer.Dragged += delta =>
            {
                double next = Math.Clamp(UvEditorColumn.ActualWidth - delta, 280, Math.Max(280, Root.ActualWidth - SidebarColumn.ActualWidth - 360));
                UvEditorColumn.Width = new GridLength(next); _settings.UvEditorWidth = next;
            };
            UvEditorSizer.DragCompleted += () => { _settings.Save(); UvEditor.Redraw(true); };
        }
        // A selected mesh is edited first (the UVs are the edited mesh's).
        if (open && !s.MeshEditing && s.SelectedId is not null) ToggleMeshEdit();
        s.UvEditorOpen = open;
        UvEditorColumn.Width = new GridLength(open ? Math.Clamp(_settings.UvEditorWidth, 280, 1400) : 0);
        UvEditorSizer.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        UvEditorMenu.IsChecked = open;
        if (open)
        {
            UvEditor.Open();
            s.Status = s.MeshEditing ? Loc.T("UV editor: G, R, S move, turn and scale the selected UVs; U unwraps; right click for the UV tools.")
                : Loc.T("UV editor: select a mesh and edit it (Edit mesh) to see its UVs here.");
        }
        else { UvEditor.Close(); ViewportFocus.Focus(FocusState.Programmatic); }
        return true;
    }
}
