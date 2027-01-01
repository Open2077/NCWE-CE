// SPDX-License-Identifier: GPL-3.0-only
// What the render menu remembers between two launches, in studio-menu.json
// of the copy's --state-dir, or %LOCALAPPDATA%\NCWE\studio-menu.<Studio folder>.<path hash>.json for a copy
// started without one. Studio's own switches (sky, decals, road textures,
// particles, faces, materials) stay in Studio's settings: only the menu's own choices are here.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using NCWE.Core;
using NCWE.Render;

namespace NCWE.Studio;

internal sealed class MenuState
{
	// The mode every launch starts in (RenderMenu.Attach): never Rendered. The saved Mode is the last one chosen.
	public const string StartMode = "textured";

	public string Mode { get; set; } = StartMode;

	// Index in Quality.Levels, or -1: Custom (a level's value changed by hand).
	public int Level { get; set; } = 2;

	// The last level chosen: what a value of the level resets to once it reads Custom.
	public int LastLevel { get; set; } = 2;

	// The hour of the game render: the sun, the sky and the night follow it there.
	public float Hour { get; set; } = 12f;

	// Inside a game interior (a light channel volume), the world light goes off on its own. Off unless
	// turned on: the detection can light a room by day next to a dark one. Saved under its own key, so the
	// value an earlier default wrote ("AutoInterior": true) is not read back.
	[System.Text.Json.Serialization.JsonPropertyName("AutoInteriorOn")]
	public bool AutoInterior { get; set; }

	// Each light lights only the surfaces of its channel, as in the game (D3DRenderer.LightChannels).
	public bool LightChannels { get; set; } = true;

	// The shadows of the lights the game shadows, up to 8 near the camera (D3DRenderer.Shadows).
	public bool Shadows { get; set; }

	// Game lights in the game's units (lumen, nit, EV) and linear colour (D3DRenderer.LightUnits), and the
	// calibration factor of all game lights, 0.01 to 100 (D3DRenderer.LightUnitScale).
	public bool LightUnits { get; set; } = true;

	public float LightUnitScale { get; set; } = 1f;

	// Game lights take their own shape and falloff: capsules, source radius, falloff law (D3DRenderer.LightShapes).
	public bool LightShapes { get; set; } = true;

	// Each shadowed game light takes its own edge softness (D3DRenderer.ShadowSoftness).
	public bool ShadowSoftness { get; set; }

	// The holograms and their strength, 0 to 2, 1 the game's look (D3DRenderer.HologramsOn, HologramStrength).
	public bool Holograms { get; set; } = true;

	// What moves with the material clock: screens, water, holograms, game signs, diodes, neon tubes
	// Applied in every view mode: it is motion, not the game's picture.
	public bool AnimateMaterials { get; set; } = true;

	// Bloom around emissive light and its intensity, 0 to 2. On from High:
	// it costs 0.03 ms.
	public bool Bloom { get; set; } = true;

	public float BloomIntensity { get; set; } = 1f;

	// The game render always draws the game's height and far fog: its weather (an index into
	// EnvironmentTables.States) and its strength, 0 to 4, its formula still to compare with the game.

	public int Weather { get; set; }

	public float GameFogStrength { get; set; } = 1f;

	public float HologramStrength { get; set; } = 1f;

	// Snapping (NCWE.Render.Snapping): the world grid, the box snap, the move, turn and scale steps,
	// and the slow move under Shift.
	// Off by default: game meshes do not sit on a world grid (none of 389 at the city hall on 0.5 or 1 m), so a
	// move goes by steps from where the object is. On, for builds laid module against module.
	public bool SnapGrid { get; set; }

	public bool SnapObjects { get; set; } = true;

	// How close a moved face must come to a nearby box's face to snap onto it, 0.01 to 1 m (Snapping.Reach).
	public float SnapReach { get; set; } = 0.1f;

	// A move by the gizmo's centre puts the object's origin on the surface under the pointer (Snapping.Surface).
	public bool SnapSurface { get; set; }

	// Each mesh placed from the Library gets a fitted collision box.
	public bool DefaultCollision { get; set; } = true;

	public float MoveStep { get; set; } = 0.5f;

