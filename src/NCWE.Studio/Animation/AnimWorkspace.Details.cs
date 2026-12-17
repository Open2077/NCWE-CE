// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NCWE.Core.Animation;
using NCWE.Studio.Vfx;

namespace NCWE.Studio.Animation;

// The details of the animation open: where it comes from, what is done to it (trim, speed, loop,
// in place, mirror, ground, heading), how the source's bones map onto the game's joints, the key
// poses of the selected joint, and how Open77 plays it.
public sealed partial class AnimWorkspace
{
    private void BuildAnimationDetails()
    {
        var a = _anim.Value;
        DetailsPanel.Children.Clear();
        DetailsGlyph.Glyph = "";
        DetailsTitle.Text = a.Name;
        DetailsSubtitle.Text = SourceLabel(a) + (_animId.Length == 0 ? " · " + Loc.T("not saved yet") : "");
        void Add(UIElement e) => DetailsPanel.Children.Add(e);
        void Edit(Func<AnimAsset, AnimAsset> change, string? merge = null) => QuietEdit(change, merge);
        void Settings(Func<AnimSettings, AnimSettings> change, string merge) => Edit(x => x with { Settings = change(x.Settings) }, merge);

        Add(AnimationSteps(a));

        // --- Source ---
        Add(VfxFields.Section(Loc.T("Source")));
        switch (a.Kind)
        {
            case AnimSourceKind.Empty:
                Add(VfxFields.Hint(Loc.T("No source: the rest pose, shaped by key poses.")));
                Add(VfxFields.Row(Loc.T("Length (s)"), VfxFields.Number(a.EmptyDuration, v => Edit(x => x with { EmptyDuration = (float)v }, "empty-length"), .05, 600, .1, 2)));
                break;
            case AnimSourceKind.Game:
                Add(VfxFields.Row(Loc.T("Game bank"), new TextBlock { Text = a.GameResource, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontSize = 12 }));
                Add(VfxFields.Row(Loc.T("Animation"), new TextBlock { Text = a.GameAnimation, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true }));
                break;
            default:
                Add(VfxFields.Row(Loc.T("File"), new TextBlock { Text = _source is { } src ? Path.GetFileName(src.File) + " · " + src.Format : a.SourceFile, TextWrapping = TextWrapping.Wrap }));
                break;
        }
        if (_source is { } source)
        {
            if (source.Clips.Length > 1)
            {
                var names = source.Clips.Select(c => c.Name).ToList();
                int index = Math.Max(0, names.IndexOf(a.SourceClip));
                Add(VfxFields.Row(Loc.T("Clip"), VfxFields.Choice(names.Select((n, i) => Loc.F("{0} ({1:0.##} s)", n, source.Clips[i].Duration)).ToList(), index, i => Edit(x => x with { SourceClip = names[i] }))));
            }
            var clip = source.Clips.FirstOrDefault(c => c.Name == a.SourceClip) ?? source.Clips.FirstOrDefault();
            if (clip is not null) Add(VfxFields.Hint(Loc.F("{0} bones · {1} frames at {2:0.##} fps ({3:0.##} s) · rig: {4}", source.Skeleton.Bones.Length, clip.Frames, clip.Fps, clip.Duration,
                AnimRetarget.IsGameRig(source.Skeleton) ? Loc.T("the game's own") : BoneMapping.Convention(source.Skeleton))));
            foreach (var note in source.Notes) Add(VfxFields.Hint(note));
        }
        else if (_sourceError.Length > 0) Add(Warning(Loc.F("The source could not be read: {0}", _sourceError)));
        else if (a.Kind != AnimSourceKind.Empty) Add(VfxFields.Hint(Loc.T("Reading the source…")));
        if (_built is { } built) foreach (var note in built.Notes) Add(VfxFields.Hint(note));
        if (_buildError.Length > 0) Add(Warning(_buildError));

        // --- Settings ---
        var s = a.Settings;
        Add(VfxFields.Section(Loc.T("Clip")));
        Add(VfxFields.Row(Loc.T("Frame rate"), VfxFields.Number(s.Fps, v => Settings(x => x with { Fps = (float)v }, "fps"), 1, 240, 1, 1), Loc.T("Frames per second of the exported animation (30 is the game's usual rate).")));
        Add(VfxFields.Row(Loc.T("Trim start (s)"), VfxFields.Number(s.TrimStart, v => Settings(x => x with { TrimStart = (float)v }, "trim-start"), 0, 600, .033, 3), Loc.T("Seconds cut from the start of the source.")));
        Add(VfxFields.Row(Loc.T("Trim end (s)"), VfxFields.Number(s.TrimEnd, v => Settings(x => x with { TrimEnd = (float)v }, "trim-end"), 0, 600, .033, 3), Loc.T("Seconds cut from the end of the source.")));
        Add(VfxFields.Row(Loc.T("Speed"), VfxFields.Number(s.Speed, v => Settings(x => x with { Speed = (float)v }, "speed"), .05, 20, .05, 2), Loc.T("2 plays twice as fast (the animation gets shorter).")));
        Add(VfxFields.Row(Loc.T("Heading (°)"), VfxFields.Number(s.HeadingDegrees, v => Settings(x => x with { HeadingDegrees = (float)v }, "heading"), -180, 180, 5, 1), Loc.T("Turns the source about the vertical before it is carried onto the character (when it walks the wrong way).")));
        Add(VfxFields.Check(Loc.T("Loops"), s.Loop, on => Settings(x => x with { Loop = on }, ""), Loc.T("A cycle (walk, idle): its last frame meets its first.")));
        if (s.Loop) Add(VfxFields.Row(Loc.T("Loop blend (s)"), VfxFields.Number(s.LoopBlendSeconds, v => Settings(x => x with { LoopBlendSeconds = (float)v }, "loop-blend"), 0, 10, .05, 2), Loc.T("Blends the end into the start over these seconds, to hide a jump at the loop.")));
        Add(VfxFields.Check(Loc.T("In place"), s.InPlace, on => Settings(x => x with { InPlace = on }, ""), Loc.T("Removes the forward travel of the hips (Open77 moves the player itself: locomotion clips should be in place).")));
        Add(VfxFields.Check(Loc.T("Mirror"), s.Mirror, on => Settings(x => x with { Mirror = on }, ""), Loc.T("Left becomes right.")));
        Add(VfxFields.Check(Loc.T("Feet on the ground"), s.Ground, on => Settings(x => x with { Ground = on }, ""), Loc.T("Lifts or lowers the clip so that its lowest heel or toe touches the ground.")));
        Add(VfxFields.Check(Loc.T("Hips travel"), s.HipTravel, on => Settings(x => x with { HipTravel = on }, ""), Loc.T("The hips follow the source's movement (off: they keep the rig's height, only turning).")));

        // --- Mapping ---
        if (_source is { } src2 && !AnimRetarget.IsGameRig(src2.Skeleton)) BuildMapping(a, src2.Skeleton);

        // --- Key poses ---
        BuildKeys(a);

        // --- Notes and use ---
        Add(VfxFields.Section(Loc.T("Notes")));
        var notes = new TextBox { Text = a.Notes, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 60, PlaceholderText = Loc.T("Where it comes from, its license, what it is for…") };
        notes.LostFocus += (_, _) => { if (notes.Text != _anim.Value.Notes) Edit(x => x with { Notes = notes.Text }); };
        Add(notes);
        Add(VfxFields.Section(Loc.T("In Open77")));
        var packages = _animId.Length == 0 ? [] : PackagesWith(_animId);
        if (packages.Count == 0)
            Add(VfxFields.Hint(Loc.T("Open77 plays animations from packages: put this one in a package (From this animation to Open77, above), export the package, and a server script plays it.")));
        foreach (var p in packages)
        {
            var clip = p.Graph.Clips.First(c => c.Animation == _animId);
            Add(VfxFields.Hint(Loc.F("In {0} as the clip {1}. From a server script:", p.Name, clip.Id)));
            Add(CodeBlock($"Open77.locomotion.set(playerId, '{p.Graph.Id}')\nOpen77.locomotion.playClip(playerId, '{clip.Id}', {{ speed = 1.0, blendInMs = 120, blendOutMs = 160 }})"));
        }
    }

