// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using NCWE.Core.Fx;
using NCWE.Formats;
using Windows.System;

namespace NCWE.Studio.Vfx;

// The VFX workspace (MainWindow switches to it from the world and back): an effect of the user's
// library open in its own scene, its emitters and modules in a stack on the left (Unreal's
// Niagara stack, Unity's particle modules), the details of what is selected on the right, the
// time line and the curve editor below. Edits go through the document (one undo step each); the
// scene plays the effect again after every one.
public sealed partial class VfxWorkspace : UserControl
{
    private GameArchiveIndex? _index;
    private VfxLibrary? _library;
    private VfxViewport? _viewport;
    private VfxDocument _document = new(VfxPresets.Effect("empty")!.Make());
    private long _shownStructure = -1, _shownRevision = -1;
    private VfxSelection _shownDetails = new((VfxPart)(-1));
    // The value the curve editor shows: where it lives in the effect.
    private (VfxSelection Owner, string Key, int Channels, bool Color, string Title)? _curve;

    // Asked of the main window: back to the world, a status line, the game's effect paths, play a sound.
    internal Action? Back { get; set; }
    internal Func<string?>? PlaceInWorld { get; set; }
    private void OnPlaceInWorld(object sender, RoutedEventArgs e) => PlaceInWorld?.Invoke();
    internal Action<string>? Status { get; set; }
    internal Func<IReadOnlyList<string>>? GameEffects { get; set; }
    internal Action<string, Vector3>? PlaySound { get; set; }
    internal Func<string, IEnumerable<string>>? FindSounds { get; set; }
    internal Func<string, int, IReadOnlyList<string>>? FindTextures { get; set; }
    internal Func<Task<string?>>? PickFolder { get; set; }
    internal Func<Task<string?>>? PickImage { get; set; }

    internal VfxDocument Document => _document;
    internal VfxViewport? Scene3D => _viewport;
    internal VfxLibrary? Library => _library;
    public bool IsOpen { get; private set; }

    public VfxWorkspace()
    {
        InitializeComponent();
        Timeline.Seek = t => { _viewport?.Seek(t); };
        Timeline.SelectPart = s => _document.Select(s);
        Timeline.EditAsset = (change, merge) => _document.Edit(change, merge: merge);
        Curves.Changed = OnCurveChanged;
        foreach (var preset in VfxPresets.Effects)
        {
            var item = new MenuFlyoutItem { Text = Loc.T(preset.Label), Icon = new FontIcon { Glyph = preset.Glyph } };
            ToolTipService.SetToolTip(item, Loc.T(preset.Description));
            var p = preset;
            item.Click += (_, _) => NewEffect(p.Make());
            NewMenu.Items.Add(item);
        }
        PreviewKeyDown += OnKeys;
        Loaded += (_, _) => Loc.Translate(this);
    }

    // Called once the game is open (the scene needs its pictures and meshes).
    internal void Attach(GameArchiveIndex index, VfxLibrary library)
    {
        if (_index == index && _library == library) return;
        _index = index; _library = library;
        _viewport?.Dispose();
        _viewport = new VfxViewport(Scene, index, library) { Active = IsOpen };
        _viewport.Sound = (name, at) => PlaySound?.Invoke(name, at);
        _viewport.Frame += OnSceneFrame;
        library.Changed += () => DispatcherQueue.TryEnqueue(RefreshLibrary);
        Bind(_document);
        _viewport.FrameEffect();
        RefreshLibrary();
    }

    internal void SetOpen(bool open)
    {
        IsOpen = open;
        Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (_viewport is { } v) v.Active = open;
        if (open) { Refresh(force: true); RefreshLibrary(); Scene.Focus(FocusState.Programmatic); }
    }

    // --- The document --------------------------------------------------------------------------------

    internal void Open(VfxAsset asset)
    {
        Bind(new VfxDocument(asset));
        _viewport?.FrameEffect();
    }

    internal void NewEffect(VfxAsset asset)
    {
        if (!ConfirmLeave()) return;
        asset.Id = "";
        Open(asset);
        Status?.Invoke(Loc.F("New effect: {0}. Save it to keep it in your library.", asset.Name));
    }

