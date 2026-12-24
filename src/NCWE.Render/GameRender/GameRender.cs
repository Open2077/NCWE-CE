// SPDX-License-Identifier: GPL-3.0-only
// The game render mode.
// Studio has one lighting path per frame: its sun and sky by day, or its placed and game lights in
// the lights-only view (night, world light off, an interior). The game lights a street by both:
// the sun and the lamps, signs and windows that stay on by day. In the game render:
// - the hour drives the sun and the sky (TimeOfDay.cs); switching to it without an hour
//   takes noon;
// - by day the lights are gathered and uploaded too (GatherLights), and the material shader adds
//   the lights loop to its sun branch when StudioParams[1].z is 1 (SunSky);
// - by day a light reaches only as far as it still adds DayShare of the sun's light on a surface
//   facing both (DayReach): the light grid (LightGrid.cs) lists it in those cells only, so
//   a street of weak lamps costs few lights per pixel under the sun;
// - inside a game interior (InteriorFeed.cs) the view takes the lights-only path, as with
//   the auto-interior switch: the game lights an interior by its lamps, with no direct sun;
// - an outdoor lamp (a light in no light channel volume, so on LC_ChannelWorld only: LightChannels.cs)
//   is off while the sun stands LampSunHeight or more above the horizon. The game turns its street
//   lamps, signs and facade lights off by day and keeps a room's lamps on; its own switch lives in
//   scripts not read, so the sun's height stands for it;
// - smoke and steam particles in the lights-only view (night, interior) are lit by Studio's fixed ambient,
//   whatever lamps stand around; with the exposure set for a dark interior they turned the Arasaka jungle
//   into a uniform grey veil, where the game's mist is dark except where a lamp crosses it. The game render
//   scales that ambient by ParticleNightAmbient (ParticleInfo.w; view_settings effects.particle_night_ambient);
// - Studio's x1.6 night exposure is off (AutoExposure.cs), and so is its x1.6 on emissive surfaces
//   in the lights-only view (StudioParams[3].z), a look of Studio's own that the game does not have;
// - by day the lamps count DayGainNow times less against the sun and the sky (StudioParams[1].w,
//   the shader's day branch): in the game the sun's illuminance is far above any lamp's, so a lamp
//   that shows at night fades by day. Done in the lights, not the exposure: a facade in the shade
//   at noon, lit by the sky alone, keeps its brightness.
// Keys: view_settings render_mode ("work" or "game"), default "work"; effects.day_light_share,
// effects.day_sun_gain.
using System;
using NCWE.Core;
using Vector4 = System.Numerics.Vector4;

namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	private static bool _gameRender;

	public static bool GameRender
	{
		get => _gameRender;
		set
		{
			bool changed = value != _gameRender;
			_gameRender = value;
			if (value && !Hour.HasValue)
			{
				Hour = 12f;
			}
			if (changed)
			{
				SetGameEffects(value);
			}
		}
	}

	// Entering the game render turns on every effect the game draws (its fog, the fog volumes and their
	// lights and shadows, the lights' units, shapes, channels and shadows, auto exposure, bloom,
	// holograms, animated materials); the work view turns the lighting, fog and image effects off,
	// Studio's own look, and leaves the holograms and the animated materials as they are. A switch
	// set by hand afterwards stays as set until the mode changes again.
	private static void SetGameEffects(bool on)
	{
		GameFog = on;
		FogFeedState.Enabled = on;
		FogLights = on;
		FogShadows = on;
		LightUnits = on;
		LightShapes = on;
		ShadowSoftness = on;
		LightChannels = on;
		Shadows = on;
		AutoExposure = on;
		Bloom = on;
		AreaSpecular = on;
		RoomEnvironment = on;
		// The game's screens and signs light nothing by themselves (its GI's emissiveScale is 0); only a hand turns this on.
		StudioHooks.SetEmissiveLights?.Invoke(false);
		ReflectionProbes = on;
		// The game's ScreenSpaceReflectionsQuality at High in the game render (3), off in the work view.
		ScreenReflectionQuality = on ? 3 : 0;
		AmbientOcclusionLevel = on ? GameAmbientOcclusionLevel : 0;
		// The game's GlobaIlluminationRange (sic) at High, its default; off in the work view.
		GlobalIlluminationLevel = on ? 1 : 0;
		if (on)
		{
			HologramsOn = true;
			AnimateMaterials = true;
		}
		StudioHooks.RenderSettingsChanged?.Invoke();
	}

	// The game's AmbientOcclusion in the game render: Low, the game's default (options.json default_index 1). The one
	// place to change if the game render ever takes the player's own game settings.
	private static int GameAmbientOcclusionLevel => 1;

	// The lights are gathered and uploaded: the lights-only view, or the game render by day.
	public bool GatherLights => LightsOnly || GameRender;

	// The game render by day: the sun and the lights in one pass.
	public bool DayLights => GameRender && !LightsOnly;

	// A light counts by day while it adds at least this share of the sun's light.
	// view_settings effects.day_light_share (0.005 to 1).
	public static float DayShare { get; set; } = 0.03f;

	// view_settings effects.day_sun_gain (0.1 to 4): the daylight against the lamps, times the game's own (GameExposure.SkyLight).
	public static float DaySunGain { get; set; } = 1f;

	// The sun's height (sine of its elevation) above which an outdoor lamp is off: about 3 degrees.
	private const float LampSunHeight = 0.05f;

	// 1 when the light shines, 0 for an outdoor lamp by day in the game render. channel: the light's
	// channel mask (PreviewLight.Padding.X, 256 alone for a light in no channel volume).
	private static float LampOn(float channel)
	{
		if (!GameRender || ((uint)channel & 256u) == 0u || ((uint)channel & ~256u) != 0u)
		{
			return 1f;
		}
		return SunHeight < LampSunHeight ? 1f : 0f;
	}

	// view_settings effects.night_sky_reflection (0 to 1): the night sky's reflection in the game render's
	// lights-only view, whose ambient is also neutral there. Studio's night ambient (0.02, 0.024, 0.035) and its
	// blue night sky reflected by every surface gave the Arasaka jungle blue shadows (0.035 against the game's
	// 0.009 after the game's LUT); the jungle is under a roof, and the game's dark areas hold no blue.
	public static float NightSkyReflection { get; set; } = 0.2f;

	// view_settings effects.particle_lamp_gain (0 to 1): how strongly the lamps light smoke and steam particles
	// in the game render (ParticleLamps). At 0.5 the Arasaka jungle's steam filled a spot's cone and
	// veiled the bush it lights, which the game shows crisp under a faint shaft.
	public static float ParticleLampGain { get; set; } = 0.15f;

	// view_settings effects.particle_night_ambient (0.01 to 1): the particles' lights-only ambient in the game render.
	public static float ParticleNightAmbient { get; set; } = 0.1f;

	// ParticleInfo.w for the particle pass: 0 keeps Studio's ambient (the work view).
	private static float ParticleAmbientScale => GameRender ? ParticleNightAmbient : 0f;

	// How many times less the lamps count against the sun and the sky at this hour: what brings Studio's sky to the light the game's
	// gives, in the unit of the lamps. 1 at night, and with a fixed exposure, under which a room lit by lamps would go black.
	internal static float DayGainNow
	{
		get
		{
			if (!GameRender || !AutoExposure || Hour is not float hour)
			{
				return 1f;
			}
			// The shader's sky light on level ground (SunSky).
			Vector4 zenith = SkyZenith(new Vector4(0.2f, 0.31f, 0.47f, 1f)), horizon = SkyHorizon(new Vector4(0.62f, 0.66f, 0.72f, 1f));
			static float Lin(float c) => MathF.Pow(Math.Clamp(c, 0f, 1f), 2.2f);
			float sky = Luma(new Vector4(Lin(zenith.X), Lin(zenith.Y), Lin(zenith.Z), 0f)) * 1.57f + Luma(new Vector4(Lin(horizon.X), Lin(horizon.Y), Lin(horizon.Z), 0f)) * 0.43f;
			return MathF.Max(1f, GameExposure.DayGain(hour, sky) * DaySunGain);
		}
	}

	// view_settings effects.vignette: the game's darkening towards the corners, in the game render.
	public static bool Vignette { get; set; } = true;

	private static float VignetteNow => GameRender && Vignette ? GameExposure.VignetteRadius : 0f;

	// The brightest channel of the sun colour sent this frame (TimeOfDay.SunColorNow).
	internal static float SunLuma { get; private set; } = 2.7f;

	internal static void NoteSun(System.Numerics.Vector4 sun) => SunLuma = MathF.Max(sun.X, MathF.Max(sun.Y, sun.Z));

	// Distance at which the light's diffuse term, colour/(d^2 + 1), falls to DayShare of the sun's,
	// SunColor/pi (the material shader's two diffuse terms); 0 when it never reaches that.
	private static float DayReach(in PreviewLight light)
	{
		float colour = MathF.Max(light.Color.X, MathF.Max(light.Color.Y, light.Color.Z));
		// Without the day gain: a lamp lost in the sun still lights a room the sun does not reach.
		float r2 = colour * MathF.PI / (DayShare * MathF.Max(SunLuma, 0.05f)) - 1f;
		return r2 > 0f ? MathF.Sqrt(r2) : 0f;
	}

	// The light grid is rebuilt when the day cut changes: off, or the sun's level moved by 5 %.
	private float DayGridKey => DayLights ? MathF.Round(SunLuma * 20f) + DayShare * 1000f : -1f;
}
