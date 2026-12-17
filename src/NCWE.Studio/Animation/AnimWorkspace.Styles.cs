// SPDX-License-Identifier: GPL-3.0-only
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NCWE.Core.Animation;
using NCWE.Core.Animation.Locomotion;
using NCWE.Studio.Vfx;

namespace NCWE.Studio.Animation;

// A locomotion style open in the studio: its graph on the canvas below (states, transitions), the
// style, its clips (animations of the library) and what is selected in the details, and its
// parameters at the top right of the scene, driving Open77's own evaluator over the clips built
// on the body shown: what the character does there is what players see in Open77.
public sealed partial class AnimWorkspace
{
    private string? _graphSelection;
    private LocomotionMachine? _machine;
    private LocomotionSnapshot? _snapshot;
    private readonly Dictionary<string, double> _inputs = new(StringComparer.Ordinal);
    private readonly HashSet<string> _triggers = new(StringComparer.Ordinal);
    // Clip id → (what it was built from, the animation on the body shown).
    private readonly Dictionary<string, (string Key, RigAnimation Animation)> _styleClips = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _styleClipErrors = new(StringComparer.Ordinal);
    private int _styleBuildGeneration;
    private Dictionary<string, RigAnimation> _clipLookup = [];
    private int _clipLookupFor = -1, _styleClipsRevision;
    private bool _buildingStyle;
    private string _graphDrawn = "";

    internal LocomotionSnapshot? Snapshot => _snapshot;
    internal IReadOnlyDictionary<string, string> StyleClipErrors => _styleClipErrors;
    internal bool BuildingStyle => _buildingStyle;

    private void OnStyleChanged()
    {
        ResetMachine();
        BuildStyleClips();
        Refresh();
    }

    private void RefreshStyle(bool force)
    {
        var graph = _style.Value.Graph;
        string drawn = graph.ToJson() + "|" + _graphSelection;
        if (force || drawn != _graphDrawn) { Graph.Show(graph, _graphSelection, _snapshot?.State); _graphDrawn = drawn; }
        bool changed = force || !_shownStyleMode || _shownStyle != _style.Revision;
        if (changed && (force || !EditingDetails())) { BuildStyleDetails(); BuildDrivePanel(); _shownStyle = _style.Revision; }
        _shownStyleMode = true;
        RefreshNote();
    }

    private string StyleNote()
    {
        var graph = _style.Value.Graph;
        if (_previewClip is not null) return "";
        if (Style.IsClipPackage)
            return graph.Clips.Length == 0
                ? Loc.T("This package has no clip yet: add animations of your library (Clips, on the right).")
                : _buildingStyle && _styleClips.Count == 0 ? Loc.T("Building the package's animations…")
                : Loc.T("A clip package: between clips the game's own movement plays (the rest pose here). Play a clip with the buttons at the top right.");
        if (graph.Clips.Length == 0) return Loc.T("This style has no clip yet: add animations of your library in Clips (details on the right), then give them to its states.");
        if (_snapshot is { Samples.Length: 0, NativeWeight: > .5 }) return Loc.T("This state plays the game's own movement (shown here as the rest pose).");
        return _buildingStyle && _styleClips.Count == 0 ? Loc.T("Building the style's animations…") : "";
    }

    // --- Preview ---------------------------------------------------------------------------------------

    // A new evaluator from the entry state (after every edit of the graph: Open77 restarts it too).
    private void ResetMachine()
    {
        var graph = _style.Value.Graph;
        if (graph.Validate().Length > 0) { _machine = null; _snapshot = null; return; }
        _machine = new LocomotionMachine(graph);
        foreach (var p in graph.Parameters)
        {
            if (!_inputs.ContainsKey(p.Name)) _inputs[p.Name] = p.Default;
            if (p.Type != "float") _inputs[p.Name] = _inputs[p.Name] >= .5 ? 1 : 0;
        }
        foreach (var name in _inputs.Keys.Where(k => graph.Parameters.All(p => p.Name != k)).ToList()) _inputs.Remove(name);
        _snapshot = _machine.Snapshot();
    }

