// SPDX-License-Identifier: GPL-3.0-only
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NCWE.Core.Animation;
using NCWE.Core.Animation.Locomotion;
using NCWE.Formats.Animation;
using NCWE.Studio.Vfx;

namespace NCWE.Studio.Animation;

// What comes into the studio (animation files, the game's animations) and what goes out: an
// Open77 clip package, an Open77 locomotion package of the style open, or .anims files.
public sealed partial class AnimWorkspace
{
    // --- Import ---------------------------------------------------------------------------------------

    private async void OnImportFile(object sender, RoutedEventArgs e)
    {
        if (PickAnimationFiles is null || await PickAnimationFiles() is not { Count: > 0 } files) return;
        await ImportFilesAsync(files);
    }

    // Several files at once (a folder of Mixamo downloads, say): each into the library, then, if
    // asked, all of them into a package (a new one or one of the library).
    internal async Task<IReadOnlyList<AnimAsset>> ImportFilesAsync(IReadOnlyList<string> files)
    {
        var all = new List<AnimAsset>();
        foreach (var file in files) all.AddRange(await ImportFileAsync(file, null, open: false));
        if (all.Count == 0) return all;
        OpenAnimation(all[0]);
        if (all.Count > 1 || _session?.Animations.ListStyles().Count > 0) await OfferPackage(all);
        return all;
    }

