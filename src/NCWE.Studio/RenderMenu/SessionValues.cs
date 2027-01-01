// SPDX-License-Identifier: GPL-3.0-only
// The render menu shows what the renderer really draws. An MCP call
// (view_settings, studio_command) or a test may set a value the menu did not set. Once at start, and after each
// Studio command (RenderSettings.Applied, raised as a command starts and posted to the UI thread so that it reads
// after the command), PullLive reads the renderer's live values into the menu's state (MenuState.Take): the
// toolbar's View, Effects, Performance and Snapping buttons, and any of their popups that is open, then show them. A value that differs from the saved menu
// only for this session carries an amber dot, on its row and on its toolbar button. The row's dot says it is not
// saved; a click on it keeps the value for the next launches or goes back to the saved one. Save() never writes
// such a value unless the user keeps it or sets it in the menu.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using NCWE.Core;
using NCWE.Render;

namespace NCWE.Studio;

public static partial class RenderMenu
{
	private static readonly Windows.UI.Color SessionAmber = Windows.UI.Color.FromArgb(0xFF, 0xFF, 0xB8, 0x4D);

	// Each popup row that shows an option: its grid, the options it shows, and what applies them again.
	private sealed record Marked(Grid Row, List<string> Names, Action Reapply, Button Dot)
	{
		// The tooltip last set, so that it is set again only when it changes.
		public string Tip = "";
	}

	private static readonly Dictionary<Grid, Marked> MarkedRows = new();

	// The popups whose controls follow the live values while they are open.
	private static readonly List<(Flyout Flyout, Action Sync)> Watched = new();

	// The toolbar button of each group of options, by the action that applies them.
	private static readonly Dictionary<Action, HashSet<string>> Groups = new();

	private static readonly Dictionary<FrameworkElement, Ellipse> ButtonDots = new();

	private static readonly Dictionary<FrameworkElement, string> ButtonTips = new();

	// The UI thread, where a read after a command runs; and whether one is already posted.
	private static System.Threading.SynchronizationContext? _ui;

	private static bool _pullPosted;

	// The session values last written to the log, so that a change is logged once.
	private static string _sessionShown = "";

	// Set a moment after the start has applied the saved menu: before it, the renderer holds Studio's defaults.
	private static bool _liveReady;

	private static readonly Action EffectsBack = () => { ApplyEffects(); UpdateLabels(); };

	private static readonly Action PerfBack = () =>
	{
		FramePacer.LimitOn = _s.LimitOn;
		FramePacer.LimitFps = _s.LimitFps;
		FramePacer.Background = _s.Background;
		D3DRenderer.IdleFps = Math.Clamp(_s.IdleFps, 0, 60);
		D3DRenderer.MotionFps = Math.Clamp(_s.MotionFps, 0, 120);
		D3DRenderer.LightGrid = _s.LightGrid;
		UpdateLabels();
	};

	private static readonly Action SnapBack = () => ApplySnap();

	// The controls whose row is not found yet: WinUI links a popup's controls to their rows once the popup shows.
	private static readonly List<(FrameworkElement Control, string Name, Action Reapply)> Pending = new();

	// A control of a popup shows an option: its row gets the session dot, found when the popup first opens.
	private static void Bind(FrameworkElement control, string name, Action reapply)
	{
		if (!Groups.TryGetValue(reapply, out HashSet<string>? group))
		{
			Groups[reapply] = group = new HashSet<string>();
		}
		group.Add(name);
		Pending.Add((control, name, reapply));
	}

