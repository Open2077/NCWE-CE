// SPDX-License-Identifier: GPL-3.0-only
// The render menu drives Studio's own view state through Studio's own controls and handlers on MainWindow. Each
// change therefore keeps Studio's menus, its saved settings and its MCP replies in step, as if the user had used
// the View and World menus.
using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Viewport;

namespace NCWE.Studio;

internal sealed class StudioBridge
{
	private readonly MainWindow _window;

	public StudioBridge(MainWindow mainWindow)
	{
		_window = mainWindow;
	}

	// MainWindow.Controller -> ViewportController.Renderer. Null before the 3D view exists.
	public D3DRenderer? Renderer => _window.Controller?.Renderer;

	// MainWindow itself.
	public MainWindow Window => _window;

	// Studio's View and World menu toggles the render menu drives, by the item's name, with the click handler Studio gives it.
	private (ToggleMenuFlyoutItem Item, RoutedEventHandler? Handler) Switch(string item) => item switch
	{
		"AtmosphereMenu" => (_window.AtmosphereMenu, _window.OnAtmosphereMenu),
		"CollisionMenu" => (_window.CollisionMenu, null),
		"DecalsMenu" => (_window.DecalsMenu, _window.OnDecalsMenu),
		"DoorIconsMenu" => (_window.DoorIconsMenu, _window.OnDoorIconsMenu),
		"GameFacesMenu" => (_window.GameFacesMenu, _window.OnGameFacesMenu),
		"MarkersMenu" => (_window.MarkersMenu, _window.OnMarkersMenu),
		"NavigationMenu" => (_window.NavigationMenu, null),
		"PlayEffectsMenu" => (_window.PlayEffectsMenu, _window.OnPlayEffectsMenu),
		"PreflightMenu" => (_window.PreflightMenu, _window.OnPreflightMenu),
		"ProjectIconsMenu" => (_window.ProjectIconsMenu, null),
		"SurfacesMenu" => (_window.SurfacesMenu, _window.OnSurfacesMenu),
		"WireframeMenu" => (_window.WireframeMenu, _window.OnWireframeMenu),
		_ => throw new ArgumentException("not one of the menu toggles the render menu drives: " + item, nameof(item)),
	};

	// The menu item itself.
	public ToggleMenuFlyoutItem MenuItem(string item) => Switch(item).Item;

	// A toggle of Studio's menus set to a value, then its own handler, as a click would.
	public void Toggle(string item, bool on)
	{
		(ToggleMenuFlyoutItem menu, RoutedEventHandler? handler) = Switch(item);
		if (menu.IsChecked != on)
		{
			menu.IsChecked = on;
			(handler ?? throw new ArgumentException(item + " has no handler the render menu calls", nameof(item)))(menu, new RoutedEventArgs());
		}
	}

	public bool IsChecked(string item) => Switch(item).Item.IsChecked;

	// View > Shading: ShadeMaterial, ShadeTinted, ShadeClay, ShadeType (tags Material, Tinted, Clay, NodeType).
	public void Shading(string item)
	{
		RadioMenuFlyoutItem radio = item switch
		{
			"ShadeMaterial" => _window.ShadeMaterial,
			"ShadeTinted" => _window.ShadeTinted,
			"ShadeClay" => _window.ShadeClay,
			"ShadeType" => _window.ShadeType,
			_ => throw new ArgumentException("not a shading item: " + item, nameof(item)),
		};
		radio.IsChecked = true;
		_window.OnShadingMenu(radio, new RoutedEventArgs());
	}

	public void Wireframe(bool on) => Toggle("WireframeMenu", on);

	public void Night(bool on) => _window.SetNight(on);

	// Toolbar > Materials: game materials on or off, their distance, the texture size.
	public void Materials(bool on, float? range = null, int? textureLimit = null) => _window.SetMaterials(on, range, textureLimit);

	public static void HideToolbarButton(FrameworkElement button)
	{
		button.Visibility = Visibility.Collapsed;
	}
}
