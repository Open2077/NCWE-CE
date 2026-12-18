// SPDX-License-Identifier: GPL-3.0-only
// The game's animated materials, and one switch that
// stops every animation of the view.
// Studio 1.0.0 already moves its screens (television_ad and parallaxscreen atlases), water and the
// holograms of Holograms.cs with TimeExposure.x. It draws these templates still:
// - mesh_decal*.mt: an atlas of AnimationFramesWidth x AnimationFramesHeight frames played at
//   AnimationSpeed; mesh_decal_emissive.mt also scrolls by ScrollSpeed.xy;
// - metal_base_atlas_animation.mt: SubUVWidth x SubUVHeight frames at LoopedAnimationSpeed;
// - metal_base_animated_uv.mt (UvPanningSpeedX/Y), diode_pavements.mt (DiodesTilingAndScrollSpeed.zw):
//   a scroll of the whole picture;
// - signages.mt (BlinkingSpeed, BlinkingMinimumValue, BlinkingPhase, BlinkSmoothness) and
//   device_diode*.mt (Blinking, BlinkingSpeed): a light that blinks;
// - neon_tubes.mt (UseBlinkingNoise, BlinkSpeed, MinNoiseValue, TimeSeed): a light that flickers.
// The game's shaders are compiled: the timings below are read from the parameter names and their
// default values, not from the game's code.
// The values go to the material constants: Aux (index 7) for an atlas when Studio set none,
// Layers[2] (indices 18 and 19) for the scroll and the blink, free outside multilayered materials.
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using NCWE.Core;
using Vector4 = System.Numerics.Vector4;
using WolvenKit.RED4.Types;

namespace NCWE.Formats;

public static class MaterialAnimationCapture
{
	private const string Part = "animation";

	// Called by HologramCapture.Capture for every material Studio classifies.
	internal static void Capture(SurfaceMaterial? material, GameArchiveIndex.MaterialChain? chain)
	{
		if (material == null || chain == null || material.Kind == SurfaceKind.Multilayer || material.Kind == SurfaceKind.Hidden)
		{
			return;
		}
		try
		{
			string template = chain.Template ?? "";
			IDictionary values = chain.Values;
			string name = FileName(template);
			TransparentScreenCapture.Capture(material, name, values);
			TransparentTemplates.Note(material, name);
			MaterialMotion? motion = Read(name, values);
			if (motion == null)
			{
				return;
			}
			if (MaterialAnimation.Record(material, motion))
			{
				StudioLog.Debug(Part, $"{name}: atlas {motion.Atlas.X}x{motion.Atlas.Y} at {motion.Atlas.Z}/s, scroll ({motion.Motion.X}, {motion.Motion.Y})/s, blink mode {motion.Blink.X} speed {motion.Blink.Y}");
			}
		}
		catch (Exception ex)
		{
			// The material stays as Studio drew it: still.
			StudioLog.Error(Part, "animated material parameters not read", ex);
		}
	}

	private static MaterialMotion? Read(string name, IDictionary v)
	{
		Vector4 atlas = default, motion = default, blink = default;
		if (name.StartsWith("mesh_decal", StringComparison.OrdinalIgnoreCase))
		{
			float columns = Num(v, "AnimationFramesWidth", 1f), rows = Num(v, "AnimationFramesHeight", 1f);
			if (columns * rows > 1.5f)
			{
				// AnimationSpeed taken as whole loops per second, as the WolvenKit Blender add-on
				// reads it (meshdecalemissive.py): frames per second = speed x frames.
				atlas = new Vector4(columns, rows, MathF.Max(0f, Num(v, "AnimationSpeed", 1f)) * columns * rows, 0f);
			}
			Vector4 scroll = V4(v, "ScrollSpeed", default);
			motion = new Vector4(scroll.X, scroll.Y, 0f, 0f);
		}
		else if (name.Equals("metal_base_atlas_animation.mt", StringComparison.OrdinalIgnoreCase))
		{
			float columns = Num(v, "SubUVWidth", 2f), rows = Num(v, "SubUVHeight", 1f);
			if (columns * rows > 1.5f)
			{
				atlas = new Vector4(columns, rows, MathF.Max(0f, Num(v, "LoopedAnimationSpeed", 10f)), 0f);
			}
		}
		else if (name.Equals("metal_base_animated_uv.mt", StringComparison.OrdinalIgnoreCase))
		{
			motion = new Vector4(Num(v, "UvPanningSpeedX", 0f), Num(v, "UvPanningSpeedY", 0.2f), 0f, 0f);
		}
		else if (name.StartsWith("diode_pavements", StringComparison.OrdinalIgnoreCase))
		{
			Vector4 tiling = V4(v, "DiodesTilingAndScrollSpeed", new Vector4(20f, 20f, 0.1f, 0f));
			motion = new Vector4(tiling.Z, tiling.W, 0f, 0f);
		}
		else if (name.StartsWith("signages", StringComparison.OrdinalIgnoreCase))
		{
			float speed = Num(v, "BlinkingSpeed", 0f);
			if (speed > 0f)
			{
				motion = new Vector4(0f, 0f, Math.Clamp(Num(v, "BlinkSmoothness", 1f), 0f, 1f), 0f);
				blink = new Vector4(1f, speed, Math.Clamp(Num(v, "BlinkingMinimumValue", 0f), 0f, 1f), Num(v, "BlinkingPhase", 0f));
			}
		}
		else if (name.StartsWith("device_diode", StringComparison.OrdinalIgnoreCase))
		{
			float speed = Num(v, "BlinkingSpeed", 8f);
			if (Num(v, "Blinking", 0f) > 0.5f && speed > 0f)
			{
				// BlinkingSpeed taken as radians per second (default 8: about 1.3 blinks a second).
				blink = new Vector4(1f, speed / (2f * MathF.PI), 0f, 0f);
			}
		}
		else if (name.Equals("neon_tubes.mt", StringComparison.OrdinalIgnoreCase))
		{
			if (Num(v, "UseBlinkingNoise", 0f) > 0.5f)
			{
				blink = new Vector4(2f, MathF.Max(0f, Num(v, "BlinkSpeed", 100f)), Math.Clamp(Num(v, "MinNoiseValue", 0.1f), 0f, 1f), Num(v, "TimeSeed", 12345f) % 997f);
			}
		}
		if (atlas == default && motion.X == 0f && motion.Y == 0f && blink.X == 0f)
		{
			return null;
		}
		return new MaterialMotion(name, atlas, motion, blink);
	}

	private static string FileName(string template)
	{
		template = template.Replace('/', '\\');
		int slash = template.LastIndexOf('\\');
		return slash >= 0 ? template.Substring(slash + 1) : template;
	}

	private static float Num(IDictionary values, string name, float fallback)
	{
		if (values.Contains(name) && values[name] is CFloat f && float.IsFinite(f))
		{
			return f;
		}
		return fallback;
	}

	private static Vector4 V4(IDictionary values, string name, Vector4 fallback)
	{
		if (values.Contains(name) && values[name] is WolvenKit.RED4.Types.Vector4 v)
		{
			return new Vector4(v.X, v.Y, v.Z, v.W);
		}
		return fallback;
	}
}
