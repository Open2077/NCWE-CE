// SPDX-License-Identifier: GPL-3.0-only
// The render options menu. Three buttons end the viewport toolbar:
// View mode (one choice), Effects (one switch per effect) and Performance (quality level, frame rate).
// They replace the toolbar's Wireframe, Sky and Materials buttons, which are hidden: the View and World
// menus keep their entries, and both paths drive the same state through Studio's own handlers.
// MainWindow's constructor calls Attach(this); OnPreviewKeyDown calls HandleKey(e)
// first (Alt+digit picks a view mode before Studio reads the digit as a tool).
// Two modes: the game render (hour, weather, the game's effects by quality level) and the work
// view (Studio's shading, its sun and fog, no game effect). The game render sets D3DRenderer.GameRender, which
// lights the scene as the game does at the hour; the old day/night switch is gone.
// "Interiors like the game (auto)" drives D3DRenderer.AutoInterior.
// "Wireframe on solid" drives D3DRenderer.WireOverlay, its range in Camera > Display.
// "Animate holograms and textures" drives D3DRenderer.AnimateMaterials in every mode.
// "Bloom" and its intensity drive D3DRenderer.Bloom and BloomIntensity, on from High.
// The game fog is always drawn in the game render; its strength and "Weather" drive GameFogStrength and Weather.
// Not built yet in the renderer, shown disabled with that reason: clouds,
// the sun's shadows and the Auto quality.
// "Shadows of the lights" drives D3DRenderer.Shadows, "Rays through the fog"
// D3DRenderer.FogShadows and Performance's "FPS when idle" D3DRenderer.IdleFps.
using System;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Globalization.NumberFormatting;
using Windows.System;
using NCWE.Core;
using NCWE.Render;

namespace NCWE.Studio;

internal sealed record ViewMode(string Id, string Name, string Qualifier, string Glyph, int Key, string? NotBuilt = null);

public static partial class RenderMenu
{
	private const string Part = "menu";

	private static string NotBuilt => L.T("Not built yet");

	private static readonly ViewMode[] Modes =
	{
		new("rendered", "Game render", "hour, weather, effects", "\uE706", 4),
		new("textured", "Textured", "flat light", "\uE91B", 3),
		new("lights_only", "Lights only", "no textures", "\uEA80", 6),
		new("clay", "Clay", "no textures", "\uF158", 5),
		new("flat_colours", "Flat colours", "textures freed", "\uEA3A", 7),
		new("wireframe_solid", "Wireframe on solid", "", "\uE81E", 1),
		new("wireframe_see_through", "Wireframe", "", "\uE80A", 2),
		new("tint_by_resource", "Tint by resource", "", "\uE771", 0),
		new("colour_by_node_type", "Colour by node type", "", "\uE8A9", 0),
	};

	private static StudioBridge? _studio;

	private static Window? _window;

	private static MenuState _s = new();

	private static bool _started, _syncing;

	private static FontIcon? _modeIcon;

	private static TextBlock? _modeText, _perfText;

	private static ToolbarWrap? _wrap;

	private static DropDownButton? _viewButton, _fxButton, _perfButton;

	private static StackPanel? _toolbarItems;

	private static readonly StackPanel StreamingSlot = new() { VerticalAlignment = VerticalAlignment.Center };

	private static TextBlock? _fxText;

	[DllImport("user32.dll")]
	private static extern short GetKeyState(int key);

