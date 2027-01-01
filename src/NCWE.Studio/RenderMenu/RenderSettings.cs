// SPDX-License-Identifier: GPL-3.0-only
// The render switches through the MCP tool view_settings.
// view_settings forwards its arguments to Studio's "api.view" command. Automation.Execute(command) first calls
// Apply(command), and the bridge serialises each reply through Serialize(result, options), which adds the render
// states to the api.view reply.
// Keys, named by the render menu's brief, as a
// nested object ({"effects": {"fog_volumes": false}}) or a dotted key ({"effects.fog_volumes": false}):
// effects.fog_volumes (bool): the game's fog volumes, FogFeedState.Enabled.
// - effects.fog_density (number, 0 to 4, 1 = the game's density): D3DRenderer.FogGain.
// - effects.auto_exposure (bool): D3DRenderer.AutoExposure.
// - effects.exposure_ev (number, -4 to +4): offsets the exposure, fixed or automatic.
// - effects.world_light (bool): the sun and sky light, D3DRenderer.WorldLight (off: lights only).
// - render_mode ("work" or "game", D2): Studio's work view, or the game render (GameRender.cs).
// - effects.animated_materials: screens, decals, signs, water and holograms move;
//   off stops them where they are (D3DRenderer.AnimateMaterials). The reply's
//   animated_material_templates counts the animated materials met, by template.
// - quality_overrides.multilayer_microblends: read, answered, not switchable yet.
// - wait_ready ({timeout_ms}, at most 50000): waits until the scene has finished loading
//   (ReadyState.cs); repeat the call for a longer load.
// Every reply holds "ready": {ready, pending: [{id, remaining, total}], completed_ms_ago, last_load}; after a
// wait_ready, also timed_out and waited_ms.
// Each effect's state in the reply: "on", "off" or "not_built". A quality level writes the effect
// switches like a preset, and a change by hand makes it "custom": the levels are not
// built yet, so "quality" answers "custom".
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using NCWE.Core;
using NCWE.Render;
using NCWE.Formats;

namespace NCWE.Studio;

public static class RenderSettings
{
	private const string Part = "settings";

	private const float FogDensityMax = 4f;

	private const float ExposureEvMax = 4f;

	// Keys the last api.view could not apply, with why: added to its reply, then cleared.
	private static List<JsonObject> _ignored = new List<JsonObject>();

	// The answer of a check_scan request (NodeScan), added to the reply once.
	private static JsonObject? _scan;

	// The answer of a check_light request, added to the reply once.
	private static JsonObject? _light;

	// The answer of an assets_scene request (AssetsMcp.cs, the Assets mode over MCP), added to the reply once.
	private static JsonObject? _assets;

	// The answer of a check_repeat request, added to the reply once.
	private static JsonObject? _repeat;

	// The answer of a check_groups request, added to the reply once.
	private static JsonObject? _groups;

	// The answer of a check_fill request, added to the reply once.
	private static JsonObject? _fill;

	// The answer of a check_spline request, added to the reply once.
	private static JsonObject? _spline;

	// The answer of a volume_guard request, added to the reply once.
	private static JsonObject? _guard;

	// The answer of a check_material_preview request, added to the reply once.
	private static JsonObject? _materialPreview;

	// The answer of a check_volumes request, added to the reply once.
	private static JsonObject? _volumes;

	// The answer of a check_texture_scale request (TextureScaleModes.cs), added to the reply once.
	private static JsonObject? _textureScale;

	// The answer of a wait_ready request (ReadyState.cs), the reply's "ready" once.
	private static JsonObject? _waitReady;

	private static readonly object Gate = new object();

	// Raised for every Studio command (view_settings, studio_command…) as it starts, and when the game render's
	// effects switch on or off. A listener that reads the renderer posts its read to the UI thread, where it runs
	// after the command: the render menu follows MCP changes through it (SessionValues.cs).
	public static event Action? Applied;

