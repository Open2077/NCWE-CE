// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using NCWE.Core.Animation;
using NCWE.Core.Animation.Locomotion;
using NCWE.Formats.Animation;
using NCWE.Studio.Session;
using NCWE.Studio.Vfx;
using Windows.System;

namespace NCWE.Studio.Animation;

// The animation studio (MainWindow switches to it from the world and back, as to the VFX
// editor): an animation of the user's library played on the game's man or woman, its source,
// settings, bone mapping and key poses on the right, its time line below; or a locomotion style
// (an Open77 graph of states and transitions whose clips are the library's animations), driven by
// its parameters as the Open77 client drives it. Every edit is one undo step; the animation is
// rebuilt in the background after each (what plays is what is exported).
public sealed partial class AnimWorkspace : UserControl
{
    private enum Editing { Animation, Style }

    private StudioSession? _session;
    private NCWE.Formats.GameArchiveIndex? _index;
    private AnimViewport? _viewport;
    private Editing _editing = Editing.Animation;
    private AnimDocument<AnimAsset> _anim = AnimationDocument(new AnimAsset(), dirty: false);
    private AnimDocument<LocomotionStyle> _style = StyleDocument(new LocomotionStyle(), dirty: false);
    private string _animId = "", _styleId = "";
    private long _shownAnim = -1, _shownStyle = -1;
    private bool _shownStyleMode;
    private string _detailsFor = "";

    // The animation open, built on the body shown (null while the first build runs or after an error).
    private RigAnimation? _built;
    private string _buildError = "";
    private bool _building;
    private CancellationTokenSource? _buildCancel;
    private int _buildGeneration;
    // Its source, read once per source.
    private AnimSource? _source;
    private string _sourceKey = "", _sourceError = "";
    private Vector3[][]? _sourcePoses;
    private int[] _sourceParents = [];

    private float _time, _speed = 1;
    private bool _playing = true, _loopPlayback = true;
    private string? _joint;
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private double _lastFrame;

    internal Action? Back { get; set; }
    internal Action<string>? Status { get; set; }
    internal Func<Task<IReadOnlyList<string>>>? PickAnimationFiles { get; set; }
    internal Func<Task<string?>>? PickFolder { get; set; }

    public bool IsOpen { get; private set; }
    internal AnimViewport? Scene3D => _viewport;
    internal bool EditingStyle => _editing == Editing.Style;
    internal AnimAsset Animation => _anim.Value with { Id = _animId };
    internal LocomotionStyle Style => _style.Value with { Id = _styleId };
    internal RigAnimation? Built => _built;
    internal string BuildError => _buildError;
    internal bool Building => _building;
    internal float Time => _time;
    internal bool Playing => _playing;
    internal AnimBody Body => _viewport?.Body ?? AnimBody.Male;
    internal string? SelectedJoint => _joint;

    public AnimWorkspace()
    {
        InitializeComponent();
        Timeline.Seek += t => { _time = t; _playing = false; PlayIcon.Glyph = ""; };
        Timeline.MoveKey += (key, t) => QuietEdit(a => a with { Keys = [.. a.Keys.Select(k => k == key ? k with { Time = t } : k)] }, "key-move");
        // The key cards show times: brought up to date once the drag ends.
        Timeline.DragEnded += () => Refresh(force: true);
        Timeline.AddKey += (bone, t) => AddKey(bone, t);
        Timeline.SelectKey += key => { SelectJoint(key.Bone); _time = key.Time; };
        Graph.SelectState += id => { _graphSelection = "s:" + id; RefreshStyle(force: true); };
        Graph.SelectTransition += id => { _graphSelection = "t:" + id; RefreshStyle(force: true); };
        Graph.MoveState += (id, x, y) => _style.Edit(s => s with { Graph = s.Graph with { States = [.. s.Graph.States.Select(st => st.Id == id ? st with { X = x, Y = y } : st)] } }, "move-" + id);
        PreviewKeyDown += OnKeys;
        Loaded += (_, _) => Loc.Translate(this);
        Bind(_anim);
    }

    private static AnimDocument<AnimAsset> AnimationDocument(AnimAsset asset, bool dirty) => new(asset, a => a.ToJson(), AnimAsset.FromJson, dirty);
    private static AnimDocument<LocomotionStyle> StyleDocument(LocomotionStyle style, bool dirty) => new(style, s => s.ToJson(), LocomotionStyle.FromJson, dirty);

