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
using WolvenKit.RED4.Types;

namespace NCWE.Formats;

public static class HologramCapture
{
	private static Vector3 Srgb(byte r, byte g, byte b)
	{
		return new Vector3(Lin(r), Lin(g), Lin(b));
	}

	// Defaults of base\fx\shaders\hologram.mt, read with WolvenKit 9.1.0.
	private static readonly Vector3 DefaultSurface = Srgb(73, 168, 246), DefaultShadows = Srgb(0, 0, 0), DefaultFalloff = Srgb(0, 136, 163), DefaultDots = Srgb(73, 168, 246);

	// Called by GameArchiveIndex.Classify with each material it classifies.
	// chain is the Formats MaterialChain (Template: the base .mt path; Values: the merged parameters).
	internal static void Capture(SurfaceMaterial? material, GameArchiveIndex.MaterialChain? chain)
	{
		// The same hook serves the animated materials, whatever their kind.
		MaterialAnimationCapture.Capture(material, chain);
		try
		{
			if (material == null || chain == null || (material.Kind != SurfaceKind.Emissive && material.Kind != SurfaceKind.Hidden))
			{
				return;
			}
			string template = chain.Template ?? "";
			IDictionary values = chain.Values;
			if (material.Kind == SurfaceKind.Hidden)
			{
				// particles_hologram.mt on a mesh: Studio 1.0.0 hides every particles_ template.
				if (!template.EndsWith("particles_hologram.mt", StringComparison.OrdinalIgnoreCase) || Num(values, "UseOnMesh", 0f) < 0.5f)
				{
					return;
				}
				Holograms.Attach(material, new HologramLook(
					Col(values, "ColorParam", DefaultSurface), Vector3.Zero, Vector3.Zero, Vector3.Zero,
					0f, 0f, Num(values, "DotsCoords", 30f), 0f,
					0f, 0f, Num(values, "ColorMultiplier", 1f), Num(values, "AlphaGlobal", 1f),
					0f, 0f, Num(values, "AdditiveAlphaBlend", 1f), Tex(values, "AlphaMask"))
				{
					Mode = 1f,
					MaskUv = V4(values, "AlphaTexCoordSpeed", new System.Numerics.Vector4(1f, 1f, 0f, 0f))
				});
				return;
			}
			if (!IsHologram(template))
			{
				return;
			}
			Holograms.Attach(material, new HologramLook(
				Col(values, "SurfaceColor", DefaultSurface), Col(values, "SurfaceShadows", DefaultShadows),
				Col(values, "FallofColor", DefaultFalloff), Col(values, "DotsColor", DefaultDots),
				Num(values, "FresnelStrength", 3.07f), Num(values, "DotsFresnelStrength", 0.545f),
				Num(values, "DotsSize", 100f), Num(values, "GlowStrength", 0.253f),
				Num(values, "OpaqueScanlineDensity", 400f), Num(values, "ScanlineThickness", -0.579f),
				Num(values, "LightBleed", 0.291f), Num(values, "Opacity", 1f),
				Num(values, "FlickerChance", 0f), Num(values, "FlickerThreshold", 0f),
				Num(values, "AdditiveAlphaBlend", 1f), Tex(values, "Diffuse")));
		}
		catch (Exception ex)
		{
			// Anything unreadable draws as Studio 1.0.0 drew it.
			StudioLog.Error("holograms", "hologram parameters not read", ex);
		}
	}

	private static bool IsHologram(string template)
	{
		template = template.Replace('/', '\\');
		int slash = template.LastIndexOf('\\');
		string name = slash >= 0 ? template.Substring(slash + 1) : template;
		if (name.StartsWith("hologram", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".mt", StringComparison.OrdinalIgnoreCase))
		{
			return !name.Contains("proxy", StringComparison.OrdinalIgnoreCase);
		}
		return false;
	}

	private static float Lin(byte b)
	{
		return MathF.Pow(b / 255f, 2.2f);
	}

	private static Vector3 Col(IDictionary values, string name, Vector3 fallback)
	{
		if (values.Contains(name) && values[name] is CColor c)
		{
			return Srgb(c.Red, c.Green, c.Blue);
		}
		return fallback;
	}

	private static float Num(IDictionary values, string name, float fallback)
	{
		if (values.Contains(name) && values[name] is CFloat f && float.IsFinite(f))
		{
			return f;
		}
		return fallback;
	}

	private static System.Numerics.Vector4 V4(IDictionary values, string name, System.Numerics.Vector4 fallback)
	{
		if (values.Contains(name) && values[name] is WolvenKit.RED4.Types.Vector4 v)
		{
			return new System.Numerics.Vector4(v.X, v.Y, v.Z, v.W);
		}
		return fallback;
	}

	private static ulong Tex(IDictionary values, string name)
	{
		if (values.Contains(name) && values[name] is IRedRef r)
		{
			return r.DepotPath.GetRedHash();
		}
		return 0uL;
	}
}
