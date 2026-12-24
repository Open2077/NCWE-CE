// SPDX-License-Identifier: GPL-3.0-only
// The colours of the game's clear sky by the hour, cd/m2, linear: the horizon's, which goes on below it, and the zenith's, for a
// sky that goes from one to the other by the height to the power of ProbeAmbient.SkyCurve. From the master environment's sky
// (2.5) as the game's sky passes add it up, at the sun's height of the hour: the two colours that give a surface facing up, sideways
// and down the light the game's sky gives it, within 5 % (2 % at noon; 8 % at 19 h).
using System.Numerics;

namespace NCWE.Core;

public static class GameSky
{
	public const float FirstHour = 5.5f, LastHour = 19f;

	private static readonly (float Hour, Vector3 Horizon, Vector3 Zenith)[] Keys =
	[
		(5.5f, new(18.70f, 12.13f, 5.11f), new(0.00f, 1.20f, 3.31f)),
		(6f, new(23.06f, 20.70f, 13.22f), new(0.00f, 1.84f, 6.19f)),
		(6.5f, new(22.90f, 23.31f, 18.01f), new(0.00f, 2.56f, 7.62f)),
		(7f, new(21.94f, 24.47f, 21.53f), new(0.83f, 3.45f, 9.15f)),
		(8f, new(19.93f, 24.71f, 25.50f), new(2.26f, 5.08f, 12.25f)),
		(9f, new(18.09f, 23.15f, 26.07f), new(3.01f, 6.04f, 14.16f)),
		(10f, new(16.91f, 21.87f, 25.77f), new(3.36f, 6.58f, 15.09f)),
		(11f, new(16.25f, 21.12f, 25.28f), new(3.60f, 6.90f, 15.50f)),
		(12f, new(15.99f, 20.85f, 24.99f), new(3.73f, 7.04f, 15.63f)),
		(13f, new(16.25f, 21.12f, 25.28f), new(3.60f, 6.90f, 15.50f)),
		(14f, new(16.94f, 21.89f, 25.78f), new(3.35f, 6.57f, 15.08f)),
		(15f, new(18.06f, 23.11f, 26.06f), new(3.02f, 6.05f, 14.18f)),
		(16f, new(19.95f, 24.73f, 25.53f), new(2.26f, 5.08f, 12.25f)),
		(17f, new(21.94f, 25.02f, 22.39f), new(0.83f, 3.53f, 9.51f)),
		(17.5f, new(22.90f, 24.21f, 19.23f), new(0.00f, 2.66f, 8.13f)),
		(18f, new(23.01f, 21.80f, 14.47f), new(0.00f, 1.94f, 6.78f)),
		(18.5f, new(18.68f, 14.14f, 6.79f), new(0.00f, 1.40f, 4.40f)),
		(19f, new(9.82f, 4.83f, 1.25f), new(0.00f, 1.13f, 1.85f)),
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