    // Unsaved changes are kept by saving them before another effect is opened (no dialog: the user can undo).
    private bool ConfirmLeave()
    {
        if (_document.Dirty && _document.Asset.Emitters.Count > 0 && _library is not null) Save();
        return true;
    }

    private void Bind(VfxDocument document)
    {
        _document.Changed -= OnDocumentChanged; _document.SelectionChanged -= OnSelectionChanged;
        _document = document;
        _document.Changed += OnDocumentChanged; _document.SelectionChanged += OnSelectionChanged;
        _curve = null;
        _shownStructure = -1; _shownRevision = -1; _shownDetails = new((VfxPart)(-1));
        _viewport?.Show(_document.Asset, restart: true);
        Refresh(force: true);
    }

    private void OnDocumentChanged(bool structure)
    {
        _viewport?.Show(_document.Asset);
        Refresh();
    }

    private void OnSelectionChanged() => Refresh();

    // What shows the document follows it: the stack when its structure changed, the details when
    // what is selected changed (not while one of its fields is being typed in), the time line always.
    private void Refresh(bool force = false)
    {
        var a = _document.Asset;
        if (NameBox.FocusState == FocusState.Unfocused) NameBox.Text = a.Name;
        DirtyDot.Visibility = _document.Dirty ? Visibility.Visible : Visibility.Collapsed;
        UndoButton.IsEnabled = _document.CanUndo; RedoButton.IsEnabled = _document.CanRedo;
        bool selectionMoved = _shownDetails != _document.Selection;
        if (force || selectionMoved || _shownStructure != _document.StructureRevision || _shownRevision != _document.Revision) { BuildStack(); _shownStructure = _document.StructureRevision; }
        if (force || selectionMoved || _shownRevision != _document.Revision && !EditingDetails()) { BuildDetails(); _shownDetails = _document.Selection; }
        _shownRevision = _document.Revision;
        Timeline.Show(a, _document.Selection);
        if (_viewport is { } v) v.HighlightEmitter = _document.Selection.Emitter;
        RefreshCurve(keepRange: !force);
        SceneNote.Visibility = a.Emitters.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SceneNote.Text = Loc.T("This effect has no emitter yet: add one from the stack on the left (Add emitter).");
    }

    // A field of the details panel has the keyboard (rebuilding it would take it away mid-typing).
    private bool EditingDetails()
    {
        var focused = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
        for (var e = focused; e is not null; e = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(e))
            if (e == DetailsPanel) return focused is TextBox or NumberBox || focused is FrameworkElement { Parent: NumberBox } || IsInside(focused, typeof(NumberBox));
        return false;
    }

    private static bool IsInside(DependencyObject? e, Type type)
    {
        for (; e is not null; e = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(e)) if (type.IsInstanceOfType(e)) return true;
        return false;
    }

    // --- Library ---------------------------------------------------------------------------------------

    internal VfxAsset? Save()
    {
        if (_library is null) return null;
        byte[]? thumbnail = Thumbnail();
        var saved = _library.Save(_document.Asset, thumbnail);
        _document.MarkSaved(saved);
        Status?.Invoke(Loc.F("{0} saved in your effects library.", saved.Name));
        Refresh();
        return saved;
    }