	internal static void Changed()
	{
		try
		{
			Applied?.Invoke();
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "a listener of the applied settings failed", ex);
		}
	}

	// Called first in NCWE.Studio.Automation.Execute(command), for every command.
	public static void Apply(JsonElement command)
	{
		Changed();
		try
		{
			if (command.ValueKind != JsonValueKind.Object || !command.TryGetProperty("op", out JsonElement op) || op.GetString() != "api.view")
			{
				return;
			}
			var ignored = new List<JsonObject>();
			// Any view command may change the picture: the still-frame gate draws the next frame.
			D3DRenderer.Touch();
			// assets_mode (bool): opens or closes the Assets mode's empty scene (AssetsMode.cs) before the other keys.
			if (command.TryGetProperty("assets_mode", out JsonElement assets) && assets.ValueKind is JsonValueKind.True or JsonValueKind.False)
			{
				bool open = NCWE.Studio.RenderMenu.SetAssetsMode(assets.GetBoolean());
				if (open != assets.GetBoolean())
				{
					StudioLog.Warn(Part, $"assets_mode {assets.GetBoolean()} asked, the mode is {(open ? "open" : "closed")}");
				}
			}
			// The mode first: it sets the game effects, and the effect keys of the same command then win.
			if (command.TryGetProperty("render_mode", out JsonElement mode))
			{
				string? name = mode.ValueKind == JsonValueKind.String ? mode.GetString() : null;
				if (name is "game" or "work")
				{
					D3DRenderer.GameRender = name == "game";
				}
				else
				{
					ignored.Add(Ignored("render_mode", "needs \"work\" or \"game\""));
				}
			}
			if (Find(command, "effects", "fog_volumes") is { } fog)
			{
				FogFeedState.Enabled = Bool(fog, "effects.fog_volumes", ignored) ?? FogFeedState.Enabled;
			}
			if (Find(command, "effects", "fog_density") is { } density && Number(density, "effects.fog_density", 0f, FogDensityMax, ignored) is float gain)
			{
				D3DRenderer.FogGain = gain;
			}
			if (Find(command, "effects", "auto_exposure") is { } auto)
			{
				D3DRenderer.AutoExposure = Bool(auto, "effects.auto_exposure", ignored) ?? D3DRenderer.AutoExposure;
			}
			if (Find(command, "effects", "exposure_ev") is { } ev && Number(ev, "effects.exposure_ev", -ExposureEvMax, ExposureEvMax, ignored) is float stops)
			{
				D3DRenderer.ExposureEv = stops;
			}
			if (Find(command, "effects", "fog_lights") is { } fogLights)
			{
				D3DRenderer.FogLights = Bool(fogLights, "effects.fog_lights", ignored) ?? D3DRenderer.FogLights;
			}
			if (Find(command, "effects", "fog_light_gain") is { } fogLightGain && Number(fogLightGain, "effects.fog_light_gain", 0f, 8f, ignored) is float lightGain)
			{
				D3DRenderer.FogLightGain = lightGain;
			}
			// frame_rate.background (pause, ten, same): what Studio draws while minimised or hidden
			// A capture of a paused Studio shows its last frame.
			if (Find(command, "frame_rate", "background") is { ValueKind: JsonValueKind.String } background)
			{
				if (Enum.TryParse(background.GetString(), true, out NCWE.Studio.BackgroundRate rate))
				{
					NCWE.Studio.FramePacer.Background = rate;
				}
				else
				{
					ignored.Add(Ignored("frame_rate.background", "needs pause, ten or same"));
				}
			}
			// frame_rate.motion_fps (0 to 120): the rate kept while the view moves, in fewer pixels if it must (ViewScale.cs), 0 never.
			if (Find(command, "frame_rate", "motion_fps") is { } motion && Number(motion, "frame_rate.motion_fps", 0f, 120f, ignored) is float motionFps)
			{
				D3DRenderer.MotionFps = (int)MathF.Round(motionFps);
			}
			// frame_rate.motion_anisotropy (1 to 8): the samples of a texture along a slant while the scene is drawn smaller.
			if (Find(command, "frame_rate", "motion_anisotropy") is { } slant && Number(slant, "frame_rate.motion_anisotropy", 1f, 8f, ignored) is float slantSamples)
			{
				D3DRenderer.MotionAnisotropy = (int)MathF.Round(slantSamples);
			}
			// frame_rate.idle_fps (0 to 60): how often a still view is redrawn (StillFrames.cs), 0 every frame.
			if (Find(command, "frame_rate", "idle_fps") is { } idle && Number(idle, "frame_rate.idle_fps", 0f, 60f, ignored) is float idleFps)
			{
				D3DRenderer.IdleFps = (int)MathF.Round(idleFps);
			}
			if (Find(command, "effects", "fog_shadows") is { } fogShadows)
			{
				D3DRenderer.FogShadows = Bool(fogShadows, "effects.fog_shadows", ignored) ?? D3DRenderer.FogShadows;
			}
			// display.selection_tint (0 to 1): how far a selected object goes to the selection colour.
			if (Find(command, "display", "selection_tint") is { } sel && Number(sel, "display.selection_tint", 0f, 1f, ignored) is float selTint)
			{
				D3DRenderer.SelectionTint = selTint;
			}
			// snap.* (Snapping.cs): world grid, object snap, the three steps, precision.
			// place.default_collision (bool): a fitted collision box on each mesh placed from the Library.
			if (Find(command, "place", "default_collision") is { } defaultCollision)
			{
				DefaultCollision.Enabled = Bool(defaultCollision, "place.default_collision", ignored) ?? DefaultCollision.Enabled;
			}
			if (Find(command, "snap", "grid") is { } snapGrid)
			{
				Snapping.Grid = Bool(snapGrid, "snap.grid", ignored) ?? Snapping.Grid;
			}
			if (Find(command, "snap", "surface") is { } snapSurface)
			{
				Snapping.Surface = Bool(snapSurface, "snap.surface", ignored) ?? Snapping.Surface;
			}
			if (Find(command, "snap", "objects") is { } snapObjects)
			{
				Snapping.ObjectSnap = Bool(snapObjects, "snap.objects", ignored) ?? Snapping.ObjectSnap;
			}
			if (Find(command, "snap", "translate_step") is { } ts && Number(ts, "snap.translate_step", 0.001f, 100f, ignored) is float tsv)
			{
				Snapping.TranslateStep = tsv;
			}
			if (Find(command, "snap", "rotate_step") is { } rs && Number(rs, "snap.rotate_step", 0.1f, 90f, ignored) is float rsv)
			{
				Snapping.RotateStep = rsv;
			}
			if (Find(command, "snap", "scale_step") is { } ss && Number(ss, "snap.scale_step", 0.001f, 1f, ignored) is float ssv)
			{
				Snapping.ScaleStep = ssv;
			}
			if (Find(command, "snap", "precision_factor") is { } pf && Number(pf, "snap.precision_factor", 0.01f, 1f, ignored) is float pfv)
			{
				Snapping.PrecisionFactor = pfv;
			}
			// effects.time_of_day (0 to 24 hours; below 0, Studio's own sun): TimeOfDay.cs.
			if (Find(command, "effects", "sun_override") is { } sunOverride)
			{
				if (sunOverride.ValueKind == System.Text.Json.JsonValueKind.Array && sunOverride.GetArrayLength() == 2)
				{
					D3DRenderer.SunOverride = new System.Numerics.Vector2(sunOverride[0].GetSingle(), sunOverride[1].GetSingle());
				}
				else
				{
					D3DRenderer.SunOverride = null;
				}
				D3DRenderer.Touch();
			}
			if (Find(command, "effects", "time_of_day") is { } tod && Number(tod, "effects.time_of_day", -1f, 24f, ignored) is float hour)
			{
				D3DRenderer.Hour = hour < 0f ? null : hour;
			}
			// view.wireframe (Studio's own, edges only), view.wireframe_on_solid and view.wireframe_range
			// The render menu shows these as view modes.
			if (Find(command, "view", "wireframe") is { } wire && D3DRenderer.Current is { } viewRenderer)
			{
				viewRenderer.Wireframe = Bool(wire, "view.wireframe", ignored) ?? viewRenderer.Wireframe;
			}
			if (Find(command, "view", "wireframe_on_solid") is { } wireSolid)
			{
				D3DRenderer.WireOverlay = Bool(wireSolid, "view.wireframe_on_solid", ignored) ?? D3DRenderer.WireOverlay;
			}
			if (Find(command, "view", "wireframe_range") is { } wireRange && Number(wireRange, "view.wireframe_range", 10f, 1000f, ignored) is float wireMetres)
			{
				D3DRenderer.WireRange = wireMetres;
			}
			if (Find(command, "effects", "shadow_softness") is { } soft)
			{
				D3DRenderer.ShadowSoftness = Bool(soft, "effects.shadow_softness", ignored) ?? D3DRenderer.ShadowSoftness;
			}
			if (Find(command, "effects", "holograms") is { } holo)
			{
				D3DRenderer.HologramsOn = Bool(holo, "effects.holograms", ignored) ?? D3DRenderer.HologramsOn;
			}
			if (Find(command, "effects", "hologram_strength") is { } holoStrength && Number(holoStrength, "effects.hologram_strength", 0f, 2f, ignored) is float holoValue)
			{
				D3DRenderer.HologramStrength = holoValue;
			}
			if (Find(command, "effects", "game_fog") is { } gameFog)
			{
				D3DRenderer.GameFog = Bool(gameFog, "effects.game_fog", ignored) ?? D3DRenderer.GameFog;
				D3DRenderer.Touch();
			}
			if (Find(command, "effects", "game_fog_strength") is { } gameFogGain && Number(gameFogGain, "effects.game_fog_strength", 0f, 4f, ignored) is float gameFogValue)
			{
				D3DRenderer.GameFogStrength = gameFogValue;
				D3DRenderer.Touch();
			}
			if (Find(command, "effects", "weather") is { ValueKind: JsonValueKind.String } weather)
			{
				D3DRenderer.Weather = EnvironmentTables.IndexOf(weather.GetString() ?? "sunny");
				D3DRenderer.Touch();
			}
			if (Find(command, "effects", "bloom") is { } bloom)
			{
				D3DRenderer.Bloom = Bool(bloom, "effects.bloom", ignored) ?? D3DRenderer.Bloom;
			}
			if (Find(command, "effects", "bloom_intensity") is { } bloomGain && Number(bloomGain, "effects.bloom_intensity", 0f, 2f, ignored) is float bloomValue)
			{
				D3DRenderer.BloomIntensity = bloomValue;
			}
			if (Find(command, "debug", "flicker_all") is { } flickerAll)
			{
				D3DRenderer.FlickerAll = Bool(flickerAll, "debug.flicker_all", ignored) ?? D3DRenderer.FlickerAll;
			}
			if (Find(command, "debug", "highlight_screens") is { } highlight)
			{
				D3DRenderer.HighlightScreens = Bool(highlight, "debug.highlight_screens", ignored) ?? D3DRenderer.HighlightScreens;
			}
			if (Find(command, "effects", "animated_materials") is { } animated)
			{
				D3DRenderer.AnimateMaterials = Bool(animated, "effects.animated_materials", ignored) ?? D3DRenderer.AnimateMaterials;
			}
			if (Find(command, "effects", "reflection_probes") is { } probes)
			{
				D3DRenderer.ReflectionProbes = Bool(probes, "effects.reflection_probes", ignored) ?? D3DRenderer.ReflectionProbes;
			}
			if (Find(command, "effects", "reflection_strength") is { } reflStrength && Number(reflStrength, "effects.reflection_strength", 0f, 2f, ignored) is float reflStrengthValue)
			{
				D3DRenderer.ReflectionStrength = reflStrengthValue;
			}
			// effects.probe_sun_shadows (bool, default on): the probes' relit sun shadowed through their own depth (ReflectionProbes.cs).
			if (Find(command, "effects", "probe_sun_shadows") is { } probeSun)
			{
				D3DRenderer.ProbeSunShadows = Bool(probeSun, "effects.probe_sun_shadows", ignored) ?? D3DRenderer.ProbeSunShadows;
			}
			// effects.probe_world_sun_shadow (bool, default on): the probes' relit sun shadowed by the world, from a sun depth map
			// drawn per probe (ProbeWorldSun.cs); off, the depth march alone.
			if (Find(command, "effects", "probe_world_sun_shadow") is { } probeWorldSun)
			{
				D3DRenderer.ProbeWorldSunShadow = Bool(probeWorldSun, "effects.probe_world_sun_shadow", ignored) ?? D3DRenderer.ProbeWorldSunShadow;
			}
			// effects.probe_dimming (bool, default on): each probe's reflection dimmed to the pixel's own ambient, as the game does
			// (ReflectionProbes.cs, ProbeDimming).
			if (Find(command, "effects", "probe_dimming") is { } probeDim)
			{
				D3DRenderer.ProbeDimming = Bool(probeDim, "effects.probe_dimming", ignored) ?? D3DRenderer.ProbeDimming;
			}
			// effects.probe_game_relight (bool, default off): the probes relit with the game's formula, ambient mode and fog
			// (ReflectionProbes.cs, GameSurface).
			if (Find(command, "effects", "probe_game_relight") is { } probeGame)
			{
				D3DRenderer.ProbeGameRelight = Bool(probeGame, "effects.probe_game_relight", ignored) ?? D3DRenderer.ProbeGameRelight;
			}
			// effects.probe_rough_ambient (bool, default on): past mip 4 a probe's sample gives way to its ambient cube, as the
			// game's lighting pass does (ReflectionProbes.cs, ProbeRoughAmbient).
			if (Find(command, "effects", "probe_rough_ambient") is { } probeRough)
			{
				D3DRenderer.ProbeRoughAmbient = Bool(probeRough, "effects.probe_rough_ambient", ignored) ?? D3DRenderer.ProbeRoughAmbient;
			}
			// effects.ssr: the game's ScreenSpaceReflectionsQuality, "off", "low", "medium", "high", "ultra" (or 0 to 4).
			if (Find(command, "effects", "ssr") is { } ssr)
			{
				int level = ssr.ValueKind == JsonValueKind.String ? Array.IndexOf(D3DRenderer.ScreenReflectionNames, ssr.GetString()?.ToLowerInvariant())
					: ssr.ValueKind == JsonValueKind.Number && ssr.TryGetInt32(out int n) ? n : -1;
				if (level >= 0 && level < D3DRenderer.ScreenReflectionNames.Length)
				{
					D3DRenderer.ScreenReflectionQuality = level;
				}
				else
				{
					ignored.Add(Ignored("effects.ssr", "needs \"off\", \"low\", \"medium\", \"high\", \"ultra\" or 0 to 4"));
				}
			}
			// debug.probe_dim_view (0 to 3): the probes' dimming factor, the pixel's ambient or the probe's ambient cube in grey.
			if (Find(command, "debug", "probe_dim_view") is { } probeDimView && Number(probeDimView, "debug.probe_dim_view", 0f, 3f, ignored) is float probeDimValue)
			{
				D3DRenderer.ProbeDimView = (int)probeDimValue;
			}
			if (Find(command, "debug", "probe_view") is { } probeView)
			{
				D3DRenderer.ProbeDebugView = Bool(probeView, "debug.probe_view", ignored) ?? D3DRenderer.ProbeDebugView;
			}
			if (Find(command, "debug", "probe_faces") is { ValueKind: JsonValueKind.String } probeFaces)
			{
				D3DRenderer.ProbeFaceMap = probeFaces.GetString() ?? D3DRenderer.ProbeFaceMap;
			}
			// debug.probe_sun_mask "<file>": a probe's sun visibility per .envprobe texel, measured outside Studio (ReflectionProbes.cs,
			// ProbeSunMask); "" clears it.
			if (Find(command, "debug", "probe_sun_mask") is { ValueKind: JsonValueKind.String } sunMask)
			{
				D3DRenderer.ProbeSunMask = sunMask.GetString() ?? "";
			}
			// debug.probe_capture_offset [x, y, z]: metres (game axes) added to every probe's capture point.
			if (Find(command, "debug", "probe_capture_offset") is { } captureShift)
			{
				if (captureShift.ValueKind == JsonValueKind.Array && captureShift.GetArrayLength() == 3 && captureShift.EnumerateArray().All(v => v.ValueKind == JsonValueKind.Number))
				{
					float[] v = captureShift.EnumerateArray().Select(e => Math.Clamp(e.GetSingle(), -500f, 500f)).ToArray();
					D3DRenderer.ProbeCaptureShift = new System.Numerics.Vector3(v[0], v[1], v[2]);
				}
				else
				{
					ignored.Add(Ignored("debug.probe_capture_offset", "needs [x, y, z] metres"));
				}
			}
			if (Find(command, "effects", "area_specular") is { } areaSpec)
			{
				D3DRenderer.AreaSpecular = Bool(areaSpec, "effects.area_specular", ignored) ?? D3DRenderer.AreaSpecular;
			}
			if (Find(command, "effects", "room_environment") is { } roomEnv)
			{
				D3DRenderer.RoomEnvironment = Bool(roomEnv, "effects.room_environment", ignored) ?? D3DRenderer.RoomEnvironment;
			}
			if (Find(command, "effects", "room_environment_gain") is { } roomGain && Number(roomGain, "effects.room_environment_gain", 0f, 2f, ignored) is float roomValue)
			{
				D3DRenderer.RoomEnvironmentGain = roomValue;
			}
			if (Find(command, "effects", "emissive_lights") is { } emissiveOn)
			{
				EmissiveLights.Enabled = Bool(emissiveOn, "effects.emissive_lights", ignored) ?? EmissiveLights.Enabled;
			}
			if (Find(command, "effects", "emissive_lights_screens") is { } emissiveScreens)
			{
				EmissiveLights.Screens = Bool(emissiveScreens, "effects.emissive_lights_screens", ignored) ?? EmissiveLights.Screens;
			}
			if (Find(command, "effects", "emissive_lights_large_signs") is { } emissiveLarge)
			{
				EmissiveLights.LargeSigns = Bool(emissiveLarge, "effects.emissive_lights_large_signs", ignored) ?? EmissiveLights.LargeSigns;
			}
			if (Find(command, "effects", "emissive_lights_small_signs") is { } emissiveSmall)
			{
				EmissiveLights.SmallSigns = Bool(emissiveSmall, "effects.emissive_lights_small_signs", ignored) ?? EmissiveLights.SmallSigns;
			}
			if (Find(command, "effects", "emissive_lights_holograms") is { } emissiveHolo)
			{
				EmissiveLights.HologramLights = Bool(emissiveHolo, "effects.emissive_lights_holograms", ignored) ?? EmissiveLights.HologramLights;
			}
			if (Find(command, "effects", "emissive_light_gain") is { } emissiveGain && Number(emissiveGain, "effects.emissive_light_gain", 0f, 2f, ignored) is float emissiveGainValue)
			{
				EmissiveLights.Gain = emissiveGainValue;
			}
			if (Find(command, "effects", "emissive_light_max") is { } emissiveMax && Number(emissiveMax, "effects.emissive_light_max", 0f, 128f, ignored) is float emissiveMaxValue)
			{
				EmissiveLights.Max = (int)MathF.Round(emissiveMaxValue);
			}
			if (Find(command, "effects", "light_shapes") is { } shapes)
			{
				D3DRenderer.LightShapes = Bool(shapes, "effects.light_shapes", ignored) ?? D3DRenderer.LightShapes;
			}
			if (Find(command, "effects", "light_units") is { } units)
			{
				D3DRenderer.LightUnits = Bool(units, "effects.light_units", ignored) ?? D3DRenderer.LightUnits;
			}
			if (Find(command, "effects", "light_unit_scale") is { } unitScale && Number(unitScale, "effects.light_unit_scale", 0.01f, 100f, ignored) is float scaleValue)
			{
				D3DRenderer.LightUnitScale = scaleValue;
			}
			if (Find(command, "effects", "light_grid") is { } grid)
			{
				D3DRenderer.LightGrid = Bool(grid, "effects.light_grid", ignored) ?? D3DRenderer.LightGrid;
			}
			if (Find(command, "effects", "depth_first") is { } depthFirst)
			{
				D3DRenderer.DepthFirst = Bool(depthFirst, "effects.depth_first", ignored) ?? D3DRenderer.DepthFirst;
			}
			if (Find(command, "effects", "skip_unseen") is { } skipUnseen)
			{
				D3DRenderer.SkipUnseen = Bool(skipUnseen, "effects.skip_unseen", ignored) ?? D3DRenderer.SkipUnseen;
			}
			if (Find(command, "effects", "shadow_faces") is { } shadowFaces)
			{
				D3DRenderer.ShadowFaces = Bool(shadowFaces, "effects.shadow_faces", ignored) ?? D3DRenderer.ShadowFaces;
			}
			if (Find(command, "effects", "shadows") is { } shadows)
			{
				D3DRenderer.Shadows = Bool(shadows, "effects.shadows", ignored) ?? D3DRenderer.Shadows;
			}
			if (Find(command, "effects", "light_channels") is { } channels)
			{
				D3DRenderer.LightChannels = Bool(channels, "effects.light_channels", ignored) ?? D3DRenderer.LightChannels;
			}
			if (Find(command, "effects", "auto_interior") is { } autoInterior)
			{
				D3DRenderer.AutoInterior = Bool(autoInterior, "effects.auto_interior", ignored) ?? D3DRenderer.AutoInterior;
			}
			if (Find(command, "effects", "world_light") is { } world)
			{
				D3DRenderer.WorldLight = Bool(world, "effects.world_light", ignored) ?? D3DRenderer.WorldLight;
			}
			if (Find(command, "effects", "day_light_share") is { } share && Number(share, "effects.day_light_share", 0.005f, 1f, ignored) is float dayShare)
			{
				D3DRenderer.DayShare = dayShare;
			}
			if (Find(command, "effects", "game_grade") is { } gradeValue && Bool(gradeValue, "effects.game_grade", ignored) is bool grade)
			{
				GradeState.On = grade;
			}
			if (Find(command, "effects", "particle_lamp_gain") is { } lampValue && Number(lampValue, "effects.particle_lamp_gain", 0f, 1f, ignored) is float lamp)
			{
				D3DRenderer.ParticleLampGain = lamp;
			}
			if (Find(command, "effects", "night_sky_reflection") is { } skyValue && Number(skyValue, "effects.night_sky_reflection", 0f, 1f, ignored) is float sky)
			{
				D3DRenderer.NightSkyReflection = sky;
			}
			if (Find(command, "effects", "sky_occlusion") is { } skyOccValue && Bool(skyOccValue, "effects.sky_occlusion", ignored) is bool skyOn)
			{
				D3DRenderer.SkyOcclusion = skyOn;
			}
			if (Find(command, "effects", "sun_alpha_weight") is { } alphaValue && Number(alphaValue, "effects.sun_alpha_weight", 0f, 1f, ignored) is float alphaWeight)
			{
				D3DRenderer.SunAlphaWeight = alphaWeight;
			}
			if (Find(command, "effects", "keep_texture_scale") is { } keepValue && Bool(keepValue, "effects.keep_texture_scale", ignored) is bool keepOn)
			{
				TextureScale.On = keepOn;
			}
			if (Find(command, "effects", "sun_shadows") is { } sunValue && Bool(sunValue, "effects.sun_shadows", ignored) is bool sunOn)
			{
				D3DRenderer.SunShadows = sunOn;
			}
			if (Find(command, "effects", "grade_emissive") is { } emissiveValue && Number(emissiveValue, "effects.grade_emissive", 0.02f, 1f, ignored) is float emissive)
			{
				D3DRenderer.GradeEmissive = emissive;
			}
			if (Find(command, "effects", "particle_night_ambient") is { } particleValue && Number(particleValue, "effects.particle_night_ambient", 0.01f, 1f, ignored) is float particleAmbient)
			{
				D3DRenderer.ParticleNightAmbient = particleAmbient;
			}
			if (Find(command, "effects", "day_sun_gain") is { } sunGainValue && Number(sunGainValue, "effects.day_sun_gain", 0.1f, 4f, ignored) is float sunGain)
			{
				D3DRenderer.DaySunGain = sunGain;
			}
			if (Find(command, "effects", "vignette") is { } vignette)
			{
				D3DRenderer.Vignette = Bool(vignette, "effects.vignette", ignored) ?? D3DRenderer.Vignette;
			}
			// Assets mode.
			if (Find(command, "effects", "game_world_off") is { } worldOff)
			{
				D3DRenderer.GameWorldOff = Bool(worldOff, "effects.game_world_off", ignored) ?? D3DRenderer.GameWorldOff;
			}
			if (Find(command, "effects", "background_top") is { } bgTop && Colour(bgTop, "effects.background_top", ignored) is System.Numerics.Vector3 top)
			{
				D3DRenderer.BackgroundTop = top;
			}
			if (Find(command, "effects", "background_bottom") is { } bgBottom && Colour(bgBottom, "effects.background_bottom", ignored) is System.Numerics.Vector3 bottom)
			{
				D3DRenderer.BackgroundBottom = bottom;
			}
			if (Find(command, "effects", "ambient_color") is { } ambientColour)
			{
				if (ambientColour.ValueKind == JsonValueKind.Null)
				{
					D3DRenderer.AmbientSet = false;
					D3DRenderer.AmbientColor = new System.Numerics.Vector3(0.024f, 0.024f, 0.022f);
					D3DRenderer.AmbientStrength = 1f;
				}
				else if (Colour(ambientColour, "effects.ambient_color", ignored) is System.Numerics.Vector3 ambient)
				{
					D3DRenderer.AmbientColor = ambient;
					D3DRenderer.AmbientSet = true;
				}
			}
			if (Find(command, "effects", "ambient_strength") is { } ambientStrength && Number(ambientStrength, "effects.ambient_strength", 0f, 16f, ignored) is float strength)
			{
				D3DRenderer.AmbientStrength = strength;
				D3DRenderer.AmbientSet = true;
			}
			if (Find(command, "effects", "grid") is { } gridOn)
			{
				D3DRenderer.Grid = Bool(gridOn, "effects.grid", ignored) ?? D3DRenderer.Grid;
			}
			if (Find(command, "effects", "grid_fade") is { } gridFade && Number(gridFade, "effects.grid_fade", 5f, 2000f, ignored) is float fadeMetres)
			{
				D3DRenderer.GridFade = fadeMetres;
			}
			if (Find(command, "effects", "floor_shadow") is { } floorOn)
			{
				D3DRenderer.FloorShadow = Bool(floorOn, "effects.floor_shadow", ignored) ?? D3DRenderer.FloorShadow;
			}
			if (Find(command, "effects", "floor_shadow_debug") is { } floorDebug && Number(floorDebug, "effects.floor_shadow_debug", 0f, 5f, ignored) is float debugMode)
			{
				D3DRenderer.FloorDebug = (int)debugMode;
			}
			if (Find(command, "effects", "floor_shadow_strength") is { } floorStrength && Number(floorStrength, "effects.floor_shadow_strength", 0f, 1f, ignored) is float floorValue)
			{
				D3DRenderer.FloorShadowStrength = floorValue;
			}
			// capture.transparent_path (string): the next drawn frame, without background, grid, fog, bloom or overlays, as an RGBA PNG.
			if (Find(command, "capture", "transparent_path") is { ValueKind: JsonValueKind.String } capturePath)
			{
				string? rawPath = capturePath.GetString();
				if (string.IsNullOrWhiteSpace(rawPath)
					|| rawPath.StartsWith(@"\\", StringComparison.Ordinal)
					|| rawPath.StartsWith("//", StringComparison.Ordinal)
					|| !System.IO.Path.IsPathFullyQualified(rawPath)
					|| !rawPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
				{
					ignored.Add(Ignored("capture.transparent_path", "needs an absolute local .png path"));
				}
				else
				{
					D3DRenderer.RequestTransparentCapture(rawPath);
				}
			}
			// probe_coverage or overlay.probe_coverage (bool, default off): each surface in the colour of the probe that lights it
			// (ProbeCoverage.cs).
			if ((command.TryGetProperty("probe_coverage", out JsonElement direct) ? direct : Find(command, "overlay", "probe_coverage")) is { } coverage)
			{
				D3DRenderer.ProbeCoverage = Bool(coverage, "overlay.probe_coverage", ignored) ?? D3DRenderer.ProbeCoverage;
			}
			// probe_ambient or effects.probe_ambient (bool, default off): the reflection probes' ambient light on each surface
			// (ProbeAmbient.cs). probe_ambient_cost true: its GPU time, measured on the still view.
			if ((command.TryGetProperty("probe_ambient", out JsonElement probeLight) ? probeLight : Find(command, "effects", "probe_ambient")) is { } ambientLight)
			{
				D3DRenderer.ProbeAmbientLight = Bool(ambientLight, "probe_ambient", ignored) ?? D3DRenderer.ProbeAmbientLight;
			}
			if (command.TryGetProperty("probe_ambient_cost", out JsonElement cost) && Bool(cost, "probe_ambient_cost", ignored) == true)
			{
				if (D3DRenderer.ProbeAmbientLight)
				{
					D3DRenderer.MeasureAmbientCost();
				}
				else
				{
					ignored.Add(Ignored("probe_ambient_cost", "probe_ambient is off"));
				}
			}
			// volumes.* (GameVolumes.cs): the game volumes layer.
			GameVolumes.ApplySettings(command, ignored);
			// effects.ao* (AmbientOcclusion.cs): the ambient occlusion.
			AmbientOcclusion.ApplySettings(command, ignored);
			// effects.gi* and debug.gi_* (GlobalIllumination.cs): the game's global illumination.
			GlobalIllumination.ApplySettings(command, ignored);
			// check_mesh_shadows (MeshShadowFlags.cs): each mesh's shadow flags around the camera.
			MeshShadowChecks.ApplySettings(command, ignored);
			// check_material_names (MaterialNames.cs): a mesh's material slots and their real names.
			MaterialNames.ApplySettings(command, ignored);
			NotSwitchable(command, "quality_overrides", "multilayer_microblends", "always on: the quality levels are not built yet", ignored);
			lock (Gate)
			{
				_ignored = ignored;
				_scan = !command.TryGetProperty("check_scan", out JsonElement scan) ? null
					: scan.ValueKind == JsonValueKind.Number ? NodeScan.Scan(scan.GetSingle())
					: scan.ValueKind == JsonValueKind.Object ? NodeScan.Fields(scan) : null;
			}
			// Outside the gate: LightChecks.Handle may wait up to 5 s for the UI thread.
			JsonObject? light = command.TryGetProperty("check_light", out JsonElement lightRequest) ? NCWE.Studio.LightChecks.Handle(lightRequest) : null;
			JsonObject? repeat = command.TryGetProperty("check_repeat", out JsonElement repeatRequest) ? RepeatChecks.Handle(repeatRequest) : null;
			JsonObject? groups = command.TryGetProperty("check_groups", out JsonElement groupsRequest) ? GroupChecks.Handle(groupsRequest) : null;
			JsonObject? fill = command.TryGetProperty("check_fill", out JsonElement fillRequest) ? GapFillChecks.Handle(fillRequest) : null;
			JsonObject? spline = command.TryGetProperty("check_spline", out JsonElement splineRequest) ? SplineChecks.Handle(splineRequest) : null;
			JsonObject? guard = command.TryGetProperty("volume_guard", out JsonElement guardRequest) ? VolumeGuard.Handle(guardRequest) : null;
			JsonObject? volumes = command.TryGetProperty("check_volumes", out JsonElement volumesRequest) ? GameVolumes.Request(volumesRequest) : null;
			JsonObject? materialPreview = command.TryGetProperty("check_material_preview", out JsonElement previewRequest) ? MaterialPreviewCheck.Handle(previewRequest) : null;
			JsonObject? textureScale = command.TryGetProperty("check_texture_scale", out JsonElement textureRequest) ? TextureScaleModes.Handle(textureRequest) : null;
			JsonObject? waitReady = command.TryGetProperty("wait_ready", out JsonElement waitRequest) ? ReadyState.Answer(waitRequest) : null;
			// assets_scene (object): the Assets mode over MCP; AssetsRequest never throws and answers {"error": ...} on a failure.
			JsonObject? assetsReply = command.TryGetProperty("assets_scene", out JsonElement assetsRequest) ? NCWE.Studio.RenderMenu.AssetsRequest(assetsRequest) : null;
			lock (Gate)
			{
				_waitReady = waitReady;
				_textureScale = textureScale;
				_materialPreview = materialPreview;
				_volumes = volumes;
				_assets = assetsReply;
				_fill = fill;
				_spline = spline;
				_guard = guard;
				_light = light;
				_repeat = repeat;
				_groups = groups;
			}
			StudioLog.Debug(Part, $"view settings: fog {(FogFeedState.Enabled ? "on" : "off")} x{D3DRenderer.FogGain.ToString(CultureInfo.InvariantCulture)}, auto exposure {(D3DRenderer.AutoExposure ? "on" : "off")}, {D3DRenderer.ExposureEv.ToString("+0.##;-0.##;0", CultureInfo.InvariantCulture)} EV, {ignored.Count} key(s) ignored");
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "view settings not applied", ex);
		}
	}

	// Replaces JsonSerializer.Serialize(result, Options) in the automation bridge.
	// The api.view reply is the only one with both "game_faces" and "shadings".
	public static string Serialize(object? value, JsonSerializerOptions options)
	{
		string json = JsonSerializer.Serialize(value, options);
		try
		{
			// Reflection stays: the reply is an anonymous object built by Automation; its view_settings shape is told by its names.
			Type? type = value?.GetType();
			if (type == null || type.GetProperty("game_faces", BindingFlags.Public | BindingFlags.Instance) == null
				|| type.GetProperty("shadings", BindingFlags.Public | BindingFlags.Instance) == null)
			{
				return json;
			}
			if (JsonNode.Parse(json) is not JsonObject reply)
			{
				return json;
			}
			reply["render_mode"] = D3DRenderer.GameRender ? "game" : "work";
			reply["assets_mode"] = NCWE.Studio.RenderMenu.AssetsModeOpen;
			reply["effects"] = new JsonObject
			{
				["fog_volumes"] = FogFeedState.Enabled ? "on" : "off",
				["fog_density"] = D3DRenderer.FogGain,
				["auto_exposure"] = D3DRenderer.AutoExposure ? "on" : "off",
				["exposure_ev"] = D3DRenderer.ExposureEv,
				["exposure_scale"] = D3DRenderer.Current?.ExposureScale ?? 1f,
				["exposure_mean"] = D3DRenderer.Current?.ExposureMean ?? 0f,
				["exposure_target"] = D3DRenderer.Current?.ExposureTargetShown ?? 0f,
				["ad_lights"] = AdLights.Count,
				["reflection_probes"] = D3DRenderer.ReflectionProbes ? "on" : "off",
				["reflection_strength"] = D3DRenderer.ReflectionStrength,
				["probe_sun_shadows"] = D3DRenderer.ProbeSunShadows ? "on" : "off",
				["probe_world_sun_shadow"] = D3DRenderer.ProbeWorldSunShadow ? "on" : "off",
				["probe_dimming"] = D3DRenderer.ProbeDimming ? "on" : "off",
				["probe_game_relight"] = D3DRenderer.ProbeGameRelight ? "on" : "off",
				["probe_rough_ambient"] = D3DRenderer.ProbeRoughAmbient ? "on" : "off",
				["ssr"] = D3DRenderer.ScreenReflectionNames[Math.Clamp(D3DRenderer.ScreenReflectionQuality, 0, D3DRenderer.ScreenReflectionNames.Length - 1)],
				["reflection_state"] = new JsonObject
				{
					["probes_known"] = ReflectionProbeFeed.KnownProbes,
					["probes_chosen"] = ReflectionProbeState.Current.Length,
					["probes_interior_skipped"] = ReflectionProbeFeed.Skipped,
					["probes_shown"] = D3DRenderer.ProbesShown,
					["probes_built"] = D3DRenderer.ProbesBuilt,
					["probe_build_ms"] = Math.Round(D3DRenderer.LastProbeBuildMs, 1),
					["probes"] = D3DRenderer.ProbeNames,
					["probe_faces"] = D3DRenderer.ProbeFaceMap,
					["probe_sun_mask"] = D3DRenderer.ProbeSunMask,
					["world_sun"] = new JsonObject
					{
						["masks_drawn"] = D3DRenderer.ProbeMasksDrawn,
						["refreshes"] = D3DRenderer.ProbeMaskRefreshes,
						["changed_by_refresh"] = D3DRenderer.ProbeMaskChanges,
						["probes_stale"] = D3DRenderer.ProbesStale,
						["gpu_ms"] = double.IsNaN(D3DRenderer.LastProbeMaskGpuMs) ? null : Math.Round(D3DRenderer.LastProbeMaskGpuMs, 3),
						["gpu_reads"] = D3DRenderer.ProbeMaskGpuReads,
						["cpu_ms"] = Math.Round(D3DRenderer.LastProbeMaskCpuMs, 2),
						["jobs_done"] = D3DRenderer.MaskJobsDone,
						["job_ui_max_frame_ms"] = Math.Round(D3DRenderer.LastMaskJobMaxFrameMs, 2),
						["job_ui_ms"] = Math.Round(D3DRenderer.LastMaskJobCpuMs, 1),
						["job_frames"] = D3DRenderer.LastMaskJobFrames,
						["job_gpu_ms"] = Math.Round(D3DRenderer.LastMaskJobGpuMs, 2),
						["points_ms"] = Math.Round(D3DRenderer.LastProbeMaskPointsMs, 1),
						["readback_ms"] = Math.Round(D3DRenderer.LastProbeMaskReadbackMs, 1),
						["readback_frames"] = D3DRenderer.LastProbeMaskReadbackFrames,
						["last"] = D3DRenderer.ProbeMaskText,
					},
					["probe_capture_offset"] = new JsonArray(D3DRenderer.ProbeCaptureShift.X, D3DRenderer.ProbeCaptureShift.Y, D3DRenderer.ProbeCaptureShift.Z),
					["ssr_captures"] = D3DRenderer.ScreenReflectionCaptures,
				},
				["area_specular"] = D3DRenderer.AreaSpecular ? "on" : "off",
				["room_environment"] = D3DRenderer.RoomEnvironment ? "on" : "off",
				["room_environment_gain"] = D3DRenderer.RoomEnvironmentGain,
				["emissive_lights"] = EmissiveLights.Enabled ? "on" : "off",
				["emissive_lights_screens"] = EmissiveLights.Screens ? "on" : "off",
				["emissive_lights_large_signs"] = EmissiveLights.LargeSigns ? "on" : "off",
				["emissive_lights_small_signs"] = EmissiveLights.SmallSigns ? "on" : "off",
				["emissive_lights_holograms"] = EmissiveLights.HologramLights ? "on" : "off",
				["emissive_light_gain"] = EmissiveLights.Gain,
				["emissive_light_max"] = EmissiveLights.Max,
				["emissive_state"] = EmissiveLights.State(),
				["world_light"] = D3DRenderer.WorldLight ? "on" : "off",
				["day_light_share"] = D3DRenderer.DayShare,
				["day_sun_gain"] = D3DRenderer.DaySunGain,
				["vignette"] = D3DRenderer.Vignette ? "on" : "off",
				["particle_night_ambient"] = D3DRenderer.ParticleNightAmbient,
				["grade_emissive"] = D3DRenderer.GradeEmissive,
				["sun_shadows"] = D3DRenderer.SunShadows ? "on" : "off",
				["keep_texture_scale"] = TextureScale.On ? "on" : "off",
				["sun_alpha_weight"] = D3DRenderer.SunAlphaWeight,
				["sky_occlusion"] = D3DRenderer.SkyOcclusion ? "on" : "off",
				["sky_slices"] = D3DRenderer.SkySlicesDrawn,
				["sky_casters"] = D3DRenderer.SkyCasters,
				["sky_gpu_ms"] = double.IsNaN(D3DRenderer.LastSkyGpuMs) ? null : Math.Round(D3DRenderer.LastSkyGpuMs, 3),
				["sun_maps"] = D3DRenderer.SunMapsDrawn,
				["sun_casters"] = D3DRenderer.SunCasters,
				["sun_fit"] = D3DRenderer.SunFitText,
				["sun_gpu_ms"] = double.IsNaN(D3DRenderer.LastSunGpuMs) ? null : Math.Round(D3DRenderer.LastSunGpuMs, 3),
				["night_sky_reflection"] = D3DRenderer.NightSkyReflection,
				["particle_lamp_gain"] = D3DRenderer.ParticleLampGain,
				["game_grade"] = GradeState.On ? (GradeState.Texels.ContainsKey(GradeState.BaseLut) ? "on" : "on, not read yet") : "off",
				["grade_lut"] = D3DRenderer.GradeLutShown,
				["grade_areas"] = AreaGradeState.Count,
				["grade_area_nearest"] = AreaGradeState.Nearest(FogFeedState.LastEye),
				["grid_entries"] = D3DRenderer.GridEntries,
				["grid_busiest_cell"] = D3DRenderer.GridBusiestCell,
				["grid_cell_size"] = D3DRenderer.GridCellSize,
				["grid_build_ms"] = Math.Round(D3DRenderer.GridBuildMs, 2),
				["auto_interior"] = D3DRenderer.AutoInterior ? "on" : "off",
				["light_channels"] = D3DRenderer.LightChannels ? "on" : "off",
				["shadows"] = D3DRenderer.Shadows ? "on" : "off",
				["light_grid"] = D3DRenderer.LightGrid ? "on" : "off",
				["depth_first"] = D3DRenderer.DepthFirst ? "on" : "off",
				["shadow_faces"] = D3DRenderer.ShadowFaces ? "on" : "off",
				["skip_unseen"] = D3DRenderer.SkipUnseen ? "on" : "off",
				["unseen_objects"] = D3DRenderer.UnseenPlacements,
				["light_units"] = D3DRenderer.LightUnits ? "on" : "off",
				["light_shapes"] = D3DRenderer.LightShapes ? "on" : "off",
				["light_unit_scale"] = D3DRenderer.LightUnitScale,
				["fog_shadows"] = D3DRenderer.FogShadows ? "on" : "off",
				["fog_lights"] = D3DRenderer.FogLights ? "on" : "off",
				["fog_light_gain"] = D3DRenderer.FogLightGain,
				["holograms"] = D3DRenderer.HologramsOn ? "on" : "off",
				["hologram_strength"] = D3DRenderer.HologramStrength,
				["shadow_softness"] = D3DRenderer.ShadowSoftness ? "on" : "off",
				["time_of_day"] = D3DRenderer.Hour ?? -1f,
				["animated_materials"] = D3DRenderer.AnimateMaterials ? "on" : "off",
				["bloom"] = D3DRenderer.Bloom ? "on" : "off",
				["game_fog"] = D3DRenderer.GameFog ? "on" : "off",
				["game_fog_strength"] = D3DRenderer.GameFogStrength,
				["weather"] = EnvironmentTables.States[D3DRenderer.Weather],
				["weathers"] = new JsonArray(EnvironmentTables.States.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
				["bloom_intensity"] = D3DRenderer.BloomIntensity,
				["animated_material_templates"] = new JsonObject(MaterialAnimation.Census().Select(p => new KeyValuePair<string, JsonNode?>(p.Key, p.Value)))
			};
			reply["quality"] = "custom";
			reply["transparent_drawn_opaque"] = new JsonObject(TransparentTemplates.Census().Select(p => new KeyValuePair<string, JsonNode?>(p.Key, p.Value)));
			reply["shadow_state"] = new JsonObject { ["lights"] = D3DRenderer.LastShadowLights, ["cubes_drawn"] = D3DRenderer.ShadowCubesTotal, ["cubes_kept"] = D3DRenderer.ShadowCubesKept, ["cut_parts"] = D3DRenderer.ShadowCutParts, ["light_units_converted"] = D3DRenderer.LightUnitCounts, ["capsules"] = D3DRenderer.LastCapsules, ["linear_lights"] = D3DRenderer.LastLinearLights, ["flickering_lights"] = D3DRenderer.LastFlickering, ["flicker_samples"] = new JsonArray(D3DRenderer.LastFlickerSamples.Select(s => (JsonNode?)new JsonArray(s.Select(v => (JsonNode?)JsonValue.Create(Math.Round(v, 2))).ToArray())).ToArray()), ["fog_light_entries"] = D3DRenderer.FogLightsListed, ["nearest_casters"] = D3DRenderer.NearestShadowCasters, ["light_nodes"] = LightNodeState.Known };
			reply["place"] = new JsonObject { ["default_collision"] = DefaultCollision.Enabled };
			reply["snap"] = new JsonObject { ["grid"] = Snapping.Grid, ["objects"] = Snapping.ObjectSnap, ["surface"] = Snapping.Surface, ["translate_step"] = Snapping.TranslateStep, ["rotate_step"] = Snapping.RotateStep, ["scale_step"] = Snapping.ScaleStep, ["precision_factor"] = Snapping.PrecisionFactor, ["studio_snap_on"] = Snapping.StudioSnapOn };
			reply["display"] = new JsonObject { ["selection_tint"] = D3DRenderer.SelectionTint };
			reply["frame_rate"] = new JsonObject { ["background"] = NCWE.Studio.FramePacer.Background.ToString().ToLowerInvariant(), ["idle_fps"] = D3DRenderer.IdleFps, ["motion_fps"] = D3DRenderer.MotionFps, ["motion_anisotropy"] = D3DRenderer.MotionAnisotropy, ["scene_scale"] = Math.Round(D3DRenderer.SceneScale, 2), ["scenes_drawn"] = D3DRenderer.ScenesDrawn, ["scenes_kept"] = D3DRenderer.ScenesKept, ["last_draw_reason"] = D3DRenderer.LastDrawReason, ["draw_reasons"] = new JsonObject(D3DRenderer.DrawReasons.Select(r => KeyValuePair.Create(r.Key, (JsonNode?)r.Value))), ["scene_gpu_ms"] = Math.Round(D3DRenderer.LastSceneGpuMs, 2), ["depth_gpu_ms"] = Math.Round(D3DRenderer.LastDepthGpuMs, 2), ["opaque_gpu_ms"] = Math.Round(D3DRenderer.LastOpaqueGpuMs, 2), ["decal_gpu_ms"] = Math.Round(D3DRenderer.LastDecalGpuMs, 2), ["glass_gpu_ms"] = Math.Round(D3DRenderer.LastGlassGpuMs, 2), ["depth_first_draws"] = D3DRenderer.DepthFirstDraws, ["fog_gpu_ms"] = Math.Round(D3DRenderer.LastFogGpuMs, 2), ["shadow_gpu_ms"] = Math.Round(D3DRenderer.LastShadowGpuMs, 2), ["bloom_gpu_ms"] = Math.Round(D3DRenderer.LastBloomGpuMs, 2), ["ssr_copy_gpu_ms"] = double.IsNaN(D3DRenderer.LastSsrCopyGpuMs) ? null : Math.Round(D3DRenderer.LastSsrCopyGpuMs, 3), ["probe_gpu_ms"] = double.IsNaN(D3DRenderer.LastProbeGpuMs) ? null : Math.Round(D3DRenderer.LastProbeGpuMs, 3), ["light_grid_entries"] = D3DRenderer.GridEntries, ["light_grid_busiest_cell"] = D3DRenderer.GridBusiestCell, ["channel_volumes_seen"] = D3DRenderer.ChannelVolumesSeen };
			// effects.ao and frame_rate.ao_gpu_ms (AmbientOcclusion.cs).
			AmbientOcclusion.Reply(reply);
			// effects.gi, effects.gi_state, frame_rate.gi_gpu_ms (GlobalIllumination.cs).
			GlobalIllumination.Reply(reply);
			// effects.mesh_shadows and mesh_shadow_list (MeshShadowFlags.cs).
			MeshShadowChecks.Reply(reply);
			// material_names (MaterialNames.cs).
			MaterialNames.Reply(reply);
			// What the last drawn frame cost on the CPU side: Studio's own counters (status bar).
			reply["scene_stats"] = new JsonObject { ["draw_calls"] = D3DRenderer.Current?.DrawCalls ?? -1, ["visible"] = D3DRenderer.Current?.VisiblePlacements ?? -1 };
			reply["interior"] = D3DRenderer.Interior ? "inside" : "outside";
			reply["volumes"] = GameVolumes.State();
			reply["probe_coverage"] = ReflectionProbeFeed.CoverageReply();
			reply["probe_ambient"] = ReflectionProbeFeed.AmbientReply();
			reply["assets"] = new JsonObject
			{
				["game_world_off"] = D3DRenderer.GameWorldOff,
				["background_top"] = new JsonArray(D3DRenderer.BackgroundTop.X, D3DRenderer.BackgroundTop.Y, D3DRenderer.BackgroundTop.Z),
				["background_bottom"] = new JsonArray(D3DRenderer.BackgroundBottom.X, D3DRenderer.BackgroundBottom.Y, D3DRenderer.BackgroundBottom.Z),
				["ambient_set"] = D3DRenderer.AmbientSet,
				["ambient_color"] = new JsonArray(D3DRenderer.AmbientColor.X, D3DRenderer.AmbientColor.Y, D3DRenderer.AmbientColor.Z),
				["ambient_strength"] = D3DRenderer.AmbientStrength,
				["grid"] = D3DRenderer.Grid,
				["grid_fade"] = D3DRenderer.GridFade,
				["floor_shadow"] = D3DRenderer.FloorShadow,
				["floor_shadow_strength"] = D3DRenderer.FloorShadowStrength,
				["placements_kept"] = D3DRenderer.GameKept,
				["lights_seen"] = D3DRenderer.LightsSeen,
				["lights_kept"] = D3DRenderer.LightsKept,
				["stage_gpu_ms"] = double.IsNaN(D3DRenderer.LastStageGpuMs) ? null : Math.Round(D3DRenderer.LastStageGpuMs, 3),
				["streaming_parked"] = AssetsMode.Parked,
				["streaming_note"] = AssetsMode.Note,
				["sectors_before"] = AssetsMode.SectorsBefore,
				["sectors_now"] = AssetsMode.SectorsNow,
				["private_mb_before"] = AssetsMode.PrivateMbBefore,
				["private_mb_now"] = AssetsMode.PrivateMbNow,
				["managed_mb_before"] = AssetsMode.ManagedMbBefore,
				["managed_mb_now"] = AssetsMode.ManagedMbNow
			};
			reply["capture"] = new JsonObject { ["state"] = D3DRenderer.CaptureState, ["path"] = D3DRenderer.CapturePath, ["note"] = D3DRenderer.CaptureNote };
			reply["view"] = new JsonObject { ["wireframe"] = D3DRenderer.Current?.Wireframe ?? false, ["wireframe_on_solid"] = D3DRenderer.WireOverlay, ["wireframe_range"] = D3DRenderer.WireRange, ["wireframe_draws"] = D3DRenderer.WireOverlayDraws };
			lock (Gate)
			{
				if (_scan != null)
				{
					reply["scan"] = _scan;
					_scan = null;
				}
				if (_assets != null)
				{
					reply["assets_scene"] = _assets;
					_assets = null;
				}
				if (_light != null)
				{
					reply["light"] = _light;
					_light = null;
				}
				if (_repeat != null)
				{
					reply["repeat"] = _repeat;
					_repeat = null;
				}
				if (_groups != null)
				{
					reply["groups"] = _groups;
					_groups = null;
				}
				if (_fill != null)
				{
					reply["fill"] = _fill;
					_fill = null;
				}
				if (_spline != null)
				{
					reply["spline"] = _spline;
					_spline = null;
				}
				if (_guard != null)
				{
					reply["guard"] = _guard;
					_guard = null;
				}
				if (_materialPreview != null)
				{
					reply["material_preview"] = _materialPreview;
					_materialPreview = null;
				}
				if (_volumes != null)
				{
					reply["volume_list"] = _volumes;
					_volumes = null;
				}
				if (_textureScale != null)
				{
					reply["texture_scale"] = _textureScale;
					_textureScale = null;
				}
				reply["ready"] = _waitReady ?? ReadyState.ToJson(ReadyState.Snapshot());
				_waitReady = null;
			}
			reply["quality_overrides"] = new JsonObject
			{
				["multilayer_microblends"] = "on"
			};
			List<JsonObject> ignored;
			lock (Gate)
			{
				ignored = _ignored;
				_ignored = new List<JsonObject>();
			}
			if (ignored.Count > 0)
			{
				reply["ignored"] = new JsonArray(ignored.ToArray());
			}
			return reply.ToJsonString(options);
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "view settings reply not extended", ex);
			return json;
		}
	}

	// [r, g, b] linear numbers, or "#rrggbb" read as sRGB.
	private static System.Numerics.Vector3? Colour(JsonElement value, string key, List<JsonObject> ignored)
	{
		if (value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 3 && value.EnumerateArray().All(v => v.ValueKind == JsonValueKind.Number))
		{
			float[] c = value.EnumerateArray().Select(v => Math.Clamp(v.GetSingle(), 0f, 16f)).ToArray();
			return new System.Numerics.Vector3(c[0], c[1], c[2]);
		}
		if (value.ValueKind == JsonValueKind.String && value.GetString() is { Length: 7 } hex && hex[0] == '#' && int.TryParse(hex.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int rgb))
		{
			float L(int shift) => MathF.Pow(((rgb >> shift) & 255) / 255f, 2.2f);
			return new System.Numerics.Vector3(L(16), L(8), L(0));
		}
		ignored.Add(Ignored(key, "needs [r, g, b] linear numbers or \"#rrggbb\""));
		return null;
	}

	private static JsonElement? Find(JsonElement command, string group, string key)
	{
		if (command.TryGetProperty(group, out JsonElement nested) && nested.ValueKind == JsonValueKind.Object && nested.TryGetProperty(key, out JsonElement inner))
		{
			return inner;
		}
		return command.TryGetProperty(group + "." + key, out JsonElement dotted) ? dotted : null;
	}

	private static bool? Bool(JsonElement value, string key, List<JsonObject> ignored)
	{
		if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
		{
			return value.GetBoolean();
		}
		ignored.Add(Ignored(key, "needs true or false"));
		return null;
	}

	private static float? Number(JsonElement value, string key, float min, float max, List<JsonObject> ignored)
	{
		if (value.ValueKind == JsonValueKind.Number && value.TryGetSingle(out float number) && float.IsFinite(number))
		{
			if (number < min || number > max)
			{
				ignored.Add(Ignored(key, $"clamped to {min.ToString(CultureInfo.InvariantCulture)}..{max.ToString(CultureInfo.InvariantCulture)}"));
			}
			return Math.Clamp(number, min, max);
		}
		ignored.Add(Ignored(key, "needs a number"));
		return null;
	}

	private static void NotSwitchable(JsonElement command, string group, string key, string why, List<JsonObject> ignored)
	{
		if (Find(command, group, key) != null)
		{
			ignored.Add(Ignored(group + "." + key, why));
		}
	}

	private static JsonObject Ignored(string key, string why)
	{
		return new JsonObject { ["key"] = key, ["why"] = why };
	}
}