	public float TurnStep { get; set; } = 15f;

	public float ScaleStep { get; set; } = 0.1f;

	public float PrecisionFactor { get; set; } = 0.1f;

	public bool FogVolumes { get; set; } = true;

	public float FogDensity { get; set; } = 1f;

	// The lights scatter in the fog volumes (D3DRenderer.FogLights, FogLightGain): halos around lamps.
	public bool FogLights { get; set; } = true;

	public float FogLightGain { get; set; } = 1f;

	// God rays: the lights' scattering in the fog takes the shadows of the lights (D3DRenderer.FogShadows).
	public bool FogShadows { get; set; }

	public bool AutoExposure { get; set; }

	public float ExposureEv { get; set; }

	// The sun's shadows in the game render by day (D3DRenderer.SunShadows).
	public bool SunShadows { get; set; } = true;

	// The pivot is the median point of the selection (PivotPoint.Median, with Studio's pivot on Center).
	public bool PivotMedian { get; set; }

	// Area lights reflect as their shape on glossy surfaces (D3DRenderer.AreaSpecular).
	public bool AreaSpecular { get; set; } = true;

	// Surfaces reflect the light of the room around them (D3DRenderer.RoomEnvironment), 0 to 2.
	public bool RoomEnvironment { get; set; } = true;

	public float RoomEnvironmentGain { get; set; } = 0.25f;

	// Emissive screens, signs and holograms light the scene (EmissiveLights.cs): the switch, its four
	// kinds, its strength (0 to 2) and the most lights it adds (0 to 128, set by the quality level).
	public bool EmissiveLights { get; set; }

	public bool EmissiveScreens { get; set; } = true;

	public bool EmissiveLargeSigns { get; set; } = true;

	public bool EmissiveSmallSigns { get; set; } = true;

	public bool EmissiveHolograms { get; set; } = true;

	public float EmissiveLightGain { get; set; } = 1f;

	public int EmissiveLightMax { get; set; } = 48;

	// The game's ScreenSpaceReflectionsQuality, 0 off to 4 ultra (D3DRenderer.ScreenReflectionQuality), set by the
	// quality level; the game's reflection probes (ReflectionProbes) and their strength, 0 to 2.
	public int ScreenReflections { get; set; } = 3;

	// The game's AmbientOcclusion, 0 off to 3 high (D3DRenderer.AmbientOcclusionLevel), set by the quality level.
	// A file saved before it existed takes the saved level's value (Load), so that level still matches.
	public int AmbientOcclusion { get; set; } = 1;

	// The game's GI probes, 0 off, 1 high, 2 ultra (D3DRenderer.GlobalIlluminationLevel), set by the quality level as the
	// game's GlobaIlluminationRange (High or Ultra at every preset; off is a manual choice); the
	// bounce's strength, 0 to 2, 1 the game's weights.
	public int GlobalIllumination { get; set; } = 1;

	public float GiStrength { get; set; } = 1f;

	// Each lamp feeds the GI bricks, weighted by its scaleGI (D3DRenderer.GlobalIlluminationLamps).
	public bool GiLamps { get; set; } = true;

	// Environment areas change the ambient occlusion where the camera stands (AmbientOcclusionAreaState.On).
	public bool AoAreas { get; set; } = true;

	// The game's ShadowMeshQuality, 0 low to 2 high (D3DRenderer.ShadowMeshQuality): the shadow maps' level of detail.
	public int ShadowMeshQuality { get; set; } = 1;

	public bool ReflectionProbes { get; set; } = true;

	public float ReflectionStrength { get; set; } = 1f;

	// The reflection probes' ambient light on each surface (D3DRenderer.ProbeAmbientLight), in the work view too.
	public bool ProbeAmbient { get; set; }

	// The sky light shaded by depth maps around the camera in the game render (D3DRenderer.SkyOcclusion).
	public bool SkyOcclusion { get; set; } = true;

	// The game render goes through the game's own LUT (GradeState.On).
	public bool GameGrade { get; set; } = true;

	// The game render's fitted factors changed by hand, by view_settings key (RenderMenu.Tunings). A key absent
	// here follows the renderer's own value.
	public System.Collections.Generic.Dictionary<string, float> GameTuning { get; set; } = new();