	// Called at the end of MainWindow's constructor.
	public static void Attach(MainWindow mainWindow)
	{
		// Studio's toolbar is normally in its window by then. On a start where it is not yet (its controls exist but
		// have no parent), the menu attaches when the toolbar's anchor joins the window: its Loaded event, once.
		try
		{
			if (mainWindow.WireframeButton is FrameworkElement anchor
				&& anchor.Parent is not Panel)
			{
				StudioLog.Info(Part, "Studio's toolbar is not in its window yet: the render menu attaches when it loads");
				RoutedEventHandler? once = null;
				once = (_, _) =>
				{
					anchor.Loaded -= once;
					StudioLog.Info(Part, "Studio's toolbar loaded: the render menu attaches now");
					AttachNow(mainWindow);
				};
				anchor.Loaded += once;
				return;
			}
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "render menu: Studio's toolbar not checked before the attach", ex);
		}
		AttachNow(mainWindow);
	}

	private static void AttachNow(MainWindow mainWindow)
	{
		try
		{
			_window = (Window)mainWindow;
			_studio = new StudioBridge(mainWindow);
			_s = MenuState.Load();
			// A launch never opens in Rendered, even closed in it, as in Unreal: every launch starts in
			// Textured, and the user picks the mode again.
			_s.Mode = MenuState.StartMode;
			// The start mode is the menu's own rule, not a value of this session.
			if (_s.Saved != null)
			{
				_s.Saved.Mode = MenuState.StartMode;
			}
			FramePacer.LimitOn = _s.LimitOn;
			FramePacer.LimitFps = _s.LimitFps;
			FramePacer.Background = _s.Background;
			D3DRenderer.IdleFps = Math.Clamp(_s.IdleFps, 0, 60);
			D3DRenderer.MotionFps = Math.Clamp(_s.MotionFps, 0, 120);
			D3DRenderer.LightGrid = _s.LightGrid;
			D3DRenderer.SelectionTint = Math.Clamp(_s.SelectionTint, 0f, 1f);
			D3DRenderer.WireRange = Math.Clamp(_s.WireRange, 10f, 1000f);
			D3DRenderer.AnimateMaterials = _s.AnimateMaterials;
			FramePacer.Window = WinRT.Interop.WindowNative.GetWindowHandle(_window);
			FramePacer.Watch(_window);
			FramePacer.Startup = ApplyAtStart;
			_toolbarItems = _studio.Window.ToolbarItems;
			FrameworkElement anchor = _studio.Window.WireframeButton;
			Panel toolbar = anchor.Parent as Panel ?? throw new InvalidOperationException("WireframeButton has no panel parent");
			StudioBridge.HideToolbarButton(_studio.Window.WireframeButton);
			StudioBridge.HideToolbarButton(_studio.Window.AtmosphereButton);
			StudioBridge.HideToolbarButton(_studio.Window.MaterialsButton);
			toolbar.Children.Add(new Rectangle { Width = 1, Height = 20, Margin = new Thickness(4, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center, Fill = Brush("HairlineBrush") });
			toolbar.Children.Add(_viewButton = ViewButton());
			toolbar.Children.Add(_fxButton = Button("\uE890", _fxText = new TextBlock { Text = L.T("Effects") }, EffectsFlyout(), L.T("Effects of the preview: holograms, fog, light, exposure")));
			_perfText = new TextBlock();
			toolbar.Children.Add(_perfButton = Button("\uE9D9", _perfText, PerformanceFlyout(), L.T("Performance: render quality and frame rate")));
			// Room on one row: Fly/Walk as one toggle, speed and field of view in a Camera menu, the
			// streaming distance in Performance (ToolbarCompact.cs).
			ToolbarCompact.Apply(_studio, _studio.Window.ToolbarItems, StreamingSlot, Brush);
			ApplySnap();
			AttachSnap();
			AttachConsole();
			AttachMaterials();
			AttachLights();
			AttachLibraryDock();
			AttachSessionWatch();
			AttachHidden();
			AttachHeader();
			AttachPane();
			AttachAssets();
			_wrap = new ToolbarWrap(_studio.Window.ToolbarItems);
			ToolHeader.Start();
			AttachViewGizmo();
			StartLiveWatch();
			Guard("ready indicator", AttachReady);
			Guard("render volumes mode", AttachVolumesMode);
			UpdateLabels();
			StudioLog.Info(Part, $"render menu attached: mode {_s.Mode}, quality {Quality.Name(_s.Level)}, limit {(_s.LimitOn ? _s.LimitFps + " fps" : "off")}, background {_s.Background}");
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "render menu not attached: Studio keeps its own toolbar", ex);
		}
	}

	// The saved mode and effects, once the 3D view draws its first frame (before it, Studio's handlers do nothing).
	private static bool ApplyAtStart()
	{
		if (_started)
		{
			return true;
		}
		if (_studio?.Renderer == null)
		{
			return false;
		}
		_started = true;
		// The live values are read once the saved menu has reached the renderer.
		Later(() => Guard("live state", () => { _liveReady = true; LiveRefresh(); }), TimeSpan.FromSeconds(2));
		SetMode(Modes.FirstOrDefault(m => m.Id == _s.Mode && m.NotBuilt == null) ?? Modes[0], save: false);
		Guard("scene overlays", ApplySceneOverlays);
		// NCWE_MENU_STEPS="mode:clay,level:0,limit:30": a check of what the menu's choices do, read back
		// through view_settings and the log. Nothing of it is saved in the menu's settings.
		if (Environment.GetEnvironmentVariable("NCWE_MENU_STEPS") is { Length: > 0 } steps)
		{
			Later(() => Guard("check steps", () => RunSteps(steps)), TimeSpan.FromSeconds(3));
		}
		CheckSessionWindow(Environment.GetEnvironmentVariable("NCWE_MENU_OPEN"));
		CheckHidden(Environment.GetEnvironmentVariable("NCWE_MENU_OPEN"));
		// NCWE_MENU_OPEN=view|effects|perf opens that popup once Studio has drawn: a check by capture.
		DropDownButton? open = Environment.GetEnvironmentVariable("NCWE_MENU_OPEN") switch { "view" => _viewButton, "effects" => _fxButton, "perf" => _perfButton, "camera" => ToolbarCompact.Camera, "snap" => _snapButton, "console" => ConsoleButton, _ => null };
		// The log button has no popup while the Library dock shows the log in its own tab (LibraryDock.cs).
		if (open?.Flyout != null)
		{
			string state = Environment.GetEnvironmentVariable("NCWE_MENU_OPEN")!;
			open.Flyout.Opened += (_, _) =>
			{
				StudioLog.Info(Part, "popup open for a check: " + state);
				// After the screen capture of live_check.py (1.5 s after this line), the popups' own render.
				Later(() => _ = CheckCapture.Run(open, state), TimeSpan.FromSeconds(3));
				Later(() => Guard("popup scroll check", () => LogPopupScroll(open)), TimeSpan.FromSeconds(3));
			};
			open.Flyout.Closed += (_, _) => StudioLog.Info(Part, "popup closed");
			// Three seconds on: Studio's start moves the focus, which closes a popup opened sooner.
			Later(() => Guard("open popup for a check", () => { _window!.Activate(); open.Flyout.ShowAt(open); }), TimeSpan.FromSeconds(3));
		}
		return true;
	}

	// Called first in MainWindow.OnPreviewKeyDown. Alt+1..7 picks a view mode.
	public static bool HandleKey(Microsoft.UI.Xaml.Input.KeyRoutedEventArgs args)
	{
		try
		{
			// The material sheet's keys (MaterialSheet.cs), only while the focus is in its rows or its sheet.
			if (MaterialSheet.HandleKey(args))
			{
				return true;
			}
			// The docked Library's keys (LibraryDock.cs): Ctrl+Shift+arrows, Ctrl+Alt+Up/Down, Ctrl+L.
			if (LibraryDock.HandleKey(args))
			{
				return true;
			}
			// Ctrl+1..9 and Ctrl+Shift+B for the bookmarks, N again for the next note kind (HiddenFeatures.cs).
			if (HandleHiddenKey(args))
			{
				return true;
			}
			if (args is not KeyRoutedEventArgs e || (GetKeyState(0x12) & 0x8000) == 0 || e.Key < VirtualKey.Number1 || e.Key > VirtualKey.Number7)
			{
				return false;
			}
			int digit = (int)(e.Key - VirtualKey.Number0);
			ViewMode? mode = Modes.FirstOrDefault(m => m.Key == digit);
			if (mode == null)
			{
				return false;
			}
			if (mode.NotBuilt == null)
			{
				SetMode(mode);
			}
			e.Handled = true;
			return true;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "view mode key not handled", ex);
			return false;
		}
	}

	// ---- View mode ----------------------------------------------------------------------------------

	private static DropDownButton ViewButton()
	{
		_modeIcon = new FontIcon { FontSize = 13 };
		_modeText = new TextBlock();
		// The ground of the other popups: the menu's own acrylic leaves its text unreadable over the view.
		var ground = new Style(typeof(MenuFlyoutPresenter));
		ground.Setters.Add(new Setter(Control.BackgroundProperty, PopupGround()));
		var flyout = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft, ShouldConstrainToRootBounds = true, MenuFlyoutPresenterStyle = ground };
		// Its width before it opens: the longest item and Alt+n.
		flyout.Opening += (_, _) => Guard("view menu place", () => Place(flyout, 400));
		flyout.Items.Add(Header(L.T("Game render")));
		flyout.Items.Add(ModeItem(Modes[0]));
		flyout.Items.Add(new MenuFlyoutSeparator());
		flyout.Items.Add(Header(L.T("Work view")));
		foreach (ViewMode mode in Modes.Where(m => m.Key != 0 && m.Id != "rendered"))
		{
			flyout.Items.Add(ModeItem(mode));
		}
		flyout.Items.Add(new MenuFlyoutSeparator());
		flyout.Items.Add(Header(L.T("Inspect")));
		foreach (ViewMode mode in Modes.Where(m => m.Key == 0))
		{
			flyout.Items.Add(ModeItem(mode));
		}
		flyout.Items.Add(new MenuFlyoutSeparator());
		var faces = new ToggleMenuFlyoutItem { Text = L.T("Faces as the game draws them (backs hidden)") };
		faces.Click += (_, _) => Guard("faces", () => _studio!.Toggle("GameFacesMenu", faces.IsChecked));
		flyout.Items.Add(faces);
		flyout.Opening += (_, _) => Guard("view menu", () =>
		{
			faces.IsChecked = _studio!.IsChecked("GameFacesMenu");
			foreach (RadioMenuFlyoutItem item in flyout.Items.OfType<RadioMenuFlyoutItem>())
			{
				item.IsChecked = (string)item.Tag == _s.Mode;
			}
		});
		var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { _modeIcon, _modeText } };
		var button = new DropDownButton { Content = content, Flyout = flyout };
		StyleButton(button, L.T("View mode: how the scene is drawn (Alt+1 to Alt+7)"));
		return button;
	}

	private static MenuFlyoutItemBase ModeItem(ViewMode mode)
	{
		string name = ModeName(mode), qualifier = ModeQualifier(mode);
		string text = qualifier.Length > 0 ? $"{name} · {qualifier}" : name;
		var item = new RadioMenuFlyoutItem { Text = mode.NotBuilt == null ? text : $"{text} · {NotBuilt} ({mode.NotBuilt})", GroupName = "ncwe-view-mode", Tag = mode.Id, Icon = new FontIcon { Glyph = mode.Glyph }, IsEnabled = mode.NotBuilt == null };
		if (mode.Key != 0)
		{
			item.KeyboardAcceleratorTextOverride = $"Alt+{mode.Key}";
		}
		item.Click += (_, _) => SetMode(mode);
		return item;
	}

	private static void SetMode(ViewMode mode, bool save = true)
	{
		Guard("view mode " + mode.Id, () =>
		{
			StudioBridge studio = _studio!;
			_s.Mode = mode.Id;
			studio.Wireframe(mode.Id == "wireframe_see_through");
			// Its edges draw over the finished picture of Material shading; Studio's wireframe is off in it.
			D3DRenderer.WireOverlay = mode.Id == "wireframe_solid";
			string shading = ShadingOf(mode.Id);
			studio.Shading(shading);
			if (shading == "ShadeMaterial")
			{
				studio.Materials(mode.Id != "flat_colours");
			}
			studio.Night(mode.Id == "lights_only");
			ApplyEffects();
			UpdateLabels();
			if (save)
			{
				// A mode chosen in the menu is the user's, even when a session value was the same.
				_s.Session.Remove(nameof(MenuState.Mode));
				_s.Save();
			}
			StudioLog.Info(Part, $"view mode {mode.Id}, game render {(D3DRenderer.GameRender ? "on" : "off")}, drawn: {DrawnEffects()}");
		});
	}

	// ---- Effects ------------------------------------------------------------------------------------

	// Studio's switches as the mode allows them: fog volumes and auto exposure draw in Rendered only.
	// What the engine draws now, for the log: Studio's switches that are on, and the sun.
	private static string DrawnEffects()
	{
		string[] on = new (bool On, string Name)[]
		{
			(FogFeedState.Enabled, "fog volumes"), (D3DRenderer.FogLights, "fog lights"), (D3DRenderer.FogShadows, "rays"),
			(D3DRenderer.AutoInterior, "auto interior"), (D3DRenderer.LightChannels, "channels"), (D3DRenderer.LightUnits, "light units"),
			(D3DRenderer.LightShapes, "light shapes"), (D3DRenderer.Shadows, "shadows"), (D3DRenderer.ShadowSoftness, "softness"),
			(D3DRenderer.HologramsOn, "holograms"), (D3DRenderer.AutoExposure, "auto exposure"),
			(D3DRenderer.WireOverlay, $"wire overlay {D3DRenderer.WireRange:0} m"),
			(!D3DRenderer.AnimateMaterials, "animations stopped"), (D3DRenderer.Bloom, "bloom"),
			(D3DRenderer.GameFog, $"game fog {WeatherId(D3DRenderer.Weather)}"),
		}.Where(e => e.On).Select(e => e.Name).ToArray();
		string sun = D3DRenderer.Hour is float h ? $"hour {h:0.##}" : D3DRenderer.WorldLight ? "Studio's sun" : "no world light";
		return (on.Length == 0 ? "no render effect" : string.Join(", ", on)) + ", " + sun;
	}

	// The game render's fitted factors (view_settings effects.<Key>). Their defaults are the renderer's own values,
	// read when the menu first loads; the menu saves only a value changed by hand.
	private sealed record Tuning(string Key, double Min, double Max, double Step, string Unit, Func<float> Get, Action<float> Set);

	private static readonly Tuning[] Tunings =
	{
		new("sun_alpha_weight", 0, 1, 0.01, "", () => D3DRenderer.SunAlphaWeight, v => D3DRenderer.SunAlphaWeight = v),
		new("night_sky_reflection", 0, 1, 0.01, "\u00D7", () => D3DRenderer.NightSkyReflection, v => D3DRenderer.NightSkyReflection = v),
		new("grade_emissive", 0.02, 1, 0.01, "\u00D7", () => D3DRenderer.GradeEmissive, v => D3DRenderer.GradeEmissive = v),
		new("particle_lamp_gain", 0, 1, 0.01, "\u00D7", () => D3DRenderer.ParticleLampGain, v => D3DRenderer.ParticleLampGain = v),
		new("particle_night_ambient", 0.01, 1, 0.01, "\u00D7", () => D3DRenderer.ParticleNightAmbient, v => D3DRenderer.ParticleNightAmbient = v),
	};

	private static readonly System.Collections.Generic.Dictionary<string, float> TuningDefaults = Tunings.ToDictionary(t => t.Key, t => t.Get());

	private static string TuningText(Tuning t, float v) => t.Unit.Length > 0 ? $"{v:0.00} {t.Unit}" : $"{v:0.00}";

	// The LUT's file name, and "area" when the area the camera stands in chose it (D3DRenderer.GradeLutShown).
	private static string LutShort(string shown)
	{
		string name = System.IO.Path.GetFileNameWithoutExtension(shown.Split(" (")[0]);
		return shown.Contains("(area") ? $"{name} · {L.T("area")}" : name;
	}

	private static void ApplyEffects()
	{
		bool rendered = _s.Mode == "rendered";
		// First: a change of the flag switches the game's effects on or off, and the lines below then set the
		// menu's own choices over them.
		D3DRenderer.GameRender = rendered;
		FogFeedState.Enabled = _s.FogVolumes && rendered;
		D3DRenderer.FogGain = Math.Clamp(_s.FogDensity, 0f, 4f);
		D3DRenderer.FogLights = _s.FogLights && rendered;
		D3DRenderer.FogLightGain = Math.Clamp(_s.FogLightGain, 0f, 8f);
		D3DRenderer.AutoExposure = _s.AutoExposure && rendered;
		D3DRenderer.ExposureEv = Math.Clamp(_s.ExposureEv, -4f, 4f);
		// The other modes draw Studio's original picture, as Unreal and Blender keep the settings and draw
		// them in their rendered view only: sun and sky light on, Studio's sun, holograms as
		// Studio drew them, every render effect off. The saved switches wait for Rendered.
		// The game render takes its sun, sky and night from the hour; the work view keeps Studio's sun.
		D3DRenderer.WorldLight = true;
		D3DRenderer.Hour = rendered ? Math.Clamp(_s.Hour, 0f, 24f) : null;
		D3DRenderer.AutoInterior = _s.AutoInterior && rendered;
		D3DRenderer.LightChannels = _s.LightChannels && rendered;
		D3DRenderer.Shadows = _s.Shadows && rendered;
		D3DRenderer.FogShadows = _s.FogShadows && rendered;
		D3DRenderer.LightUnits = _s.LightUnits && rendered;
		D3DRenderer.LightUnitScale = Math.Clamp(_s.LightUnitScale, 0.01f, 100f);
		D3DRenderer.LightShapes = _s.LightShapes && rendered;
		D3DRenderer.ShadowSoftness = _s.ShadowSoftness && rendered;
		D3DRenderer.HologramsOn = !rendered || _s.Holograms;
		D3DRenderer.HologramStrength = rendered ? Math.Clamp(_s.HologramStrength, 0f, 2f) : 1f;
		D3DRenderer.Bloom = _s.Bloom && rendered;
		D3DRenderer.BloomIntensity = Math.Clamp(_s.BloomIntensity, 0f, 2f);
		D3DRenderer.GameFog = rendered;
		D3DRenderer.Weather = Math.Clamp(_s.Weather, 0, EnvironmentTables.States.Length - 1);
		D3DRenderer.GameFogStrength = Math.Clamp(_s.GameFogStrength, 0f, 4f);
		D3DRenderer.SunShadows = _s.SunShadows;
		D3DRenderer.SkyOcclusion = _s.SkyOcclusion;
		GradeState.On = _s.GameGrade;
		D3DRenderer.AreaSpecular = _s.AreaSpecular && rendered;
		D3DRenderer.RoomEnvironment = _s.RoomEnvironment && rendered;
		D3DRenderer.RoomEnvironmentGain = Math.Clamp(_s.RoomEnvironmentGain, 0f, 2f);
		EmissiveLights.Enabled = _s.EmissiveLights && rendered;
		EmissiveLights.Screens = _s.EmissiveScreens;
		EmissiveLights.LargeSigns = _s.EmissiveLargeSigns;
		EmissiveLights.SmallSigns = _s.EmissiveSmallSigns;
		EmissiveLights.HologramLights = _s.EmissiveHolograms;
		EmissiveLights.Gain = Math.Clamp(_s.EmissiveLightGain, 0f, 2f);
		EmissiveLights.Max = Math.Clamp(_s.EmissiveLightMax, 0, 128);
		D3DRenderer.ScreenReflectionQuality = rendered ? Math.Clamp(_s.ScreenReflections, 0, D3DRenderer.ScreenReflectionNames.Length - 1) : 0;
		D3DRenderer.ReflectionProbes = _s.ReflectionProbes && rendered;
		D3DRenderer.AmbientOcclusionLevel = rendered ? Math.Clamp(_s.AmbientOcclusion, 0, D3DRenderer.AmbientOcclusionNames.Length - 1) : 0;
		AmbientOcclusionAreaState.On = _s.AoAreas;
		D3DRenderer.GlobalIlluminationLevel = rendered ? Math.Clamp(_s.GlobalIllumination, 0, D3DRenderer.GlobalIlluminationNames.Length - 1) : 0;
		D3DRenderer.GlobalIlluminationStrength = Math.Clamp(_s.GiStrength, 0f, 2f);
		D3DRenderer.GlobalIlluminationLamps = _s.GiLamps;
		D3DRenderer.ShadowMeshQuality = Math.Clamp(_s.ShadowMeshQuality, 0, D3DRenderer.ShadowMeshQualityNames.Length - 1);
		D3DRenderer.ReflectionStrength = Math.Clamp(_s.ReflectionStrength, 0f, 2f);
		D3DRenderer.ProbeAmbientLight = _s.ProbeAmbient;
		Array.ForEach(Tunings, t => { if (_s.GameTuning.TryGetValue(t.Key, out float v)) t.Set(Math.Clamp(v, (float)t.Min, (float)t.Max)); });
		// The game fog's setters do not redraw a still view by themselves.
		D3DRenderer.Touch();
	}

	private static Flyout EffectsFlyout()
	{
		var hour = SliderField(0, 24, 0.25, null, new NumberField(0, 24, 0.25, 2, "h"));
		// The hour as a clock reads: 13.5 h is 13:30.
		var clock = new TextBlock { FontFamily = Font("MonoFont"), FontSize = 12, Foreground = Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center, MinWidth = 40 };
		void Clock(double h) => clock.Text = $"{(int)Math.Floor(h) % 24:00}:{(int)Math.Round((h - Math.Floor(h)) * 60) % 60:00}";
		hour.Panel.Children.Add(clock);
		// One button jumps to noon, one to midnight.
		var noon = new Button { Content = L.T("Noon"), FontSize = 12, Padding = new Thickness(8, 2, 8, 2), MinHeight = 26 };
		var midnight = new Button { Content = L.T("Midnight"), FontSize = 12, Padding = new Thickness(8, 2, 8, 2), MinHeight = 26 };
		hour.Panel.Children.Add(noon);
		hour.Panel.Children.Add(midnight);
		var auto = Switch();
		var exposure = SliderField(-4, 4, 0.05, null, new NumberField(-4, 4, 0.05, 2, "EV"));
		var interior = Switch();
		var channels = Switch();
		var shadows = Switch();
		var units = Switch();
		var lightShapes = Switch();
		var softness = Switch();
		var holograms = Switch();
		var bloom = Switch();
		var bloomIntensity = SliderField(0, 2, 0.05, null, new NumberField(0, 2, 0.05, 2, "×"));
		var animate = Switch();
		// Its tooltip counts the animated game materials met so far (MaterialAnimation.Census).
		Grid? animateRow = null;
		var hologramStrength = SliderField(0, 2, 0.05, null, new NumberField(0, 2, 0.05, 2, "×"));
		var unitScale = SliderField(0.01, 100, 0.01, null, new NumberField(0.01, 100, 0.01, 2, "×"), log: true);
		// Where the camera is, read from the renderer: inside a game interior or outside.
		var where = new TextBlock { FontFamily = Font("MonoFont"), FontSize = 12, Foreground = Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center };
		// How many lights the renderer shadowed last frame.
		var shadowed = new TextBlock { FontFamily = Font("MonoFont"), FontSize = 12, Foreground = Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center };
		var fog = Switch();
		var gameFogStrength = SliderField(0, 4, 0.05, null, new NumberField(0, 4, 0.05, 2, "×"));
		var weather = new ComboBox { FontSize = 12, MinWidth = 150 };
		for (int i = 0; i < EnvironmentTables.States.Length; i++)
		{
			weather.Items.Add(new ComboBoxItem { Content = WeatherName(i), Tag = i });
		}
		var density = SliderField(0, 4, 0.05, null, new NumberField(0, 4, 0.05, 2, "×"));
		var fogLights = Switch();
		var fogLightGain = SliderField(0, 8, 0.05, null, new NumberField(0, 8, 0.05, 2, "×"));
		var fogShadows = Switch();
		var decals = Switch();
		var roads = Switch();
		var particles = Switch();
		var sunShadows = Switch();
		// How many objects cast the sun's shadow; the tooltip gives the last sun map's GPU time.
		var sunState = new TextBlock { FontFamily = Font("MonoFont"), FontSize = 12, Foreground = Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center };
		var skyOcclusion = Switch();
		// How many objects shade the sky light; the tooltip gives the depth maps and the last one's GPU time.
		var skyState = new TextBlock { FontFamily = Font("MonoFont"), FontSize = 12, Foreground = Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center };
		var grade = Switch();
		// The LUT in use; the tooltip gives its path and the grade areas loaded.
		var lutName = new TextBlock { FontFamily = Font("MonoFont"), FontSize = 12, Foreground = Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center, MaxWidth = 150, TextTrimming = TextTrimming.CharacterEllipsis };
		var areaSpecular = Switch();
		var roomEnvironment = Switch();
		var roomGain = SliderField(0, 2, 0.05, null, new NumberField(0, 2, 0.05, 2, "\u00D7"));
		var emissive = Switch();
		// How many emissive parts light the scene, of how many met near the camera (EmissiveLights.State).
		var emissiveState = new TextBlock { FontFamily = Font("MonoFont"), FontSize = 12, Foreground = Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center };
		ToggleButton Kind(string text, string tip)
		{
			var b = new ToggleButton { Content = text, FontSize = 12, Padding = new Thickness(8, 2, 8, 2), MinHeight = 26 };
			ToolTipService.SetToolTip(b, tip);
			return b;
		}
		var emissiveScreens = Kind(L.T("Screens"), L.T("Screens and billboards"));
		var emissiveLarge = Kind(L.T("Large signs"), L.T("Signs of 2 m\u00B2 or more."));
		var emissiveSmall = Kind(L.T("Small signs"), L.T("Signs under 2 m\u00B2."));
		var emissiveHolograms = Kind(L.T("Holograms"), L.T("Hologram light"));
		var emissiveKinds = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { emissiveScreens, emissiveLarge, emissiveSmall, emissiveHolograms } };
		var emissiveGain = SliderField(0, 2, 0.05, null, new NumberField(0, 2, 0.05, 2, "\u00D7"));
		var emissiveMax = SliderField(0, 128, 1, null, new NumberField(0, 128, 1, 0, ""));
		var ssr = new ComboBox { FontSize = 12, MinWidth = 110 };
		for (int i = 0; i < D3DRenderer.ScreenReflectionNames.Length; i++)
		{
			ssr.Items.Add(new ComboBoxItem { Content = SsrName(i), Tag = i });
		}
		// The last frame's GPU time of the reflections, and the probes shown.
		var ssrState = new TextBlock { FontFamily = Font("MonoFont"), FontSize = 12, Foreground = Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center };
		var ao = new ComboBox { FontSize = 12, MinWidth = 110 };
		for (int i = 0; i < D3DRenderer.AmbientOcclusionNames.Length; i++)
		{
			ao.Items.Add(new ComboBoxItem { Content = AoName(i), Tag = i });
		}
		// The last frame's GPU time of the occlusion pass.
		var aoState = new TextBlock { FontFamily = Font("MonoFont"), FontSize = 12, Foreground = Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center };
		var gi = new ComboBox { FontSize = 12, MinWidth = 110 };
		for (int i = 0; i < D3DRenderer.GlobalIlluminationNames.Length; i++)
		{
			gi.Items.Add(new ComboBoxItem { Content = GiName(i), Tag = i });
		}
		// The last frame's GPU time of the GI pass.
		var giState = new TextBlock { FontFamily = Font("MonoFont"), FontSize = 12, Foreground = Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center };
		var giStrength = SliderField(0, 2, 0.05, null, new NumberField(0, 2, 0.05, 2, "\u00D7"));
		var aoAreas = Switch();
		var giLamps = Switch();
		// The lamps' bounce has nothing to feed while the GI is off.
		void GiLampsEnabled() => giLamps.IsEnabled = _s.GlobalIllumination > 0;
		var shadowMesh = new ComboBox { FontSize = 12, MinWidth = 110 };
		for (int i = 0; i < D3DRenderer.ShadowMeshQualityNames.Length; i++)
		{
			shadowMesh.Items.Add(new ComboBoxItem { Content = ShadowMeshName(i), Tag = i });
		}
		// The triangles of the sun's last map.
		var shadowMeshState = new TextBlock { FontFamily = Font("MonoFont"), FontSize = 12, Foreground = Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center };
		var probes = Switch();
		var probeAmbient = Switch();
		var probeAmbientState = new TextBlock { FontFamily = Font("MonoFont"), FontSize = 12, Foreground = Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center };
		var probeState = new TextBlock { FontFamily = Font("MonoFont"), FontSize = 12, Foreground = Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center };
		var reflectionStrength = SliderField(0, 2, 0.05, null, new NumberField(0, 2, 0.05, 2, "\u00D7"));
		var tuneFields = Tunings.ToDictionary(t => t.Key, t => SliderField(t.Min, t.Max, t.Step, null, new NumberField(t.Min, t.Max, t.Step, 2, t.Unit)));
		Array.ForEach(Tunings, t => tuneFields[t.Key].Box!.Changed = v => Change(t.Key.Replace('_', ' '), () => { _s.GameTuning[t.Key] = (float)v; ApplyEffects(); }));
		sunShadows.Toggled += (_, _) => Change("sun shadows", () => { _s.SunShadows = sunShadows.IsOn; ApplyEffects(); Where(); });
		skyOcclusion.Toggled += (_, _) => Change("sky occlusion", () => { _s.SkyOcclusion = skyOcclusion.IsOn; ApplyEffects(); Where(); });
		grade.Toggled += (_, _) => Change("game colour grade", () => { _s.GameGrade = grade.IsOn; ApplyEffects(); Where(); });
		ssr.SelectionChanged += (_, _) => Change("screen space reflections", () => { if (ssr.SelectedItem is ComboBoxItem { Tag: int i }) { _s.ScreenReflections = i; ApplyEffects(); MarkCustom(); UpdateLabels(); Where(); } });
		ao.SelectionChanged += (_, _) => Change("ambient occlusion", () => { if (ao.SelectedItem is ComboBoxItem { Tag: int i }) { _s.AmbientOcclusion = i; ApplyEffects(); MarkCustom(); UpdateLabels(); Where(); } });
		gi.SelectionChanged += (_, _) => Change("game global illumination", () => { if (gi.SelectedItem is ComboBoxItem { Tag: int i }) { _s.GlobalIllumination = i; ApplyEffects(); MarkCustom(); UpdateLabels(); Where(); GiLampsEnabled(); } });
		giLamps.Toggled += (_, _) => Change("lamp bounce", () => { _s.GiLamps = giLamps.IsOn; ApplyEffects(); });
		giStrength.Box!.Changed = v => Change("global illumination strength", () => { _s.GiStrength = (float)v; ApplyEffects(); });
		aoAreas.Toggled += (_, _) => Change("occlusion from the area", () => { _s.AoAreas = aoAreas.IsOn; ApplyEffects(); MarkCustom(); UpdateLabels(); });
		shadowMesh.SelectionChanged += (_, _) => Change("shadow detail", () => { if (shadowMesh.SelectedItem is ComboBoxItem { Tag: int i }) { _s.ShadowMeshQuality = i; ApplyEffects(); MarkCustom(); UpdateLabels(); Where(); } });
		probes.Toggled += (_, _) => Change("reflection probes", () => { _s.ReflectionProbes = probes.IsOn; ApplyEffects(); MarkCustom(); UpdateLabels(); Where(); });
		probeAmbient.Toggled += (_, _) => Change("light from the probes", () => { _s.ProbeAmbient = probeAmbient.IsOn; ApplyEffects(); Where(); });
		reflectionStrength.Box!.Changed = v => Change("reflection strength", () => { _s.ReflectionStrength = (float)v; ApplyEffects(); });
		areaSpecular.Toggled += (_, _) => Change("area light reflections", () => { _s.AreaSpecular = areaSpecular.IsOn; ApplyEffects(); MarkCustom(); UpdateLabels(); });
		roomEnvironment.Toggled += (_, _) => Change("room colour in reflections", () => { _s.RoomEnvironment = roomEnvironment.IsOn; ApplyEffects(); MarkCustom(); UpdateLabels(); });
		roomGain.Box!.Changed = v => Change("room colour strength", () => { _s.RoomEnvironmentGain = (float)v; ApplyEffects(); });
		emissive.Toggled += (_, _) => Change("light from screens and signs", () => { _s.EmissiveLights = emissive.IsOn; ApplyEffects(); MarkCustom(); UpdateLabels(); Where(); });
		emissiveScreens.Click += (_, _) => Change("emissive screens", () => { _s.EmissiveScreens = emissiveScreens.IsChecked == true; ApplyEffects(); });
		emissiveLarge.Click += (_, _) => Change("emissive large signs", () => { _s.EmissiveLargeSigns = emissiveLarge.IsChecked == true; ApplyEffects(); });
		emissiveSmall.Click += (_, _) => Change("emissive small signs", () => { _s.EmissiveSmallSigns = emissiveSmall.IsChecked == true; ApplyEffects(); });
		emissiveHolograms.Click += (_, _) => Change("emissive holograms", () => { _s.EmissiveHolograms = emissiveHolograms.IsChecked == true; ApplyEffects(); });
		emissiveGain.Box!.Changed = v => Change("emissive light strength", () => { _s.EmissiveLightGain = (float)v; ApplyEffects(); });
		emissiveMax.Box!.Changed = v => Change("emissive light budget", () => { _s.EmissiveLightMax = (int)Math.Round(v); ApplyEffects(); MarkCustom(); UpdateLabels(); });

		hour.Box!.Changed = v => Change("hour", () => { _s.Hour = (float)v; ApplyEffects(); Clock(v); });
		noon.Click += (_, _) => Change("noon", () => { _s.Hour = 12f; hour.Set(12); Clock(12); ApplyEffects(); });
		midnight.Click += (_, _) => Change("midnight", () => { _s.Hour = 0f; hour.Set(0); Clock(0); ApplyEffects(); });
		// The hour draws in the game render only: the work view keeps Studio's sun.
		void HourState()
		{
			bool game = _s.Mode == "rendered";
			hour.Panel.Opacity = game ? 1 : 0.5;
			ToolTipService.SetToolTip(hour.Panel, game ? null : L.T("Game render only: the work view keeps Studio's sun."));
		}
		auto.Toggled += (_, _) => Change("auto exposure", () => { _s.AutoExposure = auto.IsOn; ApplyEffects(); });
		exposure.Box!.Changed = v => Change("exposure", () => { _s.ExposureEv = (float)v; ApplyEffects(); });
		interior.Toggled += (_, _) => Change("auto interior", () => { _s.AutoInterior = interior.IsOn; ApplyEffects(); MarkCustom(); UpdateLabels(); });
		channels.Toggled += (_, _) => Change("light channels", () => { _s.LightChannels = channels.IsOn; ApplyEffects(); MarkCustom(); UpdateLabels(); });
		shadows.Toggled += (_, _) => Change("shadows of the lights", () => { _s.Shadows = shadows.IsOn; ApplyEffects(); MarkCustom(); UpdateLabels(); });
		units.Toggled += (_, _) => Change("game light units", () => { _s.LightUnits = units.IsOn; ApplyEffects(); MarkCustom(); UpdateLabels(); });
		lightShapes.Toggled += (_, _) => Change("game light shapes", () => { _s.LightShapes = lightShapes.IsOn; ApplyEffects(); MarkCustom(); UpdateLabels(); });
		softness.Toggled += (_, _) => Change("shadow softness", () => { _s.ShadowSoftness = softness.IsOn; ApplyEffects(); MarkCustom(); UpdateLabels(); });
		holograms.Toggled += (_, _) => Change("holograms", () => { _s.Holograms = holograms.IsOn; ApplyEffects(); MarkCustom(); UpdateLabels(); });
		animate.Toggled += (_, _) => Change("animate materials", () => { _s.AnimateMaterials = D3DRenderer.AnimateMaterials = animate.IsOn; StudioLog.Info(Part, "animate holograms and textures " + (animate.IsOn ? "on" : "off")); });
		hologramStrength.Box!.Changed = v => Change("hologram strength", () => { _s.HologramStrength = (float)v; ApplyEffects(); });
		bloom.Toggled += (_, _) => Change("bloom", () => { _s.Bloom = bloom.IsOn; ApplyEffects(); MarkCustom(); UpdateLabels(); });
		bloomIntensity.Box!.Changed = v => Change("bloom intensity", () => { _s.BloomIntensity = (float)v; ApplyEffects(); });
		unitScale.Box!.Changed = v => Change("light level", () => { _s.LightUnitScale = (float)v; ApplyEffects(); });
		fog.Toggled += (_, _) => Change("fog volumes", () => { _s.FogVolumes = fog.IsOn; MarkCustom(); ApplyEffects(); UpdateLabels(); });
		density.Box!.Changed = v => Change("fog density", () => { _s.FogDensity = (float)v; ApplyEffects(); });
		gameFogStrength.Box!.Changed = v => Change("game fog strength", () => { _s.GameFogStrength = (float)v; ApplyEffects(); });
		weather.SelectionChanged += (_, _) => Change("weather", () => { if (weather.SelectedItem is ComboBoxItem { Tag: int i }) { _s.Weather = i; ApplyEffects(); } });
		fogLights.Toggled += (_, _) => Change("lights in the fog", () => { _s.FogLights = fogLights.IsOn; ApplyEffects(); MarkCustom(); UpdateLabels(); });
		fogLightGain.Box!.Changed = v => Change("lights in the fog strength", () => { _s.FogLightGain = (float)v; ApplyEffects(); });
		fogShadows.Toggled += (_, _) => Change("rays through the fog", () => { _s.FogShadows = fogShadows.IsOn; ApplyEffects(); MarkCustom(); UpdateLabels(); });
		decals.Toggled += (_, _) => Change("decals", () => _studio!.Toggle("DecalsMenu", decals.IsOn));
		roads.Toggled += (_, _) => Change("road textures", () => _studio!.Toggle("SurfacesMenu", roads.IsOn));
		particles.Toggled += (_, _) => Change("visual effects", () => _studio!.Toggle("PlayEffectsMenu", particles.IsOn));

		var d = new MenuState();
		// A reset applies its default as a hand change would, then shows the popup's values again.
		ResetButton R(string what, Func<string> value, Func<bool> isDefault, Action restore) =>
			Reset(() => L.F("{0}: {1}", what, value()), isDefault, () => Change("reset", () => { restore(); Sync(); }));
		Grid TuneRow(string key, string label, string tip)
		{
			var t = Tunings.First(x => x.Key == key);
			float def = TuningDefaults[key];
			return Tip(Row(null, label, tuneFields[key].Panel, indent: true, reset: R(label, () => TuningText(t, def), () => Math.Abs(t.Get() - def) < 0.005f, () => { _s.GameTuning.Remove(key); t.Set(def); ApplyEffects(); })), tip);
		}
		ResetButton Studio(string what, string menu) =>
			R(what, () => L.T("on"), () => _studio!.IsChecked(menu), () => _studio!.Toggle(menu, true));

		var light = Column(L.T("Light"),
			Tip(Row("\uE823", L.T("Time of day"), hour.Panel, reset: R(L.T("Time of day"), () => $"{d.Hour:0.##} h", () => Math.Abs(_s.Hour - d.Hour) < 0.01f, () => { _s.Hour = d.Hour; ApplyEffects(); })),
				L.T("The sun, the sky and the night of the game render follow the hour (an equinox day at 37° north).")),
			Tip(Row(null, L.T("Sun shadows"), new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { sunState, sunShadows } }, indent: true, reset: R(L.T("Sun shadows"), () => OnOff(d.SunShadows), () => _s.SunShadows == d.SunShadows, () => { _s.SunShadows = d.SunShadows; ApplyEffects(); })),
				L.T("The sun's shadows in the game render by day. A still view draws them once.")),
			Tip(Row(null, L.T("Sky occlusion"), new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { skyState, skyOcclusion } }, indent: true, reset: R(L.T("Sky occlusion"), () => OnOff(d.SkyOcclusion), () => _s.SkyOcclusion == d.SkyOcclusion, () => { _s.SkyOcclusion = d.SkyOcclusion; ApplyEffects(); })),
				L.T("The sky's light is shaded by the objects around the camera: under roofs, in streets and alleys. A still view draws it once.")),
			Tip(Row("\uE81E", L.T("Ambient occlusion"), new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { aoState, ao } }, reset: R(L.T("Ambient occlusion"), () => $"{AoName(Base().AmbientOcclusion)} ({BaseName()})", () => _s.AmbientOcclusion == Base().AmbientOcclusion, () => { _s.AmbientOcclusion = Base().AmbientOcclusion; MarkCustom(); ApplyEffects(); UpdateLabels(); })),
				L.T("The game's Ambient Occlusion setting: corners, gaps and contacts get darker in the sky light and the ambient light, never under the sun or the lamps. At 1080p in a lobby, Low costs about 0.3 ms.")),
			Tip(Row(null, L.T("Occlusion from the area"), aoAreas, indent: true, reset: R(L.T("Occlusion from the area"), () => $"{OnOff(Base().AoAreas)} ({BaseName()})", () => _s.AoAreas == Base().AoAreas, () => { _s.AoAreas = Base().AoAreas; MarkCustom(); ApplyEffects(); UpdateLabels(); })),
				L.T("The game's environment areas set how strong the occlusion is where the camera stands: an interior or a street can darken more or less. Off: the same strength everywhere.")),
			Tip(Row("\uE706", L.T("Game global illumination"), new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { giState, gi } }, reset: R(L.T("Game global illumination"), () => $"{GiName(Base().GlobalIllumination)} ({BaseName()})", () => _s.GlobalIllumination == Base().GlobalIllumination, () => { _s.GlobalIllumination = Base().GlobalIllumination; MarkCustom(); ApplyEffects(); UpdateLabels(); })),
				L.T("The game's own light probes: by day, light bounced off the ground and walls lights what the sun does not reach. Read from the game's GI data around the camera, relit when the sun moves.")),
			Tip(Row(null, L.T("Strength"), giStrength.Panel, indent: true, reset: R(L.T("Global illumination strength"), () => $"{d.GiStrength:0.00} \u00D7", () => Math.Abs(_s.GiStrength - d.GiStrength) < 0.005f, () => { _s.GiStrength = d.GiStrength; ApplyEffects(); })),
				L.T("1 is the game's weights.")),
			Tip(Row(null, L.T("Lamp bounce"), giLamps, indent: true, reset: R(L.T("Lamp bounce"), () => OnOff(d.GiLamps), () => _s.GiLamps == d.GiLamps, () => { _s.GiLamps = d.GiLamps; ApplyEffects(); })),
				L.T("The lamps feed the global illumination too, as in the game: each lamp adds its light to the bounce around it, weighted by its GI scale. Off: only the sun bounces.")),
			TuneRow("sun_alpha_weight", L.T("Low sun dimming"), L.T("How much the game's sun colour dims a low sun. The default is fitted on a capture of the game.")),
			TuneRow("night_sky_reflection", L.T("Night sky in reflections"), L.T("How much of the night sky the surfaces reflect in the game render.")),
			Row("\uE80F", L.T("Interiors like the game (auto)"), new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { where, interior } }, reset: R(L.T("Interiors like the game"), () => $"{OnOff(Base().AutoInterior)} ({BaseName()})", () => _s.AutoInterior == Base().AutoInterior, () => { _s.AutoInterior = Base().AutoInterior; MarkCustom(); ApplyEffects(); UpdateLabels(); })),
			Row("\uE8B1", L.T("Light channels like the game"), channels, reset: R(L.T("Light channels like the game"), () => $"{OnOff(Base().LightChannels)} ({BaseName()})", () => _s.LightChannels == Base().LightChannels, () => { _s.LightChannels = Base().LightChannels; MarkCustom(); ApplyEffects(); UpdateLabels(); })),
			Tip(Row("\uE9D9", L.T("Game light units"), units, reset: R(L.T("Game light units"), () => $"{OnOff(Base().LightUnits)} ({BaseName()})", () => _s.LightUnits == Base().LightUnits, () => { _s.LightUnits = Base().LightUnits; MarkCustom(); ApplyEffects(); UpdateLabels(); })),
				L.T("Lights use the game's units (lumen, nit, EV) and linear colour. Off: Studio's own formula.")),
			Tip(Row(null, L.T("Light level"), unitScale.Panel, indent: true, reset: R(L.T("Light level"), () => $"{d.LightUnitScale:0.00} \u00D7", () => Math.Abs(_s.LightUnitScale - d.LightUnitScale) < 0.005f, () => { _s.LightUnitScale = d.LightUnitScale; ApplyEffects(); })),
				L.T("The level of all the game's lights, a factor set against a capture of the game. The slider moves by powers of ten.")),
			Tip(Row("\uEA3A", L.T("Game light shapes"), lightShapes, reset: R(L.T("Game light shapes"), () => $"{OnOff(Base().LightShapes)} ({BaseName()})", () => _s.LightShapes == Base().LightShapes, () => { _s.LightShapes = Base().LightShapes; MarkCustom(); ApplyEffects(); UpdateLabels(); })),
				L.T("Capsule tubes, source radius and falloff law read from each game light. Off: Studio's point falloff.")),
			Tip(Row("\uF4A5", L.T("Area light reflections"), areaSpecular, reset: R(L.T("Area light reflections"), () => $"{OnOff(Base().AreaSpecular)} ({BaseName()})", () => _s.AreaSpecular == Base().AreaSpecular, () => { _s.AreaSpecular = Base().AreaSpecular; MarkCustom(); ApplyEffects(); UpdateLabels(); })),
				L.T("A lamp strip or a panel light reflects as its shape on a glossy surface, a streak that widens with roughness. Off: a round highlight. A Studio preview effect, not a game setting.")),
			Tip(Row("\uE8B9", L.T("Room colour in reflections"), roomEnvironment, reset: R(L.T("Room colour in reflections"), () => $"{OnOff(Base().RoomEnvironment)} ({BaseName()})", () => _s.RoomEnvironment == Base().RoomEnvironment, () => { _s.RoomEnvironment = Base().RoomEnvironment; MarkCustom(); ApplyEffects(); UpdateLabels(); })),
				L.T("Surfaces reflect the colour of the lights around them, and the sky leaves the reflections inside a game interior. A Studio preview effect, not a game setting.")),
			Tip(Row(null, L.T("Strength"), roomGain.Panel, indent: true, reset: R(L.T("Room colour strength"), () => $"{d.RoomEnvironmentGain:0.00} \u00D7", () => Math.Abs(_s.RoomEnvironmentGain - d.RoomEnvironmentGain) < 0.005f, () => { _s.RoomEnvironmentGain = d.RoomEnvironmentGain; ApplyEffects(); })),
				L.T("0.25 is a wall of mid albedo seen by half of its hemisphere.")),
			Tip(Row("\uE7F4", L.T("Light from screens and signs"), new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { emissiveState, emissive } }, reset: R(L.T("Light from screens and signs"), () => $"{OnOff(Base().EmissiveLights)} ({BaseName()})", () => _s.EmissiveLights == Base().EmissiveLights, () => { _s.EmissiveLights = Base().EmissiveLights; MarkCustom(); ApplyEffects(); UpdateLabels(); })),
				L.T("Screens, billboards, signs and holograms light the street around them, each one as an area light. Signs near a lamp the game already placed are left out. A Studio preview effect, not a game setting.")),
			Tip(Row(null, L.T("Kinds"), emissiveKinds, indent: true, reset: R(L.T("Kinds of emissive parts"), () => L.T("all"), () => _s.EmissiveScreens && _s.EmissiveLargeSigns && _s.EmissiveSmallSigns && _s.EmissiveHolograms, () => { (_s.EmissiveScreens, _s.EmissiveLargeSigns, _s.EmissiveSmallSigns, _s.EmissiveHolograms) = (d.EmissiveScreens, d.EmissiveLargeSigns, d.EmissiveSmallSigns, d.EmissiveHolograms); ApplyEffects(); })),
				L.T("The kinds of emissive parts that light the scene. Other emissives (diodes, windows, decals) do not light.")),
			Tip(Row(null, L.T("Strength"), emissiveGain.Panel, indent: true, reset: R(L.T("Light from screens strength"), () => $"{d.EmissiveLightGain:0.00} \u00D7", () => Math.Abs(_s.EmissiveLightGain - d.EmissiveLightGain) < 0.005f, () => { _s.EmissiveLightGain = d.EmissiveLightGain; ApplyEffects(); })),
				L.T("1 is the light the surface's own emission gives.")),
			Tip(Row(null, L.T("Most lights"), emissiveMax.Panel, indent: true, reset: R(L.T("Most lights from screens"), () => $"{Base().EmissiveMax} ({BaseName()})", () => _s.EmissiveLightMax == Base().EmissiveMax, () => { _s.EmissiveLightMax = Base().EmissiveMax; MarkCustom(); ApplyEffects(); UpdateLabels(); })),
				L.T("The emissive parts nearest the camera that light the scene, out of Studio's 256 lights. The quality level sets it: High 48, Very high 64, Ultra 128.")),
			Tip(Row("\uE793", L.T("Shadows of the lights"), new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { shadowed, shadows } }, reset: R(L.T("Shadows of the lights"), () => $"{OnOff(Base().Shadows)} ({BaseName()})", () => _s.Shadows == Base().Shadows, () => { _s.Shadows = Base().Shadows; MarkCustom(); ApplyEffects(); UpdateLabels(); })),
				L.F("The shadows of the lights the game shadows, up to {0} near the camera. Drawn again only when the scene changes.", D3DRenderer.MaximumShadowLights)),
			Tip(Row(null, L.T("Shadow softness"), softness, indent: true, reset: R(L.T("Shadow softness"), () => $"{OnOff(Base().ShadowSoftness)} ({BaseName()})", () => _s.ShadowSoftness == Base().ShadowSoftness, () => { _s.ShadowSoftness = Base().ShadowSoftness; MarkCustom(); ApplyEffects(); UpdateLabels(); })),
				L.T("Each shadowed game light takes its own edge softness, from extra soft to extra sharp. Off: one softness for all.")),
			Tip(Row(null, L.T("Shadow detail"), new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { shadowMeshState, shadowMesh } }, indent: true, reset: R(L.T("Shadow detail"), () => $"{ShadowMeshName(Base().ShadowMeshQuality)} ({BaseName()})", () => _s.ShadowMeshQuality == Base().ShadowMeshQuality, () => { _s.ShadowMeshQuality = Base().ShadowMeshQuality; MarkCustom(); ApplyEffects(); UpdateLabels(); })),
				L.T("The game's Shadow Mesh Quality setting: the level of detail the sun's shadow and the lights' shadows draw. Higher draws more triangles in the shadow maps.")),
			Row("\uE7B3", L.T("Auto exposure"), auto, reset: R(L.T("Auto exposure"), () => OnOff(d.AutoExposure), () => _s.AutoExposure == d.AutoExposure, () => { _s.AutoExposure = d.AutoExposure; ApplyEffects(); })),
			Row("\uE7A1", L.T("Exposure"), exposure.Panel, reset: R(L.T("Exposure"), () => $"{d.ExposureEv:0.00} EV", () => Math.Abs(_s.ExposureEv - d.ExposureEv) < 0.005f, () => { _s.ExposureEv = d.ExposureEv; ApplyEffects(); })));
		var air = Column(L.T("Fog and weather"),
			Row("\uE9F3", L.T("Game fog volumes"), fog, reset: R(L.T("Game fog volumes"), () => $"{OnOff(Base().FogVolumes)} ({BaseName()})", () => _s.FogVolumes == Base().FogVolumes, () => { _s.FogVolumes = Base().FogVolumes; MarkCustom(); ApplyEffects(); UpdateLabels(); })),
			Row(null, L.T("Density"), density.Panel, indent: true, reset: R(L.T("Density"), () => $"{d.FogDensity:0.00} \u00D7", () => Math.Abs(_s.FogDensity - d.FogDensity) < 0.005f, () => { _s.FogDensity = d.FogDensity; ApplyEffects(); })),
			Row("\uEA80", L.T("Lights in the fog"), fogLights, reset: R(L.T("Lights in the fog"), () => $"{OnOff(Base().FogLights)} ({BaseName()})", () => _s.FogLights == Base().FogLights, () => { _s.FogLights = Base().FogLights; MarkCustom(); ApplyEffects(); UpdateLabels(); })),
			Row(null, L.T("Strength"), fogLightGain.Panel, indent: true, reset: R(L.T("Strength"), () => $"{d.FogLightGain:0.00} \u00D7", () => Math.Abs(_s.FogLightGain - d.FogLightGain) < 0.005f, () => { _s.FogLightGain = d.FogLightGain; ApplyEffects(); })),
			Tip(Row(null, L.T("Rays through the fog"), fogShadows, indent: true, reset: R(L.T("Rays through the fog"), () => $"{OnOff(Base().FogShadows)} ({BaseName()})", () => _s.FogShadows == Base().FogShadows, () => { _s.FogShadows = Base().FogShadows; MarkCustom(); ApplyEffects(); UpdateLabels(); })),
				L.T("God rays: the lights in the fog take the shadows of the lights. They need Shadows of the lights on.")),
			Tip(Row("\uE7B3", L.T("Game fog strength"), gameFogStrength.Panel, reset: R(L.T("Game fog strength"), () => $"{d.GameFogStrength:0.00} \u00D7", () => Math.Abs(_s.GameFogStrength - d.GameFogStrength) < 0.005f, () => { _s.GameFogStrength = d.GameFogStrength; ApplyEffects(); })),
				L.T("The game render always draws the game's height fog and far fog, by the hour and the weather below. 1 is Studio's reading of the game.")),
			Row("\uEB42", L.T("Weather"), weather, reset: R(L.T("Weather"), () => WeatherName(d.Weather), () => _s.Weather == d.Weather, () => { _s.Weather = d.Weather; ApplyEffects(); })),
			Row("\uE753", L.T("Clouds"), Disabled(), NotBuilt));
		animateRow = Row("\uE768", L.T("Animate holograms and textures"), animate, reset: R(L.T("Animate"), () => OnOff(d.AnimateMaterials), () => _s.AnimateMaterials == d.AnimateMaterials, () => _s.AnimateMaterials = D3DRenderer.AnimateMaterials = d.AnimateMaterials));
		var surfaces = Column(L.T("Surfaces"),
			Tip(Row("\uE7F8", L.T("Screen space reflections"), new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { ssrState, ssr } }, reset: R(L.T("Screen space reflections"), () => $"{SsrName(Base().ScreenReflections)} ({BaseName()})", () => _s.ScreenReflections == Base().ScreenReflections, () => { _s.ScreenReflections = Base().ScreenReflections; MarkCustom(); ApplyEffects(); UpdateLabels(); })),
				L.T("The game's Screen Space Reflections Quality setting: glossy floors and walls reflect what the screen shows. At 1080p in a marble lobby, High costs about 0.9 ms and Ultra about 1.1 ms.")),
			Tip(Row("\uE8B9", L.T("Game reflection probes"), new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { probeState, probes } }, reset: R(L.T("Game reflection probes"), () => $"{OnOff(Base().ReflectionProbes)} ({BaseName()})", () => _s.ReflectionProbes == Base().ReflectionProbes, () => { _s.ReflectionProbes = Base().ReflectionProbes; MarkCustom(); ApplyEffects(); UpdateLabels(); })),
				L.T("Outside game interiors, surfaces reflect the game's own reflection probes, relit by the hour. The game always uses them: there is no game setting for them.")),
			Tip(Row(null, L.T("Strength"), reflectionStrength.Panel, indent: true, reset: R(L.T("Reflection strength"), () => $"{d.ReflectionStrength:0.00} \u00D7", () => Math.Abs(_s.ReflectionStrength - d.ReflectionStrength) < 0.005f, () => { _s.ReflectionStrength = d.ReflectionStrength; ApplyEffects(); })),
				L.T("1 is the probes as relit.")),
			Tip(Row("\uE706", L.T("Light from the probes"), new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { probeAmbientState, probeAmbient } }, reset: R(L.T("Light from the probes"), () => OnOff(d.ProbeAmbient), () => _s.ProbeAmbient == d.ProbeAmbient, () => { _s.ProbeAmbient = d.ProbeAmbient; ApplyEffects(); })),
				L.T("Each surface takes its ambient light from the reflection probe around it, the project's and the game's, as in the game: a sky scale of 0 leaves a room without lamps black. Material shading only.")),
			Row("\uEBD2", L.T("Holograms"), holograms, reset: R(L.T("Holograms"), () => $"{OnOff(Base().Holograms)} ({BaseName()})", () => _s.Holograms == Base().Holograms, () => { _s.Holograms = Base().Holograms; MarkCustom(); ApplyEffects(); UpdateLabels(); })),
			Tip(Row(null, L.T("Strength"), hologramStrength.Panel, indent: true, reset: R(L.T("Hologram strength"), () => $"{d.HologramStrength:0.00} \u00D7", () => Math.Abs(_s.HologramStrength - d.HologramStrength) < 0.005f, () => { _s.HologramStrength = d.HologramStrength; ApplyEffects(); })),
				L.T("1 is the game's look.")),
			animateRow,
			Tip(Row("\uE706", L.T("Bloom"), bloom, reset: R(L.T("Bloom"), () => $"{OnOff(Base().Bloom)} ({BaseName()})", () => _s.Bloom == Base().Bloom, () => { _s.Bloom = Base().Bloom; MarkCustom(); ApplyEffects(); UpdateLabels(); })),
				L.T("A glow around bright light: screens, neon, lamps, holograms.")),
			Tip(Row(null, L.T("Intensity"), bloomIntensity.Panel, indent: true, reset: R(L.T("Bloom intensity"), () => $"{d.BloomIntensity:0.00} \u00D7", () => Math.Abs(_s.BloomIntensity - d.BloomIntensity) < 0.005f, () => { _s.BloomIntensity = d.BloomIntensity; ApplyEffects(); })),
				L.T("1 is the calibrated value.")),
			Tip(Row("\uE771", L.T("Game colour grade (LUT)"), new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { lutName, grade } }, reset: R(L.T("Game colour grade (LUT)"), () => OnOff(d.GameGrade), () => _s.GameGrade == d.GameGrade, () => { _s.GameGrade = d.GameGrade; ApplyEffects(); })),
				L.T("The game render goes through the game's own colour grade: the LUT of the area the camera stands in.")),
			TuneRow("grade_emissive", L.T("Emissives and screens"), L.T("How much of the colour grade emissive surfaces and screens take.")),
			Row("\uE790", L.T("Decals"), decals, reset: Studio(L.T("Decals"), "DecalsMenu")),
			Row("\uE804", L.T("Road textures"), roads, reset: Studio(L.T("Road textures"), "SurfacesMenu")),
			Row("\uE945", L.T("Visual effects (particles)"), particles, reset: Studio(L.T("Visual effects"), "PlayEffectsMenu")),
			TuneRow("particle_lamp_gain", L.T("Lamps on smoke and steam"), L.T("How strongly the lamps around smoke and steam light them, in the game render.")),
			TuneRow("particle_night_ambient", L.T("Night ambient"), L.T("The ambient light of smoke and steam at night, from the lights alone.")));
		// Three columns side by side when the window has the width, else Light beside Air over Surfaces, the
		// most even split of the rows: the popup stays short enough to need no scrollbar.
		var columns = new AdaptiveColumns(new UIElement[] { light, air, surfaces }, new[] { new[] { 0 }, new[] { 1 }, new[] { 2 } }, new[] { new[] { 0 }, new[] { 1, 2 } });
		var reset = new HyperlinkButton { Content = L.T("Reset all to defaults"), Padding = new Thickness(0), FontSize = 12 };
		var body = new StackPanel
		{
			Spacing = 4,
			Children =
			{
				Title(L.T("Effects of the preview"), reset),
				Hint(L.T("The game render draws every effect ticked here, with the hour and the weather. The work view shows Studio's own picture: Textured draws holograms and decals, the other modes draw none.")),
				columns.Grid,
				Hint(L.T("The quality level sets the effects: change one by hand and the level reads Custom. Effects draw in the game render only. Animate applies in every mode. Light channels, shadows of the lights, lights and rays in the fog show where the scene is lit by its own lights: at night or inside. The arrow at a row's end gives back its default."), top: 8),
			},
		};
		var flyout = Popup(body, columns);
		body.Children.Add(SettingsLink("render", flyout));
		void Sync() => Synced(() =>
		{
			PullLive();
			// view_settings (MCP) may have changed Studio's switches since: in Rendered, take them back. In the
			// other modes the engine holds the original picture, and the popup shows the saved switches.
			interior.IsOn = _s.AutoInterior;
			channels.IsOn = _s.LightChannels;
			shadows.IsOn = _s.Shadows;
			units.IsOn = _s.LightUnits;
			lightShapes.IsOn = _s.LightShapes;
			softness.IsOn = _s.ShadowSoftness;
			holograms.IsOn = _s.Holograms;
			hologramStrength.Set(_s.HologramStrength);
			bloom.IsOn = _s.Bloom;
			bloomIntensity.Set(_s.BloomIntensity);
			// In every mode, and view_settings (MCP) may have changed it since.
			animate.IsOn = _s.AnimateMaterials;
			if (animateRow != null)
			{
				ToolTipService.SetToolTip(animateRow, AnimateTip());
			}
			unitScale.Set(_s.LightUnitScale);
			Where();
			// view_settings effects.time_of_day may have changed the hour since.
			hour.Set(_s.Hour);
			Clock(_s.Hour);
			HourState();
			auto.IsOn = _s.AutoExposure;
			exposure.Set(_s.ExposureEv);
			fog.IsOn = _s.FogVolumes;
			gameFogStrength.Set(_s.GameFogStrength);
			// view_settings effects.weather may have changed it since, in any mode.
			weather.SelectedIndex = Math.Clamp(_s.Weather, 0, weather.Items.Count - 1);
			density.Set(_s.FogDensity);
			fogLights.IsOn = _s.FogLights;
			fogLightGain.Set(_s.FogLightGain);
			fogShadows.IsOn = _s.FogShadows;
			sunShadows.IsOn = _s.SunShadows;
			skyOcclusion.IsOn = _s.SkyOcclusion;
			grade.IsOn = _s.GameGrade;
			areaSpecular.IsOn = _s.AreaSpecular;
			roomEnvironment.IsOn = _s.RoomEnvironment;
			roomGain.Set(_s.RoomEnvironmentGain);
			emissive.IsOn = _s.EmissiveLights;
			emissiveScreens.IsChecked = _s.EmissiveScreens;
			emissiveLarge.IsChecked = _s.EmissiveLargeSigns;
			emissiveSmall.IsChecked = _s.EmissiveSmallSigns;
			emissiveHolograms.IsChecked = _s.EmissiveHolograms;
			emissiveGain.Set(_s.EmissiveLightGain);
			emissiveMax.Set(_s.EmissiveLightMax);
			ssr.SelectedIndex = Math.Clamp(_s.ScreenReflections, 0, ssr.Items.Count - 1);
			ao.SelectedIndex = Math.Clamp(_s.AmbientOcclusion, 0, ao.Items.Count - 1);
			aoAreas.IsOn = _s.AoAreas;
			gi.SelectedIndex = Math.Clamp(_s.GlobalIllumination, 0, gi.Items.Count - 1);
			giStrength.Set(_s.GiStrength);
			giLamps.IsOn = _s.GiLamps;
			GiLampsEnabled();
			shadowMesh.SelectedIndex = Math.Clamp(_s.ShadowMeshQuality, 0, shadowMesh.Items.Count - 1);
			probes.IsOn = _s.ReflectionProbes;
			reflectionStrength.Set(_s.ReflectionStrength);
			probeAmbient.IsOn = _s.ProbeAmbient;
			Array.ForEach(Tunings, t => tuneFields[t.Key].Set(t.Get()));
			decals.IsOn = _studio!.IsChecked("DecalsMenu");
			roads.IsOn = _studio.IsChecked("SurfacesMenu");
			particles.IsOn = _studio.IsChecked("PlayEffectsMenu");
		});
		Bind(interior, nameof(MenuState.AutoInterior), EffectsBack);
		Bind(channels, nameof(MenuState.LightChannels), EffectsBack);
		Bind(shadows, nameof(MenuState.Shadows), EffectsBack);
		Bind(units, nameof(MenuState.LightUnits), EffectsBack);
		Bind(lightShapes, nameof(MenuState.LightShapes), EffectsBack);
		Bind(softness, nameof(MenuState.ShadowSoftness), EffectsBack);
		Bind(holograms, nameof(MenuState.Holograms), EffectsBack);
		Bind(hologramStrength.Panel, nameof(MenuState.HologramStrength), EffectsBack);
		Bind(bloom, nameof(MenuState.Bloom), EffectsBack);
		Bind(bloomIntensity.Panel, nameof(MenuState.BloomIntensity), EffectsBack);
		Bind(animate, nameof(MenuState.AnimateMaterials), EffectsBack);
		Bind(unitScale.Panel, nameof(MenuState.LightUnitScale), EffectsBack);
		Bind(hour.Panel, nameof(MenuState.Hour), EffectsBack);
		Bind(auto, nameof(MenuState.AutoExposure), EffectsBack);
		Bind(exposure.Panel, nameof(MenuState.ExposureEv), EffectsBack);
		Bind(fog, nameof(MenuState.FogVolumes), EffectsBack);
		Bind(gameFogStrength.Panel, nameof(MenuState.GameFogStrength), EffectsBack);
		Bind(weather, nameof(MenuState.Weather), EffectsBack);
		Bind(density.Panel, nameof(MenuState.FogDensity), EffectsBack);
		Bind(fogLights, nameof(MenuState.FogLights), EffectsBack);
		Bind(fogLightGain.Panel, nameof(MenuState.FogLightGain), EffectsBack);
		Bind(fogShadows, nameof(MenuState.FogShadows), EffectsBack);
		Bind(sunShadows, nameof(MenuState.SunShadows), EffectsBack);
		Bind(skyOcclusion, nameof(MenuState.SkyOcclusion), EffectsBack);
		Bind(grade, nameof(MenuState.GameGrade), EffectsBack);
		Bind(areaSpecular, nameof(MenuState.AreaSpecular), EffectsBack);
		Bind(roomEnvironment, nameof(MenuState.RoomEnvironment), EffectsBack);
		Bind(roomGain.Panel, nameof(MenuState.RoomEnvironmentGain), EffectsBack);
		Bind(emissive, nameof(MenuState.EmissiveLights), EffectsBack);
		Bind(emissiveScreens, nameof(MenuState.EmissiveScreens), EffectsBack);
		Bind(emissiveLarge, nameof(MenuState.EmissiveLargeSigns), EffectsBack);
		Bind(emissiveSmall, nameof(MenuState.EmissiveSmallSigns), EffectsBack);
		Bind(emissiveHolograms, nameof(MenuState.EmissiveHolograms), EffectsBack);
		Bind(emissiveGain.Panel, nameof(MenuState.EmissiveLightGain), EffectsBack);
		Bind(emissiveMax.Panel, nameof(MenuState.EmissiveLightMax), EffectsBack);
		Bind(ssr, nameof(MenuState.ScreenReflections), EffectsBack);
		Bind(ao, nameof(MenuState.AmbientOcclusion), EffectsBack);
		Bind(aoAreas, nameof(MenuState.AoAreas), EffectsBack);
		Bind(gi, nameof(MenuState.GlobalIllumination), EffectsBack);
		Bind(giStrength.Panel, nameof(MenuState.GiStrength), EffectsBack);
		Bind(giLamps, nameof(MenuState.GiLamps), EffectsBack);
		Bind(shadowMesh, nameof(MenuState.ShadowMeshQuality), EffectsBack);
		Bind(probes, nameof(MenuState.ReflectionProbes), EffectsBack);
		Bind(reflectionStrength.Panel, nameof(MenuState.ReflectionStrength), EffectsBack);
		Bind(probeAmbient, nameof(MenuState.ProbeAmbient), EffectsBack);
		Watch(flyout, Sync);
		flyout.Opening += (_, _) => Guard("effects menu", Sync);
		void Where()
		{
			where.Text = D3DRenderer.Interior ? L.T("inside") : L.T("outside");
			int n = D3DRenderer.LastShadowLights;
			shadowed.Text = _s.Shadows ? (n == 1 ? L.T("1 light") : L.F("{0} lights", n)) : "";
			bool sunDrawn = _s.Mode == "rendered" && _s.SunShadows;
			sunState.Text = sunDrawn ? L.F("{0} casters", D3DRenderer.SunCasters) : "";
			ToolTipService.SetToolTip(sunState, sunDrawn && !double.IsNaN(D3DRenderer.LastSunGpuMs) ? L.F("Last sun map: {0} ms of GPU", D3DRenderer.LastSunGpuMs.ToString("0.0")) : null);
			bool skyDrawn = _s.Mode == "rendered" && _s.SkyOcclusion;
			skyState.Text = skyDrawn ? L.F("{0} casters", D3DRenderer.SkyCasters) : "";
			ToolTipService.SetToolTip(skyState, skyDrawn && !double.IsNaN(D3DRenderer.LastSkyGpuMs) ? L.F("{0} depth maps drawn, the last one in {1} ms of GPU", D3DRenderer.SkySlicesDrawn, D3DRenderer.LastSkyGpuMs.ToString("0.0")) : null);
			string lut = D3DRenderer.GradeLutShown;
			lutName.Text = _s.GameGrade && lut.Length > 0 ? LutShort(lut) : "";
			bool game = _s.Mode == "rendered";
			ssrState.Text = game && _s.ScreenReflections > 0 && !double.IsNaN(D3DRenderer.LastSsrCopyGpuMs) ? L.F("{0} ms", D3DRenderer.LastSsrCopyGpuMs.ToString("0.0")) : "";
			shadowMeshState.Text = game && D3DRenderer.SunTriangles > 0 ? L.F("{0} sun triangles", D3DRenderer.SunTriangles.ToString("N0", System.Globalization.CultureInfo.CurrentCulture)) : "";
			giState.Text = game && _s.GlobalIllumination > 0 && !double.IsNaN(D3DRenderer.LastGiGpuMs) ? L.F("{0} ms", D3DRenderer.LastGiGpuMs.ToString("0.00")) : "";
			aoState.Text = game && _s.AmbientOcclusion > 0 && !double.IsNaN(D3DRenderer.LastAoGpuMs) ? L.F("{0} ms", D3DRenderer.LastAoGpuMs.ToString("0.00")) : "";
			probeState.Text = game && _s.ReflectionProbes ? L.F("{0} shown", D3DRenderer.ProbesShown) : "";
			ToolTipService.SetToolTip(probeState, game && _s.ReflectionProbes ? L.F("{0} probes built. Last frame: {1} ms of GPU. {2}", D3DRenderer.ProbesBuilt, double.IsNaN(D3DRenderer.LastProbeGpuMs) ? "-" : D3DRenderer.LastProbeGpuMs.ToString("0.0"), D3DRenderer.ProbeNames) : null);
			probeAmbientState.Text = _s.ProbeAmbient ? L.F("{0} shown", D3DRenderer.AmbientProbesShown) : "";
			bool emissiveDrawn = _s.Mode == "rendered" && _s.EmissiveLights;
			System.Text.Json.Nodes.JsonObject? census = emissiveDrawn ? EmissiveLights.State() : null;
			emissiveState.Text = census == null ? "" : L.F("{0} of {1}", (int?)census["lights"] ?? 0, (int?)census["instances"] ?? 0);
			ToolTipService.SetToolTip(emissiveState, census == null ? null : L.F("{0} emissive parts lit near the camera, of {1} found. {2} meshes read, {3} with emissive parts.", (int?)census["lights"] ?? 0, (int?)census["instances"] ?? 0, (int?)census["meshes_read"] ?? 0, (int?)census["meshes_with_emitters"] ?? 0));
			ToolTipService.SetToolTip(lutName, lut.Length > 0 ? L.F("{0}, {1} grade areas loaded", lut, AreaGradeState.Count) : null);
		}
		// The camera may walk in or out while the popup is open.
		DispatcherTimer? whereTimer = null;
		flyout.Opened += (_, _) => { whereTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) }; whereTimer.Tick += (_, _) => Guard("interior state", Where); whereTimer.Start(); };
		flyout.Closed += (_, _) => whereTimer?.Stop();
		reset.Click += (_, _) => Change("reset effects", () =>
		{
			(_s.Hour, _s.AutoInterior, _s.LightChannels, _s.Shadows, _s.LightUnits, _s.LightUnitScale, _s.LightShapes, _s.ShadowSoftness, _s.Holograms, _s.HologramStrength, _s.FogVolumes, _s.FogDensity, _s.FogLights, _s.FogLightGain, _s.FogShadows, _s.AutoExposure, _s.ExposureEv) = (d.Hour, d.AutoInterior, d.LightChannels, d.Shadows, d.LightUnits, d.LightUnitScale, d.LightShapes, d.ShadowSoftness, d.Holograms, d.HologramStrength, d.FogVolumes, d.FogDensity, d.FogLights, d.FogLightGain, d.FogShadows, d.AutoExposure, d.ExposureEv);
			Base().WriteTo(_s);
			_s.BloomIntensity = d.BloomIntensity;
			(_s.SunShadows, _s.SkyOcclusion, _s.GameGrade) = (d.SunShadows, d.SkyOcclusion, d.GameGrade);
			(_s.RoomEnvironmentGain, _s.EmissiveLightGain, _s.ReflectionStrength) = (d.RoomEnvironmentGain, d.EmissiveLightGain, d.ReflectionStrength);
			(_s.EmissiveScreens, _s.EmissiveLargeSigns, _s.EmissiveSmallSigns, _s.EmissiveHolograms) = (d.EmissiveScreens, d.EmissiveLargeSigns, d.EmissiveSmallSigns, d.EmissiveHolograms);
			_s.GameTuning.Clear();
			Array.ForEach(Tunings, t => t.Set(TuningDefaults[t.Key]));
			(_s.GameFogStrength, _s.Weather) = (d.GameFogStrength, d.Weather);
			_s.AnimateMaterials = D3DRenderer.AnimateMaterials = d.AnimateMaterials;
			MarkCustom();
			UpdateLabels();
			_studio!.Toggle("AtmosphereMenu", true);
			_studio.Toggle("DecalsMenu", true);
			_studio.Toggle("SurfacesMenu", true);
			_studio.Toggle("PlayEffectsMenu", true);
			_studio.Night(_s.Mode == "lights_only");
			ApplyEffects();
			Sync();
		});
		return flyout;
	}

	// ---- Performance --------------------------------------------------------------------------------

	private static Flyout PerformanceFlyout()
	{
		var readout = new TextBlock { FontFamily = Font("MonoFont"), FontSize = 12, Foreground = Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center };
		var level = new Slider { Minimum = 0, Maximum = Quality.Levels.Length - 1, StepFrequency = 1, TickFrequency = 1, TickPlacement = TickPlacement.Outside, IsThumbToolTipEnabled = false, SnapsTo = SliderSnapsTo.Ticks };
		AutomationProperties.SetName(level, L.T("Render quality"));
		var levelNames = new Grid { Margin = new Thickness(0, 2, 0, 0) };
		foreach ((QualityLevel q, int i) in Quality.Levels.Select((q, i) => (q, i)))
		{
			levelNames.ColumnDefinitions.Add(new ColumnDefinition());
			var name = new TextBlock { Text = LevelName(q.Name), FontSize = 12, Foreground = Brush("TextSecondaryBrush"), TextAlignment = i == 0 ? TextAlignment.Left : i == Quality.Levels.Length - 1 ? TextAlignment.Right : TextAlignment.Center, TextWrapping = TextWrapping.Wrap };
			Grid.SetColumn(name, i);
			levelNames.Children.Add(name);
		}
		var custom = new TextBlock { FontSize = 12, Foreground = Brush("AccentBrush") };
		var auto = new Button { Content = L.T("Auto"), IsEnabled = false, FontSize = 12, Padding = new Thickness(10, 3, 10, 4) };
		ToolTipService.SetToolTip(auto, L.F("Auto: picks the level from this PC. {0}.", NotBuilt));
		var range = NumberField(20, 600, 10, 0, "m");
		var textures = new ComboBox { FontSize = 12, MinWidth = 150, Items = { Item(L.T("Light (512 px)"), 512), Item(L.T("Standard (1024 px)"), 1024), Item(L.T("High (2048 px)"), 2048) } };
		var stats = Hint("", top: 8);
		// How many of the effect switches the level turns on; the tooltip names them.
		var levelFx = Readout("");
		// Studio's own GPU timestamps and the still view's counts, so each effect's cost shows.
		var gpu = new TextBlock { FontFamily = Font("MonoFont"), FontSize = 12, Foreground = Brush("TextSecondaryBrush"), TextWrapping = TextWrapping.Wrap, MaxWidth = 620, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0) };
		// The scene counts of the last read: a rate per second from their change.
		long lastDrawn = -1, lastKept = 0;
		var since = System.Diagnostics.Stopwatch.StartNew();
		var limitOn = Switch();
		var limit = SliderField(10, 240, 1, null, new NumberField(10, 240, 1, 0, "fps"));
		var idle = SliderField(0, 60, 1, null, new NumberField(0, 60, 1, 0, "fps"));
		var motion = SliderField(0, 120, 5, null, new NumberField(0, 120, 5, 0, "fps"));
		var grid = Switch();
		var background = new Segmented((L.T("Pause"), BackgroundRate.Pause), (L.T("10 fps"), BackgroundRate.Ten), (L.T("As in front"), BackgroundRate.Same));

		level.ValueChanged += (_, e) => Change("quality", () => ApplyLevel((int)Math.Round(e.NewValue)));
		range.Changed = v => Change("material distance", () => { ApplyMaterials((float)v, null); MarkCustom(); UpdateLabels(); });
		textures.SelectionChanged += (_, _) => Change("textures", () => { if (textures.SelectedItem is ComboBoxItem { Tag: int px }) { ApplyMaterials(null, px); MarkCustom(); UpdateLabels(); } });
		limitOn.Toggled += (_, _) => Change("limit", () => { _s.LimitOn = FramePacer.LimitOn = limitOn.IsOn; UpdateLabels(); });
		limit.Box!.Changed = v => Change("limit", () => { _s.LimitFps = FramePacer.LimitFps = (int)Math.Round(v); UpdateLabels(); });
		background.Changed = rate => Change("background", () => _s.Background = FramePacer.Background = rate);
		idle.Box!.Changed = v => Change("still view", () => { _s.IdleFps = D3DRenderer.IdleFps = (int)Math.Round(v); });
		motion.Box!.Changed = v => Change("moving view", () => { _s.MotionFps = D3DRenderer.MotionFps = (int)Math.Round(v); });
		grid.Toggled += (_, _) => Change("light grid", () => _s.LightGrid = D3DRenderer.LightGrid = grid.IsOn);

		var d = new MenuState();
		ResetButton R(string what, Func<string> value, Func<bool> isDefault, Action restore) =>
			Reset(() => L.F("{0}: {1}", what, value()), isDefault, () => Change("reset", () => { restore(); Sync(); }));
		var levelReset = R(L.T("Render quality"), () => LevelText(d.Level), () => _s.Level == d.Level, () => ApplyLevel(d.Level));
		// Studio's own default (StudioSettings.ViewDistance): Medium view.
		var streamingReset = R(L.T("Streaming distance"), () => L.T("Medium view"), () => ToolbarCompact.Distance is not { } box || box.SelectedIndex == 1, () => ToolbarCompact.Distance!.SelectedIndex = 1);
		// A value of the level resets to the last level chosen.
		var rangeReset = R(L.T("Game materials within"), () => $"{Base().MaterialRange:0} m ({BaseName()})", () => _studio?.Renderer is not { } r || Math.Abs(r.MaterialRange - Base().MaterialRange) < 0.5f, () => { ApplyMaterials(Base().MaterialRange, null); MarkCustom(); UpdateLabels(); });
		var texturesReset = R(L.T("Textures"), () => $"{Base().TextureLimit} px ({BaseName()})", () => _studio?.Renderer is not { } r || r.TextureLimit == Base().TextureLimit, () => { ApplyMaterials(null, Base().TextureLimit); MarkCustom(); UpdateLabels(); });
		var limitReset = R(L.T("Maximum FPS"), () => d.LimitOn ? L.F("on, {0} fps", d.LimitFps) : L.T("off"), () => _s.LimitOn == d.LimitOn && _s.LimitFps == d.LimitFps, () => { _s.LimitOn = FramePacer.LimitOn = d.LimitOn; _s.LimitFps = FramePacer.LimitFps = d.LimitFps; UpdateLabels(); });
		var idleReset = R(L.T("FPS when idle"), () => $"{d.IdleFps} fps", () => _s.IdleFps == d.IdleFps, () => _s.IdleFps = D3DRenderer.IdleFps = d.IdleFps);
		var motionReset = R(L.T("Smooth while moving"), () => $"{d.MotionFps} fps", () => _s.MotionFps == d.MotionFps, () => _s.MotionFps = D3DRenderer.MotionFps = d.MotionFps);
		var gridReset = R(L.T("Light grid"), () => L.T("on"), () => _s.LightGrid, () => _s.LightGrid = D3DRenderer.LightGrid = true);
		var backgroundReset = R(L.T("FPS in background"), () => BackgroundName(d.Background), () => _s.Background == d.Background, () => _s.Background = FramePacer.Background = d.Background);

		var quality = Column(L.T("Render quality"),
			level, levelNames, custom,
			Row("\uE9A6", L.T("Streaming distance"), StreamingSlot, reset: streamingReset),
			Row("\uE81E", L.T("Game materials within"), range.Panel, reset: rangeReset),
			Row("\uE91B", L.T("Textures"), textures, reset: texturesReset));
		// The level's header holds its reset and the Auto button.
		((Grid)quality.Children[0]).Children.Add(Right(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { auto, levelReset.Button } }));
		var levelValues = Column(L.T("Also set by the level"),
			Row("\uE8A9", L.T("Multilayer microblends"), Readout(L.T("on"))),
			Row("\uE9F3", L.T("Fog volumes within"), Readout("400 m")),
			Row("\uE890", L.T("Effects in the game render"), levelFx));
		var frames = Column(L.T("Frame rate"),
			Row("\uE916", L.T("Maximum FPS"), new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { limitOn, limit.Panel } }, reset: limitReset),
			Tip(Row("\uE7C2", L.T("Smooth while moving"), motion.Panel, reset: motionReset),
				L.T("While the camera moves, a view too heavy to keep this many frames a second is drawn in fewer pixels. It is sharp again as soon as it stops. 0: always sharp.")),
			Row("\uE895", L.T("FPS when idle"), idle.Panel, reset: idleReset),
			Tip(Row("\uE80A", L.T("Light grid (faster, same picture)"), grid, reset: gridReset),
				L.T("Each pixel visits only the lights of its 5 m cell, not all of them. Off only to compare.")),
			Row("\uE7C4", L.T("FPS in background"), background.Panel, reset: backgroundReset),
			Hint(L.T("FPS when idle: nothing moves, loads or changes, so the view is redrawn only this often. 0 redraws every frame. FPS in background: Studio minimised or hidden. Out of focus, it keeps the maximum."), top: 6, maxWidth: 340));
		var columns = new AdaptiveColumns(new UIElement[] { quality, levelValues, frames }, new[] { new[] { 0 }, new[] { 1 }, new[] { 2 } }, new[] { new[] { 0, 1 }, new[] { 2 } });
		var body = new StackPanel { Spacing = 4, Children = { Title(L.T("Performance"), readout), columns.Grid, stats, gpu } };
		var flyout = Popup(body, columns);
		body.Children.Add(SettingsLink("render", flyout));
		DispatcherTimer? timer = null;
		static string Ms(double ms) => double.IsNaN(ms) ? "–" : $"{ms:0.00} ms";
		void Read()
		{
			long drawn = D3DRenderer.ScenesDrawn, kept = D3DRenderer.ScenesKept;
			double seconds = since.Elapsed.TotalSeconds;
			string rate = lastDrawn < 0 || seconds <= 0 ? "–" : L.F("{0:0} drawn, {1:0} kept a second", (drawn - lastDrawn) / seconds, (kept - lastKept) / seconds);
			(lastDrawn, lastKept) = (drawn, kept);
			since.Restart();
			string reason = D3DRenderer.LastDrawReason is { Length: > 0 } r0 ? L.F(" · last drawn for: {0}", r0) : "";
			// A kept frame measures nothing: the times are those of the last scene drawn.
			gpu.Text = L.F("GPU, last scene drawn: scene {0} · fog {1} · shadows {2}", Ms(D3DRenderer.LastSceneGpuMs), Ms(D3DRenderer.LastFogGpuMs), Ms(D3DRenderer.LastShadowGpuMs))
				+ (D3DRenderer.Bloom ? L.F(" · bloom {0}", Ms(D3DRenderer.LastBloomGpuMs)) : "")
				+ "\n" + L.F("Scenes: {0}{1}", rate, reason)
				+ (D3DRenderer.LightGrid ? "\n" + L.F("Light grid: {0:N0} entries, busiest cell {1} lights", D3DRenderer.GridEntries, D3DRenderer.GridBusiestCell) : "")
				+ (D3DRenderer.WireOverlay ? "\n" + L.F("Wireframe on solid: {0:N0} draw calls within {1:0} m", D3DRenderer.WireOverlayDraws, D3DRenderer.WireRange) : "");
			readout.Text = FramePacer.MeasuredFps > 0 ? $"{FramePacer.MeasuredFps} fps · {FramePacer.MeasuredMs:0.0} ms" : "";
			D3DRenderer? r = _studio!.Renderer;
			stats.Text = r == null ? "" : r.MaterialSource == null ? L.T("Open the game's archives to read its materials.")
				: L.F("{0:N0} meshes with their materials · {1:N0} textures ({2:N0} MB of {3:N0}){4} · {5:N0} parts drawn with materials.", r.SurfaceCount, r.TextureCount, r.TextureBytes >> 20, r.TextureBudgetNow >> 20, r.MaterialLoads > 0 ? L.F(" · {0} loading", r.MaterialLoads) : "", r.MaterialDraws);
		}
		Bind(limitOn, nameof(MenuState.LimitOn), PerfBack);
		Bind(limit.Panel, nameof(MenuState.LimitFps), PerfBack);
		Bind(idle.Panel, nameof(MenuState.IdleFps), PerfBack);
		Bind(motion.Panel, nameof(MenuState.MotionFps), PerfBack);
		Bind(grid, nameof(MenuState.LightGrid), PerfBack);
		Bind(level, nameof(MenuState.Level), PerfBack);
		Bind(background.Panel, nameof(MenuState.Background), PerfBack);
		Watch(flyout, Sync);
		flyout.Opening += (_, _) => Guard("performance menu", () => { lastDrawn = -1; Sync(); });
		void Sync() => Synced(() =>
		{
			PullLive();
			D3DRenderer? r = _studio!.Renderer;
			level.Value = _s.Level >= 0 ? _s.Level : Math.Clamp(_s.LastLevel, 0, Quality.Levels.Length - 1);
			custom.Text = _s.Level < 0 ? L.T("Custom: a value below was changed by hand.") : "";
			range.Value = r?.MaterialRange > 0 ? r.MaterialRange : Quality.Levels[Math.Max(_s.Level, 0)].MaterialRange;
			textures.SelectedItem = textures.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (int)i.Tag == (r?.TextureLimit ?? 1024));
			limitOn.IsOn = _s.LimitOn;
			limit.Set(_s.LimitFps);
			// view_settings (MCP) may have changed it since.
			idle.Set(_s.IdleFps);
			motion.Set(_s.MotionFps);
			grid.IsOn = _s.LightGrid;
			background.Select(_s.Background);
			string[] on = Base().EffectsOn();
			levelFx.Text = L.F("{0} of {1}", on.Length, QualityLevel.EffectCount);
			ToolTipService.SetToolTip(levelFx, on.Length == 0 ? L.T("None: Studio's original picture.") : string.Join(", ", on.Select(EffectName)));
			Read();
		});
		flyout.Opened += (_, _) => { timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) }; timer.Tick += (_, _) => Guard("performance readout", Read); timer.Start(); };
		flyout.Closed += (_, _) => timer?.Stop();
		return flyout;
	}

	private static void RunSteps(string steps)
	{
		foreach (string step in steps.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
		{
			string[] kv = step.Split(':', 2);
			string value = kv.Length > 1 ? kv[1] : "";
			switch (kv[0])
			{
				case "mode":
					SetMode(Modes.First(m => m.Id == value), save: false);
					break;
				case "level":
					ApplyLevel(int.Parse(value, System.Globalization.CultureInfo.InvariantCulture));
					break;
				case "limit":
					FramePacer.LimitFps = _s.LimitFps = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
					UpdateLabels();
					break;
				default:
					StudioLog.Warn(Part, "check step not understood: " + step);
					break;
			}
		}
		Later(() => StudioLog.Info(Part, $"check steps, 45 s on: {FramePacer.MeasuredFps} fps, {FramePacer.MeasuredMs:0.0} ms a frame"), TimeSpan.FromSeconds(45));
		StudioLog.Info(Part, $"check steps done: {steps} -> fog volumes {(FogFeedState.Enabled ? "on" : "off")}, materials {_studio?.Renderer?.MaterialRange} m, textures {_studio?.Renderer?.TextureLimit} px, shading {_studio?.Renderer?.Shading}, wireframe {_studio?.Renderer?.Wireframe}");
	}

	private static string ShadingOf(string mode) => mode switch
	{
		"lights_only" or "clay" => "ShadeClay",
		"tint_by_resource" => "ShadeTinted",
		"colour_by_node_type" => "ShadeType",
		_ => "ShadeMaterial",
	};

	// The materials' distance and texture size. Studio's SetMaterials turns Material shading on, so a mode
	// drawn without game materials (Clay, Lights only, the inspect modes) only stores the distance in
	// Studio's own slider and sets the texture size: both apply when a textured mode comes back.
	private static void ApplyMaterials(float? range, int? textureLimit)
	{
		StudioBridge studio = _studio!;
		if (ShadingOf(_s.Mode) == "ShadeMaterial")
		{
			studio.Materials(_s.Mode != "flat_colours", range, textureLimit);
			return;
		}
		if (range is float r)
		{
			studio.Window.MaterialRangeSlider.Value = Math.Clamp(r, 20f, 600f);
		}
		if (textureLimit is int px && studio.Renderer is { } renderer && renderer.TextureLimit != px)
		{
			renderer.TextureLimit = px;
			renderer.ResetMaterials();
		}
	}

	// A level writes its values like a preset.
	private static void ApplyLevel(int index)
	{
		QualityLevel q = Quality.Levels[Math.Clamp(index, 0, Quality.Levels.Length - 1)];
		_s.Level = _s.LastLevel = Array.IndexOf(Quality.Levels, q);
		q.WriteTo(_s);
		ApplyMaterials(q.MaterialRange, q.TextureLimit);
		ApplyEffects();
		UpdateLabels();
		StudioLog.Info(Part, $"quality {q.Name}: materials {q.MaterialRange} m, textures {q.TextureLimit} px, effects {string.Join(", ", q.EffectsOn())}");
	}

	// The last level chosen, whose values a reset gives back once the level reads Custom.
	private static QualityLevel Base() => Quality.Levels[Math.Clamp(_s.LastLevel, 0, Quality.Levels.Length - 1)];

	// A value of the level changed by hand: the level reads Custom unless every value still matches one.
	private static void MarkCustom()
	{
		if (_studio?.Renderer is D3DRenderer r)
		{
			_s.Level = LiveLevel(r);
		}
	}

	private static void UpdateLabels()
	{
		ViewMode mode = Modes.FirstOrDefault(m => m.Id == _s.Mode) ?? Modes[0];
		if (_modeIcon != null && _modeText != null)
		{
			_modeIcon.Glyph = mode.Glyph;
			_modeText.Text = ModeName(mode);
		}
		PerfLabel();
		// A label's width changed: the toolbar may wrap differently.
		_wrap?.Queue();
	}

	// ---- Building blocks ----------------------------------------------------------------------------

	// Runs an action at the next turn of the UI thread (a DispatcherTimer of zero: DispatcherQueue's type
	// lives in a projection NCWE.Render does not reference).
	public static void Later(Action action, TimeSpan delay = default)
	{
		var timer = new DispatcherTimer { Interval = delay };
		timer.Tick += (_, _) => { timer.Stop(); action(); };
		timer.Start();
	}

	private static void Change(string what, Action action)
	{
		if (!_syncing)
		{
			Guard(what, () => { action(); _s.Save(); });
			RefreshResets();
			RefreshMarks();
		}
	}

	private static void Synced(Action action)
	{
		_syncing = true;
		try
		{
			action();
		}
		finally
		{
			_syncing = false;
		}
		RefreshResets();
	}

	private static readonly System.Collections.Generic.List<ResetButton> Resets = new();

	// A reset arrow for one option (ResetButton), kept current after every change and popup opening.
	internal static ResetButton Reset(Func<string> text, Func<bool> isDefault, Action restore)
	{
		var reset = new ResetButton(text, isDefault, () => Guard("reset", restore));
		Resets.Add(reset);
		return reset;
	}

	internal static void RefreshResets()
	{
		foreach (ResetButton reset in Resets)
		{
			Guard("reset state", reset.Refresh);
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

	private static FontFamily Font(string key) => (FontFamily)Application.Current.Resources[key];

	// For ToolbarCompact and ToolbarWrap.
	internal static void Safe(string what, Action action) => Guard(what, action);

	internal static Grid Line(string glyph, string label, UIElement control, ResetButton? reset = null) => Row(glyph, label, control, reset: reset);

	internal static TextBlock Note(string text) => Hint(text, top: 6);

	// The selection tint lives in the camera popup (ToolbarCompact) and is saved with the menu's choices.
	internal static float SelectionTintDefault { get; } = new MenuState().SelectionTint;

	internal static void SetSelectionTint(float value) =>
		Change("selection tint", () => _s.SelectionTint = D3DRenderer.SelectionTint = Math.Clamp(value, 0f, 1f));

	// view_settings (MCP) may have changed it since: the popup shows the renderer's value and keeps it.
	internal static float SelectionTint()
	{
		_s.SelectionTint = D3DRenderer.SelectionTint;
		return _s.SelectionTint;
	}

	// "toxic_rain" reads "Toxic rain": the English name, for the log.
	private static string WeatherId(int index)
	{
		string id = EnvironmentTables.States[Math.Clamp(index, 0, EnvironmentTables.States.Length - 1)].Replace('_', ' ');
		return char.ToUpperInvariant(id[0]) + id[1..];
	}

	// Texts shown for names that live in data: each is a literal here so that the catalog generator finds it.
	private static string WeatherName(int index) => WeatherId(index) switch
	{
		"Sunny" => L.T("Sunny"),
		"Light clouds" => L.T("Light clouds"),
		"Cloudy" => L.T("Cloudy"),
		"Heavy clouds" => L.T("Heavy clouds"),
		"Fog" => L.T("Fog"),
		"Rain" => L.T("Rain"),
		"Toxic rain" => L.T("Toxic rain"),
		"Pollution" => L.T("Pollution"),
		"Sandstorm" => L.T("Sandstorm"),
		var other => other,
	};

	private static string ModeName(ViewMode mode) => mode.Id switch
	{
		"rendered" => L.T("Game render"),
		"textured" => L.T("Textured"),
		"lights_only" => L.T("Lights only"),
		"clay" => L.T("Clay"),
		"flat_colours" => L.T("Flat colours"),
		"wireframe_solid" => L.T("Wireframe on solid"),
		"wireframe_see_through" => L.T("Wireframe"),
		"tint_by_resource" => L.T("Tint by resource"),
		"colour_by_node_type" => L.T("Colour by node type"),
		_ => mode.Name,
	};

	private static string ModeQualifier(ViewMode mode) => mode.Qualifier switch
	{
		"hour, weather, effects" => L.T("hour, weather, effects"),
		"flat light" => L.T("flat light"),
		"no textures" => L.T("no textures"),
		"textures freed" => L.T("textures freed"),
		var other => other,
	};

	// The GI levels, as the menu shows them.
	private static string GiName(int level) => level switch
	{
		0 => L.T("Off"),
		1 => L.T("High"),
		_ => L.T("Ultra"),
	};

	// The game's ShadowMeshQuality values, as the menu shows them.
	private static string ShadowMeshName(int quality) => quality switch
	{
		0 => L.T("Low"),
		1 => L.T("Medium"),
		_ => L.T("High"),
	};

	// The game's AmbientOcclusion values, as the menu shows them.
	private static string AoName(int level) => level switch
	{
		0 => L.T("Off"),
		1 => L.T("Low"),
		2 => L.T("Medium"),
		_ => L.T("High"),
	};

	// The game's ScreenSpaceReflectionsQuality values, as the menu shows them.
	private static string SsrName(int quality) => quality switch
	{
		0 => L.T("Off"),
		1 => L.T("Low"),
		2 => L.T("Medium"),
		3 => L.T("High"),
		_ => L.T("Ultra"),
	};

	private static string LevelName(string name) => name switch
	{
		"Low" => L.T("Low"),
		"Medium" => L.T("Medium"),
		"High" => L.T("High"),
		"Very high" => L.T("Very high"),
		"Ultra" => L.T("Ultra"),
		"Custom" => L.T("Custom"),
		var other => other,
	};

	private static string LevelText(int level) => LevelName(Quality.Name(level));

	private static string BaseName() => LevelName(Base().Name);

	private static string OnOff(bool on) => on ? L.T("on") : L.T("off");

	private static string BackgroundName(BackgroundRate rate) => rate switch
	{
		BackgroundRate.Pause => L.T("Pause"),
		BackgroundRate.Ten => L.T("10 fps"),
		_ => L.T("As in front"),
	};

	// The effect names QualityLevel.EffectsOn gives, as the menu shows them.
	private static string EffectName(string name) => name switch
	{
		"Game fog volumes" => L.T("Game fog volumes"),
		"Holograms" => L.T("Holograms"),
		"Interiors like the game" => L.T("Interiors like the game"),
		"Light channels" => L.T("Light channels"),
		"Lights in the fog" => L.T("Lights in the fog"),
		"Game light units" => L.T("Game light units"),
		"Game light shapes" => L.T("Game light shapes"),
		"Shadows of the lights" => L.T("Shadows of the lights"),
		"Shadow softness" => L.T("Shadow softness"),
		"Rays through the fog" => L.T("Rays through the fog"),
		"Bloom" => L.T("Bloom"),
		"Area light reflections" => L.T("Area light reflections"),
		"Room colour in reflections" => L.T("Room colour in reflections"),
		"Light from screens and signs" => L.T("Light from screens and signs"),
		"Screen space reflections" => L.T("Screen space reflections"),
		"Game reflection probes" => L.T("Game reflection probes"),
		"Game fog" => L.T("Game fog"),
		_ => name,
	};

	// The Animate row's tooltip: what it stops, and the animated game materials met so far, most met first.
	private static string AnimateTip()
	{
		string what = L.T("Off stops what moves with the material clock: screens, water, holograms, game signs, diodes, neon tubes and the game lamps' flicker. A still view then redraws less.");
		var met = MaterialAnimation.Census().OrderByDescending(p => p.Value).ToArray();
		if (met.Length == 0)
		{
			return what + "\n" + L.T("No animated game material met yet.");
		}
		string list = string.Join(", ", met.Take(8).Select(p => $"{System.IO.Path.GetFileNameWithoutExtension(p.Key)} {p.Value:N0}"));
		return what + "\n" + L.F("Animated materials met: {0}{1}.", list, met.Length > 8 ? L.F(", and {0} more templates", met.Length - 8) : "");
	}

	// Wireframe on solid's range lives in the camera popup (ToolbarCompact) and is saved with the menu's choices.
	internal static float WireRangeDefault { get; } = new MenuState().WireRange;

	internal static void SetWireRange(float value) =>
		Change("wireframe range", () => _s.WireRange = D3DRenderer.WireRange = Math.Clamp(value, 10f, 1000f));

	// view_settings (MCP) may have changed it since.
	internal static float WireRange()
	{
		_s.WireRange = D3DRenderer.WireRange;
		return _s.WireRange;
	}

	// The toolbar's compaction, step by step until the bar fits one row (ToolbarWrap): 0 nothing,
	// 1 the Camera label shows the speed only, 2 the Performance label the level only, 3 Effects
	// without its label, 4 the view mode without its label. Icons and tooltips always stay.
	internal const int CompactSteps = 4;

	private static int _compact;

	// Studio places its floating toolbar again after the bar changed width (MainWindow.PositionToolbar).
	internal static void PlaceToolbar() => Guard("toolbar place", () => _studio?.Window.PositionToolbar());

	// The leftmost x Studio lets the toolbar stand at for a top y (MainWindow.ToolbarMinimumX).
	internal static double ToolbarMinimumX(double y) => _studio?.Window.ToolbarMinimumX(y) ?? 6;

	internal static void SetCompact(int step)
	{
		_compact = step;
		ToolbarCompact.ShortCamera = step >= 1;
		ToolbarCompact.RefreshCamera();
		SnapLabel();
		if (_fxText != null)
		{
			_fxText.Visibility = step >= 3 ? Visibility.Collapsed : Visibility.Visible;
		}
		if (_modeText != null)
		{
			_modeText.Visibility = step >= 4 ? Visibility.Collapsed : Visibility.Visible;
		}
		PerfLabel();
	}

	private static void PerfLabel()
	{
		if (_perfText != null)
		{
			string level = LevelText(_s.Level), fps = _s.LimitOn ? _s.LimitFps + " fps" : L.T("no limit");
			_perfText.Text = _compact >= 2 ? level : $"{level} · {fps}";
		}
	}

	internal static void StyleButton(Control control, string tip)
	{
		control.Height = 28;
		control.Padding = new Thickness(8, 0, 8, 0);
		control.CornerRadius = new CornerRadius(0);
		control.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
		control.BorderThickness = new Thickness(0);
		control.FontSize = 12;
		control.VerticalAlignment = VerticalAlignment.Center;
		ToolTipService.SetToolTip(control, tip);
		AutomationProperties.SetName(control, tip);
	}

	private static DropDownButton Button(string glyph, TextBlock label, FlyoutBase flyout, string tip)
	{
		var button = new DropDownButton { Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { new FontIcon { Glyph = glyph, FontSize = 13 }, label } }, Flyout = flyout };
		StyleButton(button, tip);
		return button;
	}

	// The popup's padding and border, and the gap it keeps to the window's edge.
	private const double PopupChrome = 16 + 16 + 2 + 16;

	internal static Flyout Popup(UIElement body, AdaptiveColumns? columns = null)
	{
		var style = new Style(typeof(FlyoutPresenter));
		// No cap of WinUI's own (456 x 758 epx): the popup takes the size of its content, laid out to need
		// no scrollbar.
		style.Setters.Add(new Setter(FrameworkElement.MaxWidthProperty, double.PositiveInfinity));
		style.Setters.Add(new Setter(FrameworkElement.MaxHeightProperty, double.PositiveInfinity));
		style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(16, 14, 16, 16)));
		// Constrained to Studio's window: the popup stays inside it, drawn in its tree.
		var flyout = new Flyout { Content = body, Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft, FlyoutPresenterStyle = style, ShouldConstrainToRootBounds = true };
		// The widest layout that still opens at its button; the narrowest one, pushed in by the window's
		// edge, only when none does.
		flyout.Opening += (_, _) => Guard("popup layout", () =>
		{
			int plans = columns?.Count ?? 1;
			for (int i = 0; i < plans; i++)
			{
				columns?.Use(i);
				body.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
				if (Place(flyout, body.DesiredSize.Width + PopupChrome + (columns == null ? 0 : AdaptiveColumns.Slack)))
				{
					break;
				}
			}
			FitHeight(flyout, style, body.DesiredSize.Height);
		});
		return flyout;
	}

	// For a check: the open popup's height and how far its presenter scrolls (0 when it shows all its content).
	private static void LogPopupScroll(FrameworkElement anchor)
	{
		foreach (Popup popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(anchor.XamlRoot))
		{
			if (popup.Child is FrameworkElement child && Descendant<ScrollViewer>(child) is { } scroller)
			{
				StudioLog.Info(Part, $"popup {child.ActualWidth:0} x {child.ActualHeight:0} epx in a {anchor.XamlRoot.Size.Width:0} x {anchor.XamlRoot.Size.Height:0} window, scrolls {scroller.ScrollableHeight:0} epx");
			}
		}
	}

	private static T? Descendant<T>(DependencyObject root) where T : DependencyObject
	{
		for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
		{
			DependencyObject c = VisualTreeHelper.GetChild(root, i);
			if (c is T hit)
			{
				return hit;
			}
			if (Descendant<T>(c) is { } deeper)
			{
				return deeper;
			}
		}
		return null;
	}

	// The popup's height: its content's while the window holds it under the button, so no scrollbar; on a
	// window too short for even the widest layout (the 1280 x 720 floor), the room left, and the popup
	// scrolls instead of cutting its last rows off at the window's edge.
	private static void FitHeight(Flyout flyout, Style style, double content)
	{
		if (flyout.Target is not FrameworkElement target || target.XamlRoot is not { } root)
		{
			return;
		}
		double top = target.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(0, target.ActualHeight)).Y;
		double room = root.Size.Height - top - 12;
		double cap = content + 30 + 4 > room ? Math.Max(200, room) : double.PositiveInfinity;
		var fitted = new Style(typeof(FlyoutPresenter)) { BasedOn = style };
		fitted.Setters.Add(new Setter(FrameworkElement.MaxHeightProperty, cap));
		fitted.Setters.Add(new Setter(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto));
		fitted.Setters.Add(new Setter(ScrollViewer.VerticalScrollModeProperty, ScrollMode.Enabled));
		flyout.FlyoutPresenterStyle = fitted;
	}

	// Under its button, the popup's left edge on the button's when it fits in the window, else its right
	// edge on the button's, so a popup opens at its button and is never pushed to the window's edge.
	// Beside the button in a vertical toolbar, on the side with room. False when neither side has
	// the room: the window's edge then pushes the popup in.
	private static bool Place(FlyoutBase flyout, double width)
	{
		if (flyout.Target is not FrameworkElement target || target.XamlRoot is not { } root)
		{
			return true;
		}
		double left = target.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(0, 0)).X;
		double right = left + target.ActualWidth;
		double room = root.Size.Width;
		bool vertical = _toolbarItems?.Orientation == Orientation.Vertical;
		if (vertical ? right + width <= room : left + width <= room)
		{
			flyout.Placement = vertical ? FlyoutPlacementMode.RightEdgeAlignedTop : FlyoutPlacementMode.BottomEdgeAlignedLeft;
			return true;
		}
		flyout.Placement = vertical ? FlyoutPlacementMode.LeftEdgeAlignedTop : FlyoutPlacementMode.BottomEdgeAlignedRight;
		return (vertical ? left : right) - width >= 0;
	}

	private static FrameworkElement Right(FrameworkElement element)
	{
		Grid.SetColumn(element, 1);
		return element;
	}

	// The ground WinUI gives a Flyout (the Effects, Performance and Camera popups), else an opaque dark grey.
	private static Brush PopupGround() =>
		Application.Current.Resources.TryGetValue("FlyoutPresenterBackground", out object? b) && b is Brush brush
			? brush
			: new SolidColorBrush(Windows.UI.Color.FromArgb(255, 44, 44, 44));

	// A group title in a menu: secondary text that takes no click or focus. A disabled item read too faint on the
	// menu's dark ground.
	private static MenuFlyoutItem Header(string text) => new() { Text = text, IsHitTestVisible = false, IsTabStop = false, FontSize = 12, Foreground = Brush("TextSecondaryBrush") };

	private static UIElement Title(string text, UIElement right)
	{
		var grid = new Grid { ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } } };
		grid.Children.Add(new TextBlock { Text = text, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 14 });
		Grid.SetColumn((FrameworkElement)right, 1);
		grid.Children.Add(right);
		return grid;
	}

	private static UIElement Section(string text, UIElement? right = null)
	{
		var grid = new Grid { Margin = new Thickness(0, 12, 0, 2), BorderBrush = Brush("HairlineBrush"), BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(0, 0, 0, 4), ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } } };
		grid.Children.Add(new TextBlock { Text = text, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Bottom });
		if (right is FrameworkElement r)
		{
			Grid.SetColumn(r, 1);
			grid.Children.Add(r);
		}
		return grid;
	}

	private static StackPanel Column(string title, params UIElement[] rows)
	{
		var panel = new StackPanel { Children = { Section(title) } };
		foreach (UIElement row in rows)
		{
			panel.Children.Add(row);
		}
		return panel;
	}

	// One line: icon, label (wraps, never cut), an optional "Not built yet" tag, the control, and the reset
	// arrow of an option that has a default (the column stays, empty, on the others: the arrows align).
	private static Grid Row(string? glyph, string label, UIElement control, string? tag = null, bool indent = false, ResetButton? reset = null)
	{
		bool off = tag != null;
		var grid = new Grid
		{
			MinHeight = 32,
			ColumnSpacing = 10,
			Margin = new Thickness(indent ? 26 : 0, 0, 0, 0),
			ColumnDefinitions = { new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition { Width = new GridLength(28) } },
		};
		if (reset != null)
		{
			Grid.SetColumn(reset.Button, 4);
			grid.Children.Add(reset.Button);
		}
		if (glyph != null)
		{
			grid.Children.Add(new FontIcon { Glyph = glyph, FontSize = 14, Width = 16, Foreground = Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center });
		}
		var text = new TextBlock { Text = label, FontSize = 14, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
		if (off)
		{
			text.Foreground = Brush("TextSecondaryBrush");
		}
		Grid.SetColumn(text, 1);
		grid.Children.Add(text);
		if (tag != null)
		{
			var border = new Border { BorderBrush = Brush("TextSecondaryBrush"), BorderThickness = new Thickness(1), Padding = new Thickness(6, 1, 6, 2), VerticalAlignment = VerticalAlignment.Center, Child = new TextBlock { Text = tag, FontSize = 12, Foreground = Brush("TextSecondaryBrush") } };
			Grid.SetColumn(border, 2);
			grid.Children.Add(border);
		}
		Grid.SetColumn((FrameworkElement)control, 3);
		grid.Children.Add(control);
		AutomationProperties.SetName(control, tag == null ? label : $"{label}, {tag}");
		return grid;
	}

	private static TextBlock Hint(string text, double top = 0, double maxWidth = 620) => new() { Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Brush("TextSecondaryBrush"), Margin = new Thickness(0, top, 0, 0), MaxWidth = maxWidth, HorizontalAlignment = HorizontalAlignment.Left };

	// A tooltip over a whole row: the hover anywhere on it explains it.
	internal static Grid Tip(Grid row, string tip)
	{
		ToolTipService.SetToolTip(row, tip);
		return row;
	}

	private static TextBlock Readout(string text) => new() { Text = text, FontFamily = Font("MonoFont"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };

	private static ToggleSwitch Switch()
	{
		var s = new ToggleSwitch { OnContent = "", OffContent = "", MinWidth = 0, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
		s.Resources["ToggleSwitchThemeMinWidth"] = 0.0;
		s.Resources["ToggleSwitchPreContentMargin"] = 0.0;
		s.Resources["ToggleSwitchPostContentMargin"] = 0.0;
		return s;
	}

	private static ToggleSwitch Disabled(bool on = false)
	{
		ToggleSwitch s = Switch();
		s.IsOn = on;
		s.IsEnabled = false;
		return s;
	}

	private static ComboBoxItem Item(string text, int tag) => new() { Content = text, Tag = tag };

	private static NumberField NumberField(double min, double max, double step, int digits, string unit) => new(min, max, step, digits, unit);

	private static SliderField SliderField(double min, double max, double step, Func<double, string>? text, NumberField? box = null, bool log = false) => new(min, max, step, text, box, log);
}

// A value field (WinUI NumberBox) with its unit: typed values, arrows step, Shift+arrows ten steps.
// A value typed out of range is clamped, an invalid one gives back the last value.
internal sealed class NumberField
{
	public readonly StackPanel Panel;

	public readonly NumberBox Box;

	public Action<double>? Changed;

	private bool _setting;

	public NumberField(double min, double max, double step, int digits, string unit)
	{
		Box = new NumberBox
		{
			Minimum = min,
			Maximum = max,
			SmallChange = step,
			LargeChange = step * 10,
			SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden,
			ValidationMode = NumberBoxValidationMode.InvalidInputOverwritten,
			MinWidth = 76,
			FontSize = 12,
			NumberFormatter = new DecimalFormatter { FractionDigits = digits, IntegerDigits = 1, NumberRounder = new IncrementNumberRounder { Increment = digits == 0 ? 1 : Math.Pow(10, -digits) } },
		};
		Box.ValueChanged += (_, e) =>
		{
			if (!_setting && !double.IsNaN(e.NewValue))
			{
				Changed?.Invoke(Math.Clamp(e.NewValue, min, max));
			}
		};
		Panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center, Children = { Box, new TextBlock { Text = unit, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Opacity = 0.75 } } };
	}

	public double Value
	{
		set
		{
			_setting = true;
			try
			{
				Box.Value = value;
			}
			finally
			{
				_setting = false;
			}
		}
	}
}

// A slider with its value at its right: a typed field (NumberField) or a text (Time of day: Day, Night).
internal sealed class SliderField
{
	public readonly StackPanel Panel;

	public readonly Slider Slider;

	public readonly NumberField? Box;

	// A log slider (log: true) moves along log10 of the value, from min to max (both above 0): a factor
	// from 0.01 to 100 puts 1 in the middle. The field shows the value itself.
	private readonly bool _log;

	public SliderField(double min, double max, double step, Func<double, string>? text, NumberField? box, bool log = false)
	{
		_log = log;
		double sliderStep = log ? 0.01 : step;
		Slider = new Slider { Minimum = ToSlider(min), Maximum = ToSlider(max), StepFrequency = sliderStep, Width = 120, IsThumbToolTipEnabled = false, VerticalAlignment = VerticalAlignment.Center };
		Box = box;
		var label = new TextBlock { FontSize = 12, MinWidth = 40, VerticalAlignment = VerticalAlignment.Center };
		Panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center, Children = { Slider } };
		if (box != null)
		{
			Panel.Children.Add(box.Panel);
			// The slider and the field show one value: each moves the other, and the field reports it.
			box.Box.ValueChanged += (_, e) => { if (!double.IsNaN(e.NewValue) && Math.Abs(Slider.Value - ToSlider(e.NewValue)) > sliderStep / 2) Slider.Value = ToSlider(e.NewValue); };
			Slider.ValueChanged += (_, e) => { if (Math.Abs(ToSlider(box.Box.Value) - e.NewValue) > sliderStep / 2) box.Box.Value = Math.Round(FromSlider(e.NewValue), 2); };
		}
		else if (text != null)
		{
			label.Text = text(Slider.Value);
			Slider.ValueChanged += (_, e) => label.Text = text(e.NewValue);
			Panel.Children.Add(label);
		}
	}

	// Shows a value without reporting it as a change.
	public void Set(double value)
	{
		if (Box != null)
		{
			Box.Value = value;
		}
		Slider.Value = ToSlider(value);
	}

	private double ToSlider(double value) => _log ? Math.Log10(Math.Max(value, 1e-6)) : value;

	private double FromSlider(double position) => _log ? Math.Pow(10, position) : position;
}