    private void StepStyle(AnimViewport v, float dt)
    {
        v.Animation = null; v.SourceSkeleton = null;
        if (StepPreviewClip(v, dt)) return;
        if (_machine is not { } m) { v.Mix = []; return; }
        var inputs = new Dictionary<string, double>(_inputs);
        foreach (var t in _triggers) inputs[t] = 1;
        _triggers.Clear();
        try { _snapshot = m.Step(_playing ? dt * _speed : 0, inputs); }
        catch (ArgumentException) { _snapshot = m.Snapshot(); }
        // The clips by id, made again only when they change (this runs every frame).
        if (_clipLookupFor != _styleClipsRevision) { _clipLookup = _styleClips.ToDictionary(c => c.Key, c => c.Value.Animation); _clipLookupFor = _styleClipsRevision; }
        v.Mix = LocomotionPreview.Mix(_snapshot, _clipLookup);
        Graph.SetPlaying(_snapshot.State);
        if (TextDue()) TimeText.Text = Loc.F("{0} · phase {1:0.00}", _snapshot.State, _snapshot.Phase);
    }

    // The style's clips built on the body shown (each animation of the library once; unchanged ones kept).
    private void BuildStyleClips()
    {
        if (_session is not { } s) return;
        var graph = _style.Value.Graph;
        var body = Body;
        var wanted = new List<(string Clip, AnimAsset Asset, string Key)>();
        _styleClipErrors.Clear();
        foreach (var c in graph.Clips)
        {
            if (s.Animations.Get(c.Animation) is not { } asset) { _styleClipErrors[c.Id] = Loc.T("Its animation is not in the library."); _styleClips.Remove(c.Id); continue; }
            string key = asset.ToJson() + "|" + body;
            if (_styleClips.TryGetValue(c.Id, out var known) && known.Key == key) continue;
            wanted.Add((c.Id, asset, key));
        }
        foreach (var id in _styleClips.Keys.Where(k => graph.Clips.All(c => c.Id != k)).ToList()) _styleClips.Remove(id);
        _styleClipsRevision++;
        if (wanted.Count == 0) { _buildingStyle = false; return; }
        int generation = ++_styleBuildGeneration;
        _buildingStyle = true;
        Task.Run(() => wanted.Select(w =>
        {
            try { return (w.Clip, w.Key, Animation: (RigAnimation?)s.BuildAnimation(w.Asset, body), Error: ""); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { return (w.Clip, w.Key, Animation: (RigAnimation?)null, Error: ex.Message); }
        }).ToList()).ContinueWith(t => DispatcherQueue.TryEnqueue(() =>
        {
            if (generation != _styleBuildGeneration || !t.IsCompletedSuccessfully) return;
            _buildingStyle = false;
            foreach (var (clip, key, animation, error) in t.Result)
            {
                if (animation is not null) _styleClips[clip] = (key, animation);
                else _styleClipErrors[clip] = error;
            }
            _styleClipsRevision++;
            if (_editing == Editing.Style && !EditingDetails()) BuildStyleDetails();
        }), TaskScheduler.Default);
    }

    // The parameters, as the game feeds them: sliders for numbers, switches for flags, buttons for triggers.
    private void BuildDrivePanel()
    {
        DriveStack.Children.Clear();
        var graph = _style.Value.Graph;
        if (Style.IsClipPackage)
        {
            // A clip package has nothing to drive: its clips are played, as a script would.
            DriveStack.Children.Add(new TextBlock { Text = Loc.T("Play a clip"), FontWeight = VfxFields.SemiBold });
            foreach (var c in graph.Clips)
            {
                string id = c.Id;
                var play = new Button { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
                play.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, Children = { new FontIcon { Glyph = "\uE768", FontSize = 12 }, new TextBlock { Text = c.Name, TextTrimming = TextTrimming.CharacterEllipsis } } };
                ToolTipService.SetToolTip(play, $"playClip(playerId, '{id}')");
                play.Click += (_, _) => PreviewClip(id);
                DriveStack.Children.Add(play);
            }
            if (graph.Clips.Length == 0) DriveStack.Children.Add(VfxFields.Hint(Loc.T("No clip yet.")));
            return;
        }
        DriveStack.Children.Add(new TextBlock { Text = Loc.T("Drive the preview"), FontWeight = VfxFields.SemiBold });
        foreach (var p in graph.Parameters)
        {
            string name = p.Name;
            double value = _inputs.GetValueOrDefault(name, p.Default);
            switch (p.Type)
            {
                case "bool":
                {
                    var box = new CheckBox { Content = name, IsChecked = value >= .5, MinWidth = 0 };
                    box.Click += (_, _) => _inputs[name] = box.IsChecked == true ? 1 : 0;
                    DriveStack.Children.Add(box);
                    break;
                }
                case "trigger":
                {
                    var button = new Button { Content = Loc.F("Fire {0}", name), HorizontalAlignment = HorizontalAlignment.Stretch };
                    button.Click += (_, _) => _triggers.Add(name);
                    DriveStack.Children.Add(button);
                    break;
                }
                default:
                {
                    (double min, double max) = name switch { "speed" => (0, 8), "directionX" or "directionY" => (-1, 1), _ => (Math.Min(0, p.Default - 1), Math.Max(1, p.Default + 1)) };
                    var label = new TextBlock { Text = $"{name}  {value:0.00}", Style = VfxFields.Res("HintStyle") };
                    var slider = new Slider { Minimum = min, Maximum = max, StepFrequency = .01, Value = value, Margin = new Thickness(0, -6, 0, -4) };
                    slider.ValueChanged += (_, e) => { _inputs[name] = e.NewValue; label.Text = $"{name}  {e.NewValue:0.00}"; };
                    DriveStack.Children.Add(label); DriveStack.Children.Add(slider);
                    break;
                }
            }
        }
        var reset = new Button { Content = Loc.T("Back to the entry state"), HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 4, 0, 0) };
        reset.Click += (_, _) => ResetMachine();
        DriveStack.Children.Add(reset);
    }