    // Called once the game is open (the characters and the game's animations come from it).
    internal void Attach(StudioSession session)
    {
        if (session.Index is not { } index) return;
        if (_session != session) session.Animations.Changed += () => DispatcherQueue.TryEnqueue(() => { RefreshLibrary(); if (_editing == Editing.Style) BuildStyleClips(); });
        if (_session == session && _index == index) return;
        _session = session; _index = index;
        _viewport?.Dispose();
        _viewport = new AnimViewport(Scene, index) { Active = IsOpen };
        _viewport.Frame += OnSceneFrame;
        _viewport.JointClicked += joint => SelectJoint(joint);
        _sourceKey = "";
        Rebuild();
        RefreshLibrary();
    }

    internal void SetOpen(bool open)
    {
        IsOpen = open;
        Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (_viewport is { } v) v.Active = open;
        if (open) { Refresh(force: true); RefreshLibrary(); Scene.Focus(FocusState.Programmatic); _lastFrame = _clock.Elapsed.TotalSeconds; }
    }

    // --- Documents ---------------------------------------------------------------------------------

    internal void OpenAnimation(AnimAsset asset, bool dirty = false)
    {
        KeepChanges();
        _animId = asset.Id;
        Bind(AnimationDocument(asset with { }, dirty));
        SetEditing(Editing.Animation);
        _time = 0; _playing = true;
        _viewport?.Frame3D();
    }

    internal void OpenStyle(LocomotionStyle style, bool dirty = false)
    {
        KeepChanges();
        _styleId = style.Id;
        _style.Changed -= OnStyleChanged;
        _style = StyleDocument(style with { }, dirty);
        _style.Changed += OnStyleChanged;
        _graphSelection = null;
        SetEditing(Editing.Style);
        ResetMachine();
        BuildStyleClips();
        SetPlaying(true);
    }

    // Unsaved changes are kept by saving them before another document opens (no dialog: undo is there).
    private void KeepChanges()
    {
        if (_session is null) return;
        if (_anim.Dirty && (_animId.Length > 0 || _anim.Value.Kind != AnimSourceKind.Empty || _anim.Value.Keys.Length > 0)) SaveAnimation();
        if (_style.Dirty) SaveStyle();
    }

    private void Bind(AnimDocument<AnimAsset> document)
    {
        _anim.Changed -= OnAnimationChanged;
        _anim = document;
        _anim.Changed += OnAnimationChanged;
        _shownAnim = -1;
        _detailsFor = "";
        _mappingOpen = null;
        if (_joint is not null && !CyberpunkRig.Load(Body).Names.ContainsKey(_joint)) _joint = null;
        Rebuild();
        Refresh(force: true);
    }

    private void SetEditing(Editing editing)
    {
        _editing = editing;
        BottomTabs.SelectedItem = editing == Editing.Style ? GraphTab : TimelineTab;
        // A graph needs more room than a time line; a clip package has neither (one native state).
        BottomRow.Height = new GridLength(editing == Editing.Style ? (_style.Value.IsClipPackage ? 0 : 300) : 210);
        GraphTab.Visibility = editing == Editing.Style && _style.Value.IsClipPackage ? Visibility.Collapsed : Visibility.Visible;
        LeftTabs.SelectedItem = editing == Editing.Style ? StylesTab : AnimationsTab;
        Refresh(force: true);
    }

    private void OnAnimationChanged()
    {
        // A quiet edit (a field of the details, a key dragged on the time line) leaves the details as
        // they are unless their layout changes: rebuilding them on every step made playback stutter.
        if (_quietEdit && DetailsShape(_anim.Value) == _shapeShown) _shownAnim = _anim.Revision;
        Rebuild();
        Refresh();
    }

    private bool _quietEdit;
    private string _shapeShown = "";

    private void QuietEdit(Func<AnimAsset, AnimAsset> change, string? merge = null)
    {
        _quietEdit = true;
        try { _anim.Edit(change, merge); }
        finally { _quietEdit = false; }
    }

    // What the details' layout depends on (not the numbers their fields show).
    private string DetailsShape(AnimAsset a) => string.Join("|", _animId, _anim.Dirty, a.Kind, a.SourceClip, a.Settings.Loop, a.Settings.InPlace,
        a.Mapping is null ? "" : string.Join(",", a.Mapping.Select(m => m.Key + "=" + m.Value)), _joint,
        string.Join(",", a.Keys.GroupBy(k => k.Bone).Select(g => g.Key + ":" + g.Count())));

