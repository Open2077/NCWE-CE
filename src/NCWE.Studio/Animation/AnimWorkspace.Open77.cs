// SPDX-License-Identifier: GPL-3.0-only
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using NCWE.Core.Animation;
using NCWE.Core.Animation.Locomotion;
using NCWE.Formats.Animation;
using NCWE.Studio.Vfx;

namespace NCWE.Studio.Animation;

// From an animation to Open77, guided: the steps an animation goes through (source read, bones
// mapped, kind of clip, saved, in a package, exported) with the action each one needs; packages
// as things of the library (a clip package, or a locomotion style) that know where they go (an
// Open77 server's resources folder, say), whether they are up to date, export again by
// themselves when asked, and show the Lua that plays them.
public sealed partial class AnimWorkspace
{
    // A clip of the package open played once in the preview (the clip package's "play" buttons).
    private (string Clip, float Time)? _previewClip;
    private readonly List<string> _autoExports = [];
    private bool _autoExporting;

    // --- The steps of an animation -------------------------------------------------------------------

    private enum StepState { Done, Todo, Warn }

    private FrameworkElement StepRow(StepState state, string text, string? action = null, Action? act = null, FrameworkElement? extra = null)
    {
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); grid.ColumnDefinitions.Add(new()); grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var icon = new FontIcon
        {
            Glyph = state switch { StepState.Done => "", StepState.Warn => "", _ => "" }, FontSize = 13, VerticalAlignment = VerticalAlignment.Center,
            Foreground = state switch
            {
                StepState.Done => new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 110, 200, 140)),
                StepState.Warn => new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 255, 170, 60)),
                _ => VfxFields.Brush("TextSecondaryBrush")
            }
        };
        grid.Children.Add(icon);
        var label = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, FontSize = 12.5 };
        Grid.SetColumn(label, 1); grid.Children.Add(label);
        FrameworkElement? button = extra;
        if (button is null && action is not null && act is not null)
        {
            var b = new Button { Content = action, Padding = new Thickness(10, 3, 10, 4), FontSize = 12 };
            b.Click += (_, _) => act();
            button = b;
        }
        if (button is not null) { Grid.SetColumn(button, 2); grid.Children.Add(button); }
        return grid;
    }

    // The card at the top of an animation's details: where it stands on its way to Open77.
    private FrameworkElement AnimationSteps(AnimAsset a)
    {
        var card = new StackPanel { Spacing = 7, Padding = new Thickness(10, 9, 10, 10), CornerRadius = new CornerRadius(6), Background = VfxFields.Brush("FieldBackgroundBrush") };
        card.Children.Add(new TextBlock { Text = Loc.T("From this animation to Open77"), FontWeight = VfxFields.SemiBold });
        // 1. The source.
        if (a.Kind == AnimSourceKind.Empty) card.Children.Add(StepRow(StepState.Done, Loc.T("Made from key poses on the rest pose.")));
        else if (_source is { } source)
        {
            bool gameRig = AnimRetarget.IsGameRig(source.Skeleton);
            card.Children.Add(StepRow(StepState.Done, gameRig ? Loc.T("Source read: the game's own skeleton.") : Loc.F("Source read: a {0} skeleton.", BoneMapping.Convention(source.Skeleton))));
            // 2. The mapping.
            if (!gameRig)
            {
                var missing = BoneMapping.Missing(AnimBuild.Mapping(a, source.Skeleton), source.Skeleton);
                card.Children.Add(missing.Length == 0
                    ? StepRow(StepState.Done, Loc.T("Its bones are mapped onto the game's joints."))
                    : StepRow(StepState.Warn, Loc.F("Choose the source bones of {0} in Bone mapping below.", string.Join(", ", missing))));
            }
        }
        else if (_sourceError.Length > 0) card.Children.Add(StepRow(StepState.Warn, Loc.F("The source could not be read: {0}", _sourceError)));
        else card.Children.Add(StepRow(StepState.Todo, Loc.T("Reading the source…")));
        // 3. The kind of clip.
        var s = a.Settings;
        bool cycle = s.Loop && s.InPlace, once = !s.Loop;
        var kind = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        var cycleButton = new ToggleButton { Content = Loc.T("Cycle"), IsChecked = cycle, Padding = new Thickness(9, 3, 9, 4), FontSize = 12 };
        ToolTipService.SetToolTip(cycleButton, Loc.T("Walk, run, idle: loops, in place (Open77 moves the player)."));
        cycleButton.Click += (_, _) => _anim.Edit(x => x with { Settings = x.Settings with { Loop = true, InPlace = true } });
        var onceButton = new ToggleButton { Content = Loc.T("One-shot"), IsChecked = once, Padding = new Thickness(9, 3, 9, 4), FontSize = 12 };
        ToolTipService.SetToolTip(onceButton, Loc.T("Emote, gesture, dance: plays once, then the game's animation comes back."));
        onceButton.Click += (_, _) => _anim.Edit(x => x with { Settings = x.Settings with { Loop = false, InPlace = true } });
        kind.Children.Add(cycleButton); kind.Children.Add(onceButton);
        card.Children.Add(StepRow(cycle || once ? StepState.Done : StepState.Todo, cycle ? Loc.T("A cycle (loops, in place).") : once ? Loc.T("A one-shot clip.") : Loc.T("What kind of clip is it?"), extra: kind));
        // 4. Saved.
        card.Children.Add(_animId.Length > 0 && !_anim.Dirty
            ? StepRow(StepState.Done, Loc.T("Saved in your animation library."))
            : StepRow(StepState.Todo, Loc.T("Not saved in your library yet."), Loc.T("Save"), () => SaveAnimation()));
        // 5. In a package, 6. exported.
        var packages = _animId.Length == 0 ? [] : PackagesWith(_animId);
        var add = new DropDownButton { Content = Loc.T("Add to a package"), Padding = new Thickness(10, 3, 10, 4), FontSize = 12, Flyout = PackageMenu() };
        card.Children.Add(packages.Count == 0
            ? StepRow(StepState.Todo, Loc.T("Not in an Open77 package yet: a package is what an Open77 server loads."), extra: add)
            : StepRow(StepState.Done, Loc.F("In {0}.", string.Join(", ", packages.Select(p => p.Name))), extra: add));
        foreach (var p in packages)
        {
            var package = p;
            var (state, text) = ExportState(package);
            card.Children.Add(StepRow(state, text, state == StepState.Done ? Loc.T("Open") : Loc.T("Export"), () =>
            {
                if (state == StepState.Done) OpenStyle(package);
                else _ = ExportPackage(package.Id, chooseFolder: package.Open77.ExportFolder.Length == 0);
            }));
        }
        return card;
    }

    private List<LocomotionStyle> PackagesWith(string animationId) =>
        _session?.Animations.ListStyles().Where(p => p.Graph.Clips.Any(c => c.Animation == animationId)).ToList() ?? [];

    private (StepState State, string Text) ExportState(LocomotionStyle package)
    {
        if (_session is null) return (StepState.Todo, "");
        if (package.Open77.LastExport is not { } when) return (StepState.Todo, Loc.F("{0}: not exported yet.", package.Name));
        bool current = package.Open77.LastStamp == package.Stamp(_session.Animations.Get);
        string ago = Ago(when);
        return current
            ? (StepState.Done, Loc.F("{0}: exported {1}, up to date.", package.Name, ago))
            : (StepState.Warn, Loc.F("{0}: exported {1}, changed since: export it again.", package.Name, ago));
    }

    private static string Ago(DateTimeOffset when)
    {
        var span = DateTimeOffset.UtcNow - when;
        return span.TotalMinutes < 1 ? Loc.T("just now")
            : span.TotalHours < 1 ? Loc.F("{0} min ago", (int)span.TotalMinutes)
            : span.TotalDays < 1 ? Loc.F("{0} h ago", (int)span.TotalHours)
            : when.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture);
    }

    // The packages the animation open can go into, and a new one.
    private MenuFlyout PackageMenu()
    {
        var menu = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };
        menu.Opening += (_, _) =>
        {
            menu.Items.Clear();
            foreach (var p in _session?.Animations.ListStyles() ?? [])
            {
                var package = p;
                var item = new MenuFlyoutItem { Text = p.Name, Icon = new FontIcon { Glyph = p.IsClipPackage ? "" : "" }, IsEnabled = p.Graph.Clips.All(c => c.Animation != _animId) };
                item.Click += (_, _) => AddToPackage(package);
                menu.Items.Add(item);
            }
            if (menu.Items.Count > 0) menu.Items.Add(new MenuFlyoutSeparator());
            var create = new MenuFlyoutItem { Text = Loc.T("New clip package…"), Icon = new FontIcon { Glyph = "" } };
            create.Click += async (_, _) => { if (await AskName(Loc.T("New clip package"), Loc.T("My animations")) is { } name) NewClipPackage(name, [Animation]); };
            menu.Items.Add(create);
        };
        return menu;
    }

    // The animation open into a package of the library (saved first), without leaving it.
    private void AddToPackage(LocomotionStyle package)
    {
        if (_session is not { } s) return;
        if (_animId.Length == 0 || _anim.Dirty) SaveAnimation();
        if (s.Animations.Get(_animId) is not { } asset) return;
        var g = package.Graph;
        string id = FreeId(g.Clips.Select(c => c.Id), ClipIdFor(asset));
        var saved = s.Animations.SaveStyle(package with { Graph = g with { Clips = [.. g.Clips, new LocomotionClip(id, asset.Name, 1, asset.Id)] } });
        if (saved.Id == _styleId) { _style.Replace(saved with { }, dirty: false); BuildStyleClips(); }
        Status?.Invoke(Loc.F("{0} added to {1} as the clip {2}.", asset.Name, saved.Name, id));
        QueueAutoExport(saved.Id);
        Refresh(force: true);
    }

    // A clip id a script can type: the animation's name in lowercase words (dance, wave_hello).
    private static string ClipIdFor(AnimAsset asset)
    {
        var id = new System.Text.StringBuilder();
        foreach (char ch in asset.Name.ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch)) id.Append(ch);
            else if (id.Length > 0 && id[^1] != '_') id.Append('_');
            if (id.Length >= 40) break;
        }
        string text = id.ToString().Trim('_');
        if (text.Length == 0) return asset.ClipId;
        return char.IsAsciiLetter(text[0]) ? text : "a_" + text;
    }

    // A new clip package of the library with these animations; opened.
    internal LocomotionStyle? NewClipPackage(string name, IReadOnlyList<AnimAsset> assets)
    {
        if (_session is not { } s) return null;
        var clips = new List<LocomotionClip>();
        foreach (var a in assets)
        {
            var asset = a;
            if (asset.Id.Length == 0 || asset.Id == _animId && _anim.Dirty) asset = SaveAnimation() ?? asset;
            if (asset.Id.Length == 0) continue;
            clips.Add(new LocomotionClip(FreeId(clips.Select(c => c.Id), ClipIdFor(asset)), asset.Name, 1, asset.Id));
        }
        string id = FreeStyleId(name);
        var package = s.Animations.SaveStyle(new LocomotionStyle { Graph = LocomotionGraph.ClipsOnly(id, name, clips) });
        OpenStyle(package);
        Status?.Invoke(Loc.F("Clip package {0} made with {1} animations. Choose where it goes (Open77 card), then export it.", name, clips.Count));
        return package;
    }

    private void OnNewClipPackage(object sender, RoutedEventArgs e) => _ = NewClipPackageAsk();

    private async Task NewClipPackageAsk()
    {
        if (await AskName(Loc.T("New clip package"), Loc.T("My animations")) is not { } name) return;
        var first = _editing == Editing.Animation && (_animId.Length > 0 || _anim.Value.Kind != AnimSourceKind.Empty) ? new[] { Animation } : [];
        NewClipPackage(name, first);
    }

    private async Task<string?> AskName(string title, string suggestion)
    {
        var box = new TextBox { Text = suggestion, MaxLength = 120, SelectionStart = 0, SelectionLength = suggestion.Length };
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = title, Content = box, PrimaryButtonText = Loc.T("Create"), CloseButtonText = Loc.T("Cancel"), DefaultButton = ContentDialogButton.Primary };
        return await dialog.ShowAsync() == ContentDialogResult.Primary && box.Text.Trim().Length > 0 ? box.Text.Trim() : null;
    }

    // --- The Open77 card of a package ----------------------------------------------------------------

    private FrameworkElement PackageCard()
    {
        var style = Style;
        var stored = _styleId.Length > 0 ? _session?.Animations.GetStyle(_styleId) : null;
        var target = stored?.Open77 ?? style.Open77;
        var card = new StackPanel { Spacing = 8, Padding = new Thickness(10, 9, 10, 10), CornerRadius = new CornerRadius(6), Background = VfxFields.Brush("FieldBackgroundBrush") };
        card.Children.Add(new TextBlock { Text = Loc.T("Open77"), FontWeight = VfxFields.SemiBold });
        card.Children.Add(VfxFields.Hint(style.IsClipPackage
            ? Loc.F("The resource {0}: a server script gives it to a player (Open77.locomotion.set), then plays its clips (playClip).", style.ResourceName)
            : Loc.F("The resource {0}: a server script gives this style to a player (Open77.locomotion.set); its states then play as the player moves.", style.ResourceName)));
        // Where it goes: the folder on a line of its own (shortened, whole in its tool tip).
        var where = new Grid { ColumnSpacing = 6 };
        where.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); where.ColumnDefinitions.Add(new()); where.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        where.Children.Add(new TextBlock { Text = Loc.T("Goes to"), Style = VfxFields.Res("PropLabelStyle"), VerticalAlignment = VerticalAlignment.Center });
        var path = new TextBlock
        {
            Text = target.ExportFolder.Length > 0 ? target.ExportFolder : Loc.T("No folder chosen yet."), TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
            Foreground = target.ExportFolder.Length > 0 ? VfxFields.Brush("TextPrimaryBrush") : VfxFields.Brush("TextSecondaryBrush")
        };
        if (target.ExportFolder.Length > 0) ToolTipService.SetToolTip(path, target.ExportFolder);
        Grid.SetColumn(path, 1); where.Children.Add(path);
        var choose = new Button { Content = Loc.T("Choose…"), FontSize = 12, Padding = new Thickness(10, 3, 10, 4) };
        ToolTipService.SetToolTip(choose, Loc.T("Your Open77 server's resources folder is a good place: the package is then installed there at each export."));
        choose.Click += async (_, _) => { if (PickFolder is not null && await PickFolder() is { } folder) SetTarget(t => t with { ExportFolder = folder }); };
        Grid.SetColumn(choose, 2); where.Children.Add(choose);
        card.Children.Add(where);
        // State and the button.
        if (stored is not null)
        {
            var (state, text) = ExportState(stored);
            card.Children.Add(StepRow(state, text));
        }
        var actions = new Grid { ColumnSpacing = 6 };
        actions.ColumnDefinitions.Add(new()); actions.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var export = new Button { HorizontalAlignment = HorizontalAlignment.Stretch, Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        export.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, Children = { new FontIcon { Glyph = "", FontSize = 13 }, new TextBlock { Text = Loc.T("Export to Open77") } } };
        export.Click += (_, _) => _ = ExportPackage(null, chooseFolder: target.ExportFolder.Length == 0);
        actions.Children.Add(export);
        var show = VfxFields.IconButton("", Loc.T("Show the folder"), () =>
        {
            string folder = target.LastResourceDirectory.Length > 0 && Directory.Exists(target.LastResourceDirectory) ? Path.GetDirectoryName(target.LastResourceDirectory)! : target.ExportFolder;
            if (Directory.Exists(folder)) System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
        }, 14);
        Grid.SetColumn(show, 1); actions.Children.Add(show);
        card.Children.Add(actions);
        card.Children.Add(VfxFields.Check(Loc.T("Export again when its animations are saved"), target.AutoExport, on => SetTarget(t => t with { AutoExport = on }),
            Loc.T("Saving an animation of this package (or the package) writes the package again, in the background.")));
        card.Children.Add(VfxFields.Check(Loc.T("Write an example gameplay resource beside it"), target.WriteExample, on => SetTarget(t => t with { WriteExample = on }),
            Loc.F("{0}: gives the package to every player and plays its clips with /anim <clip>. Written once, then yours (only its clip list is rewritten).", Open77Examples.ExampleResourceName(style.Graph.Id))));
        // Using it.
        var clips = style.Graph.Clips.Select(c => new Open77Examples.Clip(c.Id, c.Name, _styleClips.TryGetValue(c.Id, out var b) ? b.Animation.Duration : c.Duration)).ToList();
        var install = new StackPanel { Spacing = 6 };
        install.Children.Add(VfxFields.Hint(Loc.F("1. Export into your server's resources folder (or copy {0} and {1} there).", style.ResourceName, Open77Examples.ExampleResourceName(style.Graph.Id))));
        install.Children.Add(VfxFields.Hint(Loc.T("2. In server.jsonc: add both to resources.load, and requiredMods.enabled = true so players receive the package's archive.")));
        install.Children.Add(VfxFields.Hint(Loc.T("3. Restart the server; players restart their game once (new game files are read at start).")));
        install.Children.Add(VfxFields.Hint(style.IsClipPackage ? Loc.T("4. In game: /anims lists the clips, /anim <clip> plays one, /anim stop stops it.") : Loc.T("4. In game: walk, run, stop: the style plays; /anim <clip> plays one of its clips.")));
        card.Children.Add(new Expander { Header = Loc.T("Install on an Open77 server"), Content = install, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch });
        card.Children.Add(new Expander
        {
            Header = Loc.T("Lua: play it from a script"), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = CodeBlock(Open77Examples.Manifest(Open77Examples.ExampleResourceName(style.Graph.Id), style.ResourceName) + "\n\n" + Open77Examples.ServerSnippet(style.Graph.Id, clips, style.IsClipPackage))
        });
        return card;
    }

    // Code shown read-only, with a copy button.
    private static FrameworkElement CodeBlock(string code)
    {
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(new TextBox
        {
            Text = code, IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, FontSize = 11.5,
            FontFamily = (Microsoft.UI.Xaml.Media.FontFamily)Application.Current.Resources["MonoFont"]
        });
        var copy = new Button { Content = Loc.T("Copy"), HorizontalAlignment = HorizontalAlignment.Right, FontSize = 12, Padding = new Thickness(10, 3, 10, 4) };
        copy.Click += (_, _) =>
        {
            var data = new Windows.ApplicationModel.DataTransfer.DataPackage();
            data.SetText(code);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(data);
            copy.Content = Loc.T("Copied");
        };
        panel.Children.Add(copy);
        return panel;
    }

    // Where a package goes is part of it (saved at once: no undo step for a folder).
    private void SetTarget(Func<Open77Target, Open77Target> change)
    {
        if (_session is not { } s) return;
        if (_styleId.Length == 0 || _style.Dirty) SaveStyle();
        if (s.Animations.GetStyle(_styleId) is not { } stored) return;
        var saved = s.Animations.SaveStyle(stored with { Open77 = change(stored.Open77) });
        _style.Replace(saved with { }, dirty: false);
        Refresh(force: true);
    }

    // --- Export --------------------------------------------------------------------------------------

    // The package open (styleId null) or one of the library, where it goes (asked first when it has no folder).
    internal async Task<Session.StudioSession.PackageExport?> ExportPackage(string? styleId, bool chooseFolder)
    {
        if (_session is not { } s) return null;
        if (styleId is null)
        {
            var errors = _style.Value.Graph.Validate();
            if (errors.Length > 0) { Status?.Invoke(Loc.F("The package is not valid yet: {0}", errors[0])); return null; }
            if (_style.Value.Graph.Clips.Length == 0) { Status?.Invoke(Loc.T("Add at least one animation to the package.")); return null; }
            SaveStyle();
            styleId = _styleId;
        }
        string? folder = null;
        if (chooseFolder)
        {
            if (PickFolder is null || await PickFolder() is not { } picked) return null;
            folder = picked;
        }
        var result = await s.ExportPackageAsync(styleId, folder, new Progress<string>(text => Status?.Invoke(text)));
        if (result is null) { Status?.Invoke(Loc.F("Export failed: {0}", s.Error)); return null; }
        if (styleId == _styleId && s.Animations.GetStyle(styleId) is { } saved) _style.Replace(saved with { }, dirty: false);
        Refresh(force: true);
        RefreshLibrary();
        return result;
    }

    // Packages that asked to follow their animations, exported one after the other in the background.
    private void QueueAutoExport(string styleId)
    {
        if (_session?.Animations.GetStyle(styleId) is not { Open77: { AutoExport: true, ExportFolder.Length: > 0 } }) return;
        if (!_autoExports.Contains(styleId)) _autoExports.Add(styleId);
        _ = RunAutoExports();
    }

    private void QueueAutoExportsFor(string animationId)
    {
        foreach (var p in PackagesWith(animationId)) QueueAutoExport(p.Id);
    }

    private async Task RunAutoExports()
    {
        if (_autoExporting || _session is not { } s) return;
        _autoExporting = true;
        try
        {
            while (_autoExports.Count > 0)
            {
                // Another export (or the world's) runs: wait for it.
                while (s.Busy) await Task.Delay(500);
                string id = _autoExports[0];
                _autoExports.RemoveAt(0);
                if (s.Animations.GetStyle(id) is not { } p || p.Open77.LastStamp == p.Stamp(s.Animations.Get)) continue;
                Status?.Invoke(Loc.F("Exporting {0} again (its animations changed)…", p.Name));
                await ExportPackage(id, chooseFolder: false);
            }
        }
        finally { _autoExporting = false; }
    }

    // --- Clip preview ----------------------------------------------------------------------------------

    internal void PreviewClip(string clip)
    {
        if (!_styleClips.ContainsKey(clip)) { Status?.Invoke(Loc.T("Building…")); return; }
        _previewClip = (clip, 0);
        SetPlaying(true);
    }

    // A clip played once over the package's own state (as playClip does in Open77): true while it plays.
    private bool StepPreviewClip(AnimViewport v, float dt)
    {
        if (_previewClip is not { } p || !_styleClips.TryGetValue(p.Clip, out var built)) { _previewClip = null; return false; }
        float t = p.Time + (_playing ? dt * _speed : 0);
        if (t > built.Animation.Duration) { _previewClip = null; return false; }
        _previewClip = (p.Clip, t);
        v.Mix = [(built.Animation, t, 1f)];
        if (TextDue()) TimeText.Text = Loc.F("clip {0} · {1:0.00} s / {2:0.00} s", p.Clip, t, built.Animation.Duration);
        return true;
    }
}
