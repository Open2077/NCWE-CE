// SPDX-License-Identifier: GPL-3.0-only
using Microsoft.UI.Xaml;
using NCWE.Formats.Animation;

namespace NCWE.Studio;

// The animation studio in the main window: the mode menu of the title bar and Window ▸ Animation
// studio (Ctrl+Shift+A). Like the VFX editor, it takes the workspace while open; the world's view
// stops drawing and the world's shortcuts wait.
public sealed partial class MainWindow
{
    internal bool AnimationOpen => AnimWorkspace.IsOpen;
    internal Animation.AnimWorkspace Anim => AnimWorkspace;

    private void OnAnimationMenu(object sender, RoutedEventArgs e) => SetAnimationOpen(!AnimationOpen);
    private void OnModeWorld(object sender, RoutedEventArgs e) { if (VfxOpen) SetVfxOpen(false); if (AnimationOpen) SetAnimationOpen(false); UpdateModeButton(); }
    private void OnModeVfx(object sender, RoutedEventArgs e) { if (!SetVfxOpen(true)) UpdateModeButton(); }
    private void OnModeAnimation(object sender, RoutedEventArgs e) { if (!SetAnimationOpen(true)) UpdateModeButton(); }

    // The title bar names the mode open; its menu ticks it.
    internal void UpdateModeButton()
    {
        bool vfx = VfxOpen, anim = AnimationOpen;
        ModeText.Text = vfx ? Loc.T("VFX") : anim ? Loc.T("Animation") : Loc.T("World");
        ModeGlyph.Glyph = vfx ? "" : anim ? "" : "";
        ModeWorldItem.IsChecked = !vfx && !anim;
        ModeVfxItem.IsChecked = vfx;
        ModeAnimationItem.IsChecked = anim;
    }

    internal bool SetAnimationOpen(bool open)
    {
        if (Session is not { } s) return false;
        if (open && s.Index is null)
        {
            s.Status = Loc.T("Open the game first: the animation studio plays animations on the game's characters.");
            StatusText.Text = s.Status;
            UpdateModeButton();
            return false;
        }
        if (open && VfxOpen) SetVfxOpen(false);
        if (open)
        {
            HideEffectHover(); AddGrid.HideHover();
            WireAnimation(s);
            AnimWorkspace.Attach(s);
        }
        if (_viewport is { } v) { v.Suspended = open; if (open) v.EndInteractions(); }
        AnimWorkspace.SetOpen(open);
        AnimationMenu.IsChecked = open;
        UpdateModeButton();
        if (!open) ViewportFocus.Focus(FocusState.Programmatic);
        s.Status = open ? Loc.T("Animation studio: import animations, carry them onto the game's characters, build locomotion styles. World (top left) goes back.") : Loc.T("Back to the world.");
        StatusText.Text = s.Status;
        return true;
    }

    private bool _animationWired;
    private void WireAnimation(Session.StudioSession s)
    {
        if (_animationWired) return;
        _animationWired = true;
        var w = AnimWorkspace;
        w.Back = () => SetAnimationOpen(false);
        w.Status = text => { s.Status = text; StatusText.Text = text; };
        w.PickAnimationFiles = () => PickFiles(Microsoft.Windows.Storage.Pickers.PickerLocationId.Downloads, AnimationImporter.Extensions);
        w.PickFolder = () => PickFolder(Microsoft.Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary);
    }
}
