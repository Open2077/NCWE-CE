// SPDX-License-Identifier: GPL-3.0-only
// Room for the render menu on one toolbar row, so the toolbar keeps
// its height.
// - Fly and Walk become one square icon button showing the current mode; its tooltip names the mode and what a click
//   does. A click switches, Tab still does. It takes less room than Studio's two labelled buttons.
// - Fly speed and field of view become one Camera drop-down whose label shows both values
//   ("21.9 m/s · 70°"). Its popup holds Studio's own speed slider (moved, so the wheel still drives it)
//   and a field of view slider with a typed field (Ctrl+wheel still drives it).
// - The streaming distance (Near, Medium, Far view) moves into the Performance popup: it is a setting
//   of the view's cost, as the render menu's brief groups them.
// Studio's own controls are moved, never rebuilt: their handlers, the wheel and the MCP keep working.
using System;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using NCWE.Core;
using NCWE.Studio.Session;
using NCWE.Render;

namespace NCWE.Studio;

internal static class ToolbarCompact
{
	// Step 1 of the toolbar's compaction (RenderMenu.SetCompact): the Camera label shows the speed only.
	public static bool ShortCamera { get; set; }

	private static Action? _showCamera;

	public static DropDownButton? Camera { get; private set; }

	// Studio's streaming distance box, now in the Performance popup.
	public static ComboBox? Distance { get; private set; }

	public static void Apply(StudioBridge studio, StackPanel toolbar, Panel streamingSlot, Func<string, Brush> brush)
	{
		NavigationToggle(studio, toolbar, brush);
		CameraButton(studio, toolbar, brush);
		Streaming(studio, toolbar, streamingSlot);
	}