	public bool LimitOn { get; set; } = true;

	public int LimitFps { get; set; } = 60;

	public BackgroundRate Background { get; set; } = BackgroundRate.Pause;

	// A still view is redrawn this many times a second; 0 redraws every frame (D3DRenderer.IdleFps).
	public int IdleFps { get; set; } = 4;

	// While the view moves it is drawn in fewer pixels when it must be to keep this many frames a second; 0 never (D3DRenderer.MotionFps).
	public int MotionFps { get; set; } = 30;

	// Each pixel visits only the lights of its 5 m cell: faster, the same picture (D3DRenderer.LightGrid).
	public bool LightGrid { get; set; } = true;

	// How strongly a selected object is tinted yellow, 0 to 1: 0 keeps its true look (D3DRenderer.SelectionTint).
	public float SelectionTint { get; set; } = 0.35f;

	// How far Wireframe on solid draws its edges, 10 to 1000 m; they fade from 0.6 of it (D3DRenderer.WireRange).
	public float WireRange { get; set; } = 80f;

	// A text label under each icon of the Inspector pane's left column (StudioPrefs.InspectorLabels).
	// Null until set: StudioPrefs then reads the Inspector pane's own earlier file once.
	public bool? InspectorLabels { get; set; }

	// The look of the view orientation gizmo: circles, cube, axes or cones (StudioPrefs.ViewGizmo).
	public string ViewGizmo { get; set; } = "circles";

	// The view orientation gizmo shown at the top right of the 3D view (View > Camera).
	public bool ShowViewGizmo { get; set; } = true;

	// default; the volumes' fill, labels and range (50 to 400 m).
	public bool OverlayOccluders { get; set; }

	public bool OverlayInteriors { get; set; }

	public bool OverlayZones { get; set; }

	public bool OverlayFogBoxes { get; set; }

	public bool OverlayReflectionBoxes { get; set; }

	public bool OverlayGiVolumes { get; set; }

	public bool OverlayLightChannels { get; set; }

	public bool OverlayPerformanceAreas { get; set; }

	// What each reflection probe lights, painted on the surfaces (ProbeCoverage.cs).
	public bool OverlayProbeCoverage { get; set; }

	public bool VolumesFill { get; set; } = true;

	public bool VolumesLabels { get; set; } = true;

	public int VolumesRange { get; set; } = 150;

	// The Assets mode's stage as it opens (StudioPrefs.Assets*, set in the Preferences window).
	public string AssetsBackground { get; set; } = "grey";

	public string AssetsCustomColour { get; set; } = "#3d3d3d";

	public bool AssetsGrid { get; set; } = true;

	public bool AssetsFloorShadow { get; set; } = true;

	public string AssetsLight { get; set; } = "studio";

	public bool AssetsFigure { get; set; }

	public string AssetsFigureCharacter { get; set; } = "river_ward";

	// The output log's filters, as the console opens (LogConsole).
	public bool ConsoleErrors { get; set; } = true;

	public bool ConsoleWarnings { get; set; } = true;

	public bool ConsoleInfos { get; set; }

	public bool ConsoleCollapse { get; set; } = true;

	// The Preferences window: the page it reopens on, and the shortcuts page's view (list or keyboard).
	public string SettingsPage { get; set; } = "interface";

	public bool SettingsKeyboard { get; set; }

	// A stretched mesh keeps its texture scale, applied at start by the Preferences window.
	public bool KeepTextureScale { get; set; } = true;

	// The physical form of the drawn keyboard: auto (from the Windows layout), ansi, iso, jis or abnt2.
	public string KeyboardForm { get; set; } = "auto";

	// The names of the drawn keys without a character: in Studio's language (ui) or the keyboard's (keyboard).
	public string KeyNames { get; set; } = "ui";

	// - started with --state-dir: studio-menu.json in that folder, which follows the copy;
	// - otherwise: studio-menu.<folder>.<hash>.json in %LOCALAPPDATA%\NCWE, the hash of the copy's full path, so two
	//   copies in folders of the same name keep their own menu.
	// A file a pre-release build kept under a "local-patch-menu." name is renamed once to the new one (StudioState.Moved).
	private static readonly string FilePath = Locate();

