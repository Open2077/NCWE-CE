// SPDX-License-Identifier: GPL-3.0-only
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NCWE.Studio.Session;

namespace NCWE.Studio;

// View ▸ Icon distance: how far the icons of the project's elements, and those of the game, show. The same
// two distances as the Camera popup, the settings, Ctrl+Shift+wheel and the MCP (SetProjectIcons, SetIconRange).
public sealed partial class MainWindow
{
    private async void OnIconRangeMenu(object sender, RoutedEventArgs e)
    {
        if (await ChosenIconDistance(sender, Loc.T("The game's icons"), _settings.IconRange) is { } metres) SetIconRange(metres);
        // The click checked its own item: the menu shows what is really in force.
        SyncIconDistanceMenu();
    }

    private async void OnProjectIconRangeMenu(object sender, RoutedEventArgs e)
    {
        if (await ChosenIconDistance(sender, Loc.T("Your project's elements"), _settings.ProjectIconRange) is { } metres) SetProjectIcons(null, metres);
        SyncIconDistanceMenu();
    }

    // The distance of the clicked entry, or the one typed for "Other distance…"; null when that is cancelled.
    private async Task<float?> ChosenIconDistance(object sender, string whose, float now)
    {
        if (Session is null || sender is not FrameworkElement { Tag: string tag }) return null;
        if (tag == "other") return await AskIconDistance(whose, now);
        return float.TryParse(tag, CultureInfo.InvariantCulture, out var metres) ? metres : null;
    }

    private void SyncIconDistanceMenu()
    {
        Mark(_settings.ProjectIconRange, ProjectIconRangeOther, ProjectIconRange3, ProjectIconRange5, ProjectIconRange10, ProjectIconRange25, ProjectIconRange50, ProjectIconRange75, ProjectIconRange150);
        Mark(_settings.IconRange, IconRangeOther, IconRange10, IconRange25, IconRange50, IconRange100, IconRange200);

        static void Mark(float metres, RadioMenuFlyoutItem other, params RadioMenuFlyoutItem[] presets)
        {
            bool preset = false;
            foreach (var item in presets)
            {
                item.IsChecked = float.TryParse(item.Tag as string, CultureInfo.InvariantCulture, out var d) && MathF.Abs(d - metres) < .5f;
                preset |= item.IsChecked;
            }
            other.IsChecked = !preset;
            other.Text = preset ? Loc.T("Other distance…") : Loc.F("Other distance… ({0:0} m)", metres);
        }
    }

    private async Task<float?> AskIconDistance(string whose, float now)
    {
        var box = new NumberBox
        {
            Header = whose, Minimum = StudioSession.MinimumIconRange, Maximum = StudioSession.MaximumIconRange,
            Value = Math.Round(now), SmallChange = 1, LargeChange = 10,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var hint = new TextBlock
        {
            Text = Loc.T("In metres from the camera. Icons farther than this are hidden; the selected ones always show."),
            Style = (Style)Application.Current.Resources["HintStyle"], TextWrapping = TextWrapping.Wrap
        };
        var panel = new StackPanel { Spacing = 10, Width = 380 };
        panel.Children.Add(box); panel.Children.Add(hint);
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot, Title = Loc.T("Icon distance"), Content = panel,
            PrimaryButtonText = Loc.T("Apply"), CloseButtonText = Loc.T("Cancel"), DefaultButton = ContentDialogButton.Primary
        };
        try { if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null; }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { return null; }
        return double.IsFinite(box.Value) ? (float)box.Value : null;
    }
}