    internal void SetInput(string name, double value) { _inputs[name] = value; BuildDrivePanel(); }
    internal void Fire(string trigger) => _triggers.Add(trigger);

    // --- Details ---------------------------------------------------------------------------------------

    private void EditGraph(Func<LocomotionGraph, LocomotionGraph> change, string? merge = null) => _style.Edit(s => s with { Graph = change(s.Graph) }, merge);

    private void BuildStyleDetails()
    {
        var g = _style.Value.Graph;
        DetailsPanel.Children.Clear();
        DetailsGlyph.Glyph = "";
        DetailsTitle.Text = g.Name;
        bool clipPackage = Style.IsClipPackage;
        DetailsSubtitle.Text = (clipPackage ? Loc.F("Clip package {0} · {1} clips", g.Id, g.Clips.Length) : Loc.F("Locomotion style {0} · {1} states · {2} clips", g.Id, g.States.Length, g.Clips.Length))
            + (_styleId.Length == 0 ? " · " + Loc.T("not saved yet") : "");
        void Add(UIElement e) => DetailsPanel.Children.Add(e);

        var errors = g.Validate();
        if (errors.Length > 0) Add(Warning(string.Join("\n", errors.Take(8))));
        Add(PackageCard());

        if (_graphSelection is { } sel && sel.StartsWith("s:", StringComparison.Ordinal) && g.States.FirstOrDefault(x => x.Id == sel[2..]) is { } state) StateDetails(g, state);
        else if (_graphSelection is { } sel2 && sel2.StartsWith("t:", StringComparison.Ordinal) && g.Transitions.FirstOrDefault(x => x.Id == sel2[2..]) is { } transition) TransitionDetails(g, transition);

        // --- Style ---
        Add(VfxFields.Section(clipPackage ? Loc.T("Package") : Loc.T("Style")));
        Add(VfxFields.Row(Loc.T("Style id"), VfxFields.Text(g.Id, v => { if (LocomotionGraph.IsIdentifier(v.Trim())) EditGraph(x => x with { Id = v.Trim() }); else { Status?.Invoke(Loc.T("A style's id starts with a letter or an underscore, then letters, digits, _ or - (64 at most).")); BuildStyleDetails(); } }),
            Loc.T("What a server script names it in Open77.locomotion.set; the resource is open77_locomotion_<id>.")));
        var stateIds = g.States.Select(x => x.Id).ToList();
        if (!clipPackage) Add(VfxFields.Row(Loc.T("Entry state"), VfxFields.Choice(g.States.Select(x => x.Name).ToList(), stateIds.IndexOf(g.Entry), i => EditGraph(x => x with { Entry = stateIds[i] }))));
        var buttons = new Grid { ColumnSpacing = 6 };
        buttons.ColumnDefinitions.Add(new()); buttons.ColumnDefinitions.Add(new());
        var addState = new Button { Content = Loc.T("Add a state"), HorizontalAlignment = HorizontalAlignment.Stretch };
        addState.Click += (_, _) => AddState();
        var addTransition = new Button { Content = Loc.T("Add a transition"), HorizontalAlignment = HorizontalAlignment.Stretch };
        addTransition.Click += (_, _) => AddTransition();
        Grid.SetColumn(addTransition, 1);
        buttons.Children.Add(addState); buttons.Children.Add(addTransition);
        if (!clipPackage) Add(buttons);

        // --- Clips ---
        Add(VfxFields.Section(Loc.T("Clips")));
        Add(VfxFields.Hint(clipPackage
            ? Loc.T("The animations of this package (both bodies are exported). A script plays one by its clip id: Open77.locomotion.playClip(playerId, '<clip id>').")
            : Loc.T("The animations this style plays (both bodies are exported). States name them by their clip id; so does Open77.locomotion.playClip.")));
        var library = _session?.Animations.List() ?? [];
        var libraryNames = library.Select(a => a.Name).ToList();
        foreach (var clip in g.Clips)
        {
            var c = clip;
            var card = new StackPanel { Spacing = 4, Padding = new Thickness(8, 6, 8, 8), Background = VfxFields.Brush("FieldBackgroundBrush"), CornerRadius = new CornerRadius(4) };
            var head = new Grid { ColumnSpacing = 6 };
            head.ColumnDefinitions.Add(new()); head.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); head.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            head.Children.Add(VfxFields.Text(c.Id, v => RenameClip(c.Id, v.Trim()), Loc.T("clip id")));
            var playClip = VfxFields.IconButton("\uE768", Loc.T("Play it once, as playClip does"), () => PreviewClip(c.Id));
            Grid.SetColumn(playClip, 2); head.Children.Add(playClip);
            var remove = VfxFields.IconButton("", Loc.T("Remove this clip from the style"), () => EditGraph(x => x with { Clips = [.. x.Clips.Where(y => y.Id != c.Id)] }));
            Grid.SetColumn(remove, 1); head.Children.Add(remove);
            card.Children.Add(head);
            int index = library.ToList().FindIndex(a => a.Id == c.Animation);
            var choice = VfxFields.Choice(libraryNames, index, i => EditGraph(x => x with { Clips = [.. x.Clips.Select(y => y.Id == c.Id ? y with { Animation = library[i].Id, Name = library[i].Name } : y)] }));
            card.Children.Add(VfxFields.Row(Loc.T("Animation"), choice));
            if (_styleClips.TryGetValue(c.Id, out var built)) card.Children.Add(VfxFields.Hint(Loc.F("{0:0.00} s on {1}{2}", built.Animation.Duration, built.Animation.Rig.Id, LoopsLabel(c.Animation))));
            else if (_styleClipErrors.TryGetValue(c.Id, out var error)) card.Children.Add(Warning(error));
            else card.Children.Add(VfxFields.Hint(Loc.T("Building…")));
            DetailsPanel.Children.Add(card);
        }
        // Any animation of the library, in one click.
        var addMenu = new MenuFlyout();
        foreach (var a in library.Where(a => g.Clips.All(c => c.Animation != a.Id)))
        {
            var asset = a;
            var item = new MenuFlyoutItem { Text = a.Name };
            item.Click += (_, _) => AddClipToStyle(asset);
            addMenu.Items.Add(item);
        }
        if (addMenu.Items.Count == 0) addMenu.Items.Add(new MenuFlyoutItem { Text = Loc.T("Every animation of your library is in it."), IsEnabled = false });
        var addClip = new DropDownButton { Content = Loc.T("Add an animation"), HorizontalAlignment = HorizontalAlignment.Stretch, Flyout = addMenu };
        ToolTipService.SetToolTip(addClip, Loc.T("Or right-click an animation of the library ▸ Add to the open package"));
        Add(addClip);
        if (clipPackage) return;