	private static string Locate()
	{
		string appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NCWE");
		string install = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
		string name = Path.GetFileName(install);
		foreach (char c in Path.GetInvalidFileNameChars())
		{
			name = name.Replace(c, '_');
		}
		name = name.Length > 0 ? name : "studio";
		string state = StudioState.Folder;
		bool ownState = !string.Equals(Path.GetFullPath(state).TrimEnd('\\'), Path.GetFullPath(appData).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
		if (ownState)
		{
			return StudioState.Setting("studio-menu.json");
		}
		string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(install).ToLowerInvariant())))[..8].ToLowerInvariant();
		string path = StudioState.Setting($"studio-menu.{name}.{hash}.json");
		// The oldest builds named the file by the folder alone.
		return File.Exists(path) ? path : StudioState.Moved($"studio-menu.{name}.{hash}.json", $"local-patch-menu.{name}.json");
	}

	private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

	// ---- This session's values ----

	// The file as last read or written: what the next launch starts with.
	[JsonIgnore]
	public MenuState? Saved { get; set; }

	// The options whose live value, read back from the renderer, differs from the saved file and was not set in
	// the menu: an MCP call (view_settings, studio_command) or a test changed it for this session. Each holds
	// the live value it was taken at. Save() writes the saved value of each one still at that value.
	[JsonIgnore]
	public Dictionary<string, object?> Session { get; } = new();

	// Reflection stays: the render menu's own settings record, read and written by the setting names its rows give.
	private static readonly Dictionary<string, PropertyInfo> Props = typeof(MenuState).GetProperties(BindingFlags.Instance | BindingFlags.Public)
		.Where(p => p.CanWrite && p.GetCustomAttribute<JsonIgnoreAttribute>() == null).ToDictionary(p => p.Name);

	// The menu takes an option's live value. True when the menu's value or its session state changed.
	public bool Take(string name, object? live)
	{
		PropertyInfo p = Props[name];
		live = Coerce(live, p.PropertyType);
		bool changed = !Same(p.GetValue(this), live);
		if (changed)
		{
			p.SetValue(this, live);
		}
		bool wasSession = Session.ContainsKey(name);
		if (Saved == null || Same(p.GetValue(Saved), live))
		{
			Session.Remove(name);
		}
		else
		{
			Session[name] = live;
		}
		return changed || wasSession != Session.ContainsKey(name);
	}

	public object? SavedValue(string name) => Saved == null ? null : Props[name].GetValue(Saved);

	// Keeps this session's value for the next launches.
	public void Keep(string name)
	{
		if (Saved != null)
		{
			Props[name].SetValue(Saved, Props[name].GetValue(this));
		}
		Session.Remove(name);
		Save();
	}

	// Goes back to the saved value; the caller applies it to the renderer.
	public void Drop(string name)
	{
		if (Saved != null)
		{
			Props[name].SetValue(this, Props[name].GetValue(Saved));
		}
		Session.Remove(name);
	}

	private static object? Coerce(object? value, Type type)
	{
		Type target = Nullable.GetUnderlyingType(type) ?? type;
		return value == null || target.IsInstanceOfType(value) || target.IsEnum ? value : Convert.ChangeType(value, target, System.Globalization.CultureInfo.InvariantCulture);
	}

	private static bool Same(object? a, object? b) => (a, b) switch
	{
		(float x, float y) => Math.Abs(x - y) <= 1e-4f * Math.Max(1f, Math.Abs(x)),
		(double x, double y) => Math.Abs(x - y) <= 1e-4 * Math.Max(1.0, Math.Abs(x)),
		_ => Equals(a, b),
	};

	private static MenuState Copy(MenuState s) => JsonSerializer.Deserialize<MenuState>(JsonSerializer.Serialize(s, Options), Options) ?? new MenuState();

	public static MenuState Load()
	{
		try
		{
			StudioLog.Info("menu", "menu settings: " + FilePath);
			if (File.Exists(FilePath))
			{
				string text = File.ReadAllText(FilePath);
				MenuState read = JsonSerializer.Deserialize<MenuState>(text, Options) ?? new MenuState();
				// A file saved before a level setting existed: that setting follows the saved level.
				if (read.Level >= 0 && read.Level < Quality.Levels.Length)
				{
					QualityLevel saved = Quality.Levels[read.Level];
					bool Missing(string key) => !text.Contains("\"" + key + "\"", StringComparison.Ordinal);
					read.AmbientOcclusion = Missing(nameof(AmbientOcclusion)) ? saved.AmbientOcclusion : read.AmbientOcclusion;
					read.AoAreas = Missing(nameof(AoAreas)) ? saved.AoAreas : read.AoAreas;
					read.ShadowMeshQuality = Missing(nameof(ShadowMeshQuality)) ? saved.ShadowMeshQuality : read.ShadowMeshQuality;
					read.GlobalIllumination = Missing(nameof(GlobalIllumination)) ? saved.GlobalIllumination : read.GlobalIllumination;
				}
				read.Saved = Copy(read);
				return read;
			}
		}
		catch (Exception ex)
		{
			StudioLog.Error("menu", $"menu settings unreadable, defaults used: {FilePath}", ex);
		}
		// First launch: Studio's switches as the environment set them.
		var first = new MenuState { FogDensity = D3DRenderer.FogGain, FogLightGain = D3DRenderer.FogLightGain, IdleFps = D3DRenderer.IdleFps, MotionFps = D3DRenderer.MotionFps, SelectionTint = D3DRenderer.SelectionTint, LightUnitScale = D3DRenderer.LightUnitScale, AutoExposure = D3DRenderer.AutoExposure };
		first.Saved = Copy(first);
		return first;
	}

	public void Save()
	{
		try
		{
			Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
			// An option still at the value this session took from the renderer keeps its saved value; one changed
			// since, in the menu or the Preferences, is the user's and is written.
			MenuState written = Copy(this);
			foreach ((string name, object? taken) in Session.ToArray())
			{
				if (Same(Props[name].GetValue(this), taken) && Saved != null)
				{
					Props[name].SetValue(written, Props[name].GetValue(Saved));
				}
				else
				{
					Session.Remove(name);
				}
			}
			string tmp = FilePath + ".tmp";
			File.WriteAllText(tmp, JsonSerializer.Serialize(written, Options));
			File.Move(tmp, FilePath, overwrite: true);
			Saved = written;
		}
		catch (Exception ex)
		{
			StudioLog.Error("menu", $"menu settings not saved: {FilePath}", ex);
		}
	}
}

