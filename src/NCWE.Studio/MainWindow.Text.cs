// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NCWE.Core;

namespace NCWE.Studio;

public sealed partial class MainWindow
{
    private async void OnCreateText(object sender, RoutedEventArgs e)
    {
        if (Session is not { Index: not null } s) return;
        var text = new TextBox { Header = Loc.T("Text"), Text = "NIGHT CITY", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxLength = 512, MinHeight = 75 };
        var height = new NumberBox { Header = Loc.T("Letter height (m)"), Value = 1, Minimum = .01, Maximum = 100, SmallChange = .1 };
        var spacing = new NumberBox { Header = Loc.T("Letter spacing (× height)"), Value = .1, Minimum = 0, Maximum = 5, SmallChange = .05 };
        var lines = new NumberBox { Header = Loc.T("Line spacing (× height)"), Value = 1.4, Minimum = 1, Maximum = 10, SmallChange = .1 };
        var alignment = new ComboBox { Header = Loc.T("Alignment"), ItemsSource = new[] { Loc.T("Left"), Loc.T("Center"), Loc.T("Right") }, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var panel = new StackPanel { Spacing = 8, Width = 400 };
        panel.Children.Add(new TextBlock { Text = Loc.T("Konpeki letters from the game: A–Z, 0–9, - / _. Lowercase becomes uppercase. The letters form one group that you can move, rotate and save as a prefab."), TextWrapping = TextWrapping.Wrap });
        foreach (var control in new UIElement[] { text, height, spacing, lines, alignment, error }) panel.Children.Add(control);
        var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, Title = Loc.T("Create 3D text"), Content = panel, PrimaryButtonText = Loc.T("Create"), CloseButtonText = Loc.T("Cancel"), DefaultButton = ContentDialogButton.Primary };
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            try
            {
                var forward = Coordinates.ViewToGame(s.Camera.Forward);
                var origin = new PlacementTransform(Coordinates.ViewToGame(s.Camera.Eye + s.Camera.Forward * 6), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.Atan2(-forward.X, forward.Y)), Vector3.One);
                var result = await s.CreateTextAsync(new(text.Text) { Height = (float)height.Value, Spacing = (float)spacing.Value, LineSpacing = (float)lines.Value, Alignment = (LetterTextAlignment)alignment.SelectedIndex }, origin);
                if (result is null) { args.Cancel = true; error.Text = s.Error; }
            }
            finally { deferral.Complete(); }
        };
        await dialog.ShowAsync();
    }
}
