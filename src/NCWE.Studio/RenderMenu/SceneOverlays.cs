// SPDX-License-Identifier: GPL-3.0-only
//   it; each already has a session flag. Collision and Navigation are Studio's own View items, moved here with their
//   ShowInteriors and ShowZones. Under them, the game's render volumes (GameVolumes.cs): fog boxes,
//   reflection boxes, GI volumes, light channels, performance areas, with their fill, labels and range, through
//   view_settings keys.
//   All off by default, saved with the menu.
//   volumes.mode on; picking any of Studio's layers turns it off. A launch starts without it.
using System;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

public static partial class RenderMenu
{
	private static readonly (string Key, Func<string> Text, string Glyph, Func<bool> Get, Action<bool> Set)[] VolumeOverlays =
	{
		("fog_boxes", () => L.T("Fog volumes and height fog areas"), "", () => _s.OverlayFogBoxes, v => _s.OverlayFogBoxes = v),
		("reflection_boxes", () => L.T("Reflection probe boxes"), "", () => _s.OverlayReflectionBoxes, v => _s.OverlayReflectionBoxes = v),
		("gi_volumes", () => L.T("GI volumes"), "", () => _s.OverlayGiVolumes, v => _s.OverlayGiVolumes = v),
		("light_channels", () => L.T("Light channel volumes"), "", () => _s.OverlayLightChannels, v => _s.OverlayLightChannels = v),
		("performance_areas", () => L.T("Performance areas"), "\uE9D9", () => _s.OverlayPerformanceAreas, v => _s.OverlayPerformanceAreas = v),
	};

	private static readonly int[] VolumeRanges = { 50, 100, 150, 250, 400 };

	private static RadioMenuFlyoutItem? _volumesItem;

	private static bool _volumesMode, _settingLayer;

	private static MenuFlyoutSubItem SceneOverlaySubmenu(MenuBarItem view)
	{
		MenuFlyoutSubItem sub = ViewSub(L.T("Show in the scene"), "");
		foreach (ToggleMenuFlyoutItem item in new[] { _studio!.Window.CollisionMenu, _studio.Window.NavigationMenu })
		{
			string name = item.Name;
			if (Holder(view.Items, item) is { } holder)
			{
				holder.Remove(item);
				sub.Items.Add(item);
			}
			else
			{
				StudioLog.Warn(Part, $"show in the scene: Studio's {name} is not in View, left where it is");
			}
		}
		if (_studio!.Window.CollisionMenu is ToggleMenuFlyoutItem collision)
		{
			ToolTipService.SetToolTip(collision, L.T("Collision shapes around the camera. They are built again as the camera moves, which costs time on large scenes."));
		}
		sub.Items.Add(ViewToggle(L.T("Occluders"), "", () => _s.OverlayOccluders, v => { _s.OverlayOccluders = v; ApplySceneOverlays(); }));
		sub.Items.Add(ViewToggle(L.T("Interiors"), "", () => _s.OverlayInteriors, v => { _s.OverlayInteriors = v; ApplySceneOverlays(); }));
		sub.Items.Add(ViewToggle(L.T("Zones"), "", () => _s.OverlayZones, v => { _s.OverlayZones = v; ApplySceneOverlays(); }));
		sub.Items.Add(new MenuFlyoutSeparator());
		foreach (var o in VolumeOverlays)
		{
			sub.Items.Add(ViewToggle(o.Text(), o.Glyph, o.Get, v => { o.Set(v); ApplyVolumes(); }));
		}
		sub.Items.Add(new MenuFlyoutSeparator());
		ToggleMenuFlyoutItem coverage = ViewToggle(L.T("What each probe lights"), "\uE790", () => _s.OverlayProbeCoverage, v => { _s.OverlayProbeCoverage = v; ApplyVolumes(); });
		ToolTipService.SetToolTip(coverage, L.T("Paints each surface with the colour of the reflection probe that gives it ambient light. Stripes: two probes mix there. Red: no probe."));
		sub.Items.Add(coverage);
		sub.Items.Add(new MenuFlyoutSeparator());
		sub.Items.Add(ViewToggle(L.T("Fill the volumes"), "", () => _s.VolumesFill, v => { _s.VolumesFill = v; ApplyVolumes(); }));
		sub.Items.Add(ViewToggle(L.T("Volume labels"), "", () => _s.VolumesLabels, v => { _s.VolumesLabels = v; ApplyVolumes(); }));
		MenuFlyoutSubItem range = ViewSub(L.T("Volumes within"), "");
		foreach (int metres in VolumeRanges)
		{
			var item = new RadioMenuFlyoutItem { Text = $"{metres} m", GroupName = "ncwe-volume-range", IsChecked = metres == _s.VolumesRange };
			item.Click += (_, _) => Change("volume range", () => { _s.VolumesRange = metres; ApplyVolumes(); });
			range.Items.Add(item);
		}
		sub.Items.Add(range);
		return sub;
	}

