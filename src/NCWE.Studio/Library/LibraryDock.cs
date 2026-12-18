// SPDX-License-Identifier: GPL-3.0-only
// The Library docked at the bottom, on the left or on the right of the 3D view, the
// The Library stays Studio's own LibraryWindow (NCWE.Studio.dll is not rebuilt). Docked, that window is hidden,
// never closed, and its content (the Grid "Root") lives in a zone of MainWindow's workspace grid; floating, Root goes
// back into its window. Both hosts stay alive, so the three preview SwapChainPanels, the catalog and the thumbnails
// survive each switch: rebuilding the Library instead costs about 1 s to its first card and 10 s to its first preview.
// The workspace grid gets stable cells once: rows (3D view, handle, bottom zone) and columns (left zone, handle,
// 3D view, handle, right zone); the unused ones are 0 wide. Changing side moves the zone to another cell, so nothing
// leaves the tree. The 3D view changes size once per gesture: the handle draws a ghost line while dragged and the
// zone takes its size on release, so the swap chain resizes once instead of on every mouse move.
// Every way into the Library goes through MainWindow.OpenLibrary, which calls Opening(main)
// first: docked, it shows the zone and answers true. The floating window's close button hides it (WM_CLOSE caught
// by a window subclass), except while Studio itself closes.
// The choice is saved in studio-library-dock.json in Studio's state folder (StudioState: %LOCALAPPDATA%\NCWE, or the
// copy's --state-dir).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.System;
using NCWE.Core;
using NCWE.Formats;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

public static partial class RenderMenu
{
	private static void AttachLibraryDock() => LibraryDock.Attach(_studio!, _window!);

	internal static Brush DockPopupGround() => PopupGround();

	// The Output log's body in the dock's tab, and back to its flyout (LogConsole.cs).
	internal static bool ConsoleDockIn(Border host)
	{
		_console?.DockIn(host);
		return _console != null;
	}

	internal static void ConsoleUndock(Border host) => _console?.Undock(host);
}

public static class LibraryDock
{
	private const string Part = "library";

	private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

	// D's heights at the bottom (Short, Medium, Tall), the 3D view's floor, a side's width range.
	private static readonly double[] Stops = { 180, 296, 400 };

	private const double ViewFloor = 200, SideMin = 320, SideMax = 720, Snap = 20, Handle = 5, TabBar = 34;

	// Under this width the Library's navigation and details columns fold away; a toggle brings each back.
	private const double Narrow = 900;

	// Under this width (a 320 to 380 px side) the side buttons and the Browse and Details labels give way.
	private const double Tight = 380;

	// The room a tab keeps on its right for its close cross, shown or not, so the tab never changes width on hover.
	private const double CrossRoom = 18;

	private sealed class DockState
	{
		public string Mode { get; set; } = "dock";

		public string Side { get; set; } = "bottom";

		public double Height { get; set; } = 296;

		public double Width { get; set; } = 400;

		public bool Folded { get; set; }

		public bool Browse { get; set; }

		public bool Details { get; set; }

		// Studio's Outliner: in the sidebar (Studio's place) or a tab of the dock zone, shown or hidden.
		public bool OutlinerInDock { get; set; }

		public bool OutlinerShown { get; set; } = true;

		// The Output log: a tab of the dock zone or the flyout above the status bar, shown or hidden.
		public bool LogInDock { get; set; } = true;

		public bool LogShown { get; set; } = true;
	}

	private static string StatePath => StudioState.Setting("studio-library-dock.json");

	private static DockState _s = new();

	private static StudioBridge? _studio;

	private static Window? _main;

	private static Grid? _work;

	private static FrameworkElement? _viewportArea;

	// The 3D view's column, read at use: the material sheet's own column (MaterialColumn.cs) renumbers this grid too.
	private static int _vCol => _viewportArea != null ? Grid.GetColumn(_viewportArea) : -1;

	// The dock: a tab bar over the host of the Library's Root.
	private static readonly Grid Zone = new();

	private static readonly Border Host = new();

	// The Output log tab's host: the console's body moves here while that tab shows (D: the log is a tab of the zone).
	private static readonly Border LogHost = new() { Padding = new Thickness(12, 8, 12, 8), Visibility = Visibility.Collapsed };

	private static string _tab = "library";

	private static Button? _libTab, _logTab;

	// Each tab of the zone in its box: the tab button and its close cross, by tab id.
	private static readonly Dictionary<string, Grid> TabBoxes = new();

	// Tabs other parts of Studio added, closed by their cross until their ShowTab.
	private static readonly HashSet<string> ClosedExtra = new();

	// What each tab's cross does, by tab id.
	private static readonly Dictionary<string, Action> TabClose = new();

	// Studio's main window, for parts that act without the Library (LibraryPrefabs.SelectionMenu).
	internal static StudioBridge? Studio => _studio;

	private static FlyoutBase? _consoleFlyout;

	// Studio's Outliner (Sidebar row 0), its sizer (row 1) and the Inspector grid (row 2); its tab host in the zone.
	private static Grid? _sidebar;

	private static FrameworkElement? _outliner, _outlinerSizer, _inspector;

	private static readonly Border OutlinerHost = new();

	private static ToggleMenuFlyoutItem? _menuOutliner, _menuLog, _menuTabLibrary, _menuTabOutliner, _menuTabLog;

	private static MenuFlyoutSubItem? _menuSide, _menuTabs;

	private static MenuBarItem? _windowMenu;

	// The tabs other parts of Studio add to the zone (AddTab): their button and their host, by id.
	private static readonly Dictionary<string, (Button Tab, Border Host)> Extra = new();

	private static readonly StackPanel TabsPanel = new() { Orientation = Orientation.Horizontal };

	// The Library's source tabs (Assets, Sounds, Effects, My prefabs) while docked: in the tab bar, after the dock's tabs.
	private static readonly StackPanel SourceSlot = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

	// Narrow (a side, or a narrow window), the source tabs and the Browse and Details toggles take a second row: one row
	// of the tab bar cannot hold them at 320 to 480 px.
	private static readonly Grid SecondRow = new() { Visibility = Visibility.Collapsed, ColumnSpacing = 4, Padding = new Thickness(0, 0, 4, 0) };

	private static readonly StackPanel BarLeft = new() { Orientation = Orientation.Horizontal };

	private static TextBlock? _floatLabel;

	private static bool _twoRows;

	private static SizerGrid? _sizer;

	private static readonly Rectangle Ghost = new() { IsHitTestVisible = false, Visibility = Visibility.Collapsed };

	private static double _drag;

	private static bool _open;

	// The Library window this dock serves, its Root, title row, title bar region and HWND.
	private static LibraryWindow? _lib;

	private static Grid? _root;

	private static UIElement? _dragRegion;

	private static nint _libHwnd;

	private static Grid? _body;

	private static double _navWidth = 232, _detailsWidth = 360;

	private static ToggleButton? _sideBottom, _sideLeft, _sideRight, _browseToggle, _detailsToggle;

	private static readonly ToggleButton[] StopButtons = new ToggleButton[3];

	private static Button? _fold;

	private static FontIcon? _foldIcon;

	private static StackPanel? _stopsPanel, _narrowPanel;

	private static MenuFlyout? _more;

	private static Button? _moreButton;