// The quality levels. A level writes these values like a preset, from Studio's own 120 m and 1024 px as High.
// Each level also sets the effect switches, and the top one is the closest to the game: the cheap ones from Medium, the heavy ones (shadows, rays) at the top, everything at Ultra.
// They draw in Rendered only.
internal sealed record QualityLevel(string Name, float MaterialRange, int TextureLimit, bool FogVolumes,
	bool Holograms = false, bool AutoInterior = false, bool LightChannels = false, bool FogLights = false, bool LightUnits = false,
	bool LightShapes = false, bool Shadows = false, bool ShadowSoftness = false, bool FogShadows = false, bool Bloom = false,
	bool AreaSpecular = false, bool RoomEnvironment = false, bool EmissiveLights = false, int EmissiveMax = 48,
	int ScreenReflections = 1, bool ReflectionProbes = false, int AmbientOcclusion = 0, bool AoAreas = false, int ShadowMeshQuality = 1, int GlobalIllumination = 0)
{
	public void WriteTo(MenuState s)
	{
		(s.FogVolumes, s.Holograms, s.AutoInterior, s.LightChannels, s.FogLights, s.LightUnits, s.LightShapes, s.Shadows, s.ShadowSoftness, s.FogShadows, s.Bloom) =
		(FogVolumes, Holograms, AutoInterior, LightChannels, FogLights, LightUnits, LightShapes, Shadows, ShadowSoftness, FogShadows, Bloom);
		(s.AreaSpecular, s.RoomEnvironment, s.EmissiveLights, s.EmissiveLightMax) = (AreaSpecular, RoomEnvironment, EmissiveLights, EmissiveMax);
		(s.ScreenReflections, s.ReflectionProbes, s.AmbientOcclusion, s.AoAreas, s.ShadowMeshQuality, s.GlobalIllumination) = (ScreenReflections, ReflectionProbes, AmbientOcclusion, AoAreas, ShadowMeshQuality, GlobalIllumination);
	}

	public bool Matches(MenuState s) =>
		(s.FogVolumes, s.Holograms, s.AutoInterior, s.LightChannels, s.FogLights, s.LightUnits, s.LightShapes, s.Shadows, s.ShadowSoftness, s.FogShadows, s.Bloom) ==
		(FogVolumes, Holograms, AutoInterior, LightChannels, FogLights, LightUnits, LightShapes, Shadows, ShadowSoftness, FogShadows, Bloom)
		&& (s.AreaSpecular, s.RoomEnvironment, s.EmissiveLights, s.EmissiveLightMax) == (AreaSpecular, RoomEnvironment, EmissiveLights, EmissiveMax)
		&& (s.ScreenReflections, s.ReflectionProbes, s.AmbientOcclusion, s.AoAreas, s.ShadowMeshQuality, s.GlobalIllumination) == (ScreenReflections, ReflectionProbes, AmbientOcclusion, AoAreas, ShadowMeshQuality, GlobalIllumination);

	// The effect switches this level turns on, by their menu names.
	public string[] EffectsOn() => new (bool On, string Name)[]
	{
		(FogVolumes, "Game fog volumes"), (Holograms, "Holograms"), (AutoInterior, "Interiors like the game"), (LightChannels, "Light channels"),
		(FogLights, "Lights in the fog"), (LightUnits, "Game light units"), (LightShapes, "Game light shapes"), (Shadows, "Shadows of the lights"),
		(ShadowSoftness, "Shadow softness"), (FogShadows, "Rays through the fog"), (Bloom, "Bloom"),
		(AreaSpecular, "Area light reflections"), (RoomEnvironment, "Room colour in reflections"), (EmissiveLights, "Light from screens and signs"),
		(ScreenReflections > 0, "Screen space reflections"), (ReflectionProbes, "Game reflection probes"),
		(AmbientOcclusion > 0, "Ambient occlusion"), (AoAreas, "Occlusion from the area"), (GlobalIllumination > 0, "Game global illumination"),
	}.Where(e => e.On).Select(e => e.Name).ToArray();

	public const int EffectCount = 19;
}

