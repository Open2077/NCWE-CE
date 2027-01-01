// SPDX-License-Identifier: GPL-3.0-only
// The game's colour LUT run backwards: from a pixel of the finished frame to the luminance of the exposed light that made it.
// The exposure (GameExposure.cs) measures the light before the tone curve, and Studio's frame holds it after. The LUT is run
// forwards over a grid of its own input encoding, each result dropped into the cell of the display colour it gives; a cell keeps
// the mean of the logarithms. A cell no light reaches takes the grey of its brightness.
using System;
using System.Numerics;
using System.Runtime.InteropServices;

namespace NCWE.Core;

public sealed class GradeInverse
{
	private const int Cells = 40, Steps = 72;

	// The brightest light looked for: beyond it the LUT is white.
	private const float Brightest = 0.82f;

	private readonly float[] _log = new float[Cells * Cells * Cells];

	private readonly float[] _grey = new float[256];

	// texels: Size^3 RGBA32F, blue slices, green rows, red columns; the mappings are the game's (0 linear, 1 sRGB, 2 ArriLogC).
	public GradeInverse(ReadOnlySpan<byte> texels, int size, int input, int output)
	{
		ReadOnlySpan<Vector4> lut = MemoryMarshal.Cast<byte, Vector4>(texels);
		var count = new int[_log.Length];
		var greySum = new float[256];
		var greyCount = new int[256];
		float black = input == 2 ? 0.092809f : 0f, top = input == 2 ? Brightest : 1f;
		var code = new float[Steps];
		var light = new float[Steps];
		for (int i = 0; i < Steps; i++)
		{
			code[i] = black + (top - black) * (i + 0.5f) / Steps;
			light[i] = Decode(code[i], input);
		}
		for (int b = 0; b < Steps; b++)
		{
			for (int g = 0; g < Steps; g++)
			{
				for (int r = 0; r < Steps; r++)
				{
					Vector3 shown = Shown(lut, size, new Vector3(code[r], code[g], code[b]), output);
					float log = MathF.Log2(MathF.Max(0.2126f * light[r] + 0.7152f * light[g] + 0.0722f * light[b], 1e-6f));
					int cell = Cell(shown.X, shown.Y, shown.Z);
					_log[cell] += log;
					count[cell]++;
				}
			}
		}
		const int greys = 4096;
		for (int i = 0; i < greys; i++)
		{
			float c = black + (top - black) * (i + 0.5f) / greys;
			Vector3 shown = Shown(lut, size, new Vector3(c), output);
			int at = Grey(shown.X, shown.Y, shown.Z);
			greySum[at] += MathF.Log2(MathF.Max(Decode(c, input), 1e-6f));
			greyCount[at]++;
		}
		float last = -12f;
		for (int i = 0; i < 256; i++)
		{
			last = _grey[i] = greyCount[i] > 0 ? greySum[i] / greyCount[i] : last;
		}
		for (int i = 0; i < _log.Length; i++)
		{
			if (count[i] > 0)
			{
				_log[i] /= count[i];
				continue;
			}
			float Level(int c) => c / (float)(Cells - 1) * (c / (float)(Cells - 1));
			_log[i] = _grey[Grey(Level(i % Cells), Level(i / Cells % Cells), Level(i / (Cells * Cells)))];
		}
	}

	// The exposed luminance behind a display colour, each 0 to 1. Near black the LUT is grey, and the greys are finer than the cells.
	public float Luminance(float r, float g, float b)
	{
		int grey = Grey(r, g, b);
		return MathF.Pow(2f, grey < 16 ? _grey[grey] : _log[Cell(r, g, b)]);
	}

	// The display colour of an exposed light, as the shader's GameGrade gives it.
	public static Vector3 Forward(ReadOnlySpan<byte> texels, int size, int input, int output, Vector3 light) =>
		Shown(MemoryMarshal.Cast<byte, Vector4>(texels), size, new Vector3(Encode(light.X, input), Encode(light.Y, input), Encode(light.Z, input)), output);

	private static int Grey(float r, float g, float b) => Math.Clamp((int)((0.2126f * r + 0.7152f * g + 0.0722f * b) * 255f + 0.5f), 0, 255);

	// Cells on the square root of the display value: finer in the dark.
	private static int Cell(float r, float g, float b)
	{
		static int At(float v) => (int)(MathF.Sqrt(Math.Clamp(v, 0f, 1f)) * (Cells - 1) + 0.5f);
		return (At(b) * Cells + At(g)) * Cells + At(r);
	}

	private static Vector3 Shown(ReadOnlySpan<Vector4> lut, int size, Vector3 code, int output)
	{
		Vector3 p = Vector3.Clamp(code, Vector3.Zero, Vector3.One) * (size - 1);
		int x = Math.Min((int)p.X, size - 2), y = Math.Min((int)p.Y, size - 2), z = Math.Min((int)p.Z, size - 2);
		float fx = p.X - x, fy = p.Y - y, fz = p.Z - z;
		int at = (z * size + y) * size + x, up = size, deep = size * size;
		Vector4 near = Vector4.Lerp(Vector4.Lerp(lut[at], lut[at + 1], fx), Vector4.Lerp(lut[at + up], lut[at + up + 1], fx), fy);
		Vector4 far = Vector4.Lerp(Vector4.Lerp(lut[at + deep], lut[at + deep + 1], fx), Vector4.Lerp(lut[at + deep + up], lut[at + deep + up + 1], fx), fy);
		Vector4 o = Vector4.Clamp(Vector4.Lerp(near, far, fz), Vector4.Zero, Vector4.One);
		return output == 1 ? new Vector3(o.X, o.Y, o.Z) : new Vector3(Srgb(o.X), Srgb(o.Y), Srgb(o.Z));
	}

	private static float Srgb(float v) => v <= 0.0031308f ? 12.92f * v : 1.055f * MathF.Pow(v, 1f / 2.4f) - 0.055f;

	private static float Encode(float v, int input) => input switch
	{
		2 => v > 0.010591f ? 0.247190f * MathF.Log10(5.555556f * v + 0.052272f) + 0.385537f : 5.367655f * v + 0.092809f,
		1 => Srgb(Math.Clamp(v, 0f, 1f)),
		_ => Math.Clamp(v, 0f, 1f)
	};

	private static float Decode(float c, int input) => input switch
	{
		2 => c > 0.149658f ? (MathF.Pow(10f, (c - 0.385537f) / 0.247190f) - 0.052272f) / 5.555556f : (c - 0.092809f) / 5.367655f,
		1 => c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f),
		_ => c
	};
}
