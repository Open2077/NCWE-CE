// SPDX-License-Identifier: GPL-3.0-only
// The lights of the Assets mode's Studio preset. They are not in the
// document: never saved, exported or selected with the assets. The ui (AssetsStage.cs) sets them while the mode
// is open with that preset and clears them otherwise.
// StudioSession.UpdatePreviewLights calls AdLights.Append right after it clears its list; Append calls
// StageLights.Append first, which adds them with a near-zero sort distance so they stay ahead of every other light.
// That list is only gathered on the lights-only path (D3DRenderer.LightsOnly): the preset turns the world light off.
// IsStage tells the filters downstream (the Assets mode's game-world filter, the shadow slots) that a light is one of
// these: an exact match on the view-space position Append wrote.
using System;
using System.Collections.Generic;
using System.Linq;
using NCWE.Core;
using Vector3 = System.Numerics.Vector3;

namespace NCWE.Render;

public static class StageLights
{
	// A point light in game space (metres, Z up), its linear colour already scaled by its power, and its reach.
	public readonly record struct Light(Vector3 Game, Vector3 Colour, float Radius);

	private static (Light Light, Vector3 View)[] _lights = Array.Empty<(Light, Vector3)>();

	public static int Count => _lights.Length;

	// How many light lists the session built with the stage lights in, since they were last set (for the checks).
	public static int Appended { get; private set; }

	public static void Set(IReadOnlyCollection<Light> lights)
	{
		_lights = lights.Select(l => (l, Coordinates.GameToView(l.Game))).ToArray();
		Appended = 0;
		D3DRenderer.Touch();
	}

	public static void Clear() => Set(Array.Empty<Light>());

	public static bool IsStage(Vector3 view)
	{
		(Light Light, Vector3 View)[] lights = _lights;
		return lights.Length > 0 && Array.Exists(lights, l => l.View == view);
	}

	public static void Append(List<(float, D3DRenderer.PreviewLight)> scratch)
	{
		(Light Light, Vector3 View)[] lights = _lights;
		if (lights.Length == 0)
		{
			return;
		}
		Appended++;
		scratch.AddRange(lights.Select((l, i) => (0.001f * (i + 1), new D3DRenderer.PreviewLight
		{
			Position = l.View,
			Radius = l.Light.Radius,
			Color = l.Light.Colour,
			Spot = 0,
			Direction = -Vector3.UnitY,
			CosOuter = -1f,
			CosInner = 1f,
		})));
	}
}
