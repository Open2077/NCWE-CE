// SPDX-License-Identifier: GPL-3.0-only
// The game's own exposure and daylight, in its unit of light (cd/m2), for the game render.
// Read from the game's files (2.5): the passes m_histogramDownscale, m_histogramGather, m_histogramAverage and
// m_histogramFrameExposure of staticshader_final.cache, and the master env cp2077_master_env_ep1_v006.env
// (ExposureAreaSettings, AtmosphereAreaSettings, VignetteAreaSettings).
// - The frame is sampled on a 128 x 128 grid, denser at the centre by day (exposureCenterImportance), into a histogram
//   of 512 steps of log2 luminance from -8; the darkest 2 % and the brightest 3 % are left out, and the rest averaged.
// - The level is held between 2^exposureMin / 8 and 2^exposureMax / 8, the upper bound a curve over the hour: that is why a dark
//   room stays dark and the street seen from it burns out.
// - The exposure is 0.83333 / (8 level) x 2^exposureCompensation.
using System;
using System.Numerics;

namespace NCWE.Core;

public static class GameExposure
{
	// Studio's lamps against the game's: a candela is 4 pi / 45 here, over a surface's albedo; there 1, over albedo / pi.
	public const float LampUnit = 4f * MathF.PI * MathF.PI / 45f;

	public const float MinimumEv = -1.2f, CompensationEv = -0.65f;

	public const float DropLow = 0.02f, DropHigh = 0.03f;

	public const float VignetteRadius = 0.24f, VignetteExponent = 8f;

	public const int Taps = 128;

	private const int Bins = 512;

	private const float FirstStop = -8f, BinsPerStop = 18.25f;

	private static readonly (float Hour, float Value)[] MaximumKeys =
	{
		(2f, 1f), (4f, 1.4f), (5f, 3f), (6.019f, 4.4f), (6.824f, 4.94433f), (8.025f, 5.30134f), (9.961f, 5.38f), (14.04f, 5.38f), (16.03f, 5.3f),
		(17.18f, 4.95f), (18f, 4.4f), (18.7f, 3.6f), (19f, 3f), (19.36f, 2.27602f), (20f, 1.4f), (21f, 1f)
	};

	private static readonly (float Hour, float Value)[] CentreKeys = { (3.5f, 0f), (6f, 2.25f), (19f, 2.25f), (21.5f, 0f) };

	// The light of the open sky on level ground, over pi: the game's sky model (Hosek and Wilkie, turbidity 3, its data as the game
	// ships it) under the sun of that hour, times the env's skylightColor and over its groundReflectance.
	private static readonly (float Hour, float Value)[] SkyKeys =
	{
		(4f, 0f), (4.5f, 0.58f), (5f, 1.48f), (5.5f, 3.5f), (6f, 5.69f), (7f, 7.69f), (8f, 9.03f), (9f, 9.49f), (10f, 9.65f), (12f, 9.81f), (14f, 9.65f),
		(16f, 9.03f), (17f, 7.86f), (18f, 5.97f), (18.7f, 3.2f), (19f, 1.91f), (19.33f, 0.78f), (20.06f, 0.35f), (21f, 0f)
	};

	public static float MaximumEv(float hour) => At(MaximumKeys, hour);

	public static float Centre(float hour) => At(CentreKeys, hour);

	public static float SkyLight(float hour) => At(SkyKeys, hour);

	private static float At((float Hour, float Value)[] keys, float hour)
	{
		hour = ((hour % 24f) + 24f) % 24f;
		if (hour <= keys[0].Hour)
		{
			return keys[0].Value;
		}
		for (int i = 1; i < keys.Length; i++)
		{
			if (hour < keys[i].Hour)
			{
				(float h0, float v0) = keys[i - 1];
				(float h1, float v1) = keys[i];
				return v0 + (v1 - v0) * (hour - h0) / (h1 - h0);
			}
		}
		return keys[^1].Value;
	}

	// Where tap (x, y) of the grid reads the frame, 0 to 1.
	public static Vector2 Tap(int x, int y, float centre)
	{
		Vector2 v = new Vector2(x + 0.5f, y + 0.5f) * (2f / Taps) - Vector2.One;
		float r = MathF.Pow(v.Length(), centre);
		return Vector2.Clamp(v * ((r + 1f) * 0.25f / MathF.Pow(2f, centre * 0.25f)) + new Vector2(0.5f), Vector2.Zero, Vector2.One);
	}

	// The frame's level from the luminance of its taps, in cd/m2; 0 for a black frame.
	public static float Level(ReadOnlySpan<float> luminance)
	{
		Span<float> bins = stackalloc float[Bins];
		float total = 0f;
		foreach (float l in luminance)
		{
			if (!(l > 0f) || !float.IsFinite(l))
			{
				continue;
			}
			float at = Math.Clamp((MathF.Log2(l) - FirstStop) * BinsPerStop, 0f, Bins - 1);
			int low = Math.Min((int)at, Bins - 2);
			bins[low] += 1f - (at - low);
			bins[low + 1] += at - low;
			total += 1f;
		}
		if (total <= 0f)
		{
			return 0f;
		}
		float drop = DropLow * total, take = (1f - DropLow - DropHigh) * total, sum = 0f, taken = 0f;
		for (int i = 0; i < Bins && take > 0f; i++)
		{
			float skipped = MathF.Min(bins[i], drop);
			drop -= skipped;
			float used = MathF.Min(bins[i] - skipped, take);
			take -= used;
			taken += used;
			sum += used * i;
		}
		return taken > 0f ? MathF.Pow(2f, sum / taken / BinsPerStop + FirstStop) : 0f;
	}

	// The level the exposure works from: held within the game's bounds for the hour.
	public static float Held(float level, float hour) => Math.Clamp(level, MathF.Pow(2f, MinimumEv) / 8f, MathF.Pow(2f, MaximumEv(hour)) / 8f);

	public static float Exposure(float level, float hour) => 0.83333f / (8f * Held(level, hour)) * MathF.Pow(2f, CompensationEv);

	// How many times the sky, and the sun with it, must outweigh the lamps for a sky that lights level ground with skyLuma in Studio's
	// unit; never below 1.
	public static float DayGain(float hour, float skyLuma) => MathF.Max(1f, LampUnit * SkyLight(hour) / MathF.Max(skyLuma, 1e-4f));

	// The darkening towards the corners, before the tone curve; at: 0 to 1 over the frame.
	public static float Vignette(Vector2 at, float aspect)
	{
		Vector2 v = (at * 2f - Vector2.One) * new Vector2(aspect, 1f);
		return MathF.Pow(1f + VignetteRadius * v.LengthSquared() / (aspect * aspect + 1f), -VignetteExponent);
	}
}
