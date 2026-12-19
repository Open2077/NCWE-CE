// SPDX-License-Identifier: GPL-3.0-only
// Studio's View menu tied to the render menu instead of Studio's older view
// settings. Four submenus repeat the toolbar's View mode, Effects, Performance and Camera buttons: the same
// choices, the same keys, one setting behind both. View's Shading, Wireframe, Road textures and Decals entries
// are hidden (the view modes and the Effects popup set them), its Field of view moves into Camera, and the World
// menu's Sky and distance fog and Night lighting preview are hidden: the game render and the work view decide
// the sky. Hidden, not removed: Studio's own code still reads and sets those items.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using NCWE.Core;
using NCWE.Render;

namespace NCWE.Studio;

public static partial class RenderMenu
{
	private static readonly List<(ToggleMenuFlyoutItem Item, Func<bool> On)> _viewToggles = new();

	private static readonly List<RadioMenuFlyoutItem> _viewModes = new();

	private static readonly List<RadioMenuFlyoutItem> _viewLevels = new();

	private static MenuFlyoutItem? _viewCustom;

	private static MenuFlyoutSubItem? _viewBookmarks;

	private static void AttachViewMenu()
	{
		var bar = _studio!.Window.MainMenu;
		var wireframe = _studio.Window.WireframeMenu;
		MenuBarItem view = bar.Items.First(i => i.Items.Contains(wireframe));
		var atmosphere = _studio.Window.AtmosphereMenu;
		var night = _studio.Window.NightMenu;
		atmosphere.Visibility = Visibility.Collapsed;
		night.Visibility = Visibility.Collapsed;

		var shadeMaterial = _studio.Window.ShadeMaterial;
		MenuFlyoutSubItem? shading = view.Items.OfType<MenuFlyoutSubItem>().FirstOrDefault(s => s.Items.Contains(shadeMaterial));
		MenuFlyoutSubItem? fov = view.Items.OfType<MenuFlyoutSubItem>().FirstOrDefault(s => s.Icon is FontIcon { Glyph: "\uE722" });
		foreach (MenuFlyoutItemBase hide in new MenuFlyoutItemBase?[] { shading, wireframe, _studio.Window.SurfacesMenu, _studio.Window.DecalsMenu }.OfType<MenuFlyoutItemBase>())
		{
			hide.Visibility = Visibility.Collapsed;
		}
		if (fov != null)
		{
			view.Items.Remove(fov);
		}

		var subs = new MenuFlyoutItemBase[]
		{
			new MenuFlyoutSeparator(),
			_checkMode = ModeSubmenu(),
			_checkEffects = EffectsSubmenu(),
			PerformanceSubmenu(),
			CameraSubmenu(fov),
			SceneOverlaySubmenu(view),
		};
		for (int i = 0; i < subs.Length; i++)
		{
			view.Items.Insert(1 + i, subs[i]);
		}
		// The menu bar has no opening event: the items read the state as the pointer or the keyboard reaches View.
		view.AddHandler(UIElement.PointerEnteredEvent, new PointerEventHandler((_, _) => Guard("view menu state", SyncViewMenu)), true);
		view.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => Guard("view menu state", SyncViewMenu)), true);
		view.GotFocus += (_, _) => Guard("view menu state", SyncViewMenu);
		SyncViewMenu();
		StudioLog.Info(Part, "view menu tied to the render menu; World's sky entries hidden");
	}

	private static MenuFlyoutSubItem ViewSub(string text, string glyph) => new() { Text = text, Icon = new FontIcon { Glyph = glyph } };

	// A popup of the toolbar, opened once the menu has closed (a popup opened during the menu's close loses its focus).
	private static MenuFlyoutItem OpenPopup(string text, Func<DropDownButton?> button) =>
		ViewItem(text, "\uE713", () => Later(() => Guard("open popup from the View menu", () =>
		{
			if (button() is { Flyout: { } f } b)
			{
				f.ShowAt(b);
			}
		}), TimeSpan.FromMilliseconds(150)));

	private static MenuFlyoutItem ViewItem(string text, string glyph, Action click)
	{
		var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
		item.Click += (_, _) => Guard(text, click);
		return item;
	}

	private static MenuFlyoutSubItem ModeSubmenu()
	{
		MenuFlyoutSubItem sub = ViewSub(L.T("View mode"), "\uE706");
		RadioMenuFlyoutItem Mode(ViewMode mode)
		{
			var item = new RadioMenuFlyoutItem { Text = ModeName(mode), GroupName = "ncwe-view-menu-mode", Tag = mode.Id, Icon = new FontIcon { Glyph = mode.Glyph }, IsEnabled = mode.NotBuilt == null };
			if (mode.Key != 0)
			{
				item.KeyboardAcceleratorTextOverride = $"Alt+{mode.Key}";
			}
			item.Click += (_, _) => Guard("view mode from the View menu", () => SetMode(mode));
			_viewModes.Add(item);
			return item;
		}
		sub.Items.Add(Header(L.T("Game render")));
		sub.Items.Add(Mode(Modes[0]));
		sub.Items.Add(Header(L.T("Work view")));
		foreach (ViewMode mode in Modes.Where(m => m.Key != 0 && m.Id != "rendered"))
		{
			sub.Items.Add(Mode(mode));
		}
		sub.Items.Add(Header(L.T("Inspect")));
		foreach (ViewMode mode in Modes.Where(m => m.Key == 0))
		{
			sub.Items.Add(Mode(mode));
		}
		return sub;
	}

	private static ToggleMenuFlyoutItem ViewToggle(string text, string glyph, Func<bool> on, Action<bool> set)
	{
		var item = new ToggleMenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
		item.Click += (_, _) => Change(text, () => set(item.IsChecked));
		_viewToggles.Add((item, on));
		return item;
	}

	// The switches used most, as the Effects popup sets them; the sliders stay in the popup.
	private static MenuFlyoutSubItem EffectsSubmenu()
	{
		MenuFlyoutSubItem sub = ViewSub(L.T("Effects"), "\uE890");
		void After() { ApplyEffects(); MarkCustom(); UpdateLabels(); }
		sub.Items.Add(ViewToggle(L.T("Holograms"), "\uE81E", () => _s.Holograms, v => { _s.Holograms = v; After(); }));
		sub.Items.Add(ViewToggle(L.T("Animate holograms and textures"), "\uE768", () => _s.AnimateMaterials, v => _s.AnimateMaterials = D3DRenderer.AnimateMaterials = v));
		sub.Items.Add(ViewToggle(L.T("Bloom"), "\uE706", () => _s.Bloom, v => { _s.Bloom = v; After(); }));
		sub.Items.Add(ViewToggle(L.T("Game fog volumes"), "\uE9CA", () => _s.FogVolumes, v => { _s.FogVolumes = v; After(); }));
		sub.Items.Add(ViewToggle(L.T("Shadows of the lights"), "\uE7F4", () => _s.Shadows, v => { _s.Shadows = v; After(); }));
		sub.Items.Add(ViewToggle(L.T("Sun shadows"), "\uE793", () => _s.SunShadows, v => { _s.SunShadows = v; ApplyEffects(); }));
		sub.Items.Add(ViewToggle(L.T("Sky occlusion"), "\uE753", () => _s.SkyOcclusion, v => { _s.SkyOcclusion = v; ApplyEffects(); }));
		sub.Items.Add(ViewToggle(L.T("Game colour grade (LUT)"), "\uE771", () => _s.GameGrade, v => { _s.GameGrade = v; ApplyEffects(); }));
		sub.Items.Add(ViewToggle(L.T("Light from screens and signs"), "\uE7F4", () => _s.EmissiveLights, v => { _s.EmissiveLights = v; ApplyEffects(); MarkCustom(); UpdateLabels(); }));
		sub.Items.Add(ViewToggle(L.T("Auto exposure"), "\uE7B3", () => _s.AutoExposure, v => { _s.AutoExposure = v; ApplyEffects(); }));
		sub.Items.Add(new MenuFlyoutSeparator());
		sub.Items.Add(ViewToggle(L.T("Decals"), "\uE790", () => _studio!.IsChecked("DecalsMenu"), v => _studio!.Toggle("DecalsMenu", v)));
		sub.Items.Add(ViewToggle(L.T("Road textures"), "\uE804", () => _studio!.IsChecked("SurfacesMenu"), v => _studio!.Toggle("SurfacesMenu", v)));
		sub.Items.Add(ViewToggle(L.T("Visual effects (particles)"), "\uE945", () => _studio!.IsChecked("PlayEffectsMenu"), v => _studio!.Toggle("PlayEffectsMenu", v)));
		sub.Items.Add(new MenuFlyoutSeparator());
		sub.Items.Add(OpenPopup(L.T("All effect settings…"), () => _fxButton));
		return sub;
	}

	private static MenuFlyoutSubItem PerformanceSubmenu()
	{
		MenuFlyoutSubItem sub = ViewSub(L.T("Performance"), "\uE9D9");
		sub.Items.Add(Header(L.T("Render quality")));
		for (int i = 0; i < Quality.Levels.Length; i++)
		{
			int index = i;
			var item = new RadioMenuFlyoutItem { Text = LevelName(Quality.Levels[i].Name), GroupName = "ncwe-view-menu-level" };
			item.Click += (_, _) => Change("quality from the View menu", () => ApplyLevel(index));
			_viewLevels.Add(item);
			sub.Items.Add(item);
		}
		_viewCustom = new MenuFlyoutItem { Text = L.T("Custom"), IsEnabled = false };
		sub.Items.Add(_viewCustom);
		sub.Items.Add(new MenuFlyoutSeparator());
		sub.Items.Add(OpenPopup(L.T("All performance settings…"), () => _perfButton));
		return sub;
	}

	private static MenuFlyoutSubItem CameraSubmenu(MenuFlyoutSubItem? fov)
	{
		MenuFlyoutSubItem sub = ViewSub(L.T("Camera"), "\uE722");
		if (fov != null)
		{
			sub.Items.Add(fov);
		}
		_viewBookmarks = ViewSub(L.T("Bookmarks"), "\uE718");
		sub.Items.Add(_viewBookmarks);
		sub.Items.Add(ViewToggle(L.T("View orientation gizmo"), "\uE7AD", () => _s.ShowViewGizmo, v => { _s.ShowViewGizmo = v; ViewGizmo.Refresh(); }));
		sub.Items.Add(new MenuFlyoutSeparator());
		sub.Items.Add(OpenPopup(L.T("Camera settings…"), () => ToolbarCompact.Camera));
		return sub;
	}

	private static void SyncViewMenu()
	{
		foreach ((ToggleMenuFlyoutItem item, Func<bool> on) in _viewToggles)
		{
			item.IsChecked = on();
		}
		foreach (RadioMenuFlyoutItem item in _viewModes)
		{
			item.IsChecked = (string)item.Tag == _s.Mode;
		}
		for (int i = 0; i < _viewLevels.Count; i++)
		{
			_viewLevels[i].IsChecked = _s.Level == i;
		}
		if (_viewCustom != null)
		{
			_viewCustom.Visibility = _s.Level < 0 ? Visibility.Visible : Visibility.Collapsed;
		}
		if (_viewBookmarks != null)
		{
			_viewBookmarks.Items.Clear();
			IList list = Bookmarks() ?? Array.Empty<object>();
			for (int i = 0; i < Math.Min(list.Count, BookmarkKeys); i++)
			{
				if (list[i] is { } bookmark)
				{
					MenuFlyoutItem item = ViewItem(BookmarkName(bookmark), "\uE718", () => GoToBookmark(bookmark));
					item.KeyboardAcceleratorTextOverride = $"Ctrl+{i + 1}";
					_viewBookmarks.Items.Add(item);
				}
			}
			if (list.Count == 0)
			{
				_viewBookmarks.Items.Add(new MenuFlyoutItem { Text = L.T("Bookmark the places you edit often."), IsEnabled = false });
			}
			_viewBookmarks.Items.Add(new MenuFlyoutSeparator());
			_viewBookmarks.Items.Add(OpenPopup(list.Count > BookmarkKeys ? L.F("All {0} views…", list.Count) : L.T("Save or find a view…"), () => ToolbarCompact.Camera));
		}
	}

	// ---- Checks by capture ---------------------------------------------------------------------------------

	private static MenuFlyoutSubItem? _checkMode, _checkEffects;

	// NCWE_MENU_OPEN=viewmenu-mode|viewmenu-effects|worldmenu: the menu bar's View (with a submenu) or World
	// opened through its automation peer, as a screen reader would, for a check by capture.
	private static bool CheckViewMenu(string? state)
	{
		if (state is not ("viewmenu-mode" or "viewmenu-effects" or "worldmenu"))
		{
			return false;
		}
		Later(() => Guard("view menu check", () =>
		{
			_window!.Activate();
			var bar = _studio!.Window.MainMenu;
			MenuBarItem menu = state == "worldmenu"
				? bar.Items.First(i => i.Items.Contains(_studio.Window.NightMenu))
				: bar.Items.First(i => i.Items.Contains(_studio.Window.WireframeMenu));
			Expand(menu);
			MenuFlyoutSubItem? sub = state == "viewmenu-mode" ? _checkMode : state == "viewmenu-effects" ? _checkEffects : null;
			Later(() => Guard("view submenu check", () =>
			{
				if (sub != null)
				{
					Expand(sub);
				}
				Later(() => { StudioLog.Info(Part, "popup open for a check: " + state); Later(() => _ = CheckCapture.Run(bar, state!), TimeSpan.FromSeconds(1)); }, TimeSpan.FromMilliseconds(600));
			}), TimeSpan.FromMilliseconds(700));
		}), TimeSpan.FromSeconds(3));
		return true;
	}

	private static void Expand(UIElement element)
	{
		AutomationPeer? peer = FrameworkElementAutomationPeer.FromElement(element) ?? FrameworkElementAutomationPeer.CreatePeerForElement(element);
		if (peer?.GetPattern(PatternInterface.ExpandCollapse) is IExpandCollapseProvider expand)
		{
			expand.Expand();
		}
		else
		{
			StudioLog.Warn(Part, $"no expand pattern on {element.GetType().Name} for a check");
		}
	}
}
