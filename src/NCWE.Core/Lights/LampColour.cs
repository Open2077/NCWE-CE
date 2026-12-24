// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;

namespace NCWE.Core;

// The colour a lamp's intensity is multiplied by, linear, as the game makes it (exe 2.5).
public static class LampColour
{
	// colour: sRGB, 0 to 1. temperature: kelvin, 0 or less for none.
	public static Vector3 Of(Vector3 colour, float temperature) => new Vector3(Linear(colour.X), Linear(colour.Y), Linear(colour.Z)) * (temperature > 0f ? Kelvin(temperature) : Vector3.One);

	public static float Linear(float c) => c <= 0.04045f ? MathF.Max(c, 0f) / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);

	// The black body's colour at a luminance of 1: Krystek's rational approximation of its (u, v), then XYZ to linear sRGB.
	public static Vector3 Kelvin(float kelvin)
	{
		float t = Math.Clamp(kelvin, 1000f, 15000f), t2 = t * t;
		float u = (0.860117757f + 1.54118254e-4f * t + 1.28641212e-7f * t2) / (1f + 8.42420235e-4f * t + 7.08145163e-7f * t2);
		float v = (0.317398726f + 4.22806245e-5f * t + 4.20481691e-8f * t2) / (1f - 2.89741816e-5f * t + 1.61456053e-7f * t2);
		float d = 2f * u - 8f * v + 4f, x = 3f * u / d, y = 2f * v / d;
		float bx = x / y, bz = (1f - x - y) / y;
		return Vector3.Max(Vector3.Zero, new Vector3(3.2404542f * bx - 1.5371385f - 0.4985314f * bz, -0.969266f * bx + 1.8760108f + 0.041556f * bz, 0.0556434f * bx - 0.2040259f + 1.0572252f * bz));
	}
}