	private static void ResolvePending()
	{
		for (int i = Pending.Count - 1; i >= 0; i--)
		{
			(FrameworkElement control, string name, Action reapply) = Pending[i];
			if (!control.IsLoaded)
			{
				continue;
			}
			Pending.RemoveAt(i);
			if (RowOf(control) is not Grid row)
			{
				StudioLog.Warn(Part, $"session mark: no row for {name}");
				continue;
			}
			if (MarkedRows.TryGetValue(row, out Marked? marked))
			{
				marked.Names.Add(name);
				continue;
			}
			var dot = new Button
			{
				Width = 18,
				Height = 18,
				Padding = new Thickness(0),
				BorderThickness = new Thickness(0),
				Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)),
				VerticalAlignment = VerticalAlignment.Center,
				Visibility = Visibility.Collapsed,
				Content = new Ellipse { Width = 8, Height = 8, Fill = new SolidColorBrush(SessionAmber) },
			};
			Grid.SetColumn(dot, 2);
			row.Children.Add(dot);
			var made = new Marked(row, new List<string> { name }, reapply, dot);
			MarkedRows[row] = made;
			dot.Click += (_, _) => Guard("session value", () => SessionFlyout(made).ShowAt(dot));
		}
	}

	// The row of Row(): the five-column grid the control, or the panel that holds it, sits in.
	private static Grid? RowOf(FrameworkElement control)
	{
		for (DependencyObject? e = control; e != null; e = (e as FrameworkElement)?.Parent ?? VisualTreeHelper.GetParent(e))
		{
			if (e is Grid { ColumnDefinitions.Count: 5 } grid)
			{
				return grid;
			}
		}
		return null;
	}

	private static void Watch(Flyout flyout, Action sync)
	{
		Watched.Add((flyout, sync));
		flyout.Opened += (_, _) => Later(() => Guard("session marks", RefreshMarks));
	}

	private static MenuFlyout SessionFlyout(Marked marked)
	{
		string[] names = marked.Names.Where(_s.Session.ContainsKey).ToArray();
		var menu = new MenuFlyout();
		var keep = new MenuFlyoutItem { Text = L.T("Keep for the next launches"), Icon = new FontIcon { Glyph = "" } };
		keep.Click += (_, _) => Guard("keep session value", () =>
		{
			Array.ForEach(names, _s.Keep);
			StudioLog.Info(Part, "session values kept: " + string.Join(", ", names));
			AfterSessionChange();
		});
		var back = new MenuFlyoutItem { Text = L.F("Back to the saved value ({0})", string.Join(", ", names.Select(SavedText))), Icon = new FontIcon { Glyph = "" } };
		back.Click += (_, _) => Guard("drop session value", () =>
		{
			Array.ForEach(names, _s.Drop);
			if (names.Contains(nameof(MenuState.Level)) && _s.Level >= 0)
			{
				ApplyLevel(_s.Level);
			}
			marked.Reapply();
			StudioLog.Info(Part, "session values dropped: " + string.Join(", ", names));
			AfterSessionChange();
		});
		menu.Items.Add(keep);
		menu.Items.Add(back);
		return menu;
	}

	private static void AfterSessionChange()
	{
		foreach ((Flyout flyout, Action sync) in Watched.Where(w => w.Flyout.IsOpen))
		{
			sync();
		}
		RefreshResets();
		RefreshMarks();
	}

	// An option's saved value as its row shows it.
	private static string SavedText(string name) => _s.SavedValue(name) switch
	{
		bool b => OnOff(b),
		float f => f.ToString("0.##", CultureInfo.CurrentCulture),
		double d => d.ToString("0.##", CultureInfo.CurrentCulture),
		int i when name == nameof(MenuState.Level) => i >= 0 && i < Quality.Levels.Length ? LevelName(Quality.Levels[i].Name) : LevelName("Custom"),
		int i when name == nameof(MenuState.ScreenReflections) => SsrName(i),
		int i when name == nameof(MenuState.AmbientOcclusion) => AoName(i),
		int i when name == nameof(MenuState.ShadowMeshQuality) => ShadowMeshName(i),
		int i when name == nameof(MenuState.GlobalIllumination) => GiName(i),
		int i when name == nameof(MenuState.Weather) => WeatherName(i),
		string mode when name == nameof(MenuState.Mode) => Modes.FirstOrDefault(m => m.Id == mode) is { } m ? ModeName(m) : mode,
		BackgroundRate rate => BackgroundName(rate),
		null => "-",
		var other => other.ToString() ?? "-",
	};

	// Subscribed once at attach; the first read follows the start (ApplyAtStart sets _liveReady, then calls it).
	private static void StartLiveWatch()
	{
		_ui = System.Threading.SynchronizationContext.Current;
		if (_ui == null)
		{
			StudioLog.Warn(Part, "live state: no UI synchronization context, the menu reads the renderer at start only");
		}
		RenderSettings.Applied += () =>
		{
			if (_pullPosted || _ui == null)
			{
				return;
			}
			_pullPosted = true;
			// A short debounce on the UI thread: a command that Studio finishes in a later turn has applied, and a
			// burst of commands is read once.
			_ui.Post(_ => Later(() => Guard("live state", () => { _pullPosted = false; LiveRefresh(); }), TimeSpan.FromMilliseconds(200)), null);
		};
	}

	// One read of the live values, and what follows when one changed.
	private static void LiveRefresh()
	{
		if (!PullLive())
		{
			return;
		}
		UpdateLabels();
		foreach ((Flyout flyout, Action sync) in Watched.Where(w => w.Flyout.IsOpen))
		{
			sync();
		}
		RefreshResets();
		RefreshMarks();
	}

	// The renderer's live values into the menu's state. True when one changed what the menu shows.
	internal static bool PullLive()
	{
		if (!_liveReady || _studio?.Renderer is not D3DRenderer r || AssetsModeOpen)
		{
			return false;
		}
		bool changed = false;
		void T(string name, object? live) => changed |= _s.Take(name, live);
		T(nameof(MenuState.Mode), LiveMode(r));
		// The effects draw in the game render only: in the work view the renderer holds Studio's own picture.
		if (_s.Mode == "rendered")
		{
			T(nameof(MenuState.FogVolumes), FogFeedState.Enabled);
			T(nameof(MenuState.AutoExposure), D3DRenderer.AutoExposure);
			T(nameof(MenuState.FogDensity), D3DRenderer.FogGain);
			T(nameof(MenuState.FogLights), D3DRenderer.FogLights);
			T(nameof(MenuState.FogLightGain), D3DRenderer.FogLightGain);
			T(nameof(MenuState.FogShadows), D3DRenderer.FogShadows);
			T(nameof(MenuState.ExposureEv), D3DRenderer.ExposureEv);
			T(nameof(MenuState.AutoInterior), D3DRenderer.AutoInterior);
			T(nameof(MenuState.LightChannels), D3DRenderer.LightChannels);
			T(nameof(MenuState.Shadows), D3DRenderer.Shadows);
			T(nameof(MenuState.LightUnits), D3DRenderer.LightUnits);
			T(nameof(MenuState.LightShapes), D3DRenderer.LightShapes);
			T(nameof(MenuState.ShadowSoftness), D3DRenderer.ShadowSoftness);
			T(nameof(MenuState.Holograms), D3DRenderer.HologramsOn);
			T(nameof(MenuState.HologramStrength), D3DRenderer.HologramStrength);
			T(nameof(MenuState.Bloom), D3DRenderer.Bloom);
			T(nameof(MenuState.BloomIntensity), D3DRenderer.BloomIntensity);
			T(nameof(MenuState.LightUnitScale), D3DRenderer.LightUnitScale);
			T(nameof(MenuState.Hour), D3DRenderer.Hour ?? _s.Hour);
			T(nameof(MenuState.GameFogStrength), D3DRenderer.GameFogStrength);
			T(nameof(MenuState.SunShadows), D3DRenderer.SunShadows);
			T(nameof(MenuState.SkyOcclusion), D3DRenderer.SkyOcclusion);
			T(nameof(MenuState.GameGrade), GradeState.On);
			T(nameof(MenuState.AreaSpecular), D3DRenderer.AreaSpecular);
			T(nameof(MenuState.RoomEnvironment), D3DRenderer.RoomEnvironment);
			T(nameof(MenuState.EmissiveLights), EmissiveLights.Enabled);
			T(nameof(MenuState.ScreenReflections), D3DRenderer.ScreenReflectionQuality);
			T(nameof(MenuState.AmbientOcclusion), D3DRenderer.AmbientOcclusionLevel);
			T(nameof(MenuState.AoAreas), AmbientOcclusionAreaState.On);
			T(nameof(MenuState.GlobalIllumination), D3DRenderer.GlobalIlluminationLevel);
			T(nameof(MenuState.GiStrength), D3DRenderer.GlobalIlluminationStrength);
			T(nameof(MenuState.GiLamps), D3DRenderer.GlobalIlluminationLamps);
			T(nameof(MenuState.ShadowMeshQuality), D3DRenderer.ShadowMeshQuality);
			T(nameof(MenuState.ReflectionProbes), D3DRenderer.ReflectionProbes);
		}
		T(nameof(MenuState.AnimateMaterials), D3DRenderer.AnimateMaterials);
		T(nameof(MenuState.Weather), D3DRenderer.Weather);
		T(nameof(MenuState.RoomEnvironmentGain), D3DRenderer.RoomEnvironmentGain);
		T(nameof(MenuState.EmissiveScreens), EmissiveLights.Screens);
		T(nameof(MenuState.EmissiveLargeSigns), EmissiveLights.LargeSigns);
		T(nameof(MenuState.EmissiveSmallSigns), EmissiveLights.SmallSigns);
		T(nameof(MenuState.EmissiveHolograms), EmissiveLights.HologramLights);
		T(nameof(MenuState.EmissiveLightGain), EmissiveLights.Gain);
		T(nameof(MenuState.EmissiveLightMax), EmissiveLights.Max);
		T(nameof(MenuState.ReflectionStrength), D3DRenderer.ReflectionStrength);
		T(nameof(MenuState.ProbeAmbient), D3DRenderer.ProbeAmbientLight);
		T(nameof(MenuState.IdleFps), D3DRenderer.IdleFps);
		T(nameof(MenuState.MotionFps), D3DRenderer.MotionFps);
		T(nameof(MenuState.LightGrid), D3DRenderer.LightGrid);
		T(nameof(MenuState.Background), FramePacer.Background);
		T(nameof(MenuState.LimitOn), FramePacer.LimitOn);
		T(nameof(MenuState.LimitFps), FramePacer.LimitFps);
		T(nameof(MenuState.SnapGrid), Snapping.Grid);
		T(nameof(MenuState.SnapObjects), Snapping.ObjectSnap);
		T(nameof(MenuState.SnapSurface), Snapping.Surface);
		T(nameof(MenuState.MoveStep), Snapping.TranslateStep);
		T(nameof(MenuState.TurnStep), Snapping.RotateStep);
		T(nameof(MenuState.ScaleStep), Snapping.ScaleStep);
		T(nameof(MenuState.PrecisionFactor), Snapping.PrecisionFactor);
		T(nameof(MenuState.DefaultCollision), NCWE.Studio.DefaultCollision.Enabled);
		T(nameof(MenuState.SnapReach), Snapping.Reach);
		// Last: the level these values and Studio's material range and texture size match, or Custom.
		int level = LiveLevel(r);
		T(nameof(MenuState.Level), level);
		if (level >= 0)
		{
			T(nameof(MenuState.LastLevel), level);
		}
		return changed;
	}

	// The view mode the renderer draws: the game render, else Studio's shading, wireframe, night and materials.
	private static string LiveMode(D3DRenderer r)
	{
		if (D3DRenderer.GameRender)
		{
			return "rendered";
		}
		if (r.Wireframe)
		{
			return "wireframe_see_through";
		}
		if (D3DRenderer.WireOverlay)
		{
			return "wireframe_solid";
		}
		return r.Shading switch
		{
			SceneShading.Tinted => "tint_by_resource",
			SceneShading.NodeType => "colour_by_node_type",
			SceneShading.Clay => r.NightPreview ? "lights_only" : "clay",
			_ => r.MaterialRange > 0f ? "textured" : "flat_colours",
		};
	}

	// The quality level whose values the menu and Studio's materials hold, or -1 (Custom). A mode without game
	// materials keeps no material range in the renderer: the range then matches any level.
	private static int LiveLevel(D3DRenderer r)
	{
		QualityLevel? match = Quality.Levels.FirstOrDefault(q => (r.MaterialRange <= 0f || Math.Abs(q.MaterialRange - r.MaterialRange) < 0.5f) && q.TextureLimit == r.TextureLimit && q.Matches(_s));
		return match == null ? -1 : Array.IndexOf(Quality.Levels, match);
	}

	// The amber dots: on each row whose option is set for this session only, and on its toolbar button.
	private static void RefreshMarks()
	{
		ResolvePending();
		foreach (Marked marked in MarkedRows.Values)
		{
			string[] names = marked.Names.Where(_s.Session.ContainsKey).ToArray();
			marked.Dot.Visibility = names.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
			string tip = names.Length == 0 ? "" : L.F("Set for this session by an MCP call or a test, not saved. Saved: {0}. Click to keep it or go back.", string.Join(", ", names.Select(SavedText)));
			if (tip != marked.Tip)
			{
				marked.Tip = tip;
				ToolTipService.SetToolTip(marked.Dot, tip.Length == 0 ? null : tip);
			}
		}
		string shown = string.Join(", ", _s.Session.Keys.OrderBy(k => k)) + $" | {MarkedRows.Values.Count(m => m.Dot.Visibility == Visibility.Visible)} rows marked of {MarkedRows.Count}";
		if (shown != _sessionShown)
		{
			_sessionShown = shown;
			StudioLog.Info(Part, "session values (not saved): " + shown);
		}
		ButtonDot(_viewButton, new HashSet<string> { nameof(MenuState.Mode) });
		ButtonDot(_fxButton, Groups.GetValueOrDefault(EffectsBack));
		ButtonDot(_perfButton, Groups.GetValueOrDefault(PerfBack));
		ButtonDot(_snapButton, Groups.GetValueOrDefault(SnapBack));
	}

	private static void ButtonDot(DropDownButton? button, HashSet<string>? names)
	{
		if (button?.Content is not Panel panel || names == null)
		{
			return;
		}
		string[] session = names.Where(_s.Session.ContainsKey).ToArray();
		if (!ButtonDots.TryGetValue(button, out Ellipse? dot))
		{
			if (session.Length == 0)
			{
				return;
			}
			dot = new Ellipse { Width = 7, Height = 7, Fill = new SolidColorBrush(SessionAmber), VerticalAlignment = VerticalAlignment.Center };
			panel.Children.Add(dot);
			ButtonDots[button] = dot;
		}
		dot.Visibility = session.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
		string tip = session.Length == 0 ? ""
			: session.Length == 1 ? L.T("1 value set for this session by an MCP call or a test, not saved. Open the popup to keep it or go back.")
			: L.F("{0} values set for this session by an MCP call or a test, not saved. Open the popup to keep them or go back.", session.Length);
		if (ButtonTips.GetValueOrDefault(button) != tip)
		{
			ButtonTips[button] = tip;
			ToolTipService.SetToolTip(dot, tip.Length == 0 ? null : tip);
		}
	}
}
