// SPDX-License-Identifier: GPL-3.0-only
// Area-light specular and the room's own environment colour.
// - Area specular (LampSpecular, Lights/LampFunctions.cs): for a light whose node LightShapes stamped, the highlight is the
//   one of the point of the light's capsule (then of its source sphere) nearest to the reflection ray, with
//   the lobe widened by the source's angular size and its energy scaled to match. A lamp strip reflects as
//   a streak on a glossy floor, and the streak widens with the roughness. Off: the highlight of the lamp's centre.
// - Room environment, while the camera stands in a game interior (Interior) and in the lights-only view: the light
//   the pixel receives (the sum, over the lights of its grid cell, of colour x falloff x emission cone, with no cosine
//   but a half-wrap toward the surface's side, the falloff taken 1 m away at least so a strip on the wall does not
//   flood it) stands for the colour of the room around it. A surface reflects RoomEnvironmentGain x that sum x
//   EnvBRDF, so a metal in a lamp-lit room shows the lamps' colour, and the sky's reflection is dropped. Outdoors
//   there is no room to reflect: a street light's own irradiance on a metal facade washed the whole facade out.
//   The game has no such term, and a bare metal door looked painted under it: with the game's exposure and the
//   reflection probes to mirror instead, it stays out.
// StudioParams[18] = (area specular 1/0, room environment 1/0, sky scale inside an interior, room gain).
// Switches: view_settings effects.area_specular, effects.room_environment, effects.room_environment_gain.
using System;
using System.Numerics;
using NCWE.Core;

namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	public static bool AreaSpecular { get; set; }

	public static bool RoomEnvironment { get; set; }

	// The sum of the room's light reflected by a surface of full Fresnel (0 to 2). 0.25 = a wall of albedo 0.5
	// seen by half of its hemisphere: the radiance of a Lambert wall is albedo x E / pi, and the shading's
	// light colour already carries the 1 / pi.
	public static float RoomEnvironmentGain { get; set; } = 0.25f;

	// The emissive radiance as the screen shows it: under the game's LUT the emissive gain applies (StudioParams[4].y).
	internal static float EmissiveShown { get; private set; } = 1f;

	// StudioParams[18].
	private Vector4 AreaSpecularValues()
	{
		EmissiveShown = _studioParamValues[4].X > 0.5f ? GradeEmissive : 1f;
		bool room = RoomEnvironment && Interior && !(GameExposed && ProbeAmbientValue > 0f);
		return new Vector4(AreaSpecular ? 1f : 0f, room ? 1f : 0f, room ? 0f : 1f, RoomEnvironmentGain);
	}
}
