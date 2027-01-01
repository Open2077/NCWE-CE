// SPDX-License-Identifier: GPL-3.0-only
// How a decal laid on a mesh (mesh_decal.mt, mesh_decal_parallax.mt, mesh_decal_gradientmap_recolor.mt) mixes with what is under
// it, read in the game's shaders (2.5): its colour, its relief and its gloss each have a strength of their own, and the
// templates leave all three at 0, so a decal shows only what its instance asks for. The colour goes by the square of the mask
// (but the recolored one), into a buffer that holds the square root of the colour: near enough to the frame's own curve, so the
// frame takes the same share.
using System;

namespace NCWE.Core;

public sealed record DecalBlend(float Colour, float Relief, float Gloss)
{
	// The texture whose red is the second mask, its tiling and how much it takes away.
	public ulong Second { get; init; }

	public float SecondTile { get; init; } = 1f;

	public float SecondShare { get; init; }

	// AlphaMaskContrast, -1 to 1.
	public float Contrast { get; init; }

	// The relief's mask is a texture of its own, and not the colour's alpha. ReliefMask 0: white.
	public bool OwnReliefMask { get; init; }

	public ulong ReliefMask { get; init; }

	// Relief only where it leans (NormalsBlendingMode).
	public bool Leaning { get; init; }

	// Recolored: the colour's red picks from this gradient, and Mask's red is the mask.
	public ulong Gradient { get; init; }

	public ulong Mask { get; init; }

	public float Steep => MathF.Tan((Math.Clamp(Contrast, -1f, .99f) + 1f) * (MathF.PI / 4f));

	// The share of the colour at a mask and a second mask of 0 to 1.
	public float Share(float mask, float second)
	{
		if (Gradient != 0)
		{
			mask *= Colour;
			return Math.Clamp(Steep * (mask - .5f + (second - 1f) * mask * SecondShare) + .5f, 0f, 1f);
		}
		float cut = Math.Clamp(Steep * (mask - .5f) + .5f, 0f, 1f);
		return Math.Clamp(Colour * cut * cut * (1f - SecondShare * second), 0f, 1f);
	}
}
