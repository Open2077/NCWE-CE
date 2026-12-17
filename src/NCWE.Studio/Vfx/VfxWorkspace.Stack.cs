// SPDX-License-Identifier: GPL-3.0-only
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using NCWE.Core.Fx;
using Windows.UI;

namespace NCWE.Studio.Vfx;

// The stack: the effect, then each emitter as a card with its groups in the order a particle
// meets them, coloured as Niagara colours its stages: emission (when and how many), spawn (what a
// particle is born with), update (what changes it over its life), render (how it is drawn).
public sealed partial class VfxWorkspace
{
    private static readonly Color EmissionColor = ColorHelper.FromArgb(255, 224, 145, 58), SpawnColor = ColorHelper.FromArgb(255, 109, 186, 106),
        UpdateColor = ColorHelper.FromArgb(255, 217, 96, 79), RenderColor = ColorHelper.FromArgb(255, 156, 123, 224), EffectColor = ColorHelper.FromArgb(255, 61, 125, 202);

    private void BuildStack()
    {
        var a = _document.Asset; var sel = _document.Selection;
        StackPanel.Children.Clear();
        StackPanel.Children.Add(StackRow("", a.Name, Loc.F("{0:0.##} s · {1}", a.Length, a.Loop ? Loc.T("loops") : Loc.T("plays once")), EffectColor,
            sel.Part == VfxPart.Effect, () => _document.Select(VfxSelection.Effect), bold: true));
        for (int i = 0; i < a.Emitters.Count; i++) StackPanel.Children.Add(EmitterCard(i));

        // Add an emitter (from a preset), a light, a sound.
        var add = new DropDownButton { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0) };
        add.Content = Labelled("", Loc.T("Add emitter"));
        var menu = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedLeft };
        foreach (var preset in VfxPresets.Emitters)
        {
            var p = preset;
            var item = new MenuFlyoutItem { Text = Loc.T(p.Label), Icon = new FontIcon { Glyph = p.Glyph } };
            ToolTipService.SetToolTip(item, Loc.T(p.Description));
            item.Click += (_, _) => _document.AddEmitter(p.Make());
            menu.Items.Add(item);
        }
        add.Flyout = menu;
        StackPanel.Children.Add(add);
        var extras = new Grid { ColumnSpacing = 6 };
        extras.ColumnDefinitions.Add(new()); extras.ColumnDefinitions.Add(new());
        var light = new Button { Content = Labelled("", Loc.T("Add light")), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
        light.Click += (_, _) => { _document.Edit(x => x.Lights.Add(new VfxLight { Name = Loc.T("Light") + " " + (x.Lights.Count + 1) }), structure: true); _document.Select(new(VfxPart.Light, -1, _document.Asset.Lights.Count - 1)); };
        var sound = new Button { Content = Labelled("", Loc.T("Add sound")), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
        sound.Click += (_, _) => { _document.Edit(x => x.Sounds.Add(new VfxSound()), structure: true); _document.Select(new(VfxPart.Sound, -1, _document.Asset.Sounds.Count - 1)); };
        Grid.SetColumn(sound, 1); extras.Children.Add(light); extras.Children.Add(sound);
        StackPanel.Children.Add(extras);
        for (int i = 0; i < a.Lights.Count; i++)
        {
            int index = i; var l = a.Lights[i];
            StackPanel.Children.Add(StackRow("", l.Name, Loc.F("from {0:0.##} s · radius {1}", l.Begin, VfxFields.Summary(l.Radius, 1, "m")), ColorHelper.FromArgb(255, 214, 160, 60),
                sel.Part == VfxPart.Light && sel.Index == i, () => _document.Select(new(VfxPart.Light, -1, index)), remove: () => _document.Edit(x => x.Lights.RemoveAt(index), structure: true)));
        }
        for (int i = 0; i < a.Sounds.Count; i++)
        {
            int index = i; var s = a.Sounds[i];
            StackPanel.Children.Add(StackRow("", s.Event.Length > 0 ? s.Event : Loc.T("(no sound chosen)"), Loc.F("at {0:0.##} s", s.Begin), ColorHelper.FromArgb(255, 120, 200, 140),
                sel.Part == VfxPart.Sound && sel.Index == i, () => _document.Select(new(VfxPart.Sound, -1, index)), remove: () => _document.Edit(x => x.Sounds.RemoveAt(index), structure: true)));
        }
    }

    private static StackPanel Labelled(string glyph, string text)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(new FontIcon { Glyph = glyph, FontSize = 13 });
        row.Children.Add(new TextBlock { Text = text });
        return row;
    }

    private Border EmitterCard(int index)
    {
        var e = _document.Asset.Emitters[index]; var sel = _document.Selection;
        var card = new StackPanel { Spacing = 1 };

        // Header: enable, name, solo, menu.
        var head = new Grid { ColumnSpacing = 4, Padding = new Thickness(4, 4, 2, 4), Background = new SolidColorBrush(sel.Part == VfxPart.Emitter && sel.Emitter == index ? ColorHelper.FromArgb(255, 40, 54, 76) : ColorHelper.FromArgb(255, 42, 44, 49)) };
        head.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); head.ColumnDefinitions.Add(new()); head.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); head.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var enabled = new CheckBox { IsChecked = e.Enabled, MinWidth = 0, Padding = new Thickness(0), Margin = new Thickness(2, 0, 0, 0) };
        ToolTipService.SetToolTip(enabled, Loc.T("Enabled"));
        enabled.Click += (_, _) => _document.Edit(a => a.Emitters[index].Enabled = enabled.IsChecked == true);
        head.Children.Add(enabled);
        var name = new TextBlock { Text = e.Name, FontWeight = VfxFields.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Opacity = e.Enabled ? 1 : .55 };
        Grid.SetColumn(name, 1); head.Children.Add(name);
        var solo = new Microsoft.UI.Xaml.Controls.Primitives.ToggleButton { IsChecked = e.Solo, Content = new FontIcon { Glyph = "", FontSize = 12 }, Padding = new Thickness(5, 3, 5, 3), MinWidth = 0, MinHeight = 0 };
        ToolTipService.SetToolTip(solo, Loc.T("Solo: play only this emitter (and the other solo ones) here"));
        solo.Click += (_, _) => _document.Edit(a => a.Emitters[index].Solo = solo.IsChecked == true);
        Grid.SetColumn(solo, 2); head.Children.Add(solo);
        var more = new Button { Content = new FontIcon { Glyph = "", FontSize = 12 }, Style = VfxFields.Res("IconButtonStyle"), Padding = new Thickness(5, 3, 5, 3), MinWidth = 0, MinHeight = 0 };
        var menu = new MenuFlyout();
        void Item(string text, string glyph, Action action, bool enabledItem = true) { var i = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph }, IsEnabled = enabledItem }; i.Click += (_, _) => action(); menu.Items.Add(i); }
        Item(Loc.T("Duplicate"), "", () => _document.DuplicateEmitter(index));
        Item(Loc.T("Move up"), "", () => { _document.MoveEmitter(index, index - 1); _document.Select(new(VfxPart.Emitter, index - 1)); }, index > 0);
        Item(Loc.T("Move down"), "", () => { _document.MoveEmitter(index, index + 1); _document.Select(new(VfxPart.Emitter, index + 1)); }, index < _document.Asset.Emitters.Count - 1);
        menu.Items.Add(new MenuFlyoutSeparator());
        Item(Loc.T("Delete"), "", () => _document.RemoveEmitter(index));
        more.Flyout = menu;
        Grid.SetColumn(more, 3); head.Children.Add(more);
        head.Tapped += (_, args) =>
        {
            for (var d = args.OriginalSource as DependencyObject; d is not null && d != head; d = VisualTreeHelper.GetParent(d)) if (d is CheckBox or Button or Microsoft.UI.Xaml.Controls.Primitives.ToggleButton) return;
            _document.Select(new(VfxPart.Emitter, index));
        };
        card.Children.Add(head);

        // Emission.
        string emission = (e.SpawnRate.Mode == FxValue.Mode.Constant && e.SpawnRate.A[0] == 0 ? "" : Loc.F("{0}/s", VfxFields.Summary(e.SpawnRate, 1)))
            + (e.Bursts.Count > 0 ? (e.SpawnRate.A[0] == 0 && e.SpawnRate.Mode == FxValue.Mode.Constant ? "" : " · ") + Loc.F("{0} bursts", e.Bursts.Count) : "")
            + " · " + (e.Loops <= 0 ? Loc.T("forever") : Loc.F("{0} × {1:0.##} s", e.Loops, e.Duration));
        card.Children.Add(StackRow("", Loc.T("Emission"), emission.TrimStart(' ', '·'), EmissionColor, sel.Part == VfxPart.Emission && sel.Emitter == index, () => _document.Select(new(VfxPart.Emission, index)), indent: true));

        foreach (var stage in new[] { VfxStage.Spawn, VfxStage.Update })
        {
            card.Children.Add(StageHeader(index, stage));
            for (int m = 0; m < e.Modules.Count; m++)
            {
                var module = e.Modules[m];
                var def = module.Def;
                if (def.Stage != stage) continue;
                int at = m;
                card.Children.Add(ModuleRow(index, at, module, def, sel.Part == VfxPart.Module && sel.Emitter == index && sel.Index == m));
            }
        }

        var r = e.Renderer;
        string texture = r.Textures.Values.FirstOrDefault() is { } t ? Path.GetFileNameWithoutExtension(t) : r.Drawer == FxDrawer.Mesh ? string.Join(", ", r.Meshes.Select(Path.GetFileNameWithoutExtension)) : "";
        string drawer = Loc.T(VfxCatalog.Drawers.FirstOrDefault(d => d.Drawer == r.Drawer).Label ?? r.Drawer.ToString());
        bool drawn = VfxCompiler.ToEmitter(e, 1).Drawable;
        card.Children.Add(StackRow("", Loc.T("Render"), (drawn ? "" : Loc.T("not drawn here · ")) + drawer + (texture.Length > 0 ? " · " + texture : ""), RenderColor,
            sel.Part == VfxPart.Renderer && sel.Emitter == index, () => _document.Select(new(VfxPart.Renderer, index)), indent: true));

        return new Border
        {
            Child = card, CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1), Margin = new Thickness(0, 4, 0, 0),
            BorderBrush = sel.Emitter == index && sel.Part != VfxPart.Effect ? VfxFields.Brush("AccentBrush") : VfxFields.Brush("HairlineBrush"), Background = VfxFields.Brush("CardBackgroundBrush")
        };
    }

    private Grid StageHeader(int emitter, VfxStage stage)
    {
        var color = stage == VfxStage.Spawn ? SpawnColor : UpdateColor;
        var grid = new Grid { Padding = new Thickness(12, 5, 2, 1), ColumnSpacing = 4 };
        grid.ColumnDefinitions.Add(new()); grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        grid.Children.Add(new TextBlock
        {
            Text = (stage == VfxStage.Spawn ? Loc.T("Particle spawn") : Loc.T("Particle update")).ToUpperInvariant(), FontSize = 10.5, FontWeight = VfxFields.SemiBold,
            Foreground = new SolidColorBrush(color), VerticalAlignment = VerticalAlignment.Center, CharacterSpacing = 40
        });
        var add = new Button { Content = new FontIcon { Glyph = "", FontSize = 11 }, Style = VfxFields.Res("IconButtonStyle"), Padding = new Thickness(5, 2, 5, 2), MinWidth = 0, MinHeight = 0 };
        ToolTipService.SetToolTip(add, stage == VfxStage.Spawn ? Loc.T("Add a module run when a particle is born") : Loc.T("Add a module run over the particle's life"));
        var menu = new MenuFlyout();
        var present = _document.Asset.Emitters[emitter].Modules.Select(m => m.Kind).ToHashSet();
        foreach (var def in VfxCatalog.Modules.Where(d => d.Stage == stage))
        {
            var d = def;
            var item = new MenuFlyoutItem { Text = Loc.T(d.Label) + (present.Contains(d.Kind) ? "  ✓" : ""), Icon = new FontIcon { Glyph = d.Glyph } };
            ToolTipService.SetToolTip(item, Loc.T(d.Description));
            item.Click += (_, _) => _document.AddModule(emitter, d.Kind);
            menu.Items.Add(item);
        }
        add.Flyout = menu;
        Grid.SetColumn(add, 1); grid.Children.Add(add);
        return grid;
    }

    private Grid ModuleRow(int emitter, int index, VfxModule module, VfxModuleDef def, bool selected)
    {
        string summary = def.Params.FirstOrDefault(p => p.Type == VfxParamType.Value) is { } first ? VfxFields.Summary(module.Value(first.Key), first.Channels, first.Unit) : "";
        var row = StackRow(def.Glyph, Loc.T(def.Label), summary, def.Stage == VfxStage.Spawn ? SpawnColor : UpdateColor, selected, () => _document.Select(new(VfxPart.Module, emitter, index)),
            indent: true, enabled: module.Enabled, toggle: on => _document.Edit(a => a.Emitters[emitter].Modules[index].Enabled = on), remove: () => _document.RemoveModule(emitter, index));
        if (!def.Simulated) ToolTipService.SetToolTip(row, Loc.T("Exported, not played by the editor"));
        // Right-click: move within the stack.
        row.RightTapped += (_, e) =>
        {
            var menu = new MenuFlyout();
            var list = _document.Asset.Emitters[emitter].Modules;
            int prev = list.FindLastIndex(index - 1, x => x.Def.Stage == def.Stage), next = index + 1 < list.Count ? list.FindIndex(index + 1, x => x.Def.Stage == def.Stage) : -1;
            var up = new MenuFlyoutItem { Text = Loc.T("Move up"), Icon = new FontIcon { Glyph = "" }, IsEnabled = index > 0 && prev >= 0 };
            up.Click += (_, _) => { _document.MoveModule(emitter, index, prev); _document.Select(new(VfxPart.Module, emitter, prev)); };
            var down = new MenuFlyoutItem { Text = Loc.T("Move down"), Icon = new FontIcon { Glyph = "" }, IsEnabled = next >= 0 };
            down.Click += (_, _) => { _document.MoveModule(emitter, index, next); _document.Select(new(VfxPart.Module, emitter, next)); };
            var remove = new MenuFlyoutItem { Text = Loc.T("Delete"), Icon = new FontIcon { Glyph = "" } };
            remove.Click += (_, _) => _document.RemoveModule(emitter, index);
            menu.Items.Add(up); menu.Items.Add(down); menu.Items.Add(new MenuFlyoutSeparator()); menu.Items.Add(remove);
            menu.ShowAt(row, e.GetPosition(row));
            e.Handled = true;
        };
        return row;
    }

    // A row of the stack: a coloured edge, an icon, a title and what it is set to; optional enable box and remove button.
    private static Grid StackRow(string glyph, string title, string detail, Color color, bool selected, Action select, bool indent = false, bool bold = false,
        bool enabled = true, Action<bool>? toggle = null, Action? remove = null)
    {
        var grid = new Grid
        {
            ColumnSpacing = 6, Padding = new Thickness(indent ? 8 : 4, 4, 2, 4), MinHeight = 30,
            Background = new SolidColorBrush(selected ? ColorHelper.FromArgb(255, 44, 60, 86) : Colors.Transparent)
        };
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(3) });
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new());
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        grid.Children.Add(new Border { Background = new SolidColorBrush(color), CornerRadius = new CornerRadius(1.5), Opacity = enabled ? 1 : .35 });
        if (toggle is not null)
        {
            var box = new CheckBox { IsChecked = enabled, MinWidth = 0, Padding = new Thickness(0), Margin = new Thickness(0, -6, -6, -6) };
            box.Click += (_, _) => toggle(box.IsChecked == true);
            Grid.SetColumn(box, 1); grid.Children.Add(box);
        }
        var icon = new FontIcon { Glyph = glyph, FontSize = 13, Foreground = new SolidColorBrush(color), Opacity = enabled ? 1 : .45 };
        Grid.SetColumn(icon, 2); grid.Children.Add(icon);
        var text = new StackPanel { Opacity = enabled ? 1 : .5, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = title, FontSize = bold ? 14 : 12.5, FontWeight = bold ? VfxFields.SemiBold : Microsoft.UI.Text.FontWeights.Normal, TextTrimming = TextTrimming.CharacterEllipsis });
        if (detail.Length > 0) text.Children.Add(new TextBlock { Text = detail, FontSize = 11, Foreground = VfxFields.Brush("TextTertiaryBrush"), TextTrimming = TextTrimming.CharacterEllipsis });
        Grid.SetColumn(text, 3); grid.Children.Add(text);
        if (remove is not null)
        {
            var x = VfxFields.IconButton("", Loc.T("Delete"), remove, 10);
            x.Opacity = .6;
            Grid.SetColumn(x, 4); grid.Children.Add(x);
        }
        grid.Tapped += (_, e) =>
        {
            for (var d = e.OriginalSource as DependencyObject; d is not null && d != grid; d = VisualTreeHelper.GetParent(d)) if (d is CheckBox or Button) return;
            select();
        };
        grid.PointerEntered += (_, _) => { if (!selected) grid.Background = new SolidColorBrush(ColorHelper.FromArgb(255, 48, 50, 56)); };
        grid.PointerExited += (_, _) => { if (!selected) grid.Background = new SolidColorBrush(Colors.Transparent); };
        return grid;
    }
}