	internal static void Attach(StudioBridge studio, Window main)
	{
		try
		{
			_studio = studio;
			_main = main;
			Load();
			_viewportArea = studio.Window.ViewportArea;
			_work = _viewportArea.Parent as Grid ?? throw new InvalidOperationException("ViewportArea has no grid parent");
			PrepareGrid();
			// Studio's status bar has no background: what is drawn under it shows through. With the Library docked, the
			// next row of its cards (picture, name, category) showed over the status texts at 1664x991, and clipping the
			// zone or the work grid did not stop it. The bar takes the shell's background, the colour it already showed.
			if (studio.Window.FpsText.Parent is Panel { Background: null } statusBar)
			{
				statusBar.Background = Brush("ShellBackgroundBrush");
			}
			BuildZone();
			RouteConsoleButton();
			AttachOutliner();
			AttachWindowMenu();
			Place();
			StudioLog.Info(Part, $"library dock attached: {_s.Mode}, side {_s.Side}, height {_s.Height:0}, width {_s.Width:0}");
			// NCWE_DOCK_STEPS="open,left,prefabs,select:2,float": a check of the dock's states by capture, one step
			// every 5 s once the game is open. Each step logs "dock check: <step>"; the saved layout is restored after.
			if (Environment.GetEnvironmentVariable("NCWE_DOCK_STEPS") is { Length: > 0 } steps)
			{
				WaitForGame(steps.Split(','));
			}
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "library dock not attached: the Library stays a window", ex);
		}
	}

	// ---- The way in: MainWindow.OpenLibrary calls this first ------------------------------------

	// True when the Library is docked: the zone is shown and focused, and OpenLibrary returns its _library as is.
	public static bool Opening(MainWindow mainWindow)
	{
		try
		{
			if (_work == null)
			{
				return false;
			}
			if (_s.Mode != "dock")
			{
				// Floating: Studio opens or activates its window; this hooks it once it exists.
				RenderMenu.Later(() => Guard("hook floating", () => Hook(Library())));
				return false;
			}
			if (!Ensure())
			{
				return false;
			}
			Show(focus: true);
			return true;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "docked library not opened: Studio opens its window", ex);
			return false;
		}
	}

	private static LibraryWindow? Library() => _studio?.Window._library;

	// The LibraryWindow, created hidden when Studio has none yet, hooked once. False without a game index.
	private static bool Ensure()
	{
		LibraryWindow? lib = Library();
		if (lib == null)
		{
			GameArchiveIndex? index = _studio!.Window.Session is { } session ? session.Index : null;
			if (index == null)
			{
				return false;
			}
			lib = new LibraryWindow(_studio.Window, index);
			_studio.Window._library = lib;
			StudioLog.Info(Part, "library window created hidden for the dock");
		}
		Hook(lib);
		return true;
	}

	private static void Hook(LibraryWindow? lib)
	{
		if (lib == null || lib == _lib)
		{
			return;
		}
		_lib = lib;
		_root = lib.Content as Grid ?? throw new InvalidOperationException("the Library's content is not a grid");
		_dragRegion = lib.DragRegion;
		_body = _root.Children.OfType<Grid>().FirstOrDefault(g => Grid.GetRow(g) == 1 && g.ColumnDefinitions.Count == 3);
		if (_body != null)
		{
			_navWidth = _body.ColumnDefinitions[0].Width.Value;
			_detailsWidth = _body.ColumnDefinitions[2].Width.Value;
		}
		_band = -1; // a new Library window: its columns take the layout at the next resize whatever the key

		_libHwnd = WinRT.Interop.WindowNative.GetWindowHandle(lib);
		SetWindowSubclass(_libHwnd, Subclass, 1, 0);
		lib.Closed += (_, _) => Guard("library closed", Forget);
		AddTitleButtons();
		LibraryPrefabs.Attach(_studio!, lib, _root, _body);
		StudioLog.Info(Part, $"library window hooked: body columns {_navWidth:0} | * | {_detailsWidth:0}");
	}

	// The Library window really closed (Studio closing, or MCP library-close): its previews are gone, so the dock
	// lets go of its Root and the next OpenLibrary builds a new one.
	private static void Forget()
	{
		if (Host.Child == _root)
		{
			Host.Child = null;
		}
		_lib = null;
		_root = null;
		_body = null;
		_open = false;
		Place();
	}

	// ---- Moving Root between the two hosts -----------------------------------------------------------------------

	private static void ToDock()
	{
		if (_lib == null || _root == null || Host.Child == _root)
		{
			return;
		}
		_lib.SetTitleBar(null);
		_lib.Content = new Grid();
		ShowWindow(_libHwnd, SwHide);
		TitleRow(false);
		MoveTabs(docked: true);
		Host.Child = _root;
	}

	private static void ToWindow()
	{
		if (_lib == null || _root == null || _lib.Content == _root)
		{
			return;
		}
		Host.Child = null;
		ApplyNarrow(double.PositiveInfinity);
		MoveTabs(docked: false);
		TitleRow(true);
		_lib.Content = _root;
		if (_dragRegion != null)
		{
			_lib.SetTitleBar(_dragRegion);
		}
		ShowWindow(_libHwnd, SwShow);
		_lib.Activate();
	}

	internal static Panel TabSlot => SourceSlot;

	private static void MoveTabs(bool docked)
	{
		// Removed from both hosts by name: Parent reads null in a window that was never shown.
		FrameworkElement tabs = LibraryPrefabs.Tabs;
		SourceSlot.Children.Remove(tabs);
		LibraryPrefabs.TitlePanel?.Children.Remove(tabs);
		if (docked)
		{
			SourceSlot.Children.Add(tabs);
		}
		else if (LibraryPrefabs.TitlePanel is { } title)
		{
			title.Children.Insert(Math.Min(2, title.Children.Count), tabs);
		}
	}

	// Docked, the Library's own title row (its name and the window's caption room) goes: the dock's tab bar says it.
	private static void TitleRow(bool shown)
	{
		if (_root != null && _root.RowDefinitions.Count > 0)
		{
			_root.RowDefinitions[0].Height = new GridLength(shown ? 34 : 0);
		}
	}

	// ---- What the user does ----------------------------------------------------------------------------------------

	private static void Show(bool focus)
	{
		ToDock();
		_open = true;
		_tab = "library";
		Place();
		if (focus && _lib?.SearchBox is Control search)
		{
			RenderMenu.Later(() => Guard("focus search", () => search.Focus(FocusState.Keyboard)));
		}
	}

	// The status bar's Output log button, while the Library is docked: the zone opens on its Output log tab.
	private static void ShowLog()
	{
		if (_s.Mode == "dock" && Library() is { } lib)
		{
			Hook(lib);
			ToDock();
		}
		_open = true;
		_tab = "log";
		Place();
		if (!RenderMenu.ConsoleDockIn(LogHost))
		{
			StudioLog.Warn(Part, "the Output log tab is empty: the console is not attached");
		}
	}

	private static void SelectTab(string tab)
	{
		if (tab == "log")
		{
			ShowLog();
		}
		else if (Extra.ContainsKey(tab))
		{
			ShowTab(tab);
		}
		else if (Ensure())
		{
			Show(focus: true);
		}
	}

	private static void RouteConsoleButton()
	{
		if (RenderMenu.ConsoleButton is not { } console)
		{
			return;
		}
		_consoleFlyout = console.Flyout;
		console.Click += (_, _) => Guard("output log button", () =>
		{
			if (!_s.LogInDock)
			{
				return;
			}
			if (_open && _tab == "log")
			{
				Hide();
			}
			else
			{
				ShowLog();
			}
		});
	}

	private static void Hide()
	{
		_open = false;
		Place();
		(_studio?.Window.ViewportFocus as Control)?.Focus(FocusState.Programmatic);
	}

	private static void DockAt(string side)
	{
		_s.Side = side;
		_s.Mode = "dock";
		Save();
		if (!Ensure())
		{
			StudioLog.Info(Part, "dock side set to " + side + "; the Library opens there once the game is open");
			Place();
			return;
		}
		Show(focus: false);
		StudioLog.Info(Part, "library docked " + side);
	}

	private static void Float()
	{
		_s.Mode = "float";
		Save();
		if (_tab == "library")
		{
			_open = false;
		}
		Place();
		if (Ensure())
		{
			ToWindow();
		}
		StudioLog.Info(Part, "library floating in its window");
	}

	private static void SetFolded(bool folded)
	{
		_s.Folded = folded;
		Save();
		Place();
	}

	private static void SetStop(int i)
	{
		_s.Height = Stops[i];
		_s.Folded = false;
		Save();
		Place();
	}

	private static void StepStop(int step)
	{
		int at = Array.FindIndex(Stops, h => h >= _s.Height - 1);
		at = at < 0 ? Stops.Length - 1 : at;
		if (_s.Folded)
		{
			if (step > 0)
			{
				SetFolded(false);
			}
			return;
		}
		if (at + step < 0)
		{
			SetFolded(true);
			return;
		}
		SetStop(Math.Clamp(at + step, 0, Stops.Length - 1));
	}

	private static void Reset()
	{
		_s = new DockState();
		Save();
		ApplyOutliner();
		if (Ensure())
		{
			Show(focus: false);
		}
		else
		{
			Place();
		}
		StudioLog.Info(Part, "library layout reset: docked at the bottom, Medium");
	}

	// ---- Layout of the workspace grid ----------------------------------------------------------------------------

	// Rows (3D view, handle, bottom zone) and columns (left zone, handle, 3D view, handle, right zone), made once.
	private static void PrepareGrid()
	{
		Grid g = _work!;
		int v = Grid.GetColumn(_viewportArea);
		foreach (FrameworkElement c in g.Children.OfType<FrameworkElement>())
		{
			int col = Grid.GetColumn(c);
			Grid.SetColumn(c, c == _viewportArea ? v + 2 : col > v ? col + 4 : col);
			if (c != _viewportArea)
			{
				Grid.SetRowSpan(c, Math.Max(3, Grid.GetRowSpan(c)));
			}
		}
		g.ColumnDefinitions.Insert(v, new ColumnDefinition { Width = new GridLength(0) });
		g.ColumnDefinitions.Insert(v + 1, new ColumnDefinition { Width = new GridLength(0) });
		g.ColumnDefinitions.Insert(v + 3, new ColumnDefinition { Width = new GridLength(0) });
		g.ColumnDefinitions.Insert(v + 4, new ColumnDefinition { Width = new GridLength(0) });
		if (g.RowDefinitions.Count == 0)
		{
			g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
		}
		g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(0) });
		g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(0) });
		_sizer = new SizerGrid();
		_sizer.Background = Brush("ShellBackgroundBrush");
		_sizer.Dragged += d => Guard("handle drag", () => Dragged(d));
		_sizer.DragCompleted += () => Guard("handle release", Released);
		_sizer.DoubleTapped += (_, e) => Guard("handle double-click", () => { NextSize(); e.Handled = true; });
		ToolTipService.SetToolTip(_sizer, L.T("Drag to resize the Library · double-click: next size"));
		Ghost.Fill = Brush("AccentBrush");
		g.Children.Add(_sizer);
		g.Children.Add(Zone);
		g.Children.Add(Ghost);
	}

	// Puts the zone, its handle and the ghost in the cells of the current side, at the saved size.
	private static void Place()
	{
		if (_work == null)
		{
			return;
		}
		// The zone holds Output log and the added tabs in both modes; its Library tab only while the Library is docked.
		if (!TabAvailable(_tab))
		{
			_tab = new[] { "library", "outliner", "log" }.Concat(Extra.Keys).FirstOrDefault(TabAvailable) ?? "library";
		}
		bool shown = _open && TabAvailable(_tab) && (_tab != "library" || Host.Child != null);
		string side = shown ? _s.Side : "none";
		Grid g = _work;
		double size = Clamped(side);
		g.RowDefinitions[1].Height = new GridLength(side == "bottom" && !_s.Folded ? Handle : 0);
		g.RowDefinitions[2].Height = new GridLength(side == "bottom" ? (_s.Folded ? TabBar : size) : 0);
		g.ColumnDefinitions[_vCol - 2].Width = new GridLength(side == "left" ? size : 0);
		g.ColumnDefinitions[_vCol - 1].Width = new GridLength(side == "left" ? Handle : 0);
		g.ColumnDefinitions[_vCol + 1].Width = new GridLength(side == "right" ? Handle : 0);
		g.ColumnDefinitions[_vCol + 2].Width = new GridLength(side == "right" ? size : 0);
		Zone.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
		Grid.SetRow(Zone, side == "bottom" ? 2 : 0);
		Grid.SetRowSpan(Zone, side == "bottom" ? 1 : 3);
		Grid.SetColumn(Zone, side switch { "left" => _vCol - 2, "right" => _vCol + 2, _ => _vCol });
		_sizer!.Visibility = shown && !(side == "bottom" && _s.Folded) ? Visibility.Visible : Visibility.Collapsed;
		_sizer.Vertical = side == "bottom";
		Grid.SetRow(_sizer, side == "bottom" ? 1 : 0);
		Grid.SetRowSpan(_sizer, side == "bottom" ? 1 : 3);
		Grid.SetColumn(_sizer, side switch { "left" => _vCol - 1, "right" => _vCol + 1, _ => _vCol });
		bool folded = _s.Folded && side == "bottom";
		Host.Visibility = !folded && _tab == "library" ? Visibility.Visible : Visibility.Collapsed;
		LogHost.Visibility = !folded && _tab == "log" ? Visibility.Visible : Visibility.Collapsed;
		foreach ((string id, (Button _, Border host)) in Extra)
		{
			host.Visibility = !folded && _tab == id ? Visibility.Visible : Visibility.Collapsed;
		}
		if (!shown || _tab != "log")
		{
			RenderMenu.ConsoleUndock(LogHost);
		}
		if (RenderMenu.ConsoleButton is { } console)
		{
			console.Flyout = _s.LogInDock ? null : _consoleFlyout;
			console.Visibility = _s.LogShown ? Visibility.Visible : Visibility.Collapsed;
		}
		ApplyNarrow(side == "bottom" ? (_work.ActualWidth > 0 ? _viewportArea!.ActualWidth : double.PositiveInfinity) : size);
		UpdateBar();
	}

	// The saved size of a side, kept so the 3D view keeps its floor.
	private static double Clamped(string side)
	{
		if (side == "bottom")
		{
			double room = _work!.ActualHeight > 0 ? _work.ActualHeight - ViewFloor - Handle : double.PositiveInfinity;
			return Math.Max(TabBar + 80, Math.Min(_s.Height, room));
		}
		double width = _work!.ActualWidth > 0 ? _work.ActualWidth : double.PositiveInfinity;
		double sidebar = _work.ColumnDefinitions.Where((c, i) => i > _vCol + 2).Sum(c => c.ActualWidth);
		return Math.Clamp(_s.Width, SideMin, Math.Max(SideMin, Math.Min(SideMax, width - sidebar - ViewFloor - Handle)));
	}

	// The handle draws a ghost line while dragged; the zone takes the size on release, snapped to D's heights.
	private static void Dragged(double delta)
	{
		_drag += delta;
		string side = _s.Side;
		Ghost.Visibility = Visibility.Visible;
		Grid.SetColumn(Ghost, _vCol);
		Grid.SetRow(Ghost, 0);
		if (side == "bottom")
		{
			Ghost.Height = 2;
			Ghost.Width = double.NaN;
			Ghost.VerticalAlignment = VerticalAlignment.Top;
			Ghost.HorizontalAlignment = HorizontalAlignment.Stretch;
			double y = Math.Clamp(_viewportArea!.ActualHeight + _drag, ViewFloor, _viewportArea.ActualHeight + Clamped("bottom") - TabBar - 80);
			Ghost.Margin = new Thickness(0, y - 1, 0, 0);
		}
		else
		{
			Ghost.Width = 2;
			Ghost.Height = double.NaN;
			Ghost.VerticalAlignment = VerticalAlignment.Stretch;
			Ghost.HorizontalAlignment = HorizontalAlignment.Left;
			double x = side == "left" ? _drag : _viewportArea!.ActualWidth + _drag;
			Ghost.Margin = new Thickness(Math.Clamp(x, 0, _viewportArea!.ActualWidth) - 1, 0, 0, 0);
		}
	}

	private static void Released()
	{
		Ghost.Visibility = Visibility.Collapsed;
		double delta = _drag;
		_drag = 0;
		if (Math.Abs(delta) < 1)
		{
			return;
		}
		if (_s.Side == "bottom")
		{
			double h = Clamped("bottom") - delta;
			double near = Stops.OrderBy(s => Math.Abs(s - h)).First();
			_s.Height = Math.Abs(near - h) <= Snap ? near : Math.Round(h);
		}
		else
		{
			_s.Width = Math.Round(Clamped(_s.Side) + (_s.Side == "left" ? delta : -delta));
		}
		Save();
		Place();
		StudioLog.Info(Part, _s.Side == "bottom" ? $"library height {_s.Height:0}" : $"library width {_s.Width:0}");
	}

	private static void NextSize()
	{
		if (_s.Side == "bottom")
		{
			int at = Array.FindIndex(Stops, h => h > _s.Height + 1);
			SetStop(at < 0 ? 0 : at);
		}
		else
		{
			_s.Width = _s.Width < 440 ? 480 : 360;
			Save();
			Place();
		}
	}

	// Narrow (a side, or a narrow window): the Library's navigation and details columns fold to 0, each brought
	// back by its toggle in the tab bar. Floating, both always show.
	internal static void Relayout() => ApplyNarrow(_lastWidth);

	// Opens the Library as Ctrl+L does: in the zone while docked, else Studio's own window.
	internal static void OpenLibrary()
	{
		if (_s.Mode == "dock")
		{
			if (Ensure())
			{
				Show(focus: true);
			}
			return;
		}
		_studio?.Window.OpenLibrary();
	}

	internal static bool LibraryShown() => _s.Mode == "dock" ? _open && _tab == "library" && Zone.Visibility == Visibility.Visible : _lib?.Visible == true;

	private static double _lastWidth = double.PositiveInfinity;
	private static int _band = -1;

	// Everything ApplyNarrow reads, as bits: the width thresholds the zone is under, the mode, the tab, the two panes, the
	// full-width pages and the zone's visibility. Its result changes only when this does.
	private static int Band(double width) => (width < Narrow ? 1 : 0) | (width < Tight ? 2 : 0) | (width < LibraryPrefabs.Stacked ? 4 : 0)
		| (_s.Mode == "dock" ? 8 : 0) | (_tab == "library" ? 16 : 0) | (_s.Browse ? 32 : 0) | (_s.Details ? 64 : 0)
		| (LibraryPrefabs.FullWidth ? 128 : 0) | (Zone.Visibility == Visibility.Visible ? 256 : 0) | (_s.Folded ? 512 : 0)
		| (_s.Side == "bottom" ? 1024 : 0);

	// SizeChanged fires on every layout pass of a sizer drag: the layout is applied only when a threshold is crossed.
	private static void ZoneResized()
	{
		_lastWidth = Zone.ActualWidth;
		if (Band(_lastWidth) != _band)
		{
			ApplyNarrow(_lastWidth);
		}
	}

	private static void ApplyNarrow(double width)
	{
		_lastWidth = width;
		_band = Band(width);
		bool narrow = width < Narrow && _s.Mode == "dock";
		if (_body != null && _body.ColumnDefinitions.Count == 3)
		{
			// Sounds and Effects take the full width; their pages span the results and details columns.
			_body.ColumnDefinitions[0].Width = new GridLength(LibraryPrefabs.FullWidth ? 0 : !narrow || _s.Browse ? _navWidth : 0);
			_body.ColumnDefinitions[2].Width = new GridLength(!narrow || _s.Details ? _detailsWidth : 0);
		}
		if (_narrowPanel != null)
		{
			_narrowPanel.Visibility = narrow && _tab == "library" ? Visibility.Visible : Visibility.Collapsed;
		}
		LibraryPrefabs.Narrow(narrow, width);
		bool tight = width < Tight && Zone.Visibility == Visibility.Visible;
		foreach (ToggleButton? b in new[] { _sideLeft, _sideBottom, _sideRight })
		{
			if (b != null)
			{
				b.Visibility = tight ? Visibility.Collapsed : Visibility.Visible;
			}
		}
		foreach (ToggleButton? b in new[] { _browseToggle, _detailsToggle })
		{
			if (b?.Content is StackPanel { Children.Count: > 1 } content)
			{
				content.Children[1].Visibility = tight ? Visibility.Collapsed : Visibility.Visible;
			}
		}
		bool twoRows = width < Narrow && Zone.Visibility == Visibility.Visible;
		if (twoRows != _twoRows)
		{
			_twoRows = twoRows;
			BarLeft.Children.Remove(SourceSlot);
			SecondRow.Children.Remove(SourceSlot);
			if (twoRows)
			{
				SecondRow.Children.Insert(0, SourceSlot);
			}
			else
			{
				BarLeft.Children.Add(SourceSlot);
			}
		}
		SecondRow.Visibility = twoRows && _tab == "library" && !(_s.Folded && _s.Side == "bottom") ? Visibility.Visible : Visibility.Collapsed;
		if (_sideBottom != null && TabsPanel.Children.Count > 0)
		{
			UpdateBar();
		}
		if (_floatLabel != null)
		{
			_floatLabel.Visibility = twoRows ? Visibility.Collapsed : Visibility.Visible;
		}
	}

	// ---- The dock's tab bar --------------------------------------------------------------------------------------

	private static void BuildZone()
	{
		Zone.Background = Brush("ShellBackgroundBrush");
		Zone.BorderBrush = Brush("HairlineBrush");
		Zone.BorderThickness = new Thickness(0, 1, 0, 0);
		Zone.RowDefinitions.Add(new RowDefinition { Height = new GridLength(TabBar) });
		Zone.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		Zone.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
		var bar = new Grid { Background = Brush("PaneHeaderBrush"), BorderBrush = Brush("HairlineBrush"), BorderThickness = new Thickness(0, 0, 0, 1), ColumnSpacing = 4, Padding = new Thickness(0, 0, 4, 0) };
		bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		TabsPanel.Children.Add(LibraryTab());
		TabsPanel.Children.Add(LogTab());
		BarLeft.Children.Add(TabsPanel);
		BarLeft.Children.Add(SourceSlot);
		bar.Children.Add(BarLeft);
		var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
		_browseToggle = Toggle("", L.T("Browse"), L.T("Show the Library's Browse, Favorites and Categories column"), on => { _s.Browse = on; Save(); Place(); });
		_detailsToggle = Toggle("", L.T("Details"), L.T("Show the selected asset's preview and details column"), on => { _s.Details = on; Save(); Place(); });
		_narrowPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Children = { _browseToggle, _detailsToggle, Separator() } };
		Button floatButton = TextButton("", L.T("Float"), L.T("Float the Library in its own window (Ctrl+Shift+Up)"));
		_floatLabel = (TextBlock)((StackPanel)floatButton.Content).Children[1];
		floatButton.Click += (_, _) => Guard("float", Float);
		tools.Children.Add(floatButton);
		tools.Children.Add(Separator());
		_sideLeft = SideButton("left", "", L.T("Dock on the left (Ctrl+Shift+Left)"));
		_sideBottom = SideButton("bottom", "", L.T("Dock at the bottom (Ctrl+Shift+Down)"));
		_sideRight = SideButton("right", "", L.T("Dock on the right (Ctrl+Shift+Right)"));
		tools.Children.Add(_sideLeft);
		tools.Children.Add(_sideBottom);
		tools.Children.Add(_sideRight);
		_stopsPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
		string[] tips =
		{
			L.F("Short: {0} px high (Ctrl+Alt+Up and Down step through the heights)", Stops[0]),
			L.F("Medium: {0} px high (Ctrl+Alt+Up and Down step through the heights)", Stops[1]),
			L.F("Tall: {0} px high (Ctrl+Alt+Up and Down step through the heights)", Stops[2]),
		};
		for (int i = 0; i < Stops.Length; i++)
		{
			int at = i;
			StopButtons[i] = StopButton(at, tips[i]);
			StopButtons[i].Click += (_, _) => Guard("height", () => SetStop(at));
			_stopsPanel.Children.Add(StopButtons[i]);
		}
		tools.Children.Add(Separator());
		tools.Children.Add(_stopsPanel);
		_foldIcon = new FontIcon { Glyph = "", FontSize = 12 };
		_fold = new Button { Content = _foldIcon, Width = 32 };
		RenderMenu.StyleButton(_fold, L.T("Collapse the Library to its tab bar"));
		_fold.Click += (_, _) => Guard("fold", () => SetFolded(!_s.Folded));
		tools.Children.Add(_fold);
		tools.Children.Add(MoreButton());
		Grid.SetColumn(tools, 2);
		bar.Children.Add(tools);
		Zone.Children.Add(bar);
		SecondRow.Background = Brush("PaneHeaderBrush");
		SecondRow.BorderBrush = Brush("HairlineBrush");
		SecondRow.BorderThickness = new Thickness(0, 0, 0, 1);
		SecondRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		SecondRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		_narrowPanel.VerticalAlignment = VerticalAlignment.Center;
		_narrowPanel.Children.RemoveAt(_narrowPanel.Children.Count - 1);
		Grid.SetColumn(_narrowPanel, 1);
		SecondRow.Children.Add(_narrowPanel);
		Grid.SetRow(SecondRow, 1);
		Zone.Children.Add(SecondRow);
		Grid.SetRow(Host, 2);
		Zone.Children.Add(Host);
		Grid.SetRow(LogHost, 2);
		Zone.Children.Add(LogHost);
		Zone.SizeChanged += (_, _) => Guard("dock size", ZoneResized);
	}

	private static UIElement LibraryTab()
	{
		_libTab = Tab("\uE8F1", L.T("Library"), L.T("The Library: game assets, sounds, effects and your prefabs (Ctrl+L)"), "library");
		return Boxed(_libTab, "library", L.T("Close the Library (Ctrl+L opens it again)"), Hide);
	}

	private static UIElement LogTab()
	{
		_logTab = Tab("\uE756", L.T("Output log"), L.T("Output log: Studio's own lines and exceptions"), "log");
		return Boxed(_logTab, "log", L.T("Take the Output log out of the dock zone (Window ▸ In the dock zone brings it back)"), () => SetLog(false, false));
	}

	// A tab and its close cross, like Unreal's: the cross shows while the pointer is over the tab and only its own small
	// square turns red under the pointer. It lies over the tab's right padding, beside the button rather than inside it,
	// so the button never takes its click.
	private static Grid Boxed(Button tab, string id, string closeTip, Action close)
	{
		tab.Padding = new Thickness(tab.Padding.Left, 0, tab.Padding.Right + CrossRoom, 0);
		var glyph = new FontIcon { Glyph = "\uE711", FontSize = 8, Foreground = Brush("TextSecondaryBrush") };
		var cross = new Border
		{
			Width = 18,
			Height = 18,
			CornerRadius = new CornerRadius(2),
			Margin = new Thickness(0, 2, 6, 0),
			HorizontalAlignment = HorizontalAlignment.Right,
			VerticalAlignment = VerticalAlignment.Center,
			Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)),
			Child = glyph,
			Visibility = Visibility.Collapsed,
		};
		ToolTipService.SetToolTip(cross, closeTip);
		cross.PointerEntered += (_, _) => Guard("tab cross hover", () => HotCross(cross, true));
		cross.PointerExited += (_, _) => Guard("tab cross leave", () => HotCross(cross, false));
		cross.Tapped += (_, e) => Guard("close tab " + id, () =>
		{
			e.Handled = true;
			CloseTab(id);
		});
		var box = new Grid();
		box.Children.Add(tab);
		box.Children.Add(cross);
		box.PointerEntered += (_, _) => cross.Visibility = Visibility.Visible;
		box.PointerExited += (_, _) => cross.Visibility = Visibility.Collapsed;
		TabBoxes[id] = box;
		TabClose[id] = close;
		return box;
	}

	// The cross under the pointer: its small square red, its glyph white.
	private static void HotCross(Border cross, bool hot)
	{
		cross.Background = hot ? new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0xC4, 0x2B, 0x1C)) : new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
		if (cross.Child is FontIcon glyph)
		{
			glyph.Foreground = hot ? new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF)) : Brush("TextSecondaryBrush");
		}
	}

	private static void CloseTab(string id)
	{
		if (TabBoxes.TryGetValue(id, out Grid? box) && box.Children.OfType<Border>().FirstOrDefault() is { } cross)
		{
			cross.Visibility = Visibility.Collapsed;
			HotCross(cross, false);
		}
		TabClose[id]();
	}

	// A check by capture of the hover look, through the same code the pointer events run: hover:<id> shows the cross,
	// hover:<id>:cross also turns it red.
	private static void HoverTab(string arg)
	{
		string[] parts = arg.Split(':');
		if (TabBoxes.GetValueOrDefault(parts[0])?.Children.OfType<Border>().FirstOrDefault() is not { } cross)
		{
			StudioLog.Warn(Part, "check hover: no tab " + parts[0]);
			return;
		}
		cross.Visibility = Visibility.Visible;
		HotCross(cross, parts.Length > 1 && parts[1] == "cross");
	}

	// A tab added by another part of Studio: its cross takes it out of the zone until it asks again (ShowTab).
	private static void CloseExtra(string id)
	{
		if (id == "outliner")
		{
			SetOutliner(false, false);
			return;
		}
		ClosedExtra.Add(id);
		Place();
		StudioLog.Info(Part, "dock tab closed: " + id);
	}

	// A tab of the zone: the shown one on the shell's ground with an accent line on top, the others on the bar's.
	private static Button Tab(string glyph, string text, string tip, string id)
	{
		var b = new Button { Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { new FontIcon { Glyph = glyph, FontSize = 13 }, new TextBlock { Text = text, FontSize = 12, VerticalAlignment = VerticalAlignment.Center } } } };
		RenderMenu.StyleButton(b, tip);
		b.Height = TabBar - 1;
		b.Padding = new Thickness(12, 0, 12, 0);
		b.BorderThickness = new Thickness(0, 2, 0, 0);
		b.Click += (_, _) => Guard("tab " + id, () => SelectTab(id));
		return b;
	}

	private static ToggleButton SideButton(string side, string glyph, string tip)
	{
		var b = new ToggleButton { Content = new FontIcon { Glyph = glyph, FontSize = 14 }, Width = 32 };
		RenderMenu.StyleButton(b, tip);
		b.Click += (_, _) => Guard("dock side", () =>
		{
			if (_tab == "library" || _s.Mode == "dock")
			{
				DockAt(side);
			}
			else
			{
				_s.Side = side;
				Save();
				Place();
			}
		});
		return b;
	}

	// A height button: a small frame filled from the bottom to its height, like D's pictograms.
	private static ToggleButton StopButton(int i, string tip)
	{
		var frame = new Border { Width = 16, Height = 12, BorderThickness = new Thickness(1), BorderBrush = Brush("TextSecondaryBrush"), Child = new Rectangle { Height = 3 + 3 * i, VerticalAlignment = VerticalAlignment.Bottom, Fill = Brush("TextSecondaryBrush") } };
		var b = new ToggleButton { Content = frame, Width = 32 };
		RenderMenu.StyleButton(b, tip);
		return b;
	}

	private static ToggleButton Toggle(string glyph, string text, string tip, Action<bool> set)
	{
		var b = new ToggleButton { Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { new FontIcon { Glyph = glyph, FontSize = 12 }, new TextBlock { Text = text } } } };
		RenderMenu.StyleButton(b, tip);
		b.Click += (_, _) => Guard("toggle " + text, () => set(b.IsChecked == true));
		return b;
	}

	private static Button TextButton(string glyph, string text, string tip)
	{
		var b = new Button { Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { new FontIcon { Glyph = glyph, FontSize = 12 }, new TextBlock { Text = text } } } };
		RenderMenu.StyleButton(b, tip);
		return b;
	}

	private static UIElement Separator() => new Rectangle { Width = 1, Height = 18, Margin = new Thickness(4, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center, Fill = Brush("HairlineBrush") };

	private static Button MoreButton()
	{
		var ground = new Style(typeof(MenuFlyoutPresenter));
		ground.Setters.Add(new Setter(Control.BackgroundProperty, RenderMenu.DockPopupGround()));
		_more = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight, MenuFlyoutPresenterStyle = ground };
		foreach ((string side, string text, string key) in new[] { ("bottom", L.T("Dock at the bottom"), "Ctrl+Shift+Down"), ("left", L.T("Dock on the left"), "Ctrl+Shift+Left"), ("right", L.T("Dock on the right"), "Ctrl+Shift+Right"), ("float", L.T("Float in a window"), "Ctrl+Shift+Up") })
		{
			var item = new RadioMenuFlyoutItem { Text = text, GroupName = "ncwe-library-dock", Tag = side, KeyboardAcceleratorTextOverride = key };
			item.Click += (_, _) => Guard("dock menu", () => { if (side == "float") { Float(); } else { DockAt(side); } });
			_more.Items.Add(item);
		}
		_more.Items.Add(new MenuFlyoutSeparator());
		var reset = new MenuFlyoutItem { Text = L.T("Reset the layout"), Icon = new FontIcon { Glyph = "" } };
		reset.Click += (_, _) => Guard("reset layout", Reset);
		_more.Items.Add(reset);
		_more.Opening += (_, _) => Guard("dock menu state", () =>
		{
			foreach (RadioMenuFlyoutItem item in _more.Items.OfType<RadioMenuFlyoutItem>())
			{
				item.IsChecked = (string)item.Tag == (_s.Mode == "float" ? "float" : _s.Side);
			}
		});
		var b = _moreButton = new Button { Content = new FontIcon { Glyph = "", FontSize = 14 }, Width = 32, Flyout = _more };
		RenderMenu.StyleButton(b, L.T("Where the Library goes: bottom, left, right or its own window"));
		return b;
	}

	private static void UpdateBar()
	{
		if (_sideBottom == null)
		{
			return;
		}
		_sideBottom.IsChecked = _s.Side == "bottom";
		_sideLeft!.IsChecked = _s.Side == "left";
		_sideRight!.IsChecked = _s.Side == "right";
		bool bottom = _s.Side == "bottom";
		_stopsPanel!.Visibility = bottom ? Visibility.Visible : Visibility.Collapsed;
		_fold!.Visibility = bottom ? Visibility.Visible : Visibility.Collapsed;
		for (int i = 0; i < Stops.Length; i++)
		{
			StopButtons[i].IsChecked = !_s.Folded && Math.Abs(_s.Height - Stops[i]) < 1;
		}
		_foldIcon!.Glyph = _s.Folded ? "" : "";
		ToolTipService.SetToolTip(_fold, _s.Folded ? L.T("Expand the Library") : L.T("Collapse the Library to its tab bar"));
		foreach ((string id, Grid box) in TabBoxes)
		{
			box.Visibility = TabAvailable(id) ? Visibility.Visible : Visibility.Collapsed;
		}
		SyncMenus();
		foreach ((Button? tab, string id) in new[] { (_libTab, "library"), (_logTab, "log") }.Concat(Extra.Select(x => ((Button?)x.Value.Tab, x.Key))))
		{
			if (tab != null)
			{
				bool on = _tab == id;
				tab.Background = on ? Brush("ShellBackgroundBrush") : new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
				tab.BorderBrush = on ? Brush("AccentBrush") : new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
				tab.Foreground = on ? Brush("TextPrimaryBrush") : Brush("TextSecondaryBrush");
				if (tab.Content is StackPanel { Children.Count: > 1 } content)
				{
					content.Children[1].Visibility = _twoRows && !on ? Visibility.Collapsed : Visibility.Visible;
				}
			}
		}
		LibraryPrefabs.Compact(_twoRows);
		SourceSlot.Visibility = _tab == "library" ? Visibility.Visible : Visibility.Collapsed;
		_browseToggle!.IsChecked = _s.Browse;
		_detailsToggle!.IsChecked = _s.Details;
	}

	// The floating window's way back: three side buttons in its title row, before the caption buttons.
	private static void AddTitleButtons()
	{
		// The title row: the Library's Root row 0, a grid of its name, the drag region and the caption room.
		Grid? title = _root?.Children.OfType<Grid>().FirstOrDefault(g => Grid.GetRow(g) == 0 && g.ColumnDefinitions.Count >= 3);
		FrameworkElement? drag = title?.Children.OfType<FrameworkElement>().FirstOrDefault(c => c == _dragRegion) ?? title?.Children.OfType<Grid>().FirstOrDefault(c => Grid.GetColumn(c) == 1);
		if (title == null || drag == null)
		{
			StudioLog.Warn(Part, "the Library's title row not found: no dock buttons in the floating window");
			return;
		}
		int at = Grid.GetColumn(drag) + 1;
		foreach (FrameworkElement c in title.Children.OfType<FrameworkElement>().Where(c => Grid.GetColumn(c) >= at))
		{
			Grid.SetColumn(c, Grid.GetColumn(c) + 1);
		}
		title.ColumnDefinitions.Insert(at, new ColumnDefinition { Width = GridLength.Auto });
		var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
		panel.Children.Add(new TextBlock { Text = L.T("Dock"), FontSize = 12, Foreground = Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) });
		foreach ((string side, string glyph, string tip) in new[] { ("left", "", L.T("Dock on the left (Ctrl+Shift+Left)")), ("bottom", "", L.T("Dock at the bottom (Ctrl+Shift+Down)")), ("right", "", L.T("Dock on the right (Ctrl+Shift+Right)")) })
		{
			var b = new Button { Content = new FontIcon { Glyph = glyph, FontSize = 14 }, Width = 32 };
			RenderMenu.StyleButton(b, tip);
			b.Click += (_, _) => Guard("dock from window", () => DockAt(side));
			panel.Children.Add(b);
		}
		Grid.SetColumn(panel, at);
		title.Children.Add(panel);
	}

	// ---- Studio's Outliner as a tab of the zone, on request ------------------------------------------------------------

	// Its pane moves whole, so its look and layout stay Studio's. In the sidebar, Studio's rows are untouched; while the
	// pane is away or hidden, the Inspector spans the sidebar's three rows instead (Studio saves the Outliner's height
	// only when its sizer is dragged, so nothing of this is saved by Studio).
	private static void AttachOutliner()
	{
		try
		{
			_sidebar = _studio!.Window.Sidebar;
			_outliner = _studio.Window.OutlinerPane;
			_outlinerSizer = _studio.Window.OutlinerSizer;
			_inspector = _sidebar.Children.OfType<FrameworkElement>().FirstOrDefault(c => Grid.GetRow(c) == 2 && c != _outlinerSizer);
			AddTab("outliner", "\uE8FD", L.T("Outliner"), L.T("Studio's Outliner, moved into the dock zone"), OutlinerHost);
			ApplyOutliner();
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "the Outliner cannot join the dock zone: it stays in the sidebar", ex);
		}
	}

	private static void ApplyOutliner()
	{
		if (_sidebar == null || _outliner == null)
		{
			return;
		}
		bool inDock = _s.OutlinerInDock;
		bool inSidebar = !inDock && _s.OutlinerShown;
		if (inDock && OutlinerHost.Child != _outliner)
		{
			_sidebar.Children.Remove(_outliner);
			OutlinerHost.Child = _outliner;
		}
		else if (!inDock && OutlinerHost.Child == _outliner)
		{
			OutlinerHost.Child = null;
			_sidebar.Children.Insert(0, _outliner);
			Grid.SetRow(_outliner, 0);
		}
		_outliner.Visibility = _s.OutlinerShown ? Visibility.Visible : Visibility.Collapsed;
		if (_outlinerSizer != null)
		{
			_outlinerSizer.Visibility = inSidebar ? Visibility.Visible : Visibility.Collapsed;
		}
		if (_inspector != null)
		{
			Grid.SetRow(_inspector, inSidebar ? 2 : 0);
			Grid.SetRowSpan(_inspector, inSidebar ? 1 : 3);
		}
	}

	private static void SetOutliner(bool inDock, bool show)
	{
		_s.OutlinerInDock = inDock;
		_s.OutlinerShown = _s.OutlinerShown || show;
		Save();
		ApplyOutliner();
		if (inDock && show)
		{
			ShowTab("outliner");
		}
		else
		{
			Place();
		}
		StudioLog.Info(Part, "Outliner " + (inDock ? "in the dock zone" : "in the sidebar"));
	}

	private static void ShowOutliner(bool shown)
	{
		_s.OutlinerShown = shown;
		Save();
		ApplyOutliner();
		if (shown && _s.OutlinerInDock)
		{
			ShowTab("outliner");
		}
		else
		{
			Place();
		}
	}

	private static void SetLog(bool inDock, bool show)
	{
		_s.LogInDock = inDock;
		_s.LogShown = _s.LogShown || show;
		Save();
		if (inDock && show)
		{
			ShowLog();
		}
		else
		{
			RenderMenu.ConsoleUndock(LogHost);
			Place();
		}
		StudioLog.Info(Part, "Output log " + (inDock ? "in the dock zone" : "above the status bar"));
	}

	private static void ShowLogPanel(bool shown)
	{
		_s.LogShown = shown;
		Save();
		if (shown && _s.LogInDock)
		{
			ShowLog();
			return;
		}
		if (!shown)
		{
			RenderMenu.ConsoleUndock(LogHost);
		}
		Place();
	}

	// A tab the zone may show now: Library while docked, the others while placed in the zone and shown.
	private static bool TabAvailable(string id) => id switch
	{
		"library" => _s.Mode == "dock",
		"log" => _s.LogInDock && _s.LogShown,
		"outliner" => _s.OutlinerInDock && _s.OutlinerShown && Extra.ContainsKey("outliner"),
		_ => Extra.ContainsKey(id) && !ClosedExtra.Contains(id),
	};

	// ---- Studio's Window menu: show or hide the panels, the zone's side, what the zone holds ---------------------------

	private static void AttachWindowMenu()
	{
		try
		{
			var bar = _studio!.Window.MainMenu;
			var toolbarItem = _studio.Window.ToolbarVerticalMenu;
			_windowMenu = bar.Items.FirstOrDefault(m => m.Items.Contains(toolbarItem)) ?? throw new InvalidOperationException("Window menu not found");
			int library = _windowMenu.Items.ToList().FindIndex(i => i is MenuFlyoutItem m && m.KeyboardAccelerators.Any(k => k.Key == VirtualKey.L && k.Modifiers == Windows.System.VirtualKeyModifiers.Control));
			int at = library + 1;
			void Add(MenuFlyoutItemBase item) => _windowMenu.Items.Insert(at++, item);
			_menuOutliner = new ToggleMenuFlyoutItem { Text = L.T("Outliner"), Icon = new FontIcon { Glyph = "\uE8FD" } };
			_menuOutliner.Click += (_, _) => Guard("window outliner", () => ShowOutliner(_menuOutliner.IsChecked));
			Add(_menuOutliner);
			_menuLog = new ToggleMenuFlyoutItem { Text = L.T("Output log"), Icon = new FontIcon { Glyph = "\uE756" } };
			_menuLog.Click += (_, _) => Guard("window log", () => ShowLogPanel(_menuLog.IsChecked));
			Add(_menuLog);
			Add(new MenuFlyoutSeparator());
			_menuSide = new MenuFlyoutSubItem { Text = L.T("Dock zone"), Icon = new FontIcon { Glyph = "\uE90E" } };
			foreach ((string side, string text, string key) in new[] { ("bottom", L.T("At the bottom"), "Ctrl+Shift+Down"), ("left", L.T("On the left"), "Ctrl+Shift+Left"), ("right", L.T("On the right"), "Ctrl+Shift+Right") })
			{
				var item = new RadioMenuFlyoutItem { Text = text, GroupName = "ncwe-window-dock-side", Tag = side, KeyboardAcceleratorTextOverride = key };
				item.Click += (_, _) => Guard("window dock side", () => { _s.Side = side; Save(); if (_s.Mode == "dock") { DockAt(side); } else { Place(); } });
				_menuSide.Items.Add(item);
			}
			Add(_menuSide);
			_menuTabs = new MenuFlyoutSubItem { Text = L.T("In the dock zone"), Icon = new FontIcon { Glyph = "\uE8A0" } };
			_menuTabLibrary = TabToggle(L.T("Library"), () => _s.Mode == "dock", on => { if (on) { DockAt(_s.Side); } else { Float(); } });
			_menuTabOutliner = TabToggle(L.T("Outliner"), () => _s.OutlinerInDock, on => SetOutliner(on, true));
			_menuTabLog = TabToggle(L.T("Output log"), () => _s.LogInDock, on => SetLog(on, true));
			_menuTabs.Items.Add(_menuTabLibrary);
			_menuTabs.Items.Add(_menuTabOutliner);
			_menuTabs.Items.Add(_menuTabLog);
			Add(_menuTabs);
			var reset = new MenuFlyoutItem { Text = L.T("Reset the layout"), Icon = new FontIcon { Glyph = "\uE777" } };
			reset.Click += (_, _) => Guard("window reset", Reset);
			Add(reset);
			Add(new MenuFlyoutSeparator());
			SyncMenus();
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "Window menu entries not added", ex);
		}
	}

	private static ToggleMenuFlyoutItem TabToggle(string text, Func<bool> isOn, Action<bool> set)
	{
		var item = new ToggleMenuFlyoutItem { Text = text, IsChecked = isOn() };
		item.Click += (_, _) => Guard("dock zone tab " + text, () => set(item.IsChecked));
		return item;
	}

	private static void SyncMenus()
	{
		if (_menuOutliner != null)
		{
			_menuOutliner.IsChecked = _s.OutlinerShown;
			_menuLog!.IsChecked = _s.LogShown;
			_menuTabLibrary!.IsChecked = _s.Mode == "dock";
			_menuTabOutliner!.IsChecked = _s.OutlinerInDock;
			_menuTabLog!.IsChecked = _s.LogInDock;
			foreach (RadioMenuFlyoutItem item in _menuSide!.Items.OfType<RadioMenuFlyoutItem>())
			{
				item.IsChecked = (string)item.Tag == _s.Side;
			}
		}
	}

	// ---- Tabs added by other parts of Studio (the light table) -----------------------------------------------------------

	// A tab of the zone beside Library and Output log, its content kept in the tree and collapsed while another tab shows.
	internal static void AddTab(string id, string glyph, string text, string tip, FrameworkElement content)
	{
		if (Extra.ContainsKey(id) || id is "library" or "log")
		{
			StudioLog.Warn(Part, "dock tab " + id + " already exists");
			return;
		}
		Button tab = Tab(glyph, text, tip, id);
		var host = new Border { Child = content, Visibility = Visibility.Collapsed };
		Grid.SetRow(host, 2);
		Zone.Children.Add(host);
		Extra[id] = (tab, host);
		TabsPanel.Children.Add(Boxed(tab, id, id == "outliner" ? L.T("Put the Outliner back in the sidebar") : L.T("Close this tab"), () => CloseExtra(id)));
		UpdateBar();
		StudioLog.Info(Part, "dock tab added: " + id);
	}

	// Opens the zone, at its saved side, on that tab.
	internal static void ShowTab(string id)
	{
		if (!Extra.ContainsKey(id))
		{
			return;
		}
		ClosedExtra.Remove(id);
		_open = true;
		_tab = id;
		Place();
	}

	internal static bool TabShown(string id) => _open && _tab == id && Zone.Visibility == Visibility.Visible;

	// ---- Keys: RenderMenu.HandleKey calls this first -------------------------------------------------------------

	internal static bool HandleKey(Microsoft.UI.Xaml.Input.KeyRoutedEventArgs args)
	{
		if (args is not KeyRoutedEventArgs e || _work == null)
		{
			return false;
		}
		bool ctrl = Down(0x11), shift = Down(0x10), alt = Down(0x12);
		bool text = FocusedText();
		if (ctrl && shift && !alt && !text && e.Key is VirtualKey.Left or VirtualKey.Right or VirtualKey.Down or VirtualKey.Up)
		{
			Guard("dock key", () => { if (e.Key == VirtualKey.Up) { Float(); } else { DockAt(e.Key == VirtualKey.Left ? "left" : e.Key == VirtualKey.Right ? "right" : "bottom"); } });
			e.Handled = true;
			return true;
		}
		if (ctrl && alt && !shift && _open && _s.Mode == "dock" && _s.Side == "bottom" && e.Key is VirtualKey.Up or VirtualKey.Down)
		{
			Guard("dock height key", () => StepStop(e.Key == VirtualKey.Up ? 1 : -1));
			e.Handled = true;
			return true;
		}
		if (ctrl && !shift && !alt && e.Key == VirtualKey.L && _s.Mode == "dock")
		{
			Guard("dock open key", () => { if (Ensure()) { Show(focus: true); } });
			e.Handled = true;
			return true;
		}
		// Keys typed in the docked Library are the Library's: Studio's world keys (Delete, G, R, S…) skip them.
		return _open && Host.Child != null && Within(FocusManager.GetFocusedElement(_main!.Content.XamlRoot) as DependencyObject, Host);
	}

	private static bool FocusedText() =>
		_main?.Content?.XamlRoot is { } root && FocusManager.GetFocusedElement(root) is TextBox or PasswordBox or RichEditBox or AutoSuggestBox or NumberBox;

	private static bool Within(DependencyObject? element, DependencyObject ancestor)
	{
		for (DependencyObject? e = element; e != null; e = VisualTreeHelper.GetParent(e))
		{
			if (e == ancestor)
			{
				return true;
			}
		}
		return false;
	}

	// ---- The floating window's subclass: its close button hides it; docked, it never shows -----------------------

	private static readonly SubclassProc Subclass = OnMessage;

	private static nint OnMessage(nint hwnd, uint msg, nint w, nint l, nint id, nint data)
	{
		try
		{
			if (msg == WmClose && _studio?.Window._closing is false)
			{
				ShowWindow(hwnd, SwHide);
				StudioLog.Info(Part, "floating library hidden by its close button");
				return 0;
			}
			if (msg == WmWindowPosChanging && _s.Mode == "dock" && l != 0)
			{
				uint flags = (uint)Marshal.ReadInt32(l, 32);
				if ((flags & SwpShowWindow) != 0)
				{
					Marshal.WriteInt32(l, 32, (int)(flags & ~SwpShowWindow));
					RenderMenu.Later(() => Guard("show dock", () => Show(focus: true)));
				}
			}
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "library window message not handled", ex);
		}
		return DefSubclassProc(hwnd, msg, w, l);
	}

	// ---- Check steps -----------------------------------------------------------------------------------------------------

	// The steps start once the game index is open, by events alone. The session is born in the 3D view's Loaded
	// (MainWindow.StartViewport, subscribed before this attach, so it runs first); the game index is set before the
	// session's SceneChanged (OpenGameAsync). The 3 s delay lets the first frames settle before the captures.
	private static void WaitForGame(string[] steps)
	{
		// SceneChanged may come from the loading task: Start goes back to the UI thread this attach runs on.
		System.Threading.SynchronizationContext? ui = System.Threading.SynchronizationContext.Current;
		void Start() => RenderMenu.Later(() => Guard("check start", () =>
		{
			DockState saved = JsonSerializer.Deserialize<DockState>(JsonSerializer.Serialize(_s))!;
			RunSteps(steps, 0, saved);
		}), TimeSpan.FromSeconds(3));

		void OnSession()
		{
			StudioSession? session = _studio!.Window.Session;
			bool Ready() => session?.Index != null;
			if (Ready())
			{
				Start();
				return;
			}
			if (session == null)
			{
				StudioLog.Warn(Part, "dock check not run: no Studio session");
				return;
			}
			Action? handler = null;
			handler = () =>
			{
				if (Ready())
				{
					session.SceneChanged -= handler;
					ui?.Post(_ => Start(), null);
				}
			};
			session.SceneChanged += handler;
		}

		FrameworkElement view = _studio!.Window.Viewport;
		if (_studio.Window.Session != null || view.IsLoaded)
		{
			OnSession();
			return;
		}
		RoutedEventHandler? loaded = null;
		loaded = (_, _) =>
		{
			view.Loaded -= loaded;
			Guard("check session", OnSession);
		};
		view.Loaded += loaded;
	}

	// Check step "hit:<x>;<y>" (window pixels): the elements under that point, topmost first, each with its parents up to
	// the window, to find what draws where it should not.
	private static void HitAt(string arg)
	{
		string[] xy = arg.Split(';');
		double scale = _main!.Content.XamlRoot.RasterizationScale;
		var at = new Windows.Foundation.Point(double.Parse(xy[0], System.Globalization.CultureInfo.InvariantCulture) / scale,
			double.Parse(xy[1], System.Globalization.CultureInfo.InvariantCulture) / scale);
		foreach (UIElement e in VisualTreeHelper.FindElementsInHostCoordinates(at, _main.Content, true).Take(4))
		{
			var chain = new List<string>();
			for (DependencyObject? d = e; d != null && chain.Count < 14; d = VisualTreeHelper.GetParent(d))
			{
				chain.Add(d.GetType().Name + (d is FrameworkElement { Name.Length: > 0 } f ? "#" + f.Name : ""));
			}
			StudioLog.Info(Part, $"dock check hit {arg}: {string.Join(" < ", chain)}");
		}
		string Box(FrameworkElement? f)
		{
			if (f == null)
			{
				return "none";
			}
			Windows.Foundation.Point o = f.TransformToVisual(_main.Content).TransformPoint(new Windows.Foundation.Point(0, 0));
			return $"{o.X * scale:0},{o.Y * scale:0} {f.ActualWidth * scale:0}x{f.ActualHeight * scale:0}";
		}
		FrameworkElement? statusBar = _studio!.Window.FpsText.Parent as FrameworkElement;
		StudioLog.Info(Part, $"dock check boxes: zone {Box(Zone)} · host {Box(Host)} · root {Box(_root)} · work {Box(_work)} · status bar {Box(statusBar)}");
		// Popups have their own root: the search above does not see them, a window capture does.
		foreach (Microsoft.UI.Xaml.Controls.Primitives.Popup p in VisualTreeHelper.GetOpenPopupsForXamlRoot(_main.Content.XamlRoot))
		{
			var child = p.Child as FrameworkElement;
			Windows.Foundation.Point o = child?.TransformToVisual(_main.Content).TransformPoint(new Windows.Foundation.Point(0, 0)) ?? default;
			StudioLog.Info(Part, $"dock check popup: {p.Name} child {child?.GetType().Name}#{child?.Name} at {o.X * scale:0},{o.Y * scale:0} size {(child?.ActualWidth ?? 0) * scale:0}x{(child?.ActualHeight ?? 0) * scale:0} hit {p.IsHitTestVisible}");
		}
	}

	private static void RunSteps(string[] steps, int at, DockState saved)
	{
		RenderMenu.Later(() => Guard("check step", () =>
		{
			if (at >= steps.Length)
			{
				_s = saved;
				Save();
				StudioLog.Info(Part, "dock check: done, layout restored");
				return;
			}
			string step = steps[at].Trim();
			(string name, string arg) = step.Contains(':') ? (step[..step.IndexOf(':')], step[(step.IndexOf(':') + 1)..]) : (step, "");
			// waitready: the steps after it wait for the scene to finish loading, on its Changed event.
			if (name == "waitready" && !ReadyState.Snapshot().Ready)
			{
				Action? onChange = null;
				onChange = () => Guard("check ready", () =>
				{
					if (ReadyState.Snapshot().Ready)
					{
						ReadyState.Changed -= onChange;
						StudioLog.Info(Part, "dock check: waitready · scene ready");
						RunSteps(steps, at + 1, saved);
					}
				});
				ReadyState.Changed += onChange;
				return;
			}
			switch (name)
			{
				case "open": _studio!.Window.OpenLibrary(); break;
				case "bottom" or "left" or "right": DockAt(name); break;
				case "float": Float(); break;
				case "close": Hide(); break;
				case "fold": SetFolded(true); break;
				case "unfold": SetFolded(false); break;
				case "stop": SetStop(int.Parse(arg)); break;
				case "width": _s.Width = double.Parse(arg, System.Globalization.CultureInfo.InvariantCulture); Save(); Place(); break;
				case "log": ShowLog(); break;
				case "library": SelectTab("library"); break;
				case "browse": _s.Browse = arg != "off"; Save(); Place(); break;
				case "details": _s.Details = arg != "off"; Save(); Place(); break;
				case "tab": LibraryPrefabs.CheckTab(arg); break;
				case "dock-tab": SelectTab(arg); break;
				case "outliner": if (arg is "dock" or "sidebar") { SetOutliner(arg == "dock", true); } else { ShowOutliner(arg == "show"); } break;
				case "log-place": if (arg is "dock" or "flyout") { SetLog(arg == "dock", true); } else { ShowLogPanel(arg == "show"); } break;
				case "menu": OpenMenu(arg); break;
				case "cards": LibraryCards.CheckSize(double.Parse(arg, System.Globalization.CultureInfo.InvariantCulture)); break;
				case "prefabs": LibraryPrefabs.CheckOpen(arg.Replace('/', System.IO.Path.DirectorySeparatorChar)); break;
				case "select": LibraryPrefabs.CheckSelect(int.Parse(arg)); break;
				case "search": LibraryPrefabs.CheckSearch(arg); break;
				case "tag": LibraryPrefabs.CheckTag(arg); break;
				case "navkey": LibraryPrefabs.CheckNavKey(arg.Replace('/', System.IO.Path.DirectorySeparatorChar)); break;
				case "delete": LibraryPrefabs.CheckDelete(arg.Replace('/', System.IO.Path.DirectorySeparatorChar)); break;
				case "dialog": LibraryPrefabs.CheckCloseDialog(); break;
				case "drag": LibraryPrefabs.CheckDrag(int.Parse(arg)); break;
				case "dragtab": LibraryPrefabs.CheckDragTab(int.Parse(arg.Split(':')[0]), arg.Split(':')[1]); break;
				case "dropprobe": LibraryPrefabs.CheckDropProbe(arg); break;
				case "collnew": LibraryCollections.CheckNewFolder(arg); break;
				case "colladd": LibraryCollections.CheckAddAssets(int.Parse(arg.Split(':')[0]), arg.Contains(':') ? arg[(arg.IndexOf(':') + 1)..] : ""); break;
				case "colldecals": LibraryCollections.CheckAddDecals(int.Parse(arg.Split(':')[0]), arg.Contains(':') ? arg[(arg.IndexOf(':') + 1)..] : ""); break;
				case "collnode": LibraryCollections.CheckNode(arg); break;
				case "collcolour": LibraryCollections.CheckColour(arg.Split(':')[0], arg.Split(':')[1]); break;
				case "colltag": LibraryCollections.CheckTag(int.Parse(arg.Split(':')[0]), arg.Split(':')[1]); break;
				case "collselect": LibraryCollections.CheckSelect(int.Parse(arg)); break;
				case "colltype": LibraryCollections.CheckType(arg); break;
				case "colltagpick": LibraryCollections.CheckPick(int.Parse(arg)); break;
				case "colluntag": LibraryCollections.CheckUntag(arg); break;
				case "selmenu": LibraryPrefabs.CheckSelectionMenu(); break;
				case "pointer": PointAt(arg); break;
				case "drop": LibraryPrefabs.CheckDrop(int.Parse(arg)); break;
				case "source": LibraryPrefabs.CheckSource(arg); break;
				case "hover": HoverTab(arg); break;
				case "closetab": CloseTab(arg); break;
				case "scope": _lib?.Automate("scope", arg, -1); break;
				case "card": _lib?.Automate("select", null, int.Parse(arg)); break;
				case "hit": HitAt(arg); break;
				case "decals": LibraryDecals.CheckShow(); break;
				case "decalsearch": LibraryDecals.CheckSearch(arg); break;
				case "decalplace": LibraryDecals.CheckPlace(int.Parse(arg)); break;
				case "decalstats": LibraryDecals.CheckStats(); break;
				// No GC.WaitForPendingFinalizers here: WinRT finalizers wait for this UI thread, and the two deadlock.
				case "memgc": GC.Collect(2, GCCollectionMode.Forced, true, true); StudioLog.Info(Part, $"dock check memgc: working set {System.Diagnostics.Process.GetCurrentProcess().WorkingSet64 / 1048576} MB, private {System.Diagnostics.Process.GetCurrentProcess().PrivateMemorySize64 / 1048576} MB, managed {GC.GetTotalMemory(false) / 1048576} MB"); break;
				case "mem": StudioLog.Info(Part, $"dock check mem: working set {System.Diagnostics.Process.GetCurrentProcess().WorkingSet64 / 1048576} MB, private {System.Diagnostics.Process.GetCurrentProcess().PrivateMemorySize64 / 1048576} MB, managed {GC.GetTotalMemory(false) / 1048576} MB"); break;
			}
			StudioLog.Info(Part, $"dock check: {step} · {_s.Mode} {_s.Side} open {_open} tab {_tab} zone {Zone.ActualWidth:0}x{Zone.ActualHeight:0}");
			RunSteps(steps, at + 1, saved);
		}), TimeSpan.FromSeconds(5));
	}

	// The real cursor over a part of the zone, for a capture of its hover look: tab-<id>, cross-<id> or nav (Studio's nav
	// list), and ":click" clicks there. Only while this Studio holds the foreground, so no other window gets the pointer.
	private static void PointAt(string arg)
	{
		string[] parts = arg.Split(':');
		IntPtr window = GetForegroundWindow();
		GetWindowThreadProcessId(window, out uint pid);
		if (pid != (uint)Environment.ProcessId)
		{
			StudioLog.Warn(Part, $"check pointer: another process ({pid}) holds the foreground, the cursor stays");
			return;
		}
		FrameworkElement? target = parts[0] switch
		{
			var t when t.StartsWith("tab-", StringComparison.Ordinal) => TabBoxes.GetValueOrDefault(t[4..])?.Children.OfType<Button>().FirstOrDefault(),
			var t when t.StartsWith("cross-", StringComparison.Ordinal) => TabBoxes.GetValueOrDefault(t[6..])?.Children.OfType<Border>().FirstOrDefault(),
			"nav" => _lib?.BrowseList,
			_ => null,
		};
		if (target == null)
		{
			StudioLog.Warn(Part, "check pointer: no " + parts[0]);
			return;
		}
		// A cross is collapsed until its tab is under the pointer: aim at the tab's right end, where it shows.
		bool cross = parts[0].StartsWith("cross-", StringComparison.Ordinal);
		FrameworkElement aim = cross ? (FrameworkElement)target.Parent : target;
		double x = cross ? aim.ActualWidth - 15 : aim.ActualWidth / 2;
		Windows.Foundation.Point at = aim.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(x, aim.ActualHeight / 2));
		double scale = aim.XamlRoot.RasterizationScale;
		var origin = new NativePoint();
		ClientToScreen(window, ref origin);
		int sx = origin.X + (int)(at.X * scale), sy = origin.Y + (int)(at.Y * scale);
		SetCursorPos(sx - 20, sy);
		RenderMenu.Later(() => SetCursorPos(sx, sy), TimeSpan.FromMilliseconds(150));
		if (parts.Length > 1 && parts[1] == "click")
		{
			RenderMenu.Later(() =>
			{
				mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero);
				mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero);
			}, TimeSpan.FromMilliseconds(500));
		}
		StudioLog.Info(Part, $"check pointer: {arg} at {sx},{sy}");
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct NativePoint
	{
		public int X;
		public int Y;
	}

	[DllImport("user32.dll")]
	private static extern IntPtr GetForegroundWindow();

	[DllImport("user32.dll")]
	private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);

	[DllImport("user32.dll")]
	private static extern bool ClientToScreen(IntPtr window, ref NativePoint point);

	[DllImport("user32.dll")]
	private static extern bool SetCursorPos(int x, int y);

	[DllImport("user32.dll")]
	private static extern void mouse_event(uint flags, int dx, int dy, int data, UIntPtr extra);

	private static void OpenMenu(string which)
	{
		if (which == "more" && _more != null)
		{
			_more.ShowAt((FrameworkElement?)_moreButton ?? Zone);
			return;
		}
		if (_windowMenu == null || FrameworkElementAutomationPeer.CreatePeerForElement(_windowMenu) is not MenuBarItemAutomationPeer peer)
		{
			return;
		}
		peer.Expand();
		if (which == "window-tabs" && _menuTabs != null)
		{
			RenderMenu.Later(() => Guard("submenu", () => (FrameworkElementAutomationPeer.CreatePeerForElement(_menuTabs)?.GetPattern(PatternInterface.ExpandCollapse) as Microsoft.UI.Xaml.Automation.Provider.IExpandCollapseProvider)?.Expand()), TimeSpan.FromMilliseconds(400));
		}
	}

	// ---- State, helpers ----------------------------------------------------------------------------------------------

	private static void Load()
	{
		try
		{
			if (File.Exists(StatePath))
			{
				_s = JsonSerializer.Deserialize<DockState>(File.ReadAllText(StatePath)) ?? new DockState();
			}
		}
		catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
		{
			StudioLog.Warn(Part, "library dock settings not read, defaults used: " + ex.Message);
		}
		_s.Side = _s.Side is "left" or "right" ? _s.Side : "bottom";
		_s.Mode = _s.Mode == "float" ? "float" : "dock";
	}

	private static void Save()
	{
		try
		{
			Directory.CreateDirectory(System.IO.Path.GetDirectoryName(StatePath)!);
			string tmp = StatePath + ".tmp";
			File.WriteAllText(tmp, JsonSerializer.Serialize(_s));
			File.Move(tmp, StatePath, overwrite: true);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			StudioLog.Warn(Part, "library dock settings not saved: " + ex.Message);
		}
	}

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

	private static Brush Brush(string key) => (Brush)Application.Current.Resources[key];

	private static bool Down(int key) => (GetKeyState(key) & 0x8000) != 0;

	private const uint WmClose = 0x0010, WmWindowPosChanging = 0x0046, SwpShowWindow = 0x0040;

	private const int SwHide = 0, SwShow = 5;

	private delegate nint SubclassProc(nint hwnd, uint msg, nint w, nint l, nint id, nint data);

	[DllImport("comctl32.dll")]
	private static extern bool SetWindowSubclass(nint hwnd, SubclassProc proc, nint id, nint data);

	[DllImport("comctl32.dll")]
	private static extern nint DefSubclassProc(nint hwnd, uint msg, nint w, nint l);

	[DllImport("user32.dll")]
	private static extern bool ShowWindow(nint hwnd, int cmd);

	[DllImport("user32.dll")]
	private static extern short GetKeyState(int key);
}