    // What shows the documents follows them; the details are rebuilt unless one of their fields is being typed in.
    private void Refresh(bool force = false)
    {
        bool style = _editing == Editing.Style;
        if (NameBox.FocusState == FocusState.Unfocused) NameBox.Text = style ? _style.Value.Graph.Name : _anim.Value.Name;
        NameBox.PlaceholderText = style ? Loc.T("Style name") : Loc.T("Animation name");
        DocumentGlyph.Glyph = style ? "" : "";
        DirtyDot.Visibility = (style ? _style.Dirty : _anim.Dirty) ? Visibility.Visible : Visibility.Collapsed;
        UndoButton.IsEnabled = style ? _style.CanUndo : _anim.CanUndo;
        RedoButton.IsEnabled = style ? _style.CanRedo : _anim.CanRedo;
        ExportStyleItem.IsEnabled = style;
        ExportAnimsItem.IsEnabled = !style;
        DrivePanel.Visibility = style ? Visibility.Visible : Visibility.Collapsed;
        if (style) { RefreshStyle(force); return; }
        bool changed = force || _shownStyleMode || _shownAnim != _anim.Revision;
        if (changed && (force || !EditingDetails())) { BuildAnimationDetails(); _shownAnim = _anim.Revision; _shapeShown = DetailsShape(_anim.Value); }
        _shownStyleMode = false;
        RefreshTimeline();
        RefreshNote();
    }

    private void RefreshTimeline()
    {
        float duration = _built?.Duration ?? (_anim.Value.Kind == AnimSourceKind.Empty ? _anim.Value.EmptyDuration : 1);
        Timeline.Show(duration, _anim.Value.Settings.Fps, _anim.Value.Keys, _joint);
    }

