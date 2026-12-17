// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using Microsoft.UI.Xaml;
using NCWE.Core;
using NCWE.Core.Fx;
using NCWE.Studio.Viewport;

namespace NCWE.Studio;

// The VFX workspace in the main window: the mode menu of the title bar and Window ▸ VFX
// editor (Ctrl+Shift+V). While it is open the world's view stops drawing (its frames would only
// take from the effect's scene) and the editor's world shortcuts wait.
public sealed partial class MainWindow
{
    private IReadOnlyList<string>? _gameEffectPaths, _fxTexturePaths;

    internal bool VfxOpen => VfxWorkspace.IsOpen;
    internal Vfx.VfxWorkspace Vfx => VfxWorkspace;

    private void OnVfxMenu(object sender, RoutedEventArgs e) => SetVfxOpen(!VfxOpen);

    internal bool SetVfxOpen(bool open)
    {
        if (Session is not { } s) return false;
        if (open && s.Index is not { } index)
        {
            s.Status = Loc.T("Open the game first: the VFX editor plays effects with the game's pictures.");
            UpdateModeButton();
            return false;
        }
        if (open && AnimationOpen) SetAnimationOpen(false);
        if (open)
        {
            HideEffectHover(); AddGrid.HideHover();
            if (s.EffectPreviewPath is not null) s.PreviewEffect(null);
            WireVfx(s);
            VfxWorkspace.Attach(s.Index!, s.Vfx);
        }
        if (_viewport is { } v) { v.Suspended = open; if (open) v.EndInteractions(); }
        VfxWorkspace.SetOpen(open);
        VfxMenu.IsChecked = open;
        UpdateModeButton();
        if (!open) ViewportFocus.Focus(FocusState.Programmatic);
        s.Status = open ? Loc.T("VFX editor: effects are made here, in a scene of their own. World (top left) goes back.") : Loc.T("Back to the world.");
        StatusText.Text = s.Status;
        return true;
    }

    // Effects of the library placed in the world play their saved version: a save or a delete reloads them.
    private void InitializeVfx(Session.StudioSession s) => s.Vfx.Changed += () => DispatcherQueue.TryEnqueue(s.CustomVfxChanged);

    // The effect open in the workspace (saved first) placed in front of the world's camera; back to the world.
    internal string? PlaceVfx(Vector3? gamePosition = null)
    {
        if (Session is not { } s || VfxWorkspace.Save() is not { } saved) return null;
        SetVfxOpen(false);
        string resource = NCWE.Core.Fx.VfxPaths.Effect(saved.Id);
        _suppressInspectorSwitch = true;
        var id = s.AddElementAt(new Session.StudioSession.ElementStamp(saved.Name, new ElementProperties(ElementKind.Effect) { Resource = resource }), gamePosition ?? FrontOfCamera(s));
        if (id is not null) s.Status = Loc.F("{0} placed in front of you. Export the world to try it in the game.", saved.Name);
        return id;
    }

    private bool _vfxWired;
    private void WireVfx(Session.StudioSession s)
    {
        if (_vfxWired) return;
        _vfxWired = true;
        var w = VfxWorkspace;
        w.Back = () => SetVfxOpen(false);
        w.PlaceInWorld = () => PlaceVfx();
        w.PickFolder = () => PickFolder(Microsoft.Windows.Storage.Pickers.PickerLocationId.Downloads);
        w.PickImage = () => PickFile(Microsoft.Windows.Storage.Pickers.PickerLocationId.PicturesLibrary, [".png", ".jpg", ".jpeg", ".tga", ".bmp", ".webp", ".tif", ".tiff"]);
        // The status bar follows the world's frames, which wait while the workspace is open: written here too.
        w.Status = text => { s.Status = text; StatusText.Text = text; };
        w.GameEffects = () => _gameEffectPaths ??= s.Index?.PathsWithExtension(".effect", ".particle").Order(StringComparer.OrdinalIgnoreCase).ToList() ?? [];
        w.FindTextures = (query, limit) =>
        {
            _fxTexturePaths ??= s.Index?.PathsWithExtension(".xbm").Where(p => p.StartsWith(@"base\fx\", StringComparison.OrdinalIgnoreCase) || p.StartsWith(@"ep1\fx\", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.OrdinalIgnoreCase).ToList() ?? [];
            var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return _fxTexturePaths.Where(p => words.All(x => p.Contains(x, StringComparison.OrdinalIgnoreCase))).Take(limit).ToList();
        };
        w.FindSounds = query =>
        {
            if (s.GameSoundsReady is not { } sounds) { if (!s.GameSoundsLoading) _ = s.GameSoundsAsync(); return []; }
            var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return sounds.Events.Where(e => e.Playable && words.All(x => e.Name.Contains(x, StringComparison.OrdinalIgnoreCase))).Select(e => e.Name).Order(StringComparer.Ordinal);
        };
        // The effect's sounds are heard as if the listener stood where the scene's camera looks from (a few metres away).
        w.PlaySound = (name, position) =>
        {
            if (s.GameSoundsReady is not { } sounds) { if (!s.GameSoundsLoading) _ = s.GameSoundsAsync(); return; }
            if (sounds.Find(name) is not { Playable: true } info) return;
            Audio.PlayAt(sounds, name, position, new Vector3(0, -6, 1.6f), Vector3.UnitX, Math.Clamp(info.MaxAttenuation > 0 ? info.MaxAttenuation : 30, 5, 150));
        };
    }
}