internal static class Quality
{
	public static readonly QualityLevel[] Levels =
	{
		new("Low", 40f, 512, false, ScreenReflections: 0, ShadowMeshQuality: 0, GlobalIllumination: 1),
		new("Medium", 80f, 1024, false, Holograms: true, LightChannels: true, AreaSpecular: true, RoomEnvironment: true, AmbientOcclusion: 1, AoAreas: true, GlobalIllumination: 1),
		new("High", 120f, 1024, true, Holograms: true, LightChannels: true, FogLights: true, LightUnits: true, LightShapes: true, Bloom: true,
			AreaSpecular: true, RoomEnvironment: true, EmissiveMax: 48, ScreenReflections: 3, ReflectionProbes: true, AmbientOcclusion: 1, AoAreas: true, GlobalIllumination: 1),
		new("Very high", 250f, 2048, true, Holograms: true, LightChannels: true, FogLights: true, LightUnits: true, LightShapes: true, Shadows: true, Bloom: true,
			AreaSpecular: true, RoomEnvironment: true, EmissiveMax: 64, ScreenReflections: 3, ReflectionProbes: true, AmbientOcclusion: 2, AoAreas: true, ShadowMeshQuality: 2, GlobalIllumination: 1),
		new("Ultra", 600f, 2048, true, true, true, true, true, true, true, true, true, true, Bloom: true,
			AreaSpecular: true, RoomEnvironment: true, EmissiveMax: 128, ScreenReflections: 4, ReflectionProbes: true, AmbientOcclusion: 3, AoAreas: true, ShadowMeshQuality: 2, GlobalIllumination: 2),
	};

	public static string Name(int level) => level >= 0 && level < Levels.Length ? Levels[level].Name : "Custom";
}