// The reset of one option that has a default: the counter-clockwise arrow of Segoe's
// icons (UpdateRestore), clickable only while the option differs from its default. Its tooltip names
// the default.
internal sealed class ResetButton
{
	public readonly Button Button;

	private readonly Func<string> _text;

	private readonly Func<bool> _isDefault;

	public ResetButton(Func<string> text, Func<bool> isDefault, Action restore)
	{
		_text = text;
		_isDefault = isDefault;
		Button = new Button
		{
			Width = 28,
			Height = 28,
			Padding = new Thickness(0),
			BorderThickness = new Thickness(0),
			CornerRadius = new CornerRadius(4),
			Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)),
			HorizontalAlignment = HorizontalAlignment.Right,
			VerticalAlignment = VerticalAlignment.Center,
			Content = new FontIcon { Glyph = "\uE777", FontSize = 14 },
			IsEnabled = false,
		};
		// Unchanged, only the dimmed arrow shows: no grey square of WinUI's disabled button.
		var clear = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
		Button.Resources["ButtonBackgroundDisabled"] = clear;
		Button.Resources["ButtonBorderBrushDisabled"] = clear;
		Button.Click += (_, _) => restore();
	}

	public void Refresh()
	{
		Button.IsEnabled = !_isDefault();
		string tip = L.F("Reset to {0}", _text());
		ToolTipService.SetToolTip(Button, tip);
		AutomationProperties.SetName(Button, tip);
	}
}