    // Right after an import: put the new animations into an Open77 package?
    private async Task OfferPackage(IReadOnlyList<AnimAsset> assets)
    {
        if (_session is not { } s) return;
        var packages = s.Animations.ListStyles();
        var choice = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        choice.Items.Add(Loc.T("A new clip package"));
        foreach (var p in packages) choice.Items.Add(p.Name);
        choice.SelectedIndex = 0;
        var name = new TextBox { Text = Loc.T("My animations"), MaxLength = 120 };
        choice.SelectionChanged += (_, _) => name.Visibility = choice.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        var panel = new StackPanel { Spacing = 8, Width = 480 };
        panel.Children.Add(VfxFields.Hint(Loc.F("{0} animations are in your library. Open77 plays animations from packages: put them in one now?", assets.Count)));
        panel.Children.Add(choice);
        panel.Children.Add(name);
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = Loc.T("Put them in an Open77 package"), Content = panel, PrimaryButtonText = Loc.T("Add"), CloseButtonText = Loc.T("Not now"), DefaultButton = ContentDialogButton.Primary };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        if (choice.SelectedIndex == 0) { NewClipPackage(name.Text.Trim().Length > 0 ? name.Text.Trim() : Loc.T("My animations"), assets); return; }
        var package = packages[choice.SelectedIndex - 1];
        var g = package.Graph;
        var clips = g.Clips.ToList();
        foreach (var a in assets.Where(a => clips.All(c => c.Animation != a.Id)))
            clips.Add(new LocomotionClip(FreeId(clips.Select(c => c.Id), ClipIdFor(a)), a.Name, 1, a.Id));
        var saved = s.Animations.SaveStyle(package with { Graph = g with { Clips = [.. clips] } });
        OpenStyle(saved);
        QueueAutoExport(saved.Id);
        Status?.Invoke(Loc.F("{0} animations added to {1}.", assets.Count, saved.Name));
    }

    // A file into the library: one animation per clip it holds (all of them, or those named);
    // the first one opens. Reading a large FBX takes a moment: it runs off the UI thread.
    internal async Task<IReadOnlyList<AnimAsset>> ImportFileAsync(string file, IReadOnlyList<string>? clips, string? name = null, bool open = true)
    {
        if (_session is not { } s) return [];
        if (!AnimationImporter.CanRead(file)) { Status?.Invoke(Loc.F("{0} is not an animation file NCWE reads ({1}).", Path.GetFileName(file), string.Join(", ", AnimationImporter.Extensions))); return []; }
        Status?.Invoke(Loc.F("Reading {0}…", Path.GetFileName(file)));
        AnimSource source;
        try { source = await Task.Run(() => Session.AnimationImportWorker.Read(file)); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Status?.Invoke(Loc.F("{0} could not be read: {1}", Path.GetFileName(file), ex.Message));
            return [];
        }
        if (source.Clips.Length == 0) { Status?.Invoke(Loc.F("{0} holds no animation (only a skeleton or a mesh).", Path.GetFileName(file))); return []; }
        var chosen = clips is { Count: > 0 } ? source.Clips.Where(c => clips.Contains(c.Name)).ToList() : [.. source.Clips];
        if (chosen.Count == 0) { Status?.Invoke(Loc.F("{0} has none of these clips: {1}.", Path.GetFileName(file), string.Join(", ", clips!))); return []; }
        var saved = new List<AnimAsset>();
        foreach (var clip in chosen)
        {
            string clipName = source.Clips.Length > 1 ? clip.Name : "";
            string label = name ?? (source.Clips.Length > 1 ? Path.GetFileNameWithoutExtension(file) + " " + clip.Name : Path.GetFileNameWithoutExtension(file));
            saved.Add(s.Animations.Import(file, clipName, label.Length > 120 ? label[..120] : label));
        }
        if (open) OpenAnimation(saved[0]);
        string mapped = AnimRetarget.IsGameRig(source.Skeleton) ? Loc.T("the game's own rig") : BoneMapping.Convention(source.Skeleton);
        var missing = AnimRetarget.IsGameRig(source.Skeleton) ? [] : BoneMapping.Missing(BoneMapping.Auto(source.Skeleton), source.Skeleton);
        Status?.Invoke(missing.Length == 0
            ? Loc.F("{0} animations imported from {1} ({2}).", saved.Count, Path.GetFileName(file), mapped)
            : Loc.F("{0} animations imported from {1}; choose the source bones of {2} in Bone mapping.", saved.Count, Path.GetFileName(file), string.Join(", ", missing)));
        RefreshLibrary();
        return saved;
    }

    private void OnOpenGame(object sender, RoutedEventArgs e) => _ = PickGameAnimation();

    // The game's banks (.anims), then the animations of the one chosen; double click or Open a copy.
    private async Task PickGameAnimation()
    {
        if (_index is not { } index) return;
        var banks = await Task.Run(() => GameAnimations.Banks(index));
        var search = new TextBox { PlaceholderText = Loc.T("Search the game's animation banks (walk, idle, sit, dance, gesture, man_base...)") };
        var bankList = new ListView { Height = 340, SelectionMode = ListViewSelectionMode.Single };
        var animList = new ListView { Height = 340, SelectionMode = ListViewSelectionMode.Single };
        var count = new TextBlock { Style = VfxFields.Res("HintStyle") };
        var animFilter = new TextBox { PlaceholderText = Loc.T("Filter the animations") };
        IReadOnlyList<GameAnimations.Entry> entries = [];
        void Fill()
        {
            string[] words = search.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var found = banks.Where(p => words.All(w => p.Contains(w, StringComparison.OrdinalIgnoreCase))).Take(500).ToList();
            bankList.Items.Clear(); foreach (var p in found) bankList.Items.Add(p);
            count.Text = Loc.F("{0} shown of {1:N0} animation banks", found.Count, banks.Count);
        }
        void FillAnimations()
        {
            string[] words = animFilter.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            animList.Items.Clear();
            foreach (var entry in entries.Where(x => words.All(w => x.Name.Contains(w, StringComparison.OrdinalIgnoreCase))).Take(800))
                animList.Items.Add(new ListViewItem { Content = $"{entry.Name}   ({entry.Duration:0.##} s)", Tag = entry.Name });
        }
        search.TextChanged += (_, _) => Fill();
        animFilter.TextChanged += (_, _) => FillAnimations();
        bankList.SelectionChanged += async (_, _) =>
        {
            if (bankList.SelectedItem is not string bank) return;
            animList.Items.Clear();
            try { entries = await Task.Run(() => GameAnimations.Animations(index, bank)); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { entries = []; count.Text = ex.Message; }
            FillAnimations();
        };
        var grid = new Grid { ColumnSpacing = 10, Width = 860 };
        grid.ColumnDefinitions.Add(new()); grid.ColumnDefinitions.Add(new());
        var left = new StackPanel { Spacing = 6 }; left.Children.Add(search); left.Children.Add(bankList); left.Children.Add(count);
        var right = new StackPanel { Spacing = 6 }; right.Children.Add(animFilter); right.Children.Add(animList);
        Grid.SetColumn(right, 1);
        grid.Children.Add(left); grid.Children.Add(right);
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(VfxFields.Hint(Loc.T("A copy of what you choose opens here: retime it, mirror it, loop it, add key poses, carry it onto the other body. Banks of man_base and woman_base play on Open77's players as they are.")));
        panel.Children.Add(grid);
        Fill();
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = Loc.T("Start from a game animation"), Content = panel, PrimaryButtonText = Loc.T("Open a copy"), CloseButtonText = Loc.T("Cancel"),
            DefaultButton = ContentDialogButton.Primary
        };
        dialog.Resources["ContentDialogMaxWidth"] = 960.0;
        bool picked = false;
        animList.DoubleTapped += (_, _) => { if (animList.SelectedItem is ListViewItem) { picked = true; dialog.Hide(); } };
        var result = await dialog.ShowAsync();
        if ((result == ContentDialogResult.Primary || picked) && bankList.SelectedItem is string chosenBank && animList.SelectedItem is ListViewItem { Tag: string animation })
            OpenGame(chosenBank, animation);
    }

    // A game animation as a new animation (not saved yet).
    internal void OpenGame(string bank, string animation)
    {
        OpenAnimation(new AnimAsset { Name = animation.Replace('_', ' '), Kind = AnimSourceKind.Game, GameResource = bank, GameAnimation = animation }, dirty: true);
        Status?.Invoke(Loc.F("A copy of {0} is open. Save it to keep it.", animation));
    }

    // --- Export ---------------------------------------------------------------------------------------

    // A clip package of the library made from animations chosen in a list.
    private async void OnExportClips(object sender, RoutedEventArgs e)
    {
        if (_session is not { } s) return;
        if (_editing == Editing.Animation && _anim.Dirty) SaveAnimation();
        var library = s.Animations.List();
        if (library.Count == 0) { Status?.Invoke(Loc.T("Save an animation first: a clip package carries animations of your library.")); return; }
        var name = new TextBox { Text = Loc.T("My animations"), MaxLength = 120 };
        var checks = new StackPanel { Spacing = 2 };
        foreach (var a in library) checks.Children.Add(new CheckBox { Content = a.Name, Tag = a.Id, IsChecked = a.Id == _animId });
        var panel = new StackPanel { Spacing = 8, Width = 520 };
        panel.Children.Add(VfxFields.Hint(Loc.T("A clip package is what an Open77 server loads: its animations play on players when a server script asks. It stays in your library: add or remove animations later, export it again in one click.")));
        panel.Children.Add(VfxFields.Row(Loc.T("Name"), name));
        panel.Children.Add(VfxFields.Section(Loc.T("Animations")));
        panel.Children.Add(new ScrollViewer { Content = checks, MaxHeight = 300 });
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = Loc.T("New clip package"), Content = panel, PrimaryButtonText = Loc.T("Create"), CloseButtonText = Loc.T("Cancel"), DefaultButton = ContentDialogButton.Primary };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        var chosen = checks.Children.OfType<CheckBox>().Where(c => c.IsChecked == true).Select(c => s.Animations.Get((string)c.Tag)).OfType<AnimAsset>().ToList();
        if (chosen.Count == 0) { Status?.Invoke(Loc.T("Choose at least one animation.")); return; }
        NewClipPackage(name.Text.Trim().Length > 0 ? name.Text.Trim() : Loc.T("My animations"), chosen);
    }

    // The package open, where it goes (asked the first time), then what to do next.
    private async void OnExportStyle(object sender, RoutedEventArgs e)
    {
        if (_editing != Editing.Style) { Status?.Invoke(Loc.T("Open a package first (Open77 packages tab), or add this animation to one (From this animation to Open77).")); return; }
        bool first = Style.Open77.LastExport is null;
        var result = await ExportPackage(null, chooseFolder: Style.Open77.ExportFolder.Length == 0);
        if (result is not null && first) await ShowExport(result);
    }

    private async void OnExportAnims(object sender, RoutedEventArgs e)
    {
        if (_session is not { } s || _editing != Editing.Animation) return;
        if (PickFolder is null || await PickFolder() is not { } folder) return;
        var files = await s.ExportAnimsAsync(Animation, [AnimBody.Male, AnimBody.Female], folder);
        Status?.Invoke(files is null ? Loc.F("Export failed: {0}", s.Error) : Loc.F("{0} written: {1}", Path.GetFileName(files[0]), string.Join(", ", files)));
    }

    private Progress<string> Progress() => new(text => Status?.Invoke(text));

    // After a first export: where it went and what to do next.
    private async Task ShowExport(Session.StudioSession.PackageExport export)
    {
        var result = export.Result;
        var style = Style;
        var panel = new StackPanel { Spacing = 8, Width = 580 };
        panel.Children.Add(VfxFields.Hint(Loc.F("{0} clips for both bodies, written to:", result.Clips)));
        panel.Children.Add(new TextBox { Text = result.ResourceDirectory + (export.ExampleDirectory is { } ex ? "\n" + ex : ""), IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(VfxFields.Section(Loc.T("Next")));
        panel.Children.Add(VfxFields.Hint(Loc.F("1. If this is not your server's resources folder, copy {0} there{1}.", result.ResourceName, export.ExampleDirectory is null ? "" : Loc.F(" with {0}", Path.GetFileName(export.ExampleDirectory)))));
        panel.Children.Add(VfxFields.Hint(Loc.T("2. In server.jsonc: add them to resources.load, and requiredMods.enabled = true so players receive the package's archive.")));
        panel.Children.Add(VfxFields.Hint(Loc.T("3. Restart the server; players restart their game once.")));
        if (export.ExampleDirectory is not null)
            panel.Children.Add(VfxFields.Hint(style.IsClipPackage ? Loc.T("4. In game: /anims lists the clips, /anim <clip> plays one, /anim stop stops it.") : Loc.T("4. In game: walk, run, stop: the style plays; /anim <clip> plays one of its clips.")));
        panel.Children.Add(VfxFields.Hint(Loc.T("Next time, Export to Open77 writes it again in the same place (or turn on Export again when its animations are saved).")));
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = Loc.T("Open77 package written"), Content = panel, PrimaryButtonText = Loc.T("Show the folder"), CloseButtonText = Loc.T("Close") };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{Path.GetDirectoryName(result.ResourceDirectory)}\"") { UseShellExecute = true });
    }
}