    // A small picture of the scene as it is now (the library's thumbnail).
    private byte[]? Thumbnail()
    {
        if (_viewport?.Capture() is not { } capture || capture.Width < 8) return null;
        try { return VfxImages.Png(capture.Pixels, capture.Width, capture.Height, 256); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }

    private sealed record LibraryRow(string Id, string Name, string Detail)
    {
        public override string ToString() => Name;
    }

    private void RefreshLibrary()
    {
        if (_library is null) return;
        string query = LibrarySearch.Text.Trim();
        var rows = _library.List().Where(a => query.Length == 0 || a.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Select(a => new LibraryRow(a.Id, a.Name, Loc.F("{0} emitters · {1:0.#} s{2}", a.Emitters.Count, a.Length, a.Loop ? Loc.T(" · loops") : ""))).ToList();
        LibraryList.Items.Clear();
        foreach (var row in rows) LibraryList.Items.Add(LibraryItem(row));
        LibraryEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private FrameworkElement LibraryItem(LibraryRow row)
    {
        var grid = new Grid { ColumnSpacing = 8, Padding = new Thickness(0, 4, 0, 4), Tag = row };
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(48) }); grid.ColumnDefinitions.Add(new());
        var image = new Image { Width = 48, Height = 36, Stretch = Microsoft.UI.Xaml.Media.Stretch.UniformToFill };
        string thumb = _library!.ThumbnailPath(row.Id);
        if (File.Exists(thumb)) image.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(thumb)) { CreateOptions = Microsoft.UI.Xaml.Media.Imaging.BitmapCreateOptions.IgnoreImageCache };
        grid.Children.Add(new Border { Child = image, CornerRadius = new CornerRadius(3), Background = VfxFields.Brush("ThumbBackgroundBrush") });
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = row.Name, FontWeight = VfxFields.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        text.Children.Add(new TextBlock { Text = row.Detail, Style = VfxFields.Res("HintStyle") });
        Grid.SetColumn(text, 1); grid.Children.Add(text);
        return grid;
    }

    private void OnLibrarySearch(object sender, TextChangedEventArgs e) => RefreshLibrary();

    private async void OnImportPackage(object sender, RoutedEventArgs e)
    {
        if (PickFolder is null || await PickFolder() is not { } folder) return;
        ImportPackage(folder);
    }

    // Effects made elsewhere (.vfx.json and their PNGs) into the library; the first one opens.
    internal IReadOnlyList<VfxAsset> ImportPackage(string path, string? prefix = null)
    {
        if (_library is null) return [];
        try
        {
            var saved = _library.ImportPackage(path, prefix);
            if (saved.Count > 0) { ConfirmLeave(); Open(saved[0]); }
            Status?.Invoke(Loc.F("{0} effects imported into your library.", saved.Count));
            RefreshLibrary();
            return saved;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            Status?.Invoke(Loc.F("The package could not be imported: {0}", ex.Message));
            return [];
        }
    }

    // An image file as a picture of the library (PNG); returns the depot path a renderer names it by.
    internal string ImportTexture(string file, string? name = null)
    {
        if (_library is null) throw new InvalidOperationException("The library is not available.");
        return _library.SaveTexture(name ?? Path.GetFileNameWithoutExtension(file), NCWE.Formats.Fx.VfxTextureFiles.ToPng(file));
    }