    private static Border Warning(string text) => new()
    {
        Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(40, 255, 170, 60)), CornerRadius = new CornerRadius(4), Padding = new Thickness(8, 6, 8, 6),
        Child = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12 }
    };

    // Each game joint and the source bone that drives it (the automatic guess, changed line by line).
    private void BuildMapping(AnimAsset a, SourceSkeleton skeleton)
    {
        var mapping = AnimBuild.Mapping(a, skeleton);
        var missing = BoneMapping.Missing(mapping, skeleton);
        DetailsPanel.Children.Add(VfxFields.Section(Loc.T("Bone mapping")));
        DetailsPanel.Children.Add(VfxFields.Hint(Loc.F("{0} of the game's joints are driven by the source ({1}).", mapping.Count, BoneMapping.Convention(skeleton))));
        if (missing.Length > 0) DetailsPanel.Children.Add(Warning(Loc.F("Choose a source bone for: {0}.", string.Join(", ", missing))));
        // The table (seventy lists of the source's bones) is made when it is opened: building it on
        // every edit made the studio stutter.
        var expander = new Expander
        {
            Header = Loc.F("Joints ({0} driven)", mapping.Count), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            IsExpanded = _mappingOpen ?? missing.Length > 0
        };
        void Fill() { if (expander.Content is null) expander.Content = MappingTable(mapping, skeleton); }
        if (expander.IsExpanded) Fill();
        expander.Expanding += (_, _) => { _mappingOpen = true; Fill(); };
        expander.Collapsed += (_, _) => _mappingOpen = false;
        DetailsPanel.Children.Add(expander);
        if (a.Mapping is { Count: > 0 })
        {
            var reset = new Button { Content = Loc.T("Back to the automatic mapping"), HorizontalAlignment = HorizontalAlignment.Stretch };
            reset.Click += (_, _) => _anim.Edit(x => x with { Mapping = null });
            DetailsPanel.Children.Add(reset);
        }
    }

    // Whether the mapping table is open (kept across rebuilds of the details; null: open it when bones are missing).
    private bool? _mappingOpen;

    private StackPanel MappingTable(Dictionary<string, string> mapping, SourceSkeleton skeleton)
    {
        var bones = new List<string> { Loc.T("(not driven)") };
        bones.AddRange(skeleton.Bones.Select(b => b.Name));
        var rig = CyberpunkRig.Load(Body);
        var list = new StackPanel { Spacing = 4 };
        foreach (int j in rig.Joints)
        {
            string joint = rig.Bones[j].Name;
            if (joint is "Root" or "Trajectory" or "reference_joint") continue;
            int selected = mapping.TryGetValue(joint, out var bone) ? bones.IndexOf(bone) : 0;
            var choice = VfxFields.Choice(bones, Math.Max(0, selected), i =>
            {
                string value = i == 0 ? "" : bones[i];
                _anim.Edit(x =>
                {
                    var own = new Dictionary<string, string>(x.Mapping ?? [], StringComparer.Ordinal) { [joint] = value };
                    return x with { Mapping = own };
                });
            });
            var row = VfxFields.Row(joint, choice);
            if (BoneMapping.Required.Contains(joint) && selected <= 0) row.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(40, 255, 120, 60));
            list.Children.Add(row);
        }
        return list;
    }

    // The selected joint's key poses (rotation in degrees about the joint's axes; the hips also move).
    private void BuildKeys(AnimAsset a)
    {
        DetailsPanel.Children.Add(VfxFields.Section(Loc.T("Key poses")));
        var rig = CyberpunkRig.Load(Body);
        var joints = rig.Joints.Select(j => rig.Bones[j].Name).Where(n => n is not ("Root" or "Trajectory" or "reference_joint")).ToList();
        var labels = new List<string> { Loc.T("(choose a joint)") };
        labels.AddRange(joints.Select(j => a.Keys.Any(k => k.Bone == j) ? j + " ◆" : j));
        int at = _joint is null ? 0 : joints.IndexOf(_joint) + 1;
        DetailsPanel.Children.Add(VfxFields.Row(Loc.T("Joint"), VfxFields.Choice(labels, Math.Max(0, at), i => SelectJoint(i == 0 ? null : joints[i - 1]))));
        if (_joint is not { } joint)
        {
            DetailsPanel.Children.Add(VfxFields.Hint(Loc.T("Click a joint on the character (or choose it here) to add key poses: they turn it on top of the animation, eased from one key to the next.")));
            return;
        }
        float fps = a.Settings.Fps;
        var add = new Button { HorizontalAlignment = HorizontalAlignment.Stretch, Content = Loc.F("Add a key at {0:0.00} s  (K)", MathF.Round(_time * fps) / fps) };
        add.Click += (_, _) => AddKey(joint, MathF.Round(_time * fps) / fps);
        DetailsPanel.Children.Add(add);
        bool hips = joint == "Hips";
        var keys = a.Keys.Where(k => k.Bone == joint).OrderBy(k => k.Time).ToList();
        if (keys.Count == 0) DetailsPanel.Children.Add(VfxFields.Hint(Loc.T("No key on this joint yet.")));
        foreach (var key in keys)
        {
            // The key as it is now: a field edited twice in a row (the panel waits while it has the keyboard) changes the latest.
            var k = key;
            void Set(AnimKey now, string merge) { Replace(k, now, merge); k = now; }
            var card = new StackPanel { Spacing = 4, Padding = new Thickness(8, 6, 8, 8), Background = VfxFields.Brush("FieldBackgroundBrush"), CornerRadius = new CornerRadius(4) };
            var head = new Grid { ColumnSpacing = 6 };
            head.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); head.ColumnDefinitions.Add(new()); head.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); head.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            head.Children.Add(new TextBlock { Text = "◆", Foreground = VfxFields.Brush("AccentBrush"), VerticalAlignment = VerticalAlignment.Center });
            var time = VfxFields.Number(k.Time, v => Set(k with { Time = (float)(Math.Round(v * fps) / fps) }, "key-time"), 0, 600, 1 / fps, 3);
            Grid.SetColumn(time, 1); head.Children.Add(time);
            var go = VfxFields.IconButton("", Loc.T("Go to this key"), () => Seek(k.Time));
            Grid.SetColumn(go, 2); head.Children.Add(go);
            var remove = VfxFields.IconButton("", Loc.T("Delete this key"), () => _anim.Edit(x => x with { Keys = [.. x.Keys.Where(y => y != k)] }));
            Grid.SetColumn(remove, 3); head.Children.Add(remove);
            card.Children.Add(head);
            card.Children.Add(VfxFields.Row(Loc.T("Turn (°)"), VfxFields.Numbers([k.Rotation.X, k.Rotation.Y, k.Rotation.Z], 3, (c, v) =>
            {
                var r = k.Rotation; r = c switch { 0 => r with { X = (float)v }, 1 => r with { Y = (float)v }, _ => r with { Z = (float)v } };
                Set(k with { Rotation = r }, "key-turn-" + c);
            }, -360, 360, 1)));
            if (hips || k.Move != Vector3.Zero)
                card.Children.Add(VfxFields.Row(Loc.T("Move (m)"), VfxFields.Numbers([k.Move.X, k.Move.Y, k.Move.Z], 3, (c, v) =>
                {
                    var m = k.Move; m = c switch { 0 => m with { X = (float)v }, 1 => m with { Y = (float)v }, _ => m with { Z = (float)v } };
                    Set(k with { Move = m }, "key-move-" + c);
                }, -5, 5, .01)));
            DetailsPanel.Children.Add(card);
        }
        if (a.Keys.Length > 0)
        {
            var clear = new Button { Content = Loc.F("Delete every key of {0}", joint), HorizontalAlignment = HorizontalAlignment.Stretch };
            clear.Click += (_, _) => _anim.Edit(x => x with { Keys = [.. x.Keys.Where(y => y.Bone != joint)] });
            if (keys.Count > 0) DetailsPanel.Children.Add(clear);
        }
    }

    // A key changed in place (the time line and the details keep pointing at it).
    private void Replace(AnimKey old, AnimKey now, string merge)
    {
        QuietEdit(x => x with { Keys = [.. x.Keys.Select(y => y == old ? now : y)] }, merge);
    }
}
