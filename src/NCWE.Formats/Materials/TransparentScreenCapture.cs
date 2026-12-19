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
using WolvenKit.RED4.Types;

namespace NCWE.Formats;

public static class TransparentScreenCapture
{
	// Called by MaterialAnimationCapture.Capture for every classified material, with its template file name.
	public static void Capture(SurfaceMaterial material, string templateFileName, IDictionary values)
	{
		if (material.Kind != SurfaceKind.Emissive || !templateFileName.StartsWith("parallaxscreen_transparent", StringComparison.OrdinalIgnoreCase))
		{
			return;
		}
		// Defaults of base\fx\shaders\parallaxscreen_transparent.mt, read with WolvenKit 9.1.0.
		Vector4 intensity = values.Contains("IntensityPerLayer") && values["IntensityPerLayer"] is WolvenKit.RED4.Types.Vector4 v
			? new Vector4(v.X, v.Y, v.Z, v.W)
			: new Vector4(1f, 0.35f, 0.12f, 0.05f);
		float separation = values.Contains("LayersSeparation") && values["LayersSeparation"] is CFloat s && float.IsFinite(s) ? s : 0.02f;
		float additive = values.Contains("AdditiveAlphaBlend") && values["AdditiveAlphaBlend"] is CFloat a && float.IsFinite(a) ? a : 0f;
		TransparentScreens.Attach(material, new ScreenLook(intensity, separation, additive > 0.5f ? 1f : 0f));
	}
}
