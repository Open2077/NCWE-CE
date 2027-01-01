// SPDX-License-Identifier: GPL-3.0-only
// What a fog volume of the game (worldStaticFogVolumeNode) comes to at an hour, as the game's renderer packs it (2.5).
// A volume scatters density x colour x light per metre and hides density x absorption per metre: a room's fog glows where a lamp
// crosses it and hides next to nothing. A volume that is not absolute takes its density, absorption and ambient as shares of the
// master environment's VolumetricFogAreaSettings; an absolute one takes its own, and the environment's absorption when it has none.
using System;

namespace NCWE.Core;

public readonly record struct FogAir(float Density, float Absorption, float Ambient);

public static class GameFogArea
{
	public const float Density = 0.003f;

	public const float Absorption = 0.04f;

	public const float Height = 125f;

	// localAmbientScale.
	private static readonly (float, float)[] AmbientKeys =
	{
		(2f, 2f), (2.864f, 2.0225f), (3.283f, 1.1414f), (3.872f, .65f), (4.015f, .5354f), (4.451f, .1877f), (5.032f, .15f), (13.099f, .15f),
		(17.822f, .11f), (19f, .11f), (19.958f, .1295f), (20.297f, .5213f), (20.514f, .65f), (20.878f, .9571f), (20.879f, 1.9977f), (22f, 2f)
	};

	private static readonly (float, float)[] HeightKeys = { (3.5f, .008f), (4.5f, .01f), (19.5f, .01f), (20.5f, .008f) };

	public static float LocalAmbient(float hour) => AmbientOcclusionAreaState.At(AmbientKeys, hour);

	// absorption under 0: none of its own. height: the volume's centre height, for the thinning above Height.
	public static FogAir Of(float density, float absorption, float ambient, bool absolute, bool thins, float height, float hour)
	{
		float hides = absolute ? (absorption < 0f ? Absorption : absorption) : (absorption < 0f ? 1f : absorption) * Absorption;
		float amount = absolute ? density : density * Density;
		if (thins)
		{
			amount *= MathF.Exp(-MathF.Max(height - Height, 0f) * AmbientOcclusionAreaState.At(HeightKeys, hour));
		}
		// The game keeps the ambient share in a byte.
		return new FogAir(MathF.Max(amount, 0f), MathF.Max(hides, 0f), Math.Clamp(absolute ? ambient : ambient * LocalAmbient(hour), 0f, 1f));
	}
}