    // Nothing open yet (a new empty animation nobody touched): how the studio works, and where to start.
    private void RefreshWelcome()
    {
        bool nothing = _editing == Editing.Animation && _animId.Length == 0 && !_anim.Dirty && _anim.Value.Kind == AnimSourceKind.Empty && _anim.Value.Keys.Length == 0;
        WelcomeCard.Visibility = nothing ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnWelcomeImport(object sender, RoutedEventArgs e) => OnImportFile(sender, e);
    private void OnWelcomeGame(object sender, RoutedEventArgs e) => OnOpenGame(sender, e);
    private void OnWelcomeLibrary(object sender, RoutedEventArgs e) => LeftTabs.SelectedItem = AnimationsTab;

    private void RefreshNote()
    {
        RefreshWelcome();
        string note = _editing == Editing.Style ? StyleNote()
            : _buildError.Length > 0 ? Loc.F("The animation could not be built: {0}", _buildError)
            : _built is null && _building ? Loc.T("Building the animation…")
            : "";
        if (_viewport is { ModelStatus.Length: > 0 } v) note = v.ModelStatus + (note.Length > 0 ? "\n" + note : "");
        SceneNote.Text = note;
        SceneNote.Visibility = note.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // A field of the details panel has the keyboard (rebuilding it would take it away mid-typing).
    private bool EditingDetails()
    {
        var focused = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
        bool inside = false;
        for (var e = focused; e is not null; e = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(e)) if (e == DetailsPanel) { inside = true; break; }
        return inside && (focused is TextBox || IsInside(focused, typeof(NumberBox)));
    }

    private static bool IsInside(DependencyObject? e, Type type)
    {
        for (; e is not null; e = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(e)) if (type.IsInstanceOfType(e)) return true;
        return false;
    }

    // --- Building ------------------------------------------------------------------------------------

    // The open animation rebuilt off the UI thread (a large FBX takes a moment); the newest edit wins.
    private void Rebuild()
    {
        if (_session is not { } s) return;
        _buildCancel?.Cancel();
        var cancel = _buildCancel = new CancellationTokenSource();
        int generation = ++_buildGeneration;
        var asset = Animation;
        var body = Body;
        string sourceKey = asset.Kind switch { AnimSourceKind.File => asset.Id + "|" + asset.SourceFile, AnimSourceKind.Game => asset.GameResource + "|" + asset.GameAnimation, _ => "" };
        bool newSource = sourceKey != _sourceKey;
        _building = true;
        RefreshNote();
        Task.Run(async () =>
        {
            await Task.Delay(60, cancel.Token);
            var source = asset.Kind == AnimSourceKind.Empty ? null : s.AnimationSource(asset, cancel.Token);
            // A build that fails (a short mapping) keeps the source: its bones are what the mapping is fixed with.
            RigAnimation? built = null;
            string error = "";
            try { built = AnimBuild.Build(asset, source, body, cancel.Token); }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or ArgumentException) { error = ex.Message; }
            Vector3[][]? poses = null;
            if (built is not null && source is not null && !AnimRetarget.IsGameRig(source.Skeleton))
                try
                {
                    var clip = AnimBuild.Clip(source, asset.SourceClip);
                    poses = AnimRetarget.SourcePoses(source.Skeleton, clip, built.Rig, AnimBuild.Mapping(asset, source.Skeleton), asset.Settings.HeadingDegrees, built.HipScale, new Vector3(1.1f, 0, 0), asset.Settings.InPlace, cancel.Token);
                }
                catch (InvalidDataException) { }
            return (source, built, poses, error);
        }, cancel.Token).ContinueWith(t => DispatcherQueue.TryEnqueue(() =>
        {
            if (generation != _buildGeneration) return;
            _building = false;
            if (t.IsCanceled) return;
            if (t.IsFaulted)
            {
                // The source itself could not be read.
                var error = t.Exception!.GetBaseException();
                _buildError = error.Message;
                _built = null;
                if (newSource) { _source = null; _sourceKey = sourceKey; _sourceError = error.Message; }
            }
            else
            {
                var (source, built, poses, error) = t.Result;
                _buildError = error; _built = built;
                if (newSource || !ReferenceEquals(source, _source)) { _source = source; _sourceKey = sourceKey; _sourceError = ""; }
                _sourcePoses = poses;
                _sourceParents = source is null ? [] : [.. source.Skeleton.Bones.Select(b => b.Parent)];
                if (built is not null && _time > built.Duration) _time = built.Duration > 0 ? _time % built.Duration : 0;
            }
            // The details show the source and the build's notes: rebuilt when those changed (an edit
            // already rebuilt them; a second rebuild per edit made playback stutter).
            string shown = string.Join("|", _sourceKey, _sourceError, _buildError, string.Join(",", _built?.Notes ?? []), _built is null);
            if (_editing == Editing.Animation)
            {
                if (shown != _detailsFor) { _detailsFor = shown; _shownAnim = -1; Refresh(); }
                else { RefreshTimeline(); RefreshNote(); }
            }
        }), TaskScheduler.Default);
    }

    // --- Playing ------------------------------------------------------------------------------------

    private double _statsAt, _textAt;

    // The transport's time text: ten times a second is enough (setting it every frame costs a layout).
    private bool TextDue()
    {
        double now = _clock.Elapsed.TotalSeconds;
        if (now - _textAt < .1) return false;
        _textAt = now;
        return true;
    }

    private void OnSceneFrame()
    {
        if (_viewport is not { } v) return;
        double now = _clock.Elapsed.TotalSeconds;
        float dt = (float)Math.Clamp(now - _lastFrame, 0, .1); _lastFrame = now;
        if (_editing == Editing.Style) StepStyle(v, dt);
        else StepAnimation(v, dt);
        if (now - _statsAt < .2) return;
        _statsAt = now;
        StatsText.Text = Stats(v);
        if (_editing == Editing.Animation) TimeText.Text = Loc.F("{0:0.00} s / {1:0.00} s · frame {2}", _time, _built?.Duration ?? 0, (int)MathF.Round(_time * (_built?.Fps ?? 30)));
        RefreshNote();
    }

    private void StepAnimation(AnimViewport v, float dt)
    {
        v.Mix = null;
        v.Animation = _built;
        if (_built is not { } a) { v.SourceSkeleton = null; return; }
        if (_playing && a.Duration > 0)
        {
            _time += dt * _speed;
            if (_time > a.Duration)
            {
                if (_loopPlayback) _time %= a.Duration;
                else { _time = a.Duration; _playing = false; PlayIcon.Glyph = ""; }
            }
        }
        v.Time = _time;
        Timeline.SetTime(_time);
        // The source as read: the same moment, before speed and trimming.
        if (v.ShowSource && _sourcePoses is { Length: > 0 } poses && _source is { } source)
        {
            var settings = _anim.Value.Settings;
            var clip = source.Clips.FirstOrDefault(c => c.Name == _anim.Value.SourceClip) ?? source.Clips[0];
            float at = settings.TrimStart + _time * settings.Speed;
            int frame = Math.Clamp((int)MathF.Round(at * clip.Fps), 0, poses.Length - 1);
            v.SourceSkeleton = (poses[0], poses[frame], _sourceParents);
        }
        else v.SourceSkeleton = null;
    }

    private string Stats(AnimViewport v)
    {
        string body = Body == AnimBody.Female ? "woman_base" : "man_base";
        if (_editing == Editing.Style)
            return _snapshot is { } snap
                ? Loc.F("{0} · state {1} · {2} clips playing · {3:0} fps", body, snap.State, snap.Samples.Length, v.Fps) + (snap.Transition is { } tr ? "\n" + Loc.F("crossfade {0} ({1:0%})", tr, snap.Mix) : "")
                : Loc.F("{0} · {1:0} fps", body, v.Fps);
        if (_built is not { } a) return Loc.F("{0} · {1:0} fps", body, v.Fps);
        string text = Loc.F("{0} · {1} frames at {2:0.#} fps · {3:0.00} s · {4:0} fps", body, a.Frames, a.Fps, a.Duration, v.Fps);
        if (_anim.Value.Settings.Loop) { var (deg, m) = a.LoopSeam(); text += "\n" + Loc.F("loop seam {0:0.#}° · {1:0.000} m", deg, m); }
        if (v.Failed) text += "\n" + Loc.F("The 3D scene stopped: {0}", v.Failure);
        return text;
    }

    internal void SetPlaying(bool playing)
    {
        _playing = playing;
        PlayIcon.Glyph = playing ? "" : "";
        _lastFrame = _clock.Elapsed.TotalSeconds;
    }

    internal void Seek(float time) { _time = Math.Max(0, Math.Min(time, _built?.Duration ?? time)); SetPlaying(false); }

    private void Step(int frames)
    {
        float fps = _built?.Fps ?? 30;
        SetPlaying(false);
        float duration = _built?.Duration ?? 0;
        _time = Math.Clamp(MathF.Round(_time * fps + frames) / fps, 0, duration);
    }

    private void OnRestart(object sender, RoutedEventArgs e) { _time = 0; if (_editing == Editing.Style) ResetMachine(); SetPlaying(true); }
    private void OnPlayPause(object sender, RoutedEventArgs e) => SetPlaying(!_playing);
    private void OnStepBack(object sender, RoutedEventArgs e) => Step(-1);
    private void OnStepForward(object sender, RoutedEventArgs e) => Step(1);
    private void OnLoopToggle(object sender, RoutedEventArgs e) => _loopPlayback = LoopToggle.IsChecked == true;
    private void OnSpeedChoice(object sender, SelectionChangedEventArgs e)
    {
        if (SpeedChoice.SelectedItem is ComboBoxItem { Tag: string tag }) _speed = float.Parse(tag, System.Globalization.CultureInfo.InvariantCulture);
    }

    // --- Joints and keys -----------------------------------------------------------------------------

    internal void SelectJoint(string? joint)
    {
        if (_joint == joint) return;
        _joint = joint;
        if (_viewport is { } v) v.SelectedJoint = joint;
        if (_editing == Editing.Animation) { RefreshTimeline(); BuildAnimationDetails(); _shownAnim = _anim.Revision; }
    }

    // A key at a time: the pose there now (the key poses' own value), so that adding one changes nothing until it is edited.
    internal void AddKey(string bone, float time)
    {
        var keys = _anim.Value.Keys.Where(k => k.Bone == bone).OrderBy(k => k.Time).ToList();
        if (keys.Any(k => MathF.Abs(k.Time - time) < 1e-4f)) return;
        var (rotation, move) = keys.Count == 0 ? (Quaternion.Identity, Vector3.Zero) : AnimEdit.Evaluate(keys, time);
        var key = new AnimKey(bone, time, AnimMath.ToEuler(rotation), move);
        _anim.Edit(a => a with { Keys = [.. a.Keys, key] });
        SelectJoint(bone);
    }

    // --- Library -------------------------------------------------------------------------------------

    internal AnimAsset? SaveAnimation()
    {
        if (_session is null) return null;
        var saved = _session.Animations.Save(Animation, Thumbnail());
        _animId = saved.Id;
        _anim.Dirty = false;
        Status?.Invoke(Loc.F("{0} saved in your animation library.", saved.Name));
        Refresh(force: true);
        QueueAutoExportsFor(saved.Id);
        return saved;
    }

    internal LocomotionStyle? SaveStyle()
    {
        if (_session is null) return null;
        var style = Style;
        if (style.Id.Length > 0 && _session.Animations.GetStyle(style.Id) is { } stored)
            style = style with { Open77 = stored.Open77 with { ExportFolder = style.Open77.ExportFolder.Length > 0 ? style.Open77.ExportFolder : stored.Open77.ExportFolder } };
        var saved = _session.Animations.SaveStyle(style);
        _styleId = saved.Id;
        _style.Dirty = false;
        Status?.Invoke(Loc.F("{0} saved in your Open77 packages.", saved.Name));
        Refresh();
        QueueAutoExport(saved.Id);
        return saved;
    }

    private byte[]? Thumbnail()
    {
        if (_viewport?.Capture() is not { } capture || capture.Width < 8) return null;
        try { return VfxImages.Png(capture.Pixels, capture.Width, capture.Height, 256); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }

    private sealed record LibraryRow(string Id, string Name, string Detail, bool Style)
    {
        public override string ToString() => Name;
    }

    private void RefreshLibrary()
    {
        if (_session is not { } s) return;
        string query = LibrarySearch.Text.Trim();
        bool styles = LeftTabs.SelectedItem == StylesTab;
        bool Match(string name) => query.Length == 0 || name.Contains(query, StringComparison.OrdinalIgnoreCase);
        var rows = styles
            ? s.Animations.ListStyles().Where(x => Match(x.Name)).Select(x => new LibraryRow(x.Id, x.Name, PackageLabel(x), true)).ToList()
            : s.Animations.List().Where(x => Match(x.Name)).Select(x => new LibraryRow(x.Id, x.Name, SourceLabel(x), false)).ToList();
        LibraryList.Items.Clear();
        foreach (var row in rows) LibraryList.Items.Add(LibraryItem(row));
        LibraryEmpty.Text = styles
            ? Loc.T("Open77 packages are what an Open77 server loads. Make one with New ▸ Clip package (animations a script plays) or New ▸ Locomotion style (how players walk and run).")
            : Loc.T("Animations you save are kept here, for every project. Import a file (FBX, glTF, BVH...), start from one of the game's animations, or make an empty one.");
        LibraryEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private string PackageLabel(LocomotionStyle p)
    {
        string kind = p.IsClipPackage ? Loc.F("clip package · {0} clips", p.Graph.Clips.Length) : Loc.F("locomotion style · {0} clips", p.Graph.Clips.Length);
        if (p.Open77.LastExport is null) return kind + " · " + Loc.T("not exported");
        return kind + " · " + (p.Open77.LastStamp == p.Stamp(_session!.Animations.Get) ? Loc.T("exported") : Loc.T("to export again"));
    }

    private static string SourceLabel(AnimAsset a) => a.Kind switch
    {
        AnimSourceKind.File => Loc.F("{0} file", Path.GetExtension(a.SourceFile).TrimStart('.').ToUpperInvariant()) + (a.SourceClip.Length > 0 ? " · " + a.SourceClip : ""),
        AnimSourceKind.Game => Loc.F("game · {0}", a.GameAnimation),
        _ => Loc.F("key poses · {0:0.#} s", a.EmptyDuration)
    } + (a.Keys.Length > 0 ? " · " + Loc.F("{0} keys", a.Keys.Length) : "");

    private FrameworkElement LibraryItem(LibraryRow row)
    {
        var grid = new Grid { ColumnSpacing = 8, Padding = new Thickness(0, 4, 0, 4), Tag = row };
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(48) }); grid.ColumnDefinitions.Add(new());
        FrameworkElement picture;
        string thumb = row.Style ? "" : _session!.Animations.ThumbnailPath(row.Id);
        if (thumb.Length > 0 && File.Exists(thumb))
            picture = new Image { Width = 48, Height = 36, Stretch = Microsoft.UI.Xaml.Media.Stretch.UniformToFill, Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(thumb)) { CreateOptions = Microsoft.UI.Xaml.Media.Imaging.BitmapCreateOptions.IgnoreImageCache } };
        else picture = new FontIcon { Glyph = row.Style ? (_session!.Animations.GetStyle(row.Id)?.IsClipPackage == true ? "\uE8F1" : "\uE9E9") : "\uE805", FontSize = 16, Foreground = VfxFields.Brush("TextSecondaryBrush") };
        grid.Children.Add(new Border { Child = picture, Width = 48, Height = 36, CornerRadius = new CornerRadius(3), Background = VfxFields.Brush("ThumbBackgroundBrush") });
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = row.Name, FontWeight = VfxFields.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        text.Children.Add(new TextBlock { Text = row.Detail, Style = VfxFields.Res("HintStyle"), TextTrimming = TextTrimming.CharacterEllipsis });
        Grid.SetColumn(text, 1); grid.Children.Add(text);
        return grid;
    }

