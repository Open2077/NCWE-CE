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

namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	// False stops every animated material, the screens, the water and the holograms where
	// they are, and the still view is then not redrawn at IdleFps. view_settings effects.animated_materials.
	private static bool _animateMaterials = true;

	public static bool AnimateMaterials
	{
		get => _animateMaterials;
		set
		{
			if (_animateMaterials != value)
			{
				_animateMaterials = value;
				Touch();
			}
		}
	}

	private static double _frozenSeconds = -1.0;

	// The material time sent to the shaders (TimeExposure.x): the clock, or the moment it was stopped.
	private static float MaterialTime(double totalSeconds)
	{
		double now = totalSeconds % 3600.0;
		if (_animateMaterials)
		{
			_frozenSeconds = -1.0;
			return (float)now;
		}
		if (_frozenSeconds < 0.0)
		{
			_frozenSeconds = now;
		}
		return (float)_frozenSeconds;
	}
}
