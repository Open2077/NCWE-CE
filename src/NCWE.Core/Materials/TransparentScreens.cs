// SPDX-License-Identifier: GPL-3.0-only
// The game's transparent screens.
// parallaxscreen_transparent.mt and its _ui variant are transparent in the game (main pass blends One /
// InvSrcAlpha) and Studio 1.0.0 draws them opaque, as Emissive: 459 of them met in eight places of the
// city (TransparentTemplates census), the largest gap of all.
// The game stacks up to four copies of the screen's picture, each pushed deeper along the view by
// LayersSeparation and weighted by IntensityPerLayer; the picture's alpha is the coverage; colour is
// the picture times Color times Emissive; AdditiveAlphaBlend 1 makes it purely additive. Read in the
// WolvenKit Blender add-on's port (material_types/parallaxscreentransparent.py), not in the game's
// compiled shader: an approximation.
// The renderer draws these in the transparent pass with ScreenTransparentPS, constants in
// Layers[3] (indices 23 and 24). They follow the holograms' switch and strength (StudioParams).
using System;
using System.Collections;
using System.Runtime.CompilerServices;
using NCWE.Core;
using Vector4 = System.Numerics.Vector4;

namespace NCWE.Core;

// Intensity: IntensityPerLayer. Separation: LayersSeparation. Additive: AdditiveAlphaBlend (0 or 1).
public sealed record ScreenLook(Vector4 Intensity, float Separation, float Additive);

public static class TransparentScreens
{
	private static readonly ConditionalWeakTable<SurfaceMaterial, ScreenLook> Table = new ConditionalWeakTable<SurfaceMaterial, ScreenLook>();

	// A material read back from Studio's surface cache (SurfaceSideCache).
	public static void Attach(SurfaceMaterial material, ScreenLook look)
	{
		Table.AddOrUpdate(material, look);
	}

	public static ScreenLook? Get(SurfaceMaterial material)
	{
		return Table.TryGetValue(material, out ScreenLook value) ? value : null;
	}
}
