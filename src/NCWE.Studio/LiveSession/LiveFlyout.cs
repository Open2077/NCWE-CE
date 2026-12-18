// SPDX-License-Identifier: GPL-3.0-only
// The Live panel in a flyout under the title bar's Collaborate button.
// The pane's icon column has no Live page. Studio still routes every "show the session" to ShowTab("Live"): the
// Collaborate button during a session, Start or Join while one runs, a shared world already open, the Collaborate
// menu's session panel item. When the hidden drop-down selects Live, the flyout opens under the button with the Live
// panel's own content, and the pane goes back to the page it showed. Outside a session the button keeps Studio's menu.
// Studio fills the Live panel only while its tab is Live: while the flyout is open, a timer forces that refresh.
using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using NCWE.Core;
using NCWE.Render;

namespace NCWE.Studio;

internal static class LiveFlyout
{
	private const string Part = "live";
	private const double Width = 380;

	private static StudioBridge? _studio;
	private static ComboBox? _tabs;
	private static Button? _button;
	private static Flyout? _flyout;
	private static ScrollViewer? _scroll;
	private static readonly DispatcherTimer Refresh = new() { Interval = TimeSpan.FromMilliseconds(500) };
	// The page the pane showed before Live: the pane goes back to it.
	private static string _back = "Inspector";
	// A Live tab saved by a Studio build without this flyout comes back once at start: the pane goes back without opening the flyout.
	private static bool _skipRestore;
	private static bool _returning;

	public static bool IsOpen => _flyout?.IsOpen == true;

	public static void Attach(StudioBridge studio, ComboBox tabs)
	{
		_studio = studio;
		_tabs = tabs;
		_button = studio.Window.CollabButton;
		ScrollViewer panel = studio.Window.LivePanel;
		UIElement content = panel.Content as UIElement ?? throw new InvalidOperationException("LivePanel has no content");
		panel.Content = null;
		_scroll = new ScrollViewer
		{
			Content = content,
			Width = Width,
			VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
			HorizontalScrollMode = ScrollMode.Disabled,
			HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
		};
		var style = new Style(typeof(FlyoutPresenter));
		style.Setters.Add(new Setter(FrameworkElement.MaxWidthProperty, double.PositiveInfinity));
		style.Setters.Add(new Setter(FrameworkElement.MaxHeightProperty, double.PositiveInfinity));
		style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0)));
		style.Setters.Add(new Setter(Control.BackgroundProperty, Ground()));
		// The presenter's own scroll would fight the panel's: the inner ScrollViewer scrolls, bounded by the window.
		style.Setters.Add(new Setter(ScrollViewer.VerticalScrollModeProperty, ScrollMode.Disabled));
		style.Setters.Add(new Setter(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled));
		_flyout = new Flyout
		{
			Content = _scroll,
			Placement = FlyoutPlacementMode.BottomEdgeAlignedRight,
			FlyoutPresenterStyle = style,
			ShouldConstrainToRootBounds = true,
		};
		_flyout.Opening += (_, _) => Guard("open the live panel", Opening);
		_flyout.Closed += (_, _) => Refresh.Stop();
		Refresh.Tick += (_, _) => Guard("refresh the live panel", Update);
		_skipRestore = (studio.Window._settings is { } settings
			? settings.SidebarTab
			: null) == "Live";
		if (Tag() is { } tag && tag != "Live")
		{
			_back = tag;
		}
		// Added after Studio's OnSidebarTab: Studio has already shown the page when this runs.
		tabs.SelectionChanged += (_, _) => Guard("route the live tab", OnTab);
		StudioLog.Info(Part, $"live panel moved under the Collaborate button{(_skipRestore ? ", the saved live tab goes back to " + _back : "")}");
	}

	public static void Open() => Guard("open the live panel", () => _flyout!.ShowAt(_button!));

	private static string? Tag() => (_tabs?.SelectedItem as FrameworkElement)?.Tag as string;

	private static void OnTab()
	{
		string? tag = Tag();
		if (tag == null || _returning)
		{
			return;
		}
		if (tag != "Live")
		{
			_back = tag;
			return;
		}
		bool open = !_skipRestore;
		_skipRestore = false;
		// Changing the selection inside its own SelectionChanged is left to the next dispatcher turn.
		RenderMenu.Later(() => Guard("go back to the pane's page", () =>
		{
			_returning = true;
			try
			{
				_studio!.Window.ShowTab(_back);
			}
			finally
			{
				_returning = false;
			}
			if (open && !_flyout!.IsOpen)
			{
				_flyout.ShowAt(_button!);
			}
		}));
	}

	private static void Opening()
	{
		double height = _button?.XamlRoot?.Size.Height ?? 800;
		_scroll!.MaxHeight = Math.Max(240, height * 0.8);
		Update();
		Refresh.Start();
	}

	private static void Update() => _studio!.Window.UpdateLivePanel(true);

	private static Brush Ground() =>
		Application.Current.Resources.TryGetValue("FlyoutPresenterBackground", out object? b) && b is Brush brush
			? brush
			: new SolidColorBrush(Windows.UI.Color.FromArgb(255, 44, 44, 44));

	private static void Guard(string what, Action action)
	{
		try
		{
			action();
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, what + " failed", ex);
		}
	}
}
