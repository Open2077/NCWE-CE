// SPDX-License-Identifier: GPL-3.0-only
// The parameters of a game hologram material
// (base\fx\shaders\hologram*.mt), captured when the archive index classifies a material, and read
// back by the renderer to draw it as an additive, scanned, fresnel-edged surface.
// Studio 1.0.0 classifies these materials as Emissive and looks for Color / EmissiveColor /
// MainTexture, which hologram.mt does not have, so they fell back to a dim opaque blue.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using NCWE.Core;
using Vector3 = System.Numerics.Vector3;

namespace NCWE.Core;

public sealed record HologramLook(
	Vector3 SurfaceColor, Vector3 SurfaceShadows, Vector3 FalloffColor, Vector3 DotsColor,
	float FresnelStrength, float DotsFresnelStrength, float DotsSize, float GlowStrength,
	float ScanlineDensity, float ScanlineThickness, float LightBleed, float Opacity,
	float FlickerChance, float FlickerThreshold, float Additive, ulong Diffuse)
{
	// 0: hologram.mt surface. 1: particles_hologram.mt worn by a mesh (UseOnMesh 1): a coloured
	// card cut by its AlphaMask, over a dot grid. In mode 1, LightBleed holds ColorMultiplier.
	public float Mode { get; init; }

	// Mode 1: AlphaTexCoordSpeed (u scale, v scale, u speed, v speed).
	public System.Numerics.Vector4 MaskUv { get; init; } = new System.Numerics.Vector4(1f, 1f, 0f, 0f);
}

public static class Holograms
{
	private static readonly ConditionalWeakTable<SurfaceMaterial, HologramLook> Table = new ConditionalWeakTable<SurfaceMaterial, HologramLook>();

	public static void Attach(SurfaceMaterial material, HologramLook look)
	{
		Table.AddOrUpdate(material, look);
	}

	public static HologramLook? Get(SurfaceMaterial material)
	{
		if (!Table.TryGetValue(material, out HologramLook value))
		{
			return null;
		}
		return value;
	}

	public static bool IsTransparent(SurfaceMaterial material)
	{
		if (!material.Transparent)
		{
			// The game's transparent screens go to the transparent pass too.
			return Get(material) != null || TransparentScreens.Get(material) != null;
		}
		return true;
	}

}
