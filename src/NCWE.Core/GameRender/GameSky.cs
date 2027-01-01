// SPDX-License-Identifier: GPL-3.0-only
// The colours of the game's clear sky by the hour, cd/m2, linear: the horizon's, which goes on below it, and the zenith's, for a
// sky that goes from one to the other by the height to the power of ProbeAmbient.SkyCurve. From the master environment's sky
// (2.5) as the game's sky passes add it up, at the sun's height of the hour: the two colours that come nearest to the light the
// game's sky gives a surface facing up, sideways and down. Two colours hold less than that sky does: within 8 % from 8 h to 16 h,
// 14 % at 17 h, 25 % near sunrise and sunset. Under the horizon the passes hold the height of the direction, not its angle to the
// sun: the glow round a low sun does not go on below it.
using System.Numerics;

namespace NCWE.Core;

public static class GameSky
{
	public const float FirstHour = 5.5f, LastHour = 19f;

	private static readonly (float Hour, Vector3 Horizon, Vector3 Zenith)[] Keys =
	[
		(5.5f, new(10.67f, 7.45f, 3.40f), new(0.79f, 2.00f, 3.33f)),
		(6f, new(13.84f, 13.57f, 9.56f), new(1.12f, 3.05f, 6.29f)),
		(6.5f, new(15.17f, 16.71f, 14.00f), new(1.49f, 3.58f, 7.63f)),
		(7f, new(16.23f, 19.24f, 17.83f), new(1.90f, 4.13f, 8.98f)),
		(8f, new(17.88f, 22.82f, 23.61f), new(2.67f, 5.14f, 11.58f)),
		(9f, new(18.37f, 23.84f, 26.63f), new(3.19f, 5.79f, 13.06f)),
		(10f, new(18.08f, 23.79f, 28.40f), new(3.56f, 6.27f, 13.69f)),
		(11f, new(17.55f, 23.49f, 29.46f), new(3.91f, 6.64f, 13.87f)),
		(12f, new(17.22f, 23.32f, 29.90f), new(4.11f, 6.82f, 13.88f)),
		(13f, new(17.56f, 23.49f, 29.45f), new(3.90f, 6.64f, 13.86f)),
		(14f, new(18.09f, 23.79f, 28.37f), new(3.55f, 6.26f, 13.68f)),
		(15f, new(18.36f, 23.83f, 26.65f), new(3.19f, 5.80f, 13.07f)),
		(16f, new(17.89f, 22.84f, 23.62f), new(2.67f, 5.14f, 11.59f)),
		(17f, new(16.23f, 19.68f, 18.54f), new(1.90f, 4.22f, 9.34f)),
		(17.5f, new(15.17f, 17.35f, 14.95f), new(1.49f, 3.72f, 8.15f)),
		(18f, new(13.81f, 14.28f, 10.46f), new(1.12f, 3.21f, 6.88f)),
		(18.5f, new(10.65f, 8.68f, 4.52f), new(0.79f, 2.33f, 4.42f)),
		(19f, new(5.88f, 2.90f, 0.71f), new(0.66f, 1.37f, 1.81f)),
	];

	// Null outside FirstHour to LastHour, where the sky is the night's.
	public static (Vector3 Horizon, Vector3 Zenith)? At(float hour)
	{
		hour = ((hour % 24f) + 24f) % 24f;
		if (hour < FirstHour || hour > LastHour) return null;
		int i = Math.Max(1, Array.FindIndex(Keys, k => k.Hour >= hour));
		var (a, b) = (Keys[i - 1], Keys[i]);
		float t = (hour - a.Hour) / (b.Hour - a.Hour);
		return (Vector3.Lerp(a.Horizon, b.Horizon, t), Vector3.Lerp(a.Zenith, b.Zenith, t));
	}
}
