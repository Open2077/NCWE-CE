// SPDX-License-Identifier: GPL-3.0-only
// A day and night slider.
// Studio lights the world with one fixed sun (0.45, 0.78, 0.42 in view space, turned by its sun
// yaw), one sky (horizon, zenith, ground colours) and one sun colour, or with its night switch.
// With an hour set, UpdateLighting and UpdateMaterialFrame take instead:
// - the sun's direction for that hour on a summer solstice day: the master env's LightAreaSettings give
//   the season ETOYS_Summer and a latitude that is a curve over the hour (36 in the morning and the
//   evening, 45 around noon, which lowers the noon sun to about 68 degrees), and the game computes the
//   path from them. Hour angle H = (hour - 12) x 15 degrees,
//   declination d = 23.44 degrees: sun = (east -cos d sin H, north sin d cos lat - cos d sin lat cos H,
//   up sin d sin lat + cos d cos lat cos H) in game space. Checked against in-game captures of the City
//   Hall plaza's shadows from 10:00 to 18:00: 2.9 degrees RMS, against 5.2 for a fixed latitude of 37.
//   The sun sets near 19:15;
// - the sky colours and the sun colour blended from day to sunset to night by the sun's height;
// - night (the sun 6 degrees or more below the horizon) turns the lights-only view on, as the
//   night switch does (WorldLight.LightsOnly).
// Switch: view_settings effects.time_of_day (0 to 24; -1 gives Studio's own sun back).
using System;
using System.Numerics;
using NCWE.Core;

namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	// Null: Studio's own sun.
	public static float? Hour { get; set; }

	// cp2077_master_env_ep1_v006.env, LightAreaSettings.latitude: (hour, degrees), a BezierCubic curve whose
	// tangents the converted file does not hold. Read here with flat tangents at the keys; linear or monotone
	// tangents move the sun by under 0.8 degrees. Outside 7 to 17 h the end keys hold.
	private static readonly float[][] LatitudeKeys =
	{
		new[] { 7f, 36f },
		new[] { 8.37206f, 36.2754364f },
		new[] { 10.417542f, 44.8912277f },
		new[] { 12.090398f, 45f },
		new[] { 13.75176f, 45f },
		new[] { 15.338638f, 35.8315773f },
		new[] { 17f, 36f },
	};

	private const float DeclinationDegrees = 23.44f;

	private static float LatitudeDegrees(float hour)
	{
		hour = ((hour % 24f) + 24f) % 24f;
		float[][] k = LatitudeKeys;
		if (hour <= k[0][0])
		{
			return k[0][1];
		}
		if (hour >= k[^1][0])
		{
			return k[^1][1];
		}
		int i = Array.FindIndex(k, e => e[0] > hour);
		float t = (hour - k[i - 1][0]) / (k[i][0] - k[i - 1][0]);
		return k[i - 1][1] + (k[i][1] - k[i - 1][1]) * t * t * (3f - 2f * t);
	}

	// The sun's height (sine of its elevation) for the hour set; 1 when no hour is set.
	public static float SunHeight => Hour is float hour ? SunGame(hour).Z : 1f;

	// Night: the sun 6 degrees or more below the horizon (civil twilight over).
	public static bool Night => Hour.HasValue && SunHeight < -0.1f;

	// view_settings effects.sun_override [azimuth, elevation] in degrees (azimuth from north towards east), or null:
	// a fixed sun direction, to fit the sun's path on in-game captures.
	public static Vector2? SunOverride { get; set; }

	private static Vector3 SunGame(float hour)
	{
		if (SunOverride is Vector2 o)
		{
			float az = o.X * MathF.PI / 180f, el = o.Y * MathF.PI / 180f;
			return new Vector3(MathF.Sin(az) * MathF.Cos(el), MathF.Cos(az) * MathF.Cos(el), MathF.Sin(el));
		}
		float h = (hour - 12f) * MathF.PI / 12f, lat = LatitudeDegrees(hour) * MathF.PI / 180f, dec = DeclinationDegrees * MathF.PI / 180f;
		return Vector3.Normalize(new Vector3(
			-MathF.Cos(dec) * MathF.Sin(h),
			MathF.Sin(dec) * MathF.Cos(lat) - MathF.Cos(dec) * MathF.Sin(lat) * MathF.Cos(h),
			MathF.Sin(dec) * MathF.Sin(lat) + MathF.Cos(dec) * MathF.Cos(lat) * MathF.Cos(h)));
	}

	// Studio's sun direction (view space), or the hour's. Below the horizon the light keeps the
	// sun's bearing at its lowest useful height, so a dusk scene is lit grazing, not from below.
	// On the Assets mode's stage with no hour (the Day preset), Studio's sun keeps its height but comes from azimuth -120
	// degrees (game space), 65 degrees to the left of the stage's default camera (heading 35, which stands at azimuth -55).
	// Studio's own sun comes from azimuth -43 degrees, nearly the camera's bearing: the floor shadow then lay behind the
	// prop, hidden from that view.
	private const float StageSunAzimuth = -120f * MathF.PI / 180f;

	private static Vector3 SunDirection(Vector3 studio)
	{
		if (Hour is not float hour)
		{
			if (!GameWorldOff)
			{
				return studio;
			}
			float up = Math.Clamp(studio.Y, 0.05f, 1f), flat = MathF.Sqrt(1f - up * up);
			return Vector3.Normalize(Coordinates.GameToView(new Vector3(flat * MathF.Cos(StageSunAzimuth), flat * MathF.Sin(StageSunAzimuth), up)));
		}
		Vector3 sun = SunGame(hour);
		sun.Z = MathF.Max(sun.Z, 0.05f);
		return Vector3.Normalize(Coordinates.GameToView(Vector3.Normalize(sun)));
	}

	// Day weight 1 at 15 degrees up and more, 0 at the horizon; dusk weight peaks at the horizon.
	private static (float Day, float Dusk) SkyWeights()
	{
		float up = SunHeight;
		float day = Math.Clamp(up / 0.26f, 0f, 1f);
		float dusk = Math.Clamp(1f - MathF.Abs(up) / 0.2f, 0f, 1f);
		return (day, dusk);
	}

	private static Vector4 Sky(Vector4 studioDay, Vector4 dusk, Vector4 night)
	{
		if (!Hour.HasValue)
		{
			return studioDay;
		}
		var (d, k) = SkyWeights();
		Vector4 dayOrNight = Vector4.Lerp(night, studioDay, d);
		return Vector4.Lerp(dayOrNight, dusk, k * (1f - d));
	}

	private static Vector4 StudioHorizon(Vector4 studio) => Sky(studio, new Vector4(0.86f, 0.52f, 0.34f, 1f), new Vector4(0.035f, 0.04f, 0.06f, 1f));

	private static Vector4 StudioZenith(Vector4 studio) => Sky(studio, new Vector4(0.24f, 0.22f, 0.36f, 1f), new Vector4(0.01f, 0.013f, 0.025f, 1f));

	private static Vector4 SkyHorizon(Vector4 studio) => GameSkyNow is { } sky ? sky.Horizon : StudioHorizon(studio);

	private static Vector4 SkyZenith(Vector4 studio) => GameSkyNow is { } sky ? sky.Zenith : StudioZenith(studio);

	// In the game render by day, the game's own colours (GameSky), at the brightness of Studio's sky of the hour: the lamps are
	// weighed against it (DayGainNow), and the sun keeps its share.
	private static (Vector4 Horizon, Vector4 Zenith)? GameSkyNow
	{
		get
		{
			if (!GameRender || Hour is not float hour || GameSky.At(hour) is not { } sky)
			{
				return null;
			}
			static float Level(Vector3 horizon, Vector3 zenith) => Luma(new Vector4(zenith * 1.57f + horizon * 0.43f, 0f));
			float scale = Level(Lin(StudioHorizon(new Vector4(0.62f, 0.66f, 0.72f, 1f))), Lin(StudioZenith(new Vector4(0.2f, 0.31f, 0.47f, 1f)))) / Level(sky.Horizon, sky.Zenith);
			static Vector4 Shown(Vector3 c) => new(MathF.Pow(c.X, 1f / 2.2f), MathF.Pow(c.Y, 1f / 2.2f), MathF.Pow(c.Z, 1f / 2.2f), 1f);
			return (Shown(sky.Horizon * scale), Shown(sky.Zenith * scale));
		}
	}

	private static Vector4 SkyGround(Vector4 studio) => Sky(studio, new Vector4(0.16f, 0.11f, 0.09f, 1f), new Vector4(0.02f, 0.02f, 0.025f, 1f));

	// The sun's colour: Studio's by day, warm and dim near the horizon, none at night. In the game render,
	// the game's own: the master env's LightAreaSettings.sunColor, a linear curve over the hour whose alpha
	// carries the strength, scaled so noon keeps Studio's sun brightness. Studio's blend kept a near white
	// sun at 18:30, where the game's is orange (1, 0.50, 0.17) at 27 % of noon and gilds the City Hall front.
	private static Vector4 SunColorNow(Vector4 studio)
	{
		Vector4 sun = studio;
		if (Hour is float hour && GameRender)
		{
			Vector4 game = GameSun(hour);
			Vector4 noon = GameSun(12f);
			// How much the curve's alpha dims the sun: its meaning is not read, so it is a setting.
			float strength = game.W <= 0f ? 0f : 1f - SunAlphaWeight + SunAlphaWeight * game.W / noon.W;
			float scale = Luma(studio) / Math.Max(Luma(noon), 1e-6f);
			sun = new Vector4(game.X, game.Y, game.Z, 0f) * (strength * scale);
		}
		else if (Hour.HasValue)
		{
			var (d, k) = SkyWeights();
			Vector4 low = new(1.9f, 0.95f, 0.45f, 0f);
			sun = Vector4.Lerp(low * k, studio, d);
		}
		NoteSun(sun);
		return sun;
	}

	// view_settings effects.sun_alpha_weight (0 to 1, 0.5 fitted on the 18:30 capture): 1 dims the sun by the sunColor curve's alpha (27 % of
	// noon at 18:30), 0 keeps the noon strength until the alpha reaches 0 at sunset.
	public static float SunAlphaWeight { get; set; } = 0.5f;

	private static float Luma(Vector4 c) => 0.2126f * c.X + 0.7152f * c.Y + 0.0722f * c.Z;

	// cp2077_master_env_ep1_v006.env, LightAreaSettings.sunColor: (hour, red, green, blue, alpha), linear.
	private static readonly float[][] GameSunKeys =
	{
		new[] { 4.7f, 1f, 0.565f, 0.208f, 0f },
		new[] { 5f, 1f, 0.583f, 0.243f, 0.0008f },
		new[] { 6f, 1f, 0.592f, 0.141f, 0.0031f },
		new[] { 7f, 1f, 0.770f, 0.500f, 0.0054f },
		new[] { 8f, 1f, 0.856f, 0.751f, 0.0072f },
		new[] { 10f, 1f, 0.877f, 0.788f, 0.0100f },
		new[] { 12f, 1f, 0.929f, 0.871f, 0.0115f },
		new[] { 14f, 1f, 0.884f, 0.800f, 0.0112f },
		new[] { 16f, 1f, 0.844f, 0.683f, 0.0093f },
		new[] { 17f, 1f, 0.627f, 0.349f, 0.0070f },
		new[] { 18f, 1f, 0.478f, 0.149f, 0.0045f },
		new[] { 18.7f, 1f, 0.394f, 0.149f, 0.0025f },
		new[] { 19f, 1f, 0.333f, 0.086f, 0.0014f },
		new[] { 19.3f, 1f, 0.428f, 0.247f, 0f },
		new[] { 20.5f, 1f, 1f, 1f, 0f },
	};

	// The curve at an hour (clamped to its first and last keys).
	private static Vector4 GameSun(float hour)
	{
		hour = ((hour % 24f) + 24f) % 24f;
		float[][] k = GameSunKeys;
		if (hour <= k[0][0] || hour >= k[^1][0])
		{
			float[] edge = hour <= k[0][0] ? k[0] : k[^1];
			return new Vector4(edge[1], edge[2], edge[3], edge[4]);
		}
		int i = Array.FindIndex(k, e => e[0] > hour);
		float[] a = k[i - 1], b = k[i];
		float f = (hour - a[0]) / (b[0] - a[0]);
		return new Vector4(a[1] + (b[1] - a[1]) * f, a[2] + (b[2] - a[2]) * f, a[3] + (b[3] - a[3]) * f, a[4] + (b[4] - a[4]) * f);
	}
}