        // --- Parameters ---
        Add(VfxFields.Section(Loc.T("Parameters")));
        Add(VfxFields.Hint(Loc.F("Open77 feeds {0} from the player's movement; others stay at their default.", string.Join(", ", LocomotionGraph.RuntimeParameters))));
        foreach (var p in g.Parameters.Where(p => !LocomotionGraph.RuntimeParameters.Contains(p.Name)))
        {
            var param = p;
            var row = new Grid { ColumnSpacing = 6 };
            row.ColumnDefinitions.Add(new()); row.ColumnDefinitions.Add(new() { Width = new GridLength(90) }); row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.Children.Add(new TextBlock { Text = $"{param.Name} ({param.Type})", VerticalAlignment = VerticalAlignment.Center });
            var value = VfxFields.Number(param.Default, v => EditGraph(x => x with { Parameters = [.. x.Parameters.Select(y => y.Name == param.Name ? y with { Default = param.Type == "float" ? v : v >= .5 ? 1 : 0 } : y)] }, "param-" + param.Name), -1e4, 1e4, .1, 3);
            Grid.SetColumn(value, 1); row.Children.Add(value);
            var remove = VfxFields.IconButton("", Loc.T("Remove this parameter"), () => EditGraph(x => x with { Parameters = [.. x.Parameters.Where(y => y.Name != param.Name)] }));
            Grid.SetColumn(remove, 2); row.Children.Add(remove);
            Add(row);
        }
        var addParameter = new Button { Content = Loc.T("Add a parameter"), HorizontalAlignment = HorizontalAlignment.Stretch };
        addParameter.Click += (_, _) => EditGraph(x =>
        {
            string name = "custom";
            for (int n = 2; x.Parameters.Any(p => p.Name == name); n++) name = "custom" + n;
            return x with { Parameters = [.. x.Parameters, new LocomotionParameter(name, "float", 0)] };
        });
        Add(addParameter);
    }

    private string LoopsLabel(string animationId) => _session?.Animations.Get(animationId) is { Settings.Loop: true } ? " · " + Loc.T("loops") : "";

    private void StateDetails(LocomotionGraph g, LocomotionState state)
    {
        void Add(UIElement e) => DetailsPanel.Children.Add(e);
        void Edit(Func<LocomotionState, LocomotionState> change, string? merge = null) => EditGraph(x => x with { States = [.. x.States.Select(s => s.Id == state.Id ? change(s) : s)] }, merge);
        Add(VfxFields.Section(Loc.F("State {0}", state.Id)));
        Add(VfxFields.Row(Loc.T("Name"), VfxFields.Text(state.Name, v => { if (v.Trim().Length > 0) Edit(s => s with { Name = v.Trim() }); })));
        Add(VfxFields.Row(Loc.T("Speed"), VfxFields.Number(state.Speed, v => Edit(s => s with { Speed = v }, "state-speed"), .01, 10, .05, 2)));
        Add(VfxFields.Check(Loc.T("Loops"), state.Loop, on => Edit(s => s with { Loop = on })));
        string[] types = ["native", "clip", "blend1d", "blend2d"];
        string[] labels = [Loc.T("The game's own movement"), Loc.T("One clip"), Loc.T("Blend on one parameter"), Loc.T("Blend on two parameters")];
        Add(VfxFields.Row(Loc.T("Plays"), VfxFields.Choice(labels, Array.IndexOf(types, state.Motion.Type), i =>
        {
            string first = g.Clips.FirstOrDefault()?.Id ?? "";
            Edit(s => s with
            {
                Motion = types[i] switch
                {
                    "clip" => new LocomotionMotion { Type = "clip", Clip = s.Motion.Clip.Length > 0 ? s.Motion.Clip : first },
                    "blend1d" => new LocomotionMotion { Type = "blend1d", Parameter = "speed", Points = s.Motion.Points.Length >= 2 ? s.Motion.Points : [new MotionPoint(first, 0), new MotionPoint(first, 2)] },
                    "blend2d" => new LocomotionMotion { Type = "blend2d", Parameter = "directionX", ParameterY = "directionY", Points = s.Motion.Points.Length >= 2 ? s.Motion.Points : [new MotionPoint(first, 0, 1), new MotionPoint(first, 0, -1)] },
                    _ => new LocomotionMotion()
                }
            });
        })));
        var clipIds = g.Clips.Select(c => c.Id).ToList();
        var parameterNames = g.Parameters.Where(p => p.Type == "float").Select(p => p.Name).ToList();
        var m = state.Motion;
        if (m.Type == "clip")
            Add(VfxFields.Row(Loc.T("Clip"), VfxFields.Choice(clipIds, clipIds.IndexOf(m.Clip), i => Edit(s => s with { Motion = s.Motion with { Clip = clipIds[i] } }))));
        if (m.Type is "blend1d" or "blend2d")
        {
            Add(VfxFields.Row(m.Type == "blend2d" ? Loc.T("Across") : Loc.T("Parameter"), VfxFields.Choice(parameterNames, parameterNames.IndexOf(m.Parameter), i => Edit(s => s with { Motion = s.Motion with { Parameter = parameterNames[i] } }))));
            if (m.Type == "blend2d") Add(VfxFields.Row(Loc.T("Along"), VfxFields.Choice(parameterNames, parameterNames.IndexOf(m.ParameterY), i => Edit(s => s with { Motion = s.Motion with { ParameterY = parameterNames[i] } }))));
            for (int p = 0; p < m.Points.Length; p++)
            {
                int index = p;
                var point = m.Points[p];
                var row = new Grid { ColumnSpacing = 4 };
                row.ColumnDefinitions.Add(new()); row.ColumnDefinitions.Add(new() { Width = new GridLength(58) });
                if (m.Type == "blend2d") row.ColumnDefinitions.Add(new() { Width = new GridLength(58) });
                row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                void SetPoint(Func<MotionPoint, MotionPoint> change, string? merge = null) => Edit(s => s with { Motion = s.Motion with { Points = [.. s.Motion.Points.Select((q, i) => i == index ? change(q) : q)] } }, merge);
                row.Children.Add(VfxFields.Choice(clipIds, clipIds.IndexOf(point.Clip), i => SetPoint(q => q with { Clip = clipIds[i] })));
                var x = VfxFields.Number(point.X, v => SetPoint(q => q with { X = v }, "point-x-" + index), -1e3, 1e3, .1, 2);
                ToolTipService.SetToolTip(x, m.Parameter);
                Grid.SetColumn(x, 1); row.Children.Add(x);
                int col = 2;
                if (m.Type == "blend2d")
                {
                    var y = VfxFields.Number(point.Y, v => SetPoint(q => q with { Y = v }, "point-y-" + index), -1e3, 1e3, .1, 2);
                    ToolTipService.SetToolTip(y, m.ParameterY);
                    Grid.SetColumn(y, 2); row.Children.Add(y); col = 3;
                }
                var remove = VfxFields.IconButton("", Loc.T("Remove this point"), () => Edit(s => s with { Motion = s.Motion with { Points = [.. s.Motion.Points.Where((_, i) => i != index)] } }));
                Grid.SetColumn(remove, col); row.Children.Add(remove);
                Add(row);
            }
            var addPoint = new Button { Content = Loc.T("Add a blend point"), HorizontalAlignment = HorizontalAlignment.Stretch };
            addPoint.Click += (_, _) => Edit(s => s with { Motion = s.Motion with { Points = [.. s.Motion.Points, new MotionPoint(clipIds.FirstOrDefault() ?? "", (s.Motion.Points.Length > 0 ? s.Motion.Points.Max(q => q.X) : 0) + 1)] } });
            Add(addPoint);
        }
        var actions = new Grid { ColumnSpacing = 6 };
        actions.ColumnDefinitions.Add(new()); actions.ColumnDefinitions.Add(new());
        var entry = new Button { Content = Loc.T("Make it the entry"), HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = g.Entry != state.Id };
        entry.Click += (_, _) => EditGraph(x => x with { Entry = state.Id });
        var delete = new Button { Content = Loc.T("Delete the state"), HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = g.States.Length > 1 };
        delete.Click += (_, _) =>
        {
            _graphSelection = null;
            EditGraph(x => x with
            {
                States = [.. x.States.Where(s => s.Id != state.Id)],
                Transitions = [.. x.Transitions.Where(t => t.From != state.Id && t.To != state.Id)],
                Entry = x.Entry == state.Id ? x.States.First(s => s.Id != state.Id).Id : x.Entry
            });
        };
        Grid.SetColumn(delete, 1);
        actions.Children.Add(entry); actions.Children.Add(delete);
        Add(actions);
    }

    private void TransitionDetails(LocomotionGraph g, LocomotionTransition transition)
    {
        void Add(UIElement e) => DetailsPanel.Children.Add(e);
        void Edit(Func<LocomotionTransition, LocomotionTransition> change, string? merge = null) => EditGraph(x => x with { Transitions = [.. x.Transitions.Select(t => t.Id == transition.Id ? change(t) : t)] }, merge);
        Add(VfxFields.Section(Loc.F("Transition {0}", transition.Id)));
        var ids = g.States.Select(s => s.Id).ToList();
        var from = new List<string> { "*" }; from.AddRange(ids);
        var fromLabels = new List<string> { Loc.T("Any state") }; fromLabels.AddRange(g.States.Select(s => s.Name));
        Add(VfxFields.Row(Loc.T("From"), VfxFields.Choice(fromLabels, from.IndexOf(transition.From), i => Edit(t => t with { From = from[i], ExitTime = from[i] == "*" ? null : t.ExitTime }))));
        Add(VfxFields.Row(Loc.T("To"), VfxFields.Choice(g.States.Select(s => s.Name).ToList(), ids.IndexOf(transition.To), i => Edit(t => t with { To = ids[i] }))));
        Add(VfxFields.Row(Loc.T("Crossfade (s)"), VfxFields.Number(transition.Duration, v => Edit(t => t with { Duration = v }, "duration"), 0, 10, .05, 2)));
        if (transition.From != "*")
        {
            Add(VfxFields.Check(Loc.T("Waits for an exit time"), transition.ExitTime is not null, on => Edit(t => t with { ExitTime = on ? .9 : null }), Loc.T("Leaves only once the state has played this far (0 to 1 of its cycle).")));
            if (transition.ExitTime is { } exit) Add(VfxFields.Row(Loc.T("Exit time"), VfxFields.Number(exit, v => Edit(t => t with { ExitTime = v }, "exit"), 0, 1, .05, 2)));
        }
        Add(VfxFields.Check(Loc.T("Keeps the cadence"), transition.SyncPhase, on => Edit(t => t with { SyncPhase = on }), Loc.T("The next state starts at the same point of its cycle (a walk into a run keeps the step).")));
        Add(VfxFields.Check(Loc.T("Can interrupt a crossfade"), transition.Interrupt, on => Edit(t => t with { Interrupt = on })));
        Add(VfxFields.Row(Loc.T("Priority"), VfxFields.Number(transition.Priority, v => Edit(t => t with { Priority = (int)Math.Round(v) }, "priority"), -1000, 1000, 1, 0), Loc.T("Higher priorities are tested first.")));
        Add(VfxFields.Hint(Loc.T("Goes when every condition holds:")));
        var names = g.Parameters.Select(p => p.Name).ToList();
        string[] ops = ["gt", "gte", "lt", "lte", "eq", "ne"];
        string[] opLabels = [">", "≥", "<", "≤", "=", "≠"];
        for (int c = 0; c < transition.Conditions.Length; c++)
        {
            int index = c;
            var cond = transition.Conditions[c];
            void SetCondition(Func<LocomotionCondition, LocomotionCondition> change, string? merge = null) => Edit(t => t with { Conditions = [.. t.Conditions.Select((x, i) => i == index ? change(x) : x)] }, merge);
            var row = new Grid { ColumnSpacing = 4 };
            row.ColumnDefinitions.Add(new()); row.ColumnDefinitions.Add(new() { Width = new GridLength(56) }); row.ColumnDefinitions.Add(new() { Width = new GridLength(64) }); row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.Children.Add(VfxFields.Choice(names, names.IndexOf(cond.Parameter), i => SetCondition(x => x with { Parameter = names[i] })));
            var op = VfxFields.Choice(opLabels, Array.IndexOf(ops, cond.Operator), i => SetCondition(x => x with { Operator = ops[i] }));
            Grid.SetColumn(op, 1); row.Children.Add(op);
            var value = VfxFields.Number(cond.Value, v => SetCondition(x => x with { Value = v }, "cond-" + index), -1e4, 1e4, .05, 2);
            Grid.SetColumn(value, 2); row.Children.Add(value);
            var remove = VfxFields.IconButton("", Loc.T("Remove this condition"), () => Edit(t => t with { Conditions = [.. t.Conditions.Where((_, i) => i != index)] }));
            Grid.SetColumn(remove, 3); row.Children.Add(remove);
            Add(row);
        }
        var actions = new Grid { ColumnSpacing = 6 };
        actions.ColumnDefinitions.Add(new()); actions.ColumnDefinitions.Add(new());
        var addCondition = new Button { Content = Loc.T("Add a condition"), HorizontalAlignment = HorizontalAlignment.Stretch };
        addCondition.Click += (_, _) => Edit(t => t with { Conditions = [.. t.Conditions, new LocomotionCondition("speed", "gt", .5)] });
        var delete = new Button { Content = Loc.T("Delete the transition"), HorizontalAlignment = HorizontalAlignment.Stretch };
        delete.Click += (_, _) => { _graphSelection = null; EditGraph(x => x with { Transitions = [.. x.Transitions.Where(t => t.Id != transition.Id)] }); };
        Grid.SetColumn(delete, 1);
        actions.Children.Add(addCondition); actions.Children.Add(delete);
        Add(actions);
    }

    // --- Edits ---------------------------------------------------------------------------------------

    private static string FreeId(IEnumerable<string> taken, string stem)
    {
        var set = taken.ToHashSet(StringComparer.Ordinal);
        string id = stem;
        for (int n = 2; set.Contains(id); n++) id = stem + n;
        return id;
    }

    internal string AddState(string? name = null, string? clip = null)
    {
        var g = _style.Value.Graph;
        string id = FreeId(g.States.Select(s => s.Id), "state");
        double x = g.States.Length > 0 ? g.States.Max(s => s.X) + 190 : 80, y = g.States.Length > 0 ? g.States.Min(s => s.Y) : 80;
        var motion = clip is not null ? new LocomotionMotion { Type = "clip", Clip = clip } : new LocomotionMotion();
        EditGraph(gr => gr with { States = [.. gr.States, new LocomotionState { Id = id, Name = name ?? Loc.T("New state"), X = x, Y = y, Motion = motion }] });
        _graphSelection = "s:" + id;
        RefreshStyle(force: true);
        return id;
    }

    internal string AddTransition(string? from = null, string? to = null)
    {
        var g = _style.Value.Graph;
        string id = FreeId(g.Transitions.Select(t => t.Id), "transition");
        string a = from ?? (_graphSelection is { } s && s.StartsWith("s:", StringComparison.Ordinal) ? s[2..] : g.Entry);
        string b = to ?? g.States.FirstOrDefault(x => x.Id != a)?.Id ?? a;
        EditGraph(gr => gr with { Transitions = [.. gr.Transitions, new LocomotionTransition { Id = id, From = a, To = b, Conditions = [new LocomotionCondition("speed", "gt", .5)] }] });
        _graphSelection = "t:" + id;
        RefreshStyle(force: true);
        return id;
    }

    // An animation of the library as a clip of the style open (and into an empty "clip" state that has none).
    internal string? AddClipToStyle(AnimAsset asset)
    {
        if (asset.Id.Length == 0) { Status?.Invoke(Loc.T("Save the animation first.")); return null; }
        var g = _style.Value.Graph;
        if (g.Clips.FirstOrDefault(c => c.Animation == asset.Id) is { } existing) { Status?.Invoke(Loc.F("{0} is already the clip {1} of this style.", asset.Name, existing.Id)); return existing.Id; }
        string id = FreeId(g.Clips.Select(c => c.Id), ClipIdFor(asset));
        EditGraph(gr => gr with { Clips = [.. gr.Clips, new LocomotionClip(id, asset.Name, 1, asset.Id)] });
        if (_editing != Editing.Style) SetEditing(Editing.Style);
        Status?.Invoke(Loc.F("{0} added to {1} as the clip {2}.", asset.Name, g.Name, id));
        return id;
    }

    private void RenameClip(string old, string id)
    {
        if (id == old) return;
        if (!LocomotionGraph.IsIdentifier(id) || _style.Value.Graph.Clips.Any(c => c.Id == id)) { Status?.Invoke(Loc.T("A clip id starts with a letter or an underscore, then letters, digits, _ or -, and is unique in the style.")); BuildStyleDetails(); return; }
        EditGraph(g => g with
        {
            Clips = [.. g.Clips.Select(c => c.Id == old ? c with { Id = id } : c)],
            States = [.. g.States.Select(s => s with { Motion = s.Motion with { Clip = s.Motion.Clip == old ? id : s.Motion.Clip, Points = [.. s.Motion.Points.Select(p => p.Clip == old ? p with { Clip = id } : p)] } })]
        });
        if (_styleClips.Remove(old, out var built)) { _styleClips[id] = built; _styleClipsRevision++; }
    }

    internal void EditStyle(Func<LocomotionGraph, LocomotionGraph> change) => EditGraph(change);
    internal void SelectGraph(string? selection) { _graphSelection = selection; RefreshStyle(force: true); }
}
