// SPDX-License-Identifier: GPL-3.0-only
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NCWE.Core;
using NCWE.Formats.Puppets;
using NCWE.Studio.Session;

namespace NCWE.Studio;

public sealed partial class MainWindow
{
    private CheckBox? _puppetEnabledBox, _puppetLoopBox, _puppetBonesBox, _puppetXrayBox;
    private ComboBox? _puppetBodyBox, _puppetAnimationBox;
    private NumberBox? _puppetSpeedBox;
    private Slider? _puppetSeekBar, _puppetOpacityBar;
    private Button? _puppetPlayButton;
    private TextBlock? _puppetStatusText, _puppetTimeText, _puppetSourceText;
    private bool _updatingPuppetPanel;
    private (StudioSession?, long) _puppetPanelVersion;
    private sealed record PuppetChoice(string Id, string Label) { public override string ToString() => Label; }

    private void UpdatePuppetPanel(StudioSession s)
    {
        bool visible = s.Selected?.ElementProperties?.Interaction is { } nif && NifCatalog.Get(nif.Type).Workspot;
        PuppetSection.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible) return;
        if (_puppetEnabledBox is null) CreatePuppetPanel();
        _updatingPuppetPanel = true;
        try
        {
            _puppetEnabledBox!.IsChecked = s.PuppetEnabled;
            _puppetBodyBox!.SelectedIndex = (int)s.PuppetBody;
            _puppetLoopBox!.IsChecked = s.PuppetPlayback.Loop;
            _puppetBonesBox!.IsChecked = s.PuppetSkeletonVisible;
            _puppetXrayBox!.IsChecked = s.PuppetXray;
            _puppetOpacityBar!.Value = s.PuppetOpacity;
            _puppetSpeedBox!.Value = s.PuppetPlayback.Speed;
            if (_puppetPanelVersion != (s, s.PuppetVersion))
            {
                _puppetPanelVersion = (s, s.PuppetVersion);
                var choices = s.PuppetOptions.Select(o => new PuppetChoice(o.Id, Loc.T(o.Phase) + " · " + AnimationLabel(o.Animation))).ToArray();
                _puppetAnimationBox!.ItemsSource = choices;
                _puppetAnimationBox.SelectedItem = choices.FirstOrDefault(c => c.Id == s.PuppetOption?.Id);
                _puppetSourceText!.Text = s.PuppetOption is { } source ? source.Animation : "";
                ToolTipService.SetToolTip(_puppetSourceText, s.PuppetOption is { } selected ? selected.Bank + (selected.Workspot.Length > 0 ? "\n" + selected.Workspot : "") : null);
            }
            _puppetStatusText!.Text = s.PuppetStatus;
            ToolTipService.SetToolTip(_puppetStatusText, s.PuppetDiagnostics.Length > 0 ? string.Join("\n", s.PuppetDiagnostics) : null);
            _puppetPlayButton!.Content = s.PuppetPlayback.Playing ? Loc.T("Pause") : Loc.T("Play");
            _puppetPlayButton.IsEnabled = s.PuppetReady;
            _puppetSeekBar!.IsEnabled = s.PuppetReady;
            _puppetSeekBar.Maximum = Math.Max(.001, s.PuppetDuration);
            _puppetSeekBar.Value = s.PuppetPlayback.Time;
            _puppetTimeText!.Text = $"{s.PuppetPlayback.Time:0.00} / {s.PuppetDuration:0.00} s";
        }
        finally { _updatingPuppetPanel = false; }
    }

    private void CreatePuppetPanel()
    {
        var panel = PuppetSettingsPanel;
        panel.Children.Add(PopHint("Preview the body to check its contact with the furniture. Play or pause the motion, then adjust the marker with Move and Rotate."));
        void Change(Action<StudioSession> action) { if (!_updatingPuppetPanel && Session is { } s) action(s); }
        CheckBox Check(string text, Action<StudioSession, bool> change)
        {
            var control = new CheckBox { Content = Loc.T(text) };
            control.Click += (_, _) => Change(s => change(s, control.IsChecked == true)); panel.Children.Add(control); return control;
        }
        Button Button(string text, Action<StudioSession> action)
        {
            var control = new Button { Content = Loc.T(text) }; control.Click += (_, _) => Change(action); return control;
        }
        _puppetEnabledBox = Check("Show animated character", (s, value) => s.PuppetEnabled = value);
        _puppetBodyBox = new ComboBox { Header = Loc.T("Character"), ItemsSource = new[] { Loc.T("Male"), Loc.T("Female") }, HorizontalAlignment = HorizontalAlignment.Stretch };
        _puppetBodyBox.SelectionChanged += (_, _) => { if (_puppetBodyBox.SelectedIndex >= 0) Change(s => s.PuppetBody = (PuppetBody)_puppetBodyBox.SelectedIndex); };
        panel.Children.Add(_puppetBodyBox);
        _puppetAnimationBox = new ComboBox { Header = Loc.T("Animation"), HorizontalAlignment = HorizontalAlignment.Stretch };
        _puppetAnimationBox.SelectionChanged += (_, _) => { if (_puppetAnimationBox.SelectedItem is PuppetChoice choice) Change(s => s.ChoosePuppetAnimation(choice.Id)); };
        panel.Children.Add(_puppetAnimationBox);
        var transport = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        _puppetPlayButton = Button("Pause", s =>
        {
            if (!s.PuppetPlayback.Playing && s.PuppetPlayback.Time >= s.PuppetDuration) s.SeekPuppet(0);
            s.PuppetPlayback.Playing = !s.PuppetPlayback.Playing;
        });
        transport.Children.Add(_puppetPlayButton);
        transport.Children.Add(Button("Restart", s => s.PuppetPlayback.Seek(0, s.PuppetDuration)));
        panel.Children.Add(transport);
        var stepping = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        stepping.Children.Add(Button("−1 frame", s => s.SeekPuppet(s.PuppetPlayback.Time - 1.0 / 30)));
        stepping.Children.Add(Button("+1 frame", s => s.SeekPuppet(s.PuppetPlayback.Time + 1.0 / 30)));
        panel.Children.Add(stepping);
        _puppetSeekBar = new Slider { Minimum = 0, Maximum = 1, StepFrequency = .001 };
        _puppetSeekBar.ValueChanged += (_, e) => Change(s => s.SeekPuppet(e.NewValue)); panel.Children.Add(_puppetSeekBar);
        _puppetTimeText = new TextBlock { FontSize = 12 }; panel.Children.Add(_puppetTimeText);
        panel.Children.Add(Button("Frame character", s => s.FramePuppet()));
        _puppetStatusText = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap }; panel.Children.Add(_puppetStatusText);
        var basicPanel = panel;
        panel = new StackPanel { Spacing = 8 };
        _puppetLoopBox = Check("Loop animation", (s, value) => s.PuppetPlayback.Loop = value);
        _puppetSpeedBox = new NumberBox { Header = Loc.T("Playback speed"), Minimum = .05, Maximum = 4, SmallChange = .25, LargeChange = 1, Value = 1, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        _puppetSpeedBox.ValueChanged += (_, e) => { if (double.IsFinite(e.NewValue)) Change(s => s.PuppetPlayback.Speed = Math.Clamp(e.NewValue, .05, 4)); };
        panel.Children.Add(_puppetSpeedBox);
        _puppetBonesBox = Check("Show skeleton", (s, value) => s.PuppetSkeletonVisible = value);
        _puppetXrayBox = Check("See through scenery", (s, value) => s.PuppetXray = value);
        _puppetOpacityBar = new Slider { Header = Loc.T("Character opacity"), Minimum = 0, Maximum = 1, StepFrequency = .05 };
        _puppetOpacityBar.ValueChanged += (_, e) => Change(s => s.PuppetOpacity = (float)e.NewValue); panel.Children.Add(_puppetOpacityBar);
        _puppetSourceText = new TextBlock { FontSize = 11, Opacity = .65, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true }; panel.Children.Add(_puppetSourceText);
        panel.Children.Add(new TextBlock { Text = Loc.T("Preview the selected motion to align the workspot. Game dialogue, effects and prop attachments are not simulated."), FontSize = 11, Opacity = .7, TextWrapping = TextWrapping.Wrap });
        basicPanel.Children.Add(ActivityDetails("Advanced preview controls", panel));
    }

    private static string AnimationLabel(string name)
    {
        var parts = name.Split("__", StringSplitOptions.RemoveEmptyEntries);
        string text = string.Join(" · ", parts.TakeLast(4)).Replace('_', ' ');
        return text.Length <= 90 ? text : text[..87] + "…";
    }
}