	// The list that holds an item, in a menu or one of its submenus.
	private static System.Collections.Generic.IList<MenuFlyoutItemBase>? Holder(System.Collections.Generic.IList<MenuFlyoutItemBase> items, MenuFlyoutItemBase item)
	{
		if (items.Contains(item))
		{
			return items;
		}
		foreach (MenuFlyoutSubItem sub in items.OfType<MenuFlyoutSubItem>())
		{
			if (Holder(sub.Items, item) is { } found)
			{
				return found;
			}
		}
		return null;
	}

	// The saved switches, into Studio's session and the renderer: at start and after each change.
	private static void ApplySceneOverlays()
	{
		if (_studio?.Window.Session is not { } session)
		{
			return;
		}
		if (_studio.Window.ShowOccludersBox is CheckBox box && box.IsChecked != _s.OverlayOccluders)
		{
			box.IsChecked = _s.OverlayOccluders;
			_studio.Window.OnShowOccludersBox(box, new RoutedEventArgs());
		}
		session.ShowInteriors = _s.OverlayInteriors;
		session.ShowZones = _s.OverlayZones;
		ApplyVolumes();
	}

	// The render volumes' switches go through view_settings, as an MCP call would send them.
	private static void ApplyVolumes()
	{
		string overlays = string.Join(",", VolumeOverlays.Select(o => $"\"{o.Key}\":{(o.Get() ? "true" : "false")}"));
		string json = $"{{\"op\":\"api.view\",\"overlay\":{{{overlays},\"probe_coverage\":{(_s.OverlayProbeCoverage ? "true" : "false")}}},\"volumes\":{{\"mode\":{(_volumesMode ? "true" : "false")},\"fill\":{(_s.VolumesFill ? "true" : "false")},\"labels\":{(_s.VolumesLabels ? "true" : "false")},\"range\":{Math.Clamp(_s.VolumesRange, 50, 400).ToString(CultureInfo.InvariantCulture)}}}}}";
		using JsonDocument command = JsonDocument.Parse(json);
		RenderSettings.Apply(command.RootElement);
	}

	private static void AttachVolumesMode()
	{
		var zone = _studio!.Window.ZoneLayerButton;
		var scene = _studio.Window.SceneLayerButton;
		if (_studio.Window.LayerButton.Flyout is not MenuFlyout flyout || !flyout.Items.Contains(zone))
		{
			StudioLog.Warn(Part, "render volumes mode not added: Studio's layer menu is not where it was");
			return;
		}
		_volumesItem = new RadioMenuFlyoutItem { Text = L.T("Render volumes"), GroupName = zone.GroupName, Icon = new FontIcon { Glyph = "" } };
		ToolTipService.SetToolTip(_volumesItem, L.T("The game's render volumes: fog, reflection probes, GI, light channels. Pick one by its icon or a face, move, turn or scale it; its fields are read-only."));
		flyout.Items.Insert(flyout.Items.IndexOf(zone) + 1, _volumesItem);
		_volumesItem.Click += (_, _) => Guard("render volumes mode", () => SetVolumesMode(true));
		// Any of Studio's layers checked, by a click, a key or MCP, ends the mode.
		MainWindow w = _studio.Window;
		foreach (RadioMenuFlyoutItem item in new[] { w.SceneLayerButton, w.CollisionLayerButton, w.OcclusionLayerButton, w.NavigationLayerButton, w.InteriorLayerButton, w.ZoneLayerButton })
		{
			item.RegisterPropertyChangedCallback(ToggleMenuFlyoutItem.IsCheckedProperty, (_, _) =>
			{
				if (item.IsChecked && _volumesMode && !_settingLayer)
				{
					Guard("render volumes mode", () => SetVolumesMode(false));
				}
			});
		}
		StudioLog.Info(Part, "render volumes mode in the SCENE menu, after Zones");
	}

	private static void SetVolumesMode(bool on)
	{
		_volumesMode = on;
		if (on)
		{
			// Studio's Scene layer: the volumes are picked and edited like objects.
			_settingLayer = true;
			try
			{
				_studio!.Window.SetLayer(StudioSession.EditLayer.Scene);
			}
			finally
			{
				_settingLayer = false;
			}
			_volumesItem!.IsChecked = true;
			_studio.Window.LayerButtonIcon.Glyph = "";
			_studio.Window.LayerButtonText.Text = L.T("Render volumes");
		}
		else
		{
			_volumesItem!.IsChecked = false;
		}
		ApplyVolumes();
		StudioLog.Info(Part, "render volumes mode " + (on ? "on" : "off"));
	}
}
