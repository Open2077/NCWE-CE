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

namespace NCWE.Core;

// Atlas: columns, rows, frames per second (Aux). Motion: scroll u, v per second, blink
// smoothness (Layers[2].color). Blink: mode (1 wave, 2 noise), cycles per second, lowest level, phase
// in cycles (Layers[2].tile).
public sealed record MaterialMotion(string Template, Vector4 Atlas, Vector4 Motion, Vector4 Blink);

public static class MaterialAnimation
{
	private static readonly ConditionalWeakTable<SurfaceMaterial, MaterialMotion> Table = new ConditionalWeakTable<SurfaceMaterial, MaterialMotion>();

	// Animated materials seen since start, by template file name: the scene's census for view_settings.
	private static readonly ConcurrentDictionary<string, int> Seen = new ConcurrentDictionary<string, int>();

	// A material just classified (MaterialAnimationCapture): true the first time its template is met.
	public static bool Record(SurfaceMaterial material, MaterialMotion motion)
	{
		Table.AddOrUpdate(material, motion);
		return Seen.AddOrUpdate(motion.Template, 1, (_, n) => n + 1) == 1;
	}

	// A material read back from Studio's surface cache (SurfaceSideCache): counted like a classified one.
	public static void Attach(SurfaceMaterial material, MaterialMotion motion)
	{
		Table.AddOrUpdate(material, motion);
		Seen.AddOrUpdate(motion.Template, 1, (_, n) => n + 1);
	}

	public static MaterialMotion? Get(SurfaceMaterial material)
	{
		return Table.TryGetValue(material, out MaterialMotion value) ? value : null;
	}

	// For view_settings: the animated materials met so far, by template.
	public static Dictionary<string, int> Census()
	{
		return Seen.OrderBy(p => p.Key, StringComparer.Ordinal).ToDictionary(p => p.Key, p => p.Value);
	}

}