    private void OnLibraryItem(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not FrameworkElement { Tag: LibraryRow row } || _library?.Get(row.Id) is not { } asset) return;
        if (row.Id == _document.Asset.Id) return;
        ConfirmLeave();
        Open(asset);
        LeftTabs.SelectedItem = StackTab;
    }

    private void OnLibraryRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (_library is null || (e.OriginalSource as DependencyObject) is not { } source) return;
        LibraryRow? row = null;
        for (var d = source; d is not null && row is null; d = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(d)) if (d is FrameworkElement { Tag: LibraryRow r }) row = r;
        if (row is null) return;
        var menu = new MenuFlyout();
        void Item(string text, string glyph, Action action) { var i = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } }; i.Click += (_, _) => action(); menu.Items.Add(i); }
        Item(Loc.T("Duplicate"), "", () => _library.Duplicate(row.Id));
        Item(Loc.T("Delete"), "", () =>
        {
            _library.Delete(row.Id);
            if (row.Id == _document.Asset.Id) { var a = _document.Asset.Clone(); a.Id = ""; Open(a); }
            Status?.Invoke(Loc.F("{0} deleted from your effects library.", row.Name));
        });
        menu.ShowAt((FrameworkElement)sender, e.GetPosition((FrameworkElement)sender));
    }

    // --- Toolbar ----------------------------------------------------------------------------------------

    private void OnBack(object sender, RoutedEventArgs e) => Back?.Invoke();
    private void OnSave(object sender, RoutedEventArgs e) => Save();
    private void OnUndo(object sender, RoutedEventArgs e) => _document.Undo();
    private void OnRedo(object sender, RoutedEventArgs e) => _document.Redo();

    private void OnNameCommitted(object sender, RoutedEventArgs e)
    {
        string name = NameBox.Text.Trim();
        if (name.Length > 0 && name != _document.Asset.Name) _document.Edit(a => a.Name = name);
        else NameBox.Text = _document.Asset.Name;
    }

    private void OnNameKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter) { OnNameCommitted(sender, e); Scene.Focus(FocusState.Programmatic); e.Handled = true; }
    }

    private async void OnOpenGame(object sender, RoutedEventArgs e)
    {
        if (_index is null || GameEffects is null) return;
        var paths = GameEffects();
        var search = new TextBox { PlaceholderText = Loc.T("Search the game's effects (fire, smoke, spark, explosion, magic, blood...)") };
        var list = new ListView { Height = 380, SelectionMode = ListViewSelectionMode.Single };
        var count = new TextBlock { Style = VfxFields.Res("HintStyle") };
        void Fill()
        {
            string[] words = search.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var found = paths.Where(p => words.All(w => p.Contains(w, StringComparison.OrdinalIgnoreCase))).Take(400).ToList();
            list.Items.Clear(); foreach (var p in found) list.Items.Add(p);
            count.Text = Loc.F("{0} shown of {1:N0} effects and particle systems", found.Count, paths.Count);
        }
        search.TextChanged += (_, _) => Fill();
        var panel = new StackPanel { Spacing = 8, Width = 620 };
        panel.Children.Add(VfxFields.Hint(Loc.T("A copy of what you choose opens here: its emitters, modules, timings, pictures and material settings. What the editor does not draw (screen effects, beams, heat haze, liquids) is kept as it is.")));
        panel.Children.Add(search); panel.Children.Add(list); panel.Children.Add(count);
        Fill();
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = Loc.T("Start from a game effect"), Content = panel, PrimaryButtonText = Loc.T("Open a copy"), CloseButtonText = Loc.T("Cancel"),
            DefaultButton = ContentDialogButton.Primary
        };
        bool picked = false;
        list.DoubleTapped += (_, _) => { if (list.SelectedItem is string) { picked = true; dialog.Hide(); } };
        var result = await dialog.ShowAsync();
        if ((result == ContentDialogResult.Primary || picked) && list.SelectedItem is string path) OpenGame(path);
    }

    // A game effect or particle system as a new effect of the library (not saved yet).
    internal bool OpenGame(string path)
    {
        if (_index is null) return false;
        string name = Path.GetFileNameWithoutExtension(path).Replace('_', ' ');
        VfxAsset? asset = null;
        if (path.EndsWith(".effect", StringComparison.OrdinalIgnoreCase) && _index.ReadEffect(path) is { } effect)
            asset = VfxCompiler.FromGame(effect, p => _index.ReadParticleSystem(p), name);
        else if (_index.ReadParticleSystem(path) is { } system)
            asset = VfxCompiler.FromGame(system, name, "game:" + path);
        if (asset is null) { Status?.Invoke(Loc.F("{0} could not be read.", Path.GetFileName(path))); return false; }
        NewEffect(asset);
        int hidden = asset.Emitters.Count(e => !VfxCompiler.ToEmitter(e, 1).Drawable);
        Status?.Invoke(hidden == 0 ? Loc.F("A copy of {0} is open. Save it to keep it.", name) : Loc.F("A copy of {0} is open; {1} of its emitters are not drawn by the editor (kept as they are).", name, hidden));
        return true;
    }

    private void OnViewToggle(object sender, RoutedEventArgs e)
    {
        if (_viewport is not { } v) return;
        v.ShowGrid = GridToggle.IsChecked == true; v.ShowShapes = ShapesToggle.IsChecked == true; v.ShowBounds = BoundsToggle.IsChecked == true;
    }

    private void OnMotionChoice(object sender, SelectionChangedEventArgs e)
    {
        if (_viewport is { } v && MotionChoice.SelectedItem is ComboBoxItem { Tag: string tag } && Enum.TryParse<VfxViewport.MotionKind>(tag, out var motion)) { v.Motion = motion; v.Restart(); }
    }

    private void OnBackdropChoice(object sender, SelectionChangedEventArgs e)
    {
        if (_viewport is not { } v || BackdropChoice.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        var c = tag.Split(',').Select(x => float.Parse(x, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        v.Background = new(c[0], c[1], c[2]);
    }

    private void OnLeftTab(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        bool library = sender.SelectedItem == LibraryTab;
        StackScroll.Visibility = library ? Visibility.Collapsed : Visibility.Visible;
        LibraryPane.Visibility = library ? Visibility.Visible : Visibility.Collapsed;
        if (library) RefreshLibrary();
    }

    private void OnBottomTab(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        bool curve = sender.SelectedItem == CurveTab;
        Timeline.Visibility = curve ? Visibility.Collapsed : Visibility.Visible;
        CurvePane.Visibility = curve ? Visibility.Visible : Visibility.Collapsed;
        if (curve) RefreshCurve(keepRange: true);
    }

    // --- Transport ----------------------------------------------------------------------------------------

    private void OnRestart(object sender, RoutedEventArgs e) => _viewport?.Restart();
    private void OnPlayPause(object sender, RoutedEventArgs e) => SetPlaying(!(_viewport?.Playing ?? true));
    internal void SetPlaying(bool playing)
    {
        if (_viewport is null) return;
        _viewport.Playing = playing;
        PlayIcon.Glyph = playing ? "" : "";
    }
    private void OnLoopToggle(object sender, RoutedEventArgs e) { if (_viewport is { } v) v.LoopPlayback = LoopToggle.IsChecked == true; }
    private void OnSpeedChoice(object sender, SelectionChangedEventArgs e)
    {
        if (_viewport is { } v && SpeedChoice.SelectedItem is ComboBoxItem { Tag: string tag }) v.Speed = float.Parse(tag, System.Globalization.CultureInfo.InvariantCulture);
    }

    private double _statsAt;
    private void OnSceneFrame()
    {
        if (_viewport is not { } v) return;
        Timeline.SetTime(v.Time);
        double now = Environment.TickCount64 / 1000.0;
        if (now - _statsAt < .2) return;
        _statsAt = now;
        TimeText.Text = Loc.F("{0:0.00} s / {1:0.0#} s", v.Time, _document.Asset.Length);
        var (shown, total) = v.Emitters;
        StatsText.Text = Loc.F("{0:N0} particles · {1} of {2} emitters drawn · {3:0} fps", v.Particles, shown, total, v.Fps)
            + (v.Failed ? "\n" + Loc.F("The 3D scene stopped: {0}", v.Failure) : "");
    }

    private void OnKeys(object sender, KeyRoutedEventArgs e)
    {
        var focused = FocusManager.GetFocusedElement(XamlRoot);
        bool typing = focused is TextBox or AutoSuggestBox || IsInside(focused as DependencyObject, typeof(NumberBox)) || IsInside(focused as DependencyObject, typeof(TextBox));
        bool ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (ctrl && e.Key == VirtualKey.S) { Save(); e.Handled = true; return; }
        if (typing) return;
        if (ctrl && e.Key == VirtualKey.Z) { _document.Undo(); e.Handled = true; }
        else if (ctrl && e.Key == VirtualKey.Y) { _document.Redo(); e.Handled = true; }
        else if (ctrl && e.Key == VirtualKey.D && _document.Selection.Emitter >= 0) { _document.DuplicateEmitter(_document.Selection.Emitter); e.Handled = true; }
        else if (e.Key == VirtualKey.Space) { SetPlaying(!(_viewport?.Playing ?? true)); e.Handled = true; }
        else if (e.Key == VirtualKey.F) { _viewport?.FrameEffect(); e.Handled = true; }
        else if (e.Key == VirtualKey.Delete) { DeleteSelected(); e.Handled = true; }
        else if (e.Key == VirtualKey.Escape && _document.Selection != VfxSelection.Effect) { _document.Select(VfxSelection.Effect); e.Handled = true; }
    }

    private void DeleteSelected()
    {
        var s = _document.Selection;
        switch (s.Part)
        {
            case VfxPart.Module: _document.RemoveModule(s.Emitter, s.Index); break;
            case VfxPart.Emitter: _document.RemoveEmitter(s.Emitter); break;
            case VfxPart.Light: _document.Edit(a => a.Lights.RemoveAt(s.Index), structure: true); break;
            case VfxPart.Sound: _document.Edit(a => a.Sounds.RemoveAt(s.Index), structure: true); break;
        }
    }

    // --- Curve editor ---------------------------------------------------------------------------------------

    internal void EditCurve(VfxSelection owner, string key, int channels, bool color, string title)
    {
        _curve = (owner, key, channels, color, title);
        BottomTabs.SelectedItem = CurveTab;
        RefreshCurve(keepRange: false);
    }

    private void RefreshCurve(bool keepRange)
    {
        CurveSide.Children.Clear();
        var value = _curve is { } c ? CurveValue(c.Owner, c.Key) : null;
        if (value is not { Mode: FxValue.Mode.Curve }) { Curves.Show(null, 1, false, ""); CurveSide.Children.Add(VfxFields.Hint(Loc.T("No curve is open. Set a value of a module to Curve, then use its edit button."))); return; }
        var (owner, key, channels, color, title) = _curve!.Value;
        Curves.Show(value, channels, color, title, keepRange);
        CurveSide.Children.Add(new TextBlock { Text = title, FontWeight = VfxFields.SemiBold, TextWrapping = TextWrapping.Wrap });
        CurveSide.Children.Add(VfxFields.Hint(Loc.T("Across: the particle's life (0 to 100 %). Drag keys; double-click adds one; right-click removes one; Shift moves every channel together.")));
        var fit = new Button { Content = Loc.T("Fit the view"), HorizontalAlignment = HorizontalAlignment.Stretch };
        fit.Click += (_, _) => Curves.FitRange();
        CurveSide.Children.Add(fit);
        var flat = new Button { Content = Loc.T("Reset to a straight line"), HorizontalAlignment = HorizontalAlignment.Stretch };
        flat.Click += (_, _) => { var v = value.Clone(); var first = v.Keys[0].Clone(); var last = v.Keys[^1].Clone(); first.Time = 0; last.Time = 1; v.Keys = [first, last]; OnCurveChanged(v, ""); };
        CurveSide.Children.Add(flat);
    }

    private void OnCurveChanged(VfxValue value, string merge)
    {
        if (_curve is not { } c) return;
        SetValue(c.Owner, c.Key, value, merge.Length > 0 ? "curve-" + c.Key : null);
    }

    // Where a value of the details panel lives: a module's parameter, the emitter's spawn rate, a light's radius or intensity.
    private VfxValue? CurveValue(VfxSelection owner, string key)
    {
        var a = _document.Asset;
        try
        {
            return owner.Part switch
            {
                VfxPart.Module => a.Emitters[owner.Emitter].Modules[owner.Index].Value(key),
                VfxPart.Emission => a.Emitters[owner.Emitter].SpawnRate,
                VfxPart.Light => key == "radius" ? a.Lights[owner.Index].Radius : a.Lights[owner.Index].Intensity,
                _ => null
            };
        }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    private void SetValue(VfxSelection owner, string key, VfxValue value, string? merge)
    {
        _document.Edit(a =>
        {
            switch (owner.Part)
            {
                case VfxPart.Module: a.Emitters[owner.Emitter].Modules[owner.Index].Values[key] = value.Clone(); break;
                case VfxPart.Emission: a.Emitters[owner.Emitter].SpawnRate = value.Clone(); break;
                case VfxPart.Light: if (key == "radius") a.Lights[owner.Index].Radius = value.Clone(); else a.Lights[owner.Index].Intensity = value.Clone(); break;
            }
        }, merge: merge);
    }
}