	private static void NavigationToggle(StudioBridge studio, StackPanel toolbar, Func<string, Brush> brush)
	{
		ToggleButton fly = studio.Window.FlyModeButton;
		ToggleButton walk = studio.Window.WalkModeButton;
		// One square button: its icon is the current mode, its tooltip names it and what a click does. It takes less
		// room than Studio's two labelled buttons, or the earlier two-part toggle.
		var icon = new FontIcon { FontSize = 15 };
		var toggle = new Button { Content = icon, Width = 28, MinWidth = 0, Height = 28, Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
		if (Application.Current.Resources.TryGetValue("BarButtonStyle", out object style) && style is Style bar)
		{
			toggle.Style = bar;
			toggle.Width = 28;
			toggle.MinWidth = 0;
			toggle.Padding = new Thickness(0);
		}
		void Show()
		{
			bool flying = fly.IsChecked == true;
			icon.Glyph = flying ? "\uE709" : "\uE805";
			string now = flying ? L.T("Navigation: Fly (click for Walk)") : L.T("Navigation: Walk (click for Fly)");
			ToolTipService.SetToolTip(toggle, now + " · Tab");
			Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(toggle, now);
		}
		toggle.Click += (_, _) => RenderMenu.Safe("navigation", () => studio.Window.SetNavigation(fly.IsChecked == true ? NavigationMode.Walk : NavigationMode.Fly));
		fly.RegisterPropertyChangedCallback(ToggleButton.IsCheckedProperty, (_, _) => Show());
		toolbar.Children.Insert(toolbar.Children.IndexOf(fly), toggle);
		fly.Visibility = Visibility.Collapsed;
		walk.Visibility = Visibility.Collapsed;
		Show();
	}

	private static void Foreground(Border part, Brush brush)
	{
		foreach (UIElement child in ((StackPanel)part.Child).Children)
		{
			switch (child)
			{
				case TextBlock t:
					t.Foreground = brush;
					break;
				case FontIcon i:
					i.Foreground = brush;
					break;
			}
		}
	}

	private static readonly Brush OnAccent = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 255, 255, 255));

	private static void CameraButton(StudioBridge studio, StackPanel toolbar, Func<string, Brush> brush)
	{
		Slider speed = studio.Window.SpeedSlider;
		TextBlock speedLabel = studio.Window.SpeedLabel;
		Button fovButton = studio.Window.FieldOfViewButton;
		TextBlock fovLabel = studio.Window.FieldOfViewLabel;
		var speedPanel = (Panel)speed.Parent;
		int at = toolbar.Children.IndexOf(speedPanel);
		var label = new TextBlock { FontFamily = (FontFamily)Application.Current.Resources["MonoFont"], FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
		void Show() => label.Text = ShortCamera ? speedLabel.Text : $"{speedLabel.Text} · {fovLabel.Text}";
		_showCamera = Show;
		speedLabel.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => Show());
		fovLabel.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => Show());

		// SceneCamera.MinFieldOfView, MaxFieldOfView and DefaultFieldOfView: 10, 120, 45.
		var fov = new SliderField(10, 120, 1, null, new NumberField(10, 120, 1, 0, "°"));
		fov.Box!.Changed = v => RenderMenu.Safe("field of view", () => { studio.Window.SetFieldOfView((float)v); RenderMenu.RefreshResets(); });
		double Fov() => double.TryParse(fovLabel.Text.TrimEnd('°'), NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : 45;
		ResetButton fovReset = RenderMenu.Reset(() => "45°", () => Math.Abs(Fov() - 45) < 0.5, () => { studio.Window.SetFieldOfView(45f); fov.Set(45); RenderMenu.RefreshResets(); });
		// StudioSettings.FlySpeed's default, 25 m/s, on Studio's log scale (MainWindow.SpeedToSlider).
		double defaultSpeed = Math.Log(25.0 / 0.5) / Math.Log(1600.0) * 100.0;
		ResetButton speedReset = RenderMenu.Reset(() => "25 m/s", () => Math.Abs(speed.Value - defaultSpeed) < 0.5, () => { speed.Value = defaultSpeed; RenderMenu.RefreshResets(); });
		speed.ValueChanged += (_, _) => RenderMenu.RefreshResets();
		fovLabel.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => RenderMenu.RefreshResets());

		// How strongly the selection tints an object: saved with the menu's choices.
		var tint = new SliderField(0, 1, 0.05, null, new NumberField(0, 1, 0.05, 2, ""));
		tint.Box!.Changed = v => RenderMenu.SetSelectionTint((float)v);
		ResetButton tintReset = RenderMenu.Reset(() => $"{RenderMenu.SelectionTintDefault:0.00}", () => Math.Abs(D3DRenderer.SelectionTint - RenderMenu.SelectionTintDefault) < 0.005f,
			() => { RenderMenu.SetSelectionTint(RenderMenu.SelectionTintDefault); tint.Set(RenderMenu.SelectionTintDefault); });

		// Wireframe on solid: how far its edges draw, typed in metres.
		var wire = new SliderField(10, 1000, 10, null, new NumberField(10, 1000, 5, 0, "m"));
		wire.Box!.Changed = v => RenderMenu.SetWireRange((float)v);
		ResetButton wireReset = RenderMenu.Reset(() => $"{RenderMenu.WireRangeDefault:0} m", () => Math.Abs(D3DRenderer.WireRange - RenderMenu.WireRangeDefault) < 0.5f,
			() => { RenderMenu.SetWireRange(RenderMenu.WireRangeDefault); wire.Set(RenderMenu.WireRangeDefault); });

		// How far icons show: the project's own elements, and the game's (View > Icons turns each on or off). A log
		// slider, for the close distances a furnished interior needs.
		StudioSettings prefs = studio.Window._settings;
		SliderField IconDistance(Action<float> set)
		{
			var field = new SliderField(StudioSession.MinimumIconRange, StudioSession.MaximumIconRange, 1, null, new NumberField(StudioSession.MinimumIconRange, StudioSession.MaximumIconRange, 1, 0, "m"), log: true);
			field.Box!.Changed = v => RenderMenu.Safe("icon distance", () => { set((float)v); RenderMenu.RefreshResets(); });
			return field;
		}
		const float projectIconDefault = 75, gameIconDefault = 50;
		SliderField projectIcons = IconDistance(v => studio.Window.SetProjectIcons(null, v));
		SliderField gameIcons = IconDistance(studio.Window.SetIconRange);
		ResetButton projectIconsReset = RenderMenu.Reset(() => $"{projectIconDefault:0} m", () => Math.Abs(prefs.ProjectIconRange - projectIconDefault) < 0.5f, () => { studio.Window.SetProjectIcons(null, projectIconDefault); projectIcons.Set(projectIconDefault); RenderMenu.RefreshResets(); });
		ResetButton gameIconsReset = RenderMenu.Reset(() => $"{gameIconDefault:0} m", () => Math.Abs(prefs.IconRange - gameIconDefault) < 0.5f, () => { studio.Window.SetIconRange(gameIconDefault); gameIcons.Set(gameIconDefault); RenderMenu.RefreshResets(); });

		toolbar.Children.Remove(speedPanel);
		speedPanel.Margin = new Thickness(0);
		// Its own speed icon would repeat the row's icon.
		if (speedPanel.Children.Count > 0 && speedPanel.Children[0] is FontIcon own)
		{
			own.Visibility = Visibility.Collapsed;
		}
		toolbar.Children.Remove(fovButton);
		var body = new StackPanel
		{
			Spacing = 4,
			Children =
			{
				new TextBlock { Text = L.T("Camera"), FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
				RenderMenu.Line("\uEC4A", L.T("Fly speed"), speedPanel, speedReset),
				RenderMenu.Line("\uE722", L.T("Field of view"), fov.Panel, fovReset),
				RenderMenu.Note(L.T("The wheel over the view changes the speed, Ctrl+wheel the field of view, Ctrl+Shift+wheel how far your project's icons show.")),
				new TextBlock { Text = L.T("Display"), FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 0) },
				RenderMenu.Tip(RenderMenu.Line("\uE707", L.T("Your project's icons within"), projectIcons.Panel, projectIconsReset), L.T("Icons farther than this are hidden; the selected ones always show. Also Ctrl+Shift+wheel in the 3D view.")),
				RenderMenu.Tip(RenderMenu.Line("\uE707", L.T("The game's icons within"), gameIcons.Panel, gameIconsReset), L.T("The game's lights, effects, sounds and doors. View > Icons turns them on or off.")),
				RenderMenu.Tip(RenderMenu.Line("\uE8B3", L.T("Selection tint"), tint.Panel, tintReset), L.T("How strongly the selection colours the object. 0 keeps its true look.")),
				RenderMenu.Tip(RenderMenu.Line("\uE81E", L.T("Wireframe on solid within"), wire.Panel, wireReset), L.T("How far the view mode Wireframe on solid draws the edges. They fade out over the last 40 %.")),
			},
		};
		Flyout? flyout = null;
		// Studio's view bookmarks: HiddenFeatures.cs.
		body.Children.Add(RenderMenu.BookmarkSection(() => flyout));
		flyout = RenderMenu.Popup(body);
		body.Children.Add(RenderMenu.SettingsLink("viewport", flyout));
		flyout.Opening += (_, _) => RenderMenu.Safe("camera menu", () => { fov.Set(Fov()); projectIcons.Set(Math.Round(prefs.ProjectIconRange)); gameIcons.Set(Math.Round(prefs.IconRange)); tint.Set(RenderMenu.SelectionTint()); wire.Set(RenderMenu.WireRange()); RenderMenu.RefreshResets(); RenderMenu.RefreshBookmarks(); });
		var button = new DropDownButton
		{
			Flyout = flyout,
			Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { new FontIcon { Glyph = "\uE722", FontSize = 13 }, label } },
		};
		RenderMenu.StyleButton(button, L.T("Camera and display: fly speed, field of view, distance of the icons, selection tint, wireframe range"));
		Camera = button;
		toolbar.Children.Insert(at, button);
		Show();
	}

	public static void RefreshCamera() => _showCamera?.Invoke();

	private static void Streaming(StudioBridge studio, StackPanel toolbar, Panel slot)
	{
		ComboBox distance = studio.Window.DistanceBox;
		Distance = distance;
		distance.SelectionChanged += (_, _) => RenderMenu.RefreshResets();
		int at = toolbar.Children.IndexOf(distance);
		// The separator before it would stand alone: hidden with it.
		if (at > 0 && toolbar.Children[at - 1] is Rectangle separator)
		{
			separator.Visibility = Visibility.Collapsed;
		}
		toolbar.Children.Remove(distance);
		distance.Width = 150;
		distance.Height = double.NaN;
		distance.FontSize = 12;
		slot.Children.Add(distance);
	}
}