// A popup's sections in as many columns as the window's width allows, so that no popup needs a
// scrollbar. Each plan lists its columns, each column the sections it stacks,
// widest plan first: RenderMenu.Popup takes the first that opens at its button, the last one when none does.
internal sealed class AdaptiveColumns
{
	// Margin for controls whose template is not applied before the first opening (measured narrower).
	public const double Slack = 40;

	public readonly Grid Grid = new() { ColumnSpacing = 28 };

	private readonly UIElement[] _sections;

	private readonly int[][][] _plans;

	private readonly System.Collections.Generic.List<StackPanel> _stacks = new();

	private int _plan = -1;

	public AdaptiveColumns(UIElement[] sections, params int[][][] plans)
	{
		_sections = sections;
		_plans = plans;
		Apply(0);
	}

	public int Count => _plans.Length;

	// RenderMenu.Popup tries the plans in order, widest first, and keeps the first that opens at its button.
	public void Use(int plan) => Apply(plan);

	private void Apply(int plan)
	{
		if (plan == _plan)
		{
			return;
		}
		_plan = plan;
		foreach (StackPanel stack in _stacks)
		{
			stack.Children.Clear();
		}
		_stacks.Clear();
		Grid.Children.Clear();
		Grid.ColumnDefinitions.Clear();
		for (int c = 0; c < _plans[plan].Length; c++)
		{
			Grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
			var stack = new StackPanel();
			foreach (int s in _plans[plan][c])
			{
				stack.Children.Add(_sections[s]);
			}
			Grid.SetColumn(stack, c);
			Grid.Children.Add(stack);
			_stacks.Add(stack);
		}
	}
}

// Exclusive buttons side by side (In the background: Pause, 10 fps, Same).
internal sealed class Segmented
{
	public readonly StackPanel Panel = new() { Orientation = Orientation.Horizontal };

	public Action<BackgroundRate>? Changed;

	private readonly (ToggleButton Button, BackgroundRate Rate)[] _items;

	public Segmented(params (string Text, BackgroundRate Rate)[] items)
	{
		_items = items.Select(i => (new ToggleButton { Content = i.Text, FontSize = 12, CornerRadius = new CornerRadius(0), Padding = new Thickness(10, 3, 10, 4) }, i.Rate)).ToArray();
		foreach ((ToggleButton button, BackgroundRate rate) in _items)
		{
			button.Click += (_, _) => { Select(rate); Changed?.Invoke(rate); };
			Panel.Children.Add(button);
		}
	}

	public void Select(BackgroundRate rate)
	{
		foreach ((ToggleButton button, BackgroundRate r) in _items)
		{
			button.IsChecked = r == rate;
		}
	}
}
