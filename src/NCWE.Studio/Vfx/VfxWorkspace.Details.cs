// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NCWE.Core.Fx;

namespace NCWE.Studio.Vfx;

// The details panel: every field of what is selected in the stack, built from the catalog (a
// module's parameters, the emitter's emission, its material's parameters, a light, a sound).
public sealed partial class VfxWorkspace
{
    private void BuildDetails()
    {
        DetailsPanel.Children.Clear();
        var a = _document.Asset; var s = _document.Selection;
        switch (s.Part)
        {
            case VfxPart.Effect: EffectDetails(a); break;
            case VfxPart.Emitter: EmitterDetails(s.Emitter, a.Emitters[s.Emitter]); break;
            case VfxPart.Emission: EmissionDetails(s.Emitter, a.Emitters[s.Emitter]); break;
            case VfxPart.Module: ModuleDetails(s.Emitter, s.Index, a.Emitters[s.Emitter].Modules[s.Index]); break;
            case VfxPart.Renderer: RendererDetails(s.Emitter, a.Emitters[s.Emitter]); break;
            case VfxPart.Light: LightDetails(s.Index, a.Lights[s.Index]); break;
            case VfxPart.Sound: SoundDetails(s.Index, a.Sounds[s.Index]); break;
        }
    }

    private void Head(string glyph, string title, string subtitle)
    {
        DetailsGlyph.Glyph = glyph; DetailsTitle.Text = title; DetailsSubtitle.Text = subtitle;
        DetailsSubtitle.Visibility = subtitle.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Add(UIElement e) => DetailsPanel.Children.Add(e);
    private void Edit(Action<VfxAsset> change, string? merge = null, bool structure = false) => _document.Edit(change, structure, merge);

    // --- Effect ---------------------------------------------------------------------------------------

    private void EffectDetails(VfxAsset a)
    {
        Head("", a.Name, a.Source.StartsWith("game:", StringComparison.Ordinal) ? Loc.F("A copy of the game's {0}", a.Source[5..]) : Loc.T("The whole effect: its time line and what the game does with it."));
        Add(VfxFields.Row(Loc.T("Name"), VfxFields.Text(a.Name, t => Edit(x => x.Name = t, structure: true))));
        Add(VfxFields.Section(Loc.T("Time line")));
        Add(VfxFields.Row(Loc.T("Length (s)"), VfxFields.Number(a.Length, v => Edit(x => x.Length = (float)v, "length"), .05, 120, .1, 2), Loc.T("How long the effect's time line lasts")));
        Add(VfxFields.Row(Loc.T("Loops"), VfxFields.Toggle(a.Loop, on => Edit(x => x.Loop = on)), Loc.T("Plays again and again while it is kept alive (a fire); off: plays once (an explosion)")));
        if (a.Loop)
        {
            Add(VfxFields.Row(Loc.T("Loop from (s)"), VfxFields.Number(a.LoopStart, v => Edit(x => x.LoopStart = (float)v, "loopstart"), 0, a.Length, .1, 2)));
            Add(VfxFields.Row(Loc.T("Loop to (s)"), VfxFields.Number(a.LoopEnd > a.LoopStart ? a.LoopEnd : a.Length, v => Edit(x => x.LoopEnd = (float)v, "loopend"), 0, a.Length, .1, 2)));
        }
        Add(VfxFields.Row(Loc.T("Prewarm (s)"), VfxFields.Number(a.Prewarm, v => Edit(x => x.Prewarm = (float)v, "prewarm"), 0, 30, .5, 2), Loc.T("Simulated before the first frame: a fire that already burns")));
        Add(VfxFields.Section(Loc.T("In the game")));
        Add(VfxFields.Row(Loc.T("Hidden beyond (m)"), VfxFields.Number(a.AutoHideDistance, v => Edit(x => x.AutoHideDistance = (float)v, "autohide"), 1, 2000, 5, 0)));
        var bounds = VfxCompiler.Bounds(a);
        Add(VfxFields.Hint(Loc.F("Reaches about {0:0.#} m around its origin ({1} emitters, {2} lights, {3} sounds).", bounds.Max.X, a.Emitters.Count, a.Lights.Count, a.Sounds.Count)));
        Add(VfxFields.Section(Loc.T("Notes")));
        var notes = VfxFields.Text(a.Notes, t => Edit(x => x.Notes = t), Loc.T("What it is for, where it comes from..."));
        notes.AcceptsReturn = true; notes.TextWrapping = TextWrapping.Wrap; notes.MinHeight = 60;
        Add(notes);
    }

    // --- Emitter ---------------------------------------------------------------------------------------

    private void EmitterDetails(int i, VfxEmitter e)
    {
        Head("", e.Name, Loc.F("Emitter {0} of {1}", i + 1, _document.Asset.Emitters.Count));
        Add(VfxFields.Row(Loc.T("Name"), VfxFields.Text(e.Name, t => Edit(x => x.Emitters[i].Name = x.UniqueEmitterName(t, x.Emitters[i]), structure: true))));
        Add(VfxFields.Row(Loc.T("Enabled"), VfxFields.Toggle(e.Enabled, on => Edit(x => x.Emitters[i].Enabled = on))));
        Add(VfxFields.Row(Loc.T("Solo"), VfxFields.Toggle(e.Solo, on => Edit(x => x.Emitters[i].Solo = on)), Loc.T("Plays only the solo emitters in this scene (the game plays them all)")));
        Add(VfxFields.Section(Loc.T("Particles")));
        Add(VfxFields.Row(Loc.T("At most"), VfxFields.Number(e.MaxParticles, v => Edit(x => x.Emitters[i].MaxParticles = (int)v, "max"), 1, 4096, 10, 0), Loc.T("Particles alive at once; the game's budget is per emitter")));
        Add(VfxFields.Row(Loc.T("Follow the emitter"), VfxFields.Toggle(e.Local, on => Edit(x => x.Emitters[i].Local = on)), Loc.T("On: particles move with the emitter (an aura); off: they stay where they were born (a trail of smoke)")));
        if (!e.Local)
            Add(VfxFields.Row(Loc.T("Spread births along the motion"), VfxFields.Toggle(e.SubFrameEmission, on => Edit(x => x.Emitters[i].SubFrameEmission = on)),
                Loc.T("Particles born in one frame are placed along the way the effect moved during it: unbroken trails behind a fast projectile")));
        Add(VfxFields.Row(Loc.T("Sort by distance"), VfxFields.Toggle(e.Sorted, on => Edit(x => x.Emitters[i].Sorted = on)), Loc.T("Draws far particles first (smoke that hides what is behind it)")));
        Add(VfxFields.Section(Loc.T("Stack")));
        var buttons = new StackPanel { Spacing = 6 };
        foreach (var (part, glyph, label) in new[] { (VfxPart.Emission, "", Loc.T("Emission: when and how many")), (VfxPart.Renderer, "", Loc.T("Render: how particles are drawn")) })
        {
            var b = new Button { Content = Labelled(glyph, label), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
            var p = part;
            b.Click += (_, _) => _document.Select(new(p, i));
            buttons.Children.Add(b);
        }
        Add(buttons);
        Add(VfxFields.Hint(Loc.T("Modules: + on Particle spawn or Particle update in the stack. Ctrl+D duplicates the emitter, Delete removes what is selected.")));
    }

    private void EmissionDetails(int i, VfxEmitter e)
    {
        Head("", Loc.T("Emission"), e.Name);
        Add(VfxFields.Section(Loc.T("Cycle")));
        Add(VfxFields.Row(Loc.T("Cycles"), VfxFields.Number(e.Loops, v => Edit(x => x.Emitters[i].Loops = (int)v, "loops"), 0, 1000, 1, 0), Loc.T("How many times it emits for its duration; 0: forever")));
        Add(VfxFields.Row(Loc.T("Duration (s)"), VfxFields.Number(e.Duration, v => Edit(x => x.Emitters[i].Duration = (float)v, "duration"), .01, 600, .1, 2), Loc.T("One cycle; rates and over-cycle values follow it")));
        Add(VfxFields.Row(Loc.T("Random shorter to"), VfxFields.Number(e.DurationLow < 0 ? -1 : e.DurationLow, v => Edit(x => x.Emitters[i].DurationLow = v < 0 ? -1 : (float)v, "durationlow"), -1, 600, .1, 2), Loc.T("-1: always the same duration")));
        Add(VfxFields.Row(Loc.T("Delay (s)"), VfxFields.Number(e.Delay, v => Edit(x => x.Emitters[i].Delay = (float)v, "delay"), 0, 600, .05, 2), Loc.T("Waits before it starts (drag its bar on the time line too)")));
        Add(VfxFields.Row(Loc.T("Random delay from"), VfxFields.Number(e.DelayLow < 0 ? -1 : e.DelayLow, v => Edit(x => x.Emitters[i].DelayLow = v < 0 ? -1 : (float)v, "delaylow"), -1, 600, .05, 2), Loc.T("-1: always the same delay")));
        Add(VfxFields.Row(Loc.T("Delay first cycle only"), VfxFields.Toggle(e.DelayOnce, on => Edit(x => x.Emitters[i].DelayOnce = on))));
        Add(VfxFields.Section(Loc.T("Rate")));
        var owner = new VfxSelection(VfxPart.Emission, i);
        Add(VfxFields.Value(Loc.T("Per second"), e.SpawnRate, 1, false, "", Loc.T("Particles born per second, over the cycle"), (v, merge) => SetValue(owner, "rate", v, merge.Length > 0 ? "rate" + merge : null),
            () => EditCurve(owner, "rate", 1, false, Loc.F("{0} · spawn rate", e.Name))));
        Add(VfxFields.Row(Loc.T("At start"), VfxFields.Number(e.InitialParticles, v => Edit(x => x.Emitters[i].InitialParticles = (int)v, "initial"), 0, 4096, 1, 0), Loc.T("Particles born at once when it starts")));
        Add(VfxFields.Section(Loc.T("Bursts")));
        for (int b = 0; b < e.Bursts.Count; b++)
        {
            int k = b; var burst = e.Bursts[b];
            var grid = new Grid { ColumnSpacing = 4 };
            for (int c = 0; c < 5; c++) grid.ColumnDefinitions.Add(new() { Width = c == 4 ? GridLength.Auto : new GridLength(1, GridUnitType.Star) });
            void Cell(int column, UIElement element, string tip) { Grid.SetColumn((FrameworkElement)element, column); ToolTipService.SetToolTip(element, tip); grid.Children.Add(element); }
            Cell(0, VfxFields.Number(burst.Time, v => Edit(x => x.Emitters[i].Bursts[k].Time = (float)v, "burst-t" + k), 0, 600, .05, 2), Loc.T("At (s, in the cycle)"));
            Cell(1, VfxFields.Number(burst.Count, v => Edit(x => x.Emitters[i].Bursts[k].Count = (int)v, "burst-n" + k), 0, 4096, 1, 0), Loc.T("Particles"));
            Cell(2, VfxFields.Number(burst.TimeRange, v => Edit(x => x.Emitters[i].Bursts[k].TimeRange = (float)v, "burst-r" + k), 0, 60, .05, 2), Loc.T("Spread over (s)"));
            Cell(3, VfxFields.Number(burst.Repeat, v => Edit(x => x.Emitters[i].Bursts[k].Repeat = (float)v, "burst-p" + k), 0, 600, .05, 2), Loc.T("Again every (s; 0: once)"));
            Cell(4, VfxFields.IconButton("", Loc.T("Delete"), () => Edit(x => x.Emitters[i].Bursts.RemoveAt(k), structure: true)), Loc.T("Delete"));
            Add(grid);
        }
        if (e.Bursts.Count > 0) Add(VfxFields.Hint(Loc.T("At (s) · particles · spread over (s) · again every (s)")));
        var add = new Button { Content = Labelled("", Loc.T("Add a burst")), IsEnabled = e.Bursts.Count < VfxAsset.MaxBursts };
        add.Click += (_, _) => Edit(x => x.Emitters[i].Bursts.Add(new VfxBurst()), structure: true);
        Add(add);
    }

    // --- Modules ----------------------------------------------------------------------------------------

    private void ModuleDetails(int i, int m, VfxModule module)
    {
        var def = module.Def;
        var e = _document.Asset.Emitters[i];
        Head(def.Glyph, Loc.T(def.Label), Loc.F("{0} · {1}", e.Name, def.Stage == VfxStage.Spawn ? Loc.T("Particle spawn") : Loc.T("Particle update")));
        Add(VfxFields.Hint(Loc.T(def.Description) + (def.Simulated ? "" : " " + Loc.T("Exported, not played by the editor"))));
        Add(VfxFields.Row(Loc.T("Enabled"), VfxFields.Toggle(module.Enabled, on => Edit(x => x.Emitters[i].Modules[m].Enabled = on))));
        if (def.Params.Length == 0) return;
        var owner = new VfxSelection(VfxPart.Module, i, m);
        var sides = def.Params.Where(p => p.Slot is >= VfxSlot.SidePositiveX and <= VfxSlot.SideNegativeZ).ToList();
        foreach (var p in def.Params)
        {
            string label = Loc.T(p.Label), hint = p.Hint.Length > 0 ? Loc.T(p.Hint) : "";
            switch (p.Type)
            {
                case VfxParamType.Value:
                    Add(VfxFields.Value(label, module.Value(p.Key), p.Channels, p.Color, p.Unit, hint, (v, merge) => SetValue(owner, p.Key, v, merge.Length > 0 ? p.Key + merge : null),
                        () => EditCurve(owner, p.Key, p.Channels, p.Color, Loc.F("{0} · {1} · {2}", e.Name, Loc.T(def.Label), label))));
                    break;
                case VfxParamType.Toggle when sides.Contains(p): break;
                case VfxParamType.Toggle:
                    Add(VfxFields.Row(label, VfxFields.Toggle(module.Flag(p.Key), on => Edit(x => x.Emitters[i].Modules[m].Flags[p.Key] = on)), hint)); break;
                case VfxParamType.Vector:
                    Add(VfxFields.Row(label, VfxFields.Numbers([module.Number(p.Key, 0), module.Number(p.Key, 1), module.Number(p.Key, 2)], 3,
                        (c, v) => Edit(x => { var mod = x.Emitters[i].Modules[m]; var n = new[] { mod.Number(p.Key, 0), mod.Number(p.Key, 1), mod.Number(p.Key, 2) }; n[c] = (float)v; mod.Numbers[p.Key] = n; }, p.Key + c), p.Min, p.Max), hint));
                    break;
                default:
                    Add(VfxFields.Row(p.Unit.Length > 0 ? $"{label} ({Loc.T(p.Unit)})" : label,
                        VfxFields.Number(module.Number(p.Key), v => Edit(x => x.Emitters[i].Modules[m].Numbers[p.Key] = [(float)v], p.Key), p.Min, p.Max, p.Type == VfxParamType.Integer ? 1 : .1, p.Type == VfxParamType.Integer ? 0 : 3), hint));
                    break;
            }
        }
        if (sides.Count > 0)
        {
            Add(VfxFields.Section(Loc.T("Halves it fills")));
            var wrap = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, MaximumRowsOrColumns = 3, ItemWidth = 100 };
            foreach (var p in sides) wrap.Children.Add(VfxFields.Check(Loc.T(p.Label), module.Flag(p.Key), on => Edit(x => x.Emitters[i].Modules[m].Flags[p.Key] = on)));
            Add(wrap);
        }
        var reset = new Button { Content = Labelled("", Loc.T("Reset to defaults")), Margin = new Thickness(0, 6, 0, 0) };
        reset.Click += (_, _) => Edit(x => x.Emitters[i].Modules[m] = new VfxModule(def.Kind) { Enabled = module.Enabled });
        Add(reset);
    }

    // --- Render -------------------------------------------------------------------------------------------

    private void RendererDetails(int i, VfxEmitter e)
    {
        var r = e.Renderer;
        Head("", Loc.T("Render"), e.Name);
        bool drawn = VfxCompiler.ToEmitter(e, 1).Drawable;
        if (!drawn) Add(VfxFields.Hint(r.Shader == FxShader.Unsupported
            ? Loc.F("The editor does not draw the game's {0} template: it is kept and exported as it is. Choose Fire and smoke or Picture to draw it here.", Path.GetFileName(r.TemplatePath))
            : Loc.T("Beams are drawn by the game, not by the editor yet.")));
        var drawers = VfxCatalog.Drawers;
        int drawerIndex = Array.FindIndex(drawers, d => d.Drawer == r.Drawer);
        Add(VfxFields.Row(Loc.T("Drawn as"), VfxFields.Choice(drawers.Select(d => Loc.T(d.Label)).ToArray(), drawerIndex < 0 ? 0 : drawerIndex, k => Edit(x =>
        {
            var rr = x.Emitters[i].Renderer; rr.Drawer = drawers[k].Drawer;
            if (rr.Drawer == FxDrawer.Mesh) { rr.Shader = FxShader.Mesh; rr.Template = ""; }
            else if (rr.Shader == FxShader.Mesh) { rr.Shader = FxShader.Generic; rr.Template = ""; }
        }, structure: true)), drawerIndex >= 0 ? Loc.T(drawers[Math.Max(drawerIndex, 0)].Hint) : ""));
        if (r.Drawer != FxDrawer.Mesh)
        {
            string[] shaders = [Loc.T("Fire and smoke (blackbody)"), Loc.T("Picture (generic particle)"), Loc.F("Game template: {0}", Path.GetFileName(r.TemplatePath))];
            int shader = r.Shader == FxShader.Blackbody ? 0 : r.Shader == FxShader.Generic ? 1 : 2;
            var box = VfxFields.Choice(r.Shader == FxShader.Unsupported ? shaders : shaders[..2], shader, k =>
            {
                if (k == 2) return;
                Edit(x => { var rr = x.Emitters[i].Renderer; rr.Shader = k == 0 ? FxShader.Blackbody : FxShader.Generic; rr.Template = ""; }, structure: true);
            });
            Add(VfxFields.Row(Loc.T("Material"), box, Loc.T("Blackbody: a fire picture's heat becomes light, its smoke is lit; generic: a tinted picture, added as light or blended")));
        }
        Add(VfxFields.Row(Loc.T("Template"), VfxFields.Text(r.Template, t => Edit(x => x.Emitters[i].Renderer.Template = t.Trim()), r.TemplatePath), Loc.T("The game's material template the export names (empty: the material's own)")));

        if (r.Drawer == FxDrawer.Mesh)
        {
            Add(VfxFields.Section(Loc.T("Meshes")));
            for (int k = 0; k < r.Meshes.Count; k++)
            {
                int at = k;
                var row = new Grid { ColumnSpacing = 4 };
                row.ColumnDefinitions.Add(new()); row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                row.Children.Add(VfxFields.Text(r.Meshes[k], t => Edit(x => x.Emitters[i].Renderer.Meshes[at] = t.Trim())));
                var del = VfxFields.IconButton("", Loc.T("Delete"), () => Edit(x => x.Emitters[i].Renderer.Meshes.RemoveAt(at), structure: true));
                Grid.SetColumn(del, 1); row.Children.Add(del);
                Add(row);
            }
            var addMesh = VfxFields.Text("", t => { if (t.Trim().Length > 0) Edit(x => x.Emitters[i].Renderer.Meshes.Add(t.Trim()), structure: true); }, Loc.T("Add a mesh: its depot path (.mesh)"));
            Add(addMesh);
            Add(VfxFields.Row(Loc.T("Orientation"), VfxFields.Choice([Loc.T("Turned by 3D rotation"), Loc.T("Along its motion"), Loc.T("Unturned")], (int)r.MeshOrientation, k => Edit(x => x.Emitters[i].Renderer.MeshOrientation = (FxMeshOrientation)k))));
        }
        else
        {
            Add(VfxFields.Section(Loc.T("Pictures")));
            foreach (string slot in VfxCatalog.TextureSlots(r.Shader == FxShader.Unsupported ? FxShader.Generic : r.Shader).Concat(r.Textures.Keys).Distinct(StringComparer.OrdinalIgnoreCase))
                Add(TextureRow(i, slot, r.Textures.GetValueOrDefault(slot, "")));
            if (r.Drawer == FxDrawer.MotionBlur) Add(VfxFields.Row(Loc.T("Stretch per m/s"), VfxFields.Number(r.StretchPerVelocity, v => Edit(x => x.Emitters[i].Renderer.StretchPerVelocity = (float)v, "stretch"), 0, 10, .01, 3)));
            if (r.Drawer is FxDrawer.Trail or FxDrawer.FacingTrail or FxDrawer.Beam or FxDrawer.FacingBeam)
                Add(VfxFields.Row(Loc.T("Picture repeats per metre"), VfxFields.Number(r.TexturesPerUnit, v => Edit(x => x.Emitters[i].Renderer.TexturesPerUnit = (float)v, "repeats"), .0001, 100, .05, 4),
                    Loc.T("1: the picture repeats every metre along the ribbon; small values stretch it over the whole trail")));
            if (r.Drawer == FxDrawer.EmitterOrientation)
                Add(VfxFields.Row(Loc.T("Plane (pitch yaw roll)"), VfxFields.Numbers(r.Orientation, 3, (c, v) => Edit(x => x.Emitters[i].Renderer.Orientation[c] = (float)v, "orient" + c), -360, 360, 5, false), Loc.T("0 0 0: flat on the ground; pitch 90: standing up")));
            Add(VfxFields.Row(Loc.T("Pivot offset"), VfxFields.Number(r.PivotOffset, v => Edit(x => x.Emitters[i].Renderer.PivotOffset = (float)v, "pivot"), -10, 10, .05, 3)));
        }

        Add(VfxFields.Section(Loc.T("Material settings")));
        var known = VfxCatalog.MaterialParams(r.Shader);
        foreach (var p in known) Add(MaterialRow(i, p, r));
        var others = r.Scalars.Keys.Where(k => !known.Any(p => p.Name.Equals(k, StringComparison.OrdinalIgnoreCase))).Order().ToList();
        var otherVectors = r.Vectors.Keys.Where(k => !known.Any(p => p.Name.Equals(k, StringComparison.OrdinalIgnoreCase))).Order().ToList();
        if (others.Count + otherVectors.Count > 0)
        {
            Add(VfxFields.Section(Loc.T("Other settings of the template")));
            foreach (string k in others) { string key = k; Add(VfxFields.Row(key, VfxFields.Number(r.Scalars[key], v => Edit(x => x.Emitters[i].Renderer.Scalars[key] = (float)v, "s-" + key)))); }
            foreach (string k in otherVectors) { string key = k; Add(VfxFields.Row(key, VfxFields.Numbers(r.Vectors[key], 4, (c, v) => Edit(x => x.Emitters[i].Renderer.Vectors[key][c] = (float)v, "v-" + key + c), axisTags: false))); }
        }
    }

    private FrameworkElement MaterialRow(int i, VfxMaterialParam p, VfxRenderer r)
    {
        string label = Loc.T(p.Label), hint = p.Hint.Length > 0 ? Loc.T(p.Hint) : "";
        switch (p.Kind)
        {
            case "toggle":
                return VfxFields.Row(label, VfxFields.Toggle(r.Scalars.TryGetValue(p.Name, out float on) ? on > .5f : p.Default[0] > .5f, b => Edit(x => x.Emitters[i].Renderer.Scalars[p.Name] = b ? 1 : 0)), hint);
            case "color":
            {
                var value = r.Vectors.TryGetValue(p.Name, out var v) ? v : p.Default;
                return VfxFields.Row(label, VfxFields.ColorButton(value, rgba => Edit(x => x.Emitters[i].Renderer.Vectors[p.Name] = rgba, "c-" + p.Name)), hint);
            }
            default:
                return VfxFields.Row(label, VfxFields.Number(r.Scalars.TryGetValue(p.Name, out float s) ? s : p.Default[0], x2 => Edit(x => x.Emitters[i].Renderer.Scalars[p.Name] = (float)x2, "s-" + p.Name), p.Min, p.Max, .1, 3), hint);
        }
    }

    // A picture slot: its depot path, and a picker of the game's particle pictures.
    private FrameworkElement TextureRow(int i, string slot, string path)
    {
        var grid = new Grid { ColumnSpacing = 4 };
        grid.ColumnDefinitions.Add(new()); grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var text = VfxFields.Text(path, t => Edit(x => { if (t.Trim().Length == 0) x.Emitters[i].Renderer.Textures.Remove(slot); else x.Emitters[i].Renderer.Textures[slot] = t.Trim(); }, structure: true), Loc.T("Depot path of a picture (.xbm)"));
        ToolTipService.SetToolTip(text, path);
        grid.Children.Add(text);
        var pick = new Button { Content = new FontIcon { Glyph = "", FontSize = 13 }, Padding = new Thickness(7, 4, 7, 4) };
        ToolTipService.SetToolTip(pick, Loc.T("Choose one of the game's particle pictures"));
        pick.Flyout = TexturePicker(i, slot);
        Grid.SetColumn(pick, 1); grid.Children.Add(pick);
        return VfxFields.Row(Loc.T(VfxCatalog.TextureLabel(slot)), grid);
    }

    private Flyout TexturePicker(int i, string slot)
    {
        var panel = new StackPanel { Spacing = 6, Width = 440 };
        var search = new TextBox { PlaceholderText = Loc.T("Search pictures (fire, smoke, spark, flare, dot, noise...)") };
        var list = new ListView { Height = 320, SelectionMode = ListViewSelectionMode.Single };
        var flyout = new Flyout { Content = panel };
        void Fill()
        {
            list.Items.Clear();
            string q = search.Text.Trim();
            if (q.Length == 0)
                foreach (var t in VfxCatalog.SuggestedTextures) list.Items.Add(new ListViewItem { Content = $"{Loc.T(t.Label)} · {Path.GetFileName(t.Path)}", Tag = t });
            else if (FindTextures is { } find)
                foreach (var path in find(q, 200)) list.Items.Add(new ListViewItem { Content = path, Tag = path });
        }
        search.TextChanged += (_, _) => Fill();
        list.IsItemClickEnabled = true;
        list.ItemClick += (_, e) =>
        {
            var item = list.Items.OfType<ListViewItem>().FirstOrDefault(x => x.Content == e.ClickedItem || x == e.ClickedItem);
            object? tag = item?.Tag ?? (e.ClickedItem as ListViewItem)?.Tag;
            if (tag is ValueTuple<string, string, FxShader, int, int> suggested)
            {
                var (path, _, _, columns, rows) = suggested;
                Edit(x =>
                {
                    var r = x.Emitters[i].Renderer; r.Textures[slot] = path;
                    // A sheet's frames come with the picture.
                    if (slot is "Diffuse" or "FireScatterAlpha") { bool bb = r.Shader == FxShader.Blackbody; r.Scalars[bb ? "subUVWidth" : "SubUVWidth"] = columns; r.Scalars[bb ? "subUVHeight" : "SubUVHeight"] = rows; }
                }, structure: true);
            }
            else if (tag is string p) Edit(x => x.Emitters[i].Renderer.Textures[slot] = p, structure: true);
            flyout.Hide();
        };
        var fromFile = new Button { Content = Labelled("", Loc.T("Use an image file…")), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
        fromFile.Click += async (_, _) =>
        {
            flyout.Hide();
            if (PickImage is null || await PickImage() is not { } file) return;
            try { string depot = ImportTexture(file); Edit(x => x.Emitters[i].Renderer.Textures[slot] = depot, structure: true); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException) { Status?.Invoke(Loc.F("The picture could not be read: {0}", ex.Message)); }
        };
        panel.Children.Add(search); panel.Children.Add(list); panel.Children.Add(fromFile);
        panel.Children.Add(VfxFields.Hint(Loc.T("Sheets (8x8, 2x2...) set the material's columns and rows when chosen from the suggestions.")));
        flyout.Opening += (_, _) => Fill();
        return flyout;
    }

    // --- Lights and sounds ----------------------------------------------------------------------------------

    private void LightDetails(int k, VfxLight l)
    {
        Head("", l.Name, Loc.T("A point light the effect shines (a flash, a glow)"));
        var owner = new VfxSelection(VfxPart.Light, -1, k);
        Add(VfxFields.Row(Loc.T("Name"), VfxFields.Text(l.Name, t => Edit(x => x.Lights[k].Name = t, structure: true))));
        Add(VfxFields.Row(Loc.T("Enabled"), VfxFields.Toggle(l.Enabled, on => Edit(x => x.Lights[k].Enabled = on))));
        Add(VfxFields.Row(Loc.T("From (s)"), VfxFields.Number(l.Begin, v => Edit(x => x.Lights[k].Begin = (float)v, "lb"), 0, 600, .05, 2)));
        Add(VfxFields.Row(Loc.T("For (s)"), VfxFields.Number(l.Duration, v => Edit(x => x.Lights[k].Duration = (float)v, "ld"), 0, 600, .05, 2), Loc.T("0: to the end of the effect")));
        Add(VfxFields.Row(Loc.T("Offset (m)"), VfxFields.Numbers(l.Offset, 3, (c, v) => Edit(x => x.Lights[k].Offset[c] = (float)v, "lo" + c), -100, 100, .05)));
        Add(VfxFields.Row(Loc.T("Color"), VfxFields.ColorButton([.. l.Color, 1], rgba => Edit(x => x.Lights[k].Color = rgba[..3], "lc"))));
        Add(VfxFields.Value(Loc.T("Radius"), l.Radius, 1, false, "m", Loc.T("Over the light's time"), (v, merge) => SetValue(owner, "radius", v, merge.Length > 0 ? "lr" + merge : null), () => EditCurve(owner, "radius", 1, false, Loc.F("{0} · radius", l.Name))));
        Add(VfxFields.Value(Loc.T("Intensity"), l.Intensity, 1, false, "", Loc.T("Over the light's time"), (v, merge) => SetValue(owner, "intensity", v, merge.Length > 0 ? "li" + merge : null), () => EditCurve(owner, "intensity", 1, false, Loc.F("{0} · intensity", l.Name))));
        Add(VfxFields.Row(Loc.T("Exposure (EV)"), VfxFields.Number(l.Ev, v => Edit(x => x.Lights[k].Ev = (float)v, "lev"), -10, 20, .5, 1)));
        Add(VfxFields.Hint(Loc.T("The scene shows where the light is and how far it reaches; it lights the world in the game.")));
    }

    private void SoundDetails(int k, VfxSound s)
    {
        Head("", s.Event.Length > 0 ? s.Event : Loc.T("Sound"), Loc.T("A sound event of the game, played at a moment of the time line"));
        var box = new AutoSuggestBox { Text = s.Event, PlaceholderText = Loc.T("Search the game's sounds (magic, fire, explosion...)"), QueryIcon = new SymbolIcon(Symbol.Find) };
        box.TextChanged += (sender, e) =>
        {
            if (e.Reason != AutoSuggestionBoxTextChangeReason.UserInput || FindSounds is null) return;
            sender.ItemsSource = sender.Text.Trim().Length < 2 ? null : FindSounds(sender.Text.Trim()).Take(60).ToList();
        };
        box.SuggestionChosen += (sender, e) => sender.Text = e.SelectedItem as string ?? sender.Text;
        box.QuerySubmitted += (sender, e) => { string name = (e.ChosenSuggestion as string ?? sender.Text).Trim(); Edit(x => x.Sounds[k].Event = name, structure: true); };
        Add(VfxFields.Row(Loc.T("Event"), box));
        Add(VfxFields.Row(Loc.T("At (s)"), VfxFields.Number(s.Begin, v => Edit(x => x.Sounds[k].Begin = (float)v, "sb"), 0, 600, .05, 2)));
        var play = new Button { Content = Labelled("", Loc.T("Listen")), IsEnabled = s.Event.Length > 0 };
        play.Click += (_, _) => PlaySound?.Invoke(s.Event, Vector3.Zero);
        Add(play);
    }
}