    private void OnLibrarySearch(object sender, TextChangedEventArgs e) => RefreshLibrary();
    private void OnLeftTab(SelectorBar sender, SelectorBarSelectionChangedEventArgs args) => RefreshLibrary();

    private void OnLibraryItem(object sender, ItemClickEventArgs e)
    {
        if (_session is not { } s || e.ClickedItem is not FrameworkElement { Tag: LibraryRow row }) return;
        if (row.Style) { if (row.Id != _styleId || _editing != Editing.Style) { if (s.Animations.GetStyle(row.Id) is { } style) OpenStyle(style); } }
        else if (row.Id != _animId || _editing != Editing.Animation) { if (s.Animations.Get(row.Id) is { } asset) OpenAnimation(asset); }
    }

    private void OnLibraryRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (_session is not { } s || (e.OriginalSource as DependencyObject) is not { } source) return;
        LibraryRow? row = null;
        for (var d = source; d is not null && row is null; d = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(d)) if (d is FrameworkElement { Tag: LibraryRow r }) row = r;
        if (row is null) return;
        var menu = new MenuFlyout();
        void Item(string text, string glyph, Action action) { var i = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } }; i.Click += (_, _) => action(); menu.Items.Add(i); }
        if (!row.Style)
        {
            Item(Loc.T("Duplicate"), "", () => s.Animations.Duplicate(row.Id));
            if (_editing == Editing.Style && _styleId.Length > 0) Item(Loc.F("Add to {0}", Style.Name), "\uE710", () => { if (s.Animations.Get(row.Id) is { } a) AddClipToStyle(a); });
            Item(Loc.T("New clip package with it…"), "\uE8F1", async () => { if (s.Animations.Get(row.Id) is { } a && await AskName(Loc.T("New clip package"), a.Name) is { } name) NewClipPackage(name, [a]); });
            Item(Loc.T("Delete"), "", () =>
            {
                s.Animations.Delete(row.Id);
                if (row.Id == _animId) { _animId = ""; _anim.Dirty = true; }
                Status?.Invoke(Loc.F("{0} deleted from your animation library.", row.Name));
            });
        }
        else
        {
            Item(Loc.T("Duplicate"), "", () => { if (s.Animations.GetStyle(row.Id) is { } st) s.Animations.SaveStyle(st with { Id = "", Graph = st.Graph with { Id = st.Graph.Id + "_copy", Name = st.Graph.Name + " copy" } }); });
            Item(Loc.T("Delete"), "", () =>
            {
                s.Animations.DeleteStyle(row.Id);
                if (row.Id == _styleId) { _styleId = ""; _style.Dirty = true; }
                Status?.Invoke(Loc.F("{0} deleted from your Open77 packages.", row.Name));
            });
        }
        menu.ShowAt((FrameworkElement)sender, e.GetPosition((FrameworkElement)sender));
    }

    // --- Toolbar --------------------------------------------------------------------------------------

    private void OnBack(object sender, RoutedEventArgs e) => Back?.Invoke();
    private void OnSave(object sender, RoutedEventArgs e) { if (_editing == Editing.Style) SaveStyle(); else SaveAnimation(); }
    private void OnUndo(object sender, RoutedEventArgs e) { if (_editing == Editing.Style) _style.Undo(); else _anim.Undo(); }
    private void OnRedo(object sender, RoutedEventArgs e) { if (_editing == Editing.Style) _style.Redo(); else _anim.Redo(); }

    private void OnNewEmpty(object sender, RoutedEventArgs e) => NewEmpty(Loc.T("New animation"), 2);
    private void OnNewStyle(object sender, RoutedEventArgs e) => NewStyle(Loc.T("Custom walk style"));

    internal void NewEmpty(string name, float seconds)
    {
        OpenAnimation(new AnimAsset { Name = name, Kind = AnimSourceKind.Empty, EmptyDuration = Math.Clamp(seconds, .05f, 600) }, dirty: true);
        Status?.Invoke(Loc.T("An empty animation on the rest pose: click a joint, then add key poses."));
    }

    internal void NewStyle(string name, string? id = null)
    {
        string styleId = id ?? FreeStyleId(name);
        OpenStyle(new LocomotionStyle { Graph = LocomotionGraph.Starter(styleId, name) }, dirty: true);
        Status?.Invoke(Loc.T("A new locomotion style: give each state an animation of your library (Clips), then try it with the parameters at the top right."));
    }

    // What a script types in Open77.locomotion.set: the name in lowercase words ("my_dances").
    private static string CustomStyleId(string name)
    {
        var id = new System.Text.StringBuilder();
        foreach (char ch in name.Normalize(System.Text.NormalizationForm.FormD).ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch)) id.Append(ch);
            else if ((ch is ' ' or '-' or '_' or '.') && id.Length > 0 && id[^1] != '_') id.Append('_');
            if (id.Length >= 40) break;
        }
        string text = id.ToString().Trim('_');
        if (text.Length == 0) return "style";
        return char.IsAsciiLetter(text[0]) ? text : "s_" + text;
    }

    // A style id no package of the library has yet.
    private string FreeStyleId(string name)
    {
        string id = CustomStyleId(name);
        var taken = _session?.Animations.ListStyles().Select(p => p.Graph.Id).ToHashSet(StringComparer.Ordinal) ?? [];
        for (int n = 2; taken.Contains(id); n++) id = CustomStyleId(name) + "_" + n;
        return id;
    }

    private void OnNameCommitted(object sender, RoutedEventArgs e)
    {
        string name = NameBox.Text.Trim();
        if (_editing == Editing.Style)
        {
            if (name.Length > 0 && name != _style.Value.Graph.Name) _style.Edit(s => s with { Graph = s.Graph with { Name = name } });
            else NameBox.Text = _style.Value.Graph.Name;
        }
        else if (name.Length > 0 && name != _anim.Value.Name) _anim.Edit(a => a with { Name = name });
        else NameBox.Text = _anim.Value.Name;
    }

    private void OnNameKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter) { OnNameCommitted(sender, e); Scene.Focus(FocusState.Programmatic); e.Handled = true; }
    }

    private void OnBodyChoice(object sender, SelectionChangedEventArgs e)
    {
        if (_viewport is not { } v || BodyChoice.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        if (v.Body.ToString() != tag) SetBody(Enum.Parse<AnimBody>(tag));
    }

    internal void SetBody(AnimBody body)
    {
        if (_viewport is not { } v || v.Body == body) return;
        v.Body = body;
        BodyChoice.SelectedIndex = body == AnimBody.Female ? 1 : 0;
        _built = null;
        _styleClips.Clear();
        _styleClipsRevision++;
        Rebuild();
        if (_editing == Editing.Style) BuildStyleClips();
    }

    private void OnViewToggle(object sender, RoutedEventArgs e)
    {
        if (_viewport is not { } v) return;
        v.ShowCharacter = CharacterToggle.IsChecked == true; v.ShowSkeleton = SkeletonToggle.IsChecked == true; v.ShowSource = SourceToggle.IsChecked == true;
        v.ShowGrid = GridToggle.IsChecked == true; v.RootMotion = RootMotionToggle.IsChecked == true; v.Follow = FollowToggle.IsChecked == true;
    }

    private void OnBackdropChoice(object sender, SelectionChangedEventArgs e)
    {
        if (_viewport is not { } v || BackdropChoice.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        var c = tag.Split(',').Select(x => float.Parse(x, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        v.Background = new(c[0], c[1], c[2]);
    }

    private void OnBottomTab(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        bool graph = sender.SelectedItem == GraphTab;
        Timeline.Visibility = graph ? Visibility.Collapsed : Visibility.Visible;
        Graph.Visibility = graph ? Visibility.Visible : Visibility.Collapsed;
    }

    // --- For agents (api.anim.*) -------------------------------------------------------------------

    internal bool EditAnimation(Func<AnimAsset, AnimAsset> change, bool quiet = false)
    {
        if (_editing != Editing.Animation) SetEditing(Editing.Animation);
        if (!quiet) return _anim.Edit(change);
        long before = _anim.Revision;
        QuietEdit(change);
        return _anim.Revision != before;
    }
    internal void PutAnimation(AnimAsset asset) { if (_editing != Editing.Animation) SetEditing(Editing.Animation); _anim.Edit(_ => asset.Validated()); }
    internal void PutStyle(LocomotionStyle style) { if (_editing != Editing.Style) SetEditing(Editing.Style); _style.Edit(_ => style); }
    internal void Undo(int steps) { for (int i = 0; i < steps; i++) if (_editing == Editing.Style) _style.Undo(); else _anim.Undo(); }
    internal void Redo(int steps) { for (int i = 0; i < steps; i++) if (_editing == Editing.Style) _style.Redo(); else _anim.Redo(); }
    internal bool AnimationDirty => _anim.Dirty;
    internal bool StyleDirty => _style.Dirty;
    internal AnimSource? Source => _source;
    internal string SourceError => _sourceError;
    internal void ShowStyleMode(bool style) => SetEditing(style ? Editing.Style : Editing.Animation);
    internal void SetPlaybackSpeed(float speed) => _speed = Math.Clamp(speed, .01f, 10);
    internal void SetLoopPlayback(bool loop) { _loopPlayback = loop; LoopToggle.IsChecked = loop; }
    internal void Restart() => OnRestart(this, new RoutedEventArgs());

    private void OnKeys(object sender, KeyRoutedEventArgs e)
    {
        var focused = FocusManager.GetFocusedElement(XamlRoot);
        bool typing = focused is TextBox or AutoSuggestBox || IsInside(focused as DependencyObject, typeof(NumberBox)) || IsInside(focused as DependencyObject, typeof(TextBox));
        bool ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (ctrl && e.Key == VirtualKey.S) { OnSave(this, e); e.Handled = true; return; }
        if (typing) return;
        if (ctrl && e.Key == VirtualKey.Z) { OnUndo(this, e); e.Handled = true; }
        else if (ctrl && e.Key == VirtualKey.Y) { OnRedo(this, e); e.Handled = true; }
        else if (e.Key == VirtualKey.Space) { SetPlaying(!_playing); e.Handled = true; }
        else if (e.Key == VirtualKey.F) { _viewport?.Frame3D(); e.Handled = true; }
        else if (e.Key == VirtualKey.Left && _editing == Editing.Animation) { Step(-1); e.Handled = true; }
        else if (e.Key == VirtualKey.Right && _editing == Editing.Animation) { Step(1); e.Handled = true; }
        else if (e.Key == VirtualKey.K && _joint is { } joint && _editing == Editing.Animation) { AddKey(joint, MathF.Round(_time * _anim.Value.Settings.Fps) / _anim.Value.Settings.Fps); e.Handled = true; }
        else if (e.Key == VirtualKey.Escape) { SelectJoint(null); e.Handled = true; }
    }
}
