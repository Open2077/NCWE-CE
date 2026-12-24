// SPDX-License-Identifier: GPL-3.0-only
// Game lights in their own units (plan B1).
// Studio gives every light the colour DisplayColor x intensity / 45 (StudioSession.UpdatePreviewLights),
// whatever its unit (worldStaticLightNode.unit: LU_Lumen, LU_Watt, LU_Lux, LU_Nit, LU_EV100) and EV,
// with the colour in sRGB as stored. Around the Arasaka jungle the lights mix LU_Lumen and LU_Nit
//, so a nit light and a lumen light of the same number lit alike.
// For a game light whose node LightNodeFeed holds, UploadPreviewLights replaces the
// colour by: linear colour (sRGB to linear) x luminous intensity in candela x 2^EV x Scale.
// - Colour, as the game multiplies it (exe 2.5): linear(color) x the temperature's colour at a luminance of 1 (Krystek's
//   approximation of the black body, as Unreal's). 16 lights follow the sky's colour (envColorGroup ECG_Sky), which the
//   preview does not read. A light with no node (effect) keeps Studio's intensity, its colour taken to linear.
// - Intensity: lumen I = flux / 4 pi for every type of light, as the game does (a spot's cone and an area's size do not count).
//   The game takes the number so whatever the unit (exe 2.5: x 2^EV / 4 pi, the unit never read), and so does this with the
//   game's exposure. Without it, the other units follow the conventions of physically based engines: watt
//   flux = W x 683 lm/W, then as lumen; nit I = L x the source's projected area (sphere pi r^2,
//   capsule pi r^2 + 2 r length, r = sourceRadius, at least 1 cm); EV100 L = 2^(EV100 - 3) nit, then
//   as nit; lux (directional) keeps Studio's colour.
// - Scale = 4 pi / 45 x LightUnitScale: a white 100-lumen light keeps the brightness Studio gave it,
//   so the change is the lights' brightness relative to each other; the absolute level waits for the
//   calibration on an in-game capture (plan B5), through LightUnitScale.
// Switches: view_settings effects.light_units (default on) and effects.light_unit_scale (0.01 to
// 100, default 1); env NCWE_LIGHT_UNIT_SCALE.
using System;
using System.Linq;
using System.Numerics;
using NCWE.Core;

namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	public static bool LightUnits { get; set; }

	public static float LightUnitScale { get; set; } = float.TryParse(Environment.GetEnvironmentVariable("NCWE_LIGHT_UNIT_SCALE"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float scale) ? Math.Clamp(scale, 0.01f, 100f) : 1f;

	private const float LumensPerWatt = 683f;

	// For view_settings: lights converted last frame, by unit.
	public static string LightUnitCounts { get; private set; } = "";

	private readonly int[] _unitCounts = new int[5];

	private static readonly string[] UnitNames = { "LU_Lumen", "LU_Watt", "LU_Lux", "LU_Nit", "LU_EV100" };

	// Called for each preview light by UploadPreviewLights (absolute view space, Studio's colour).
	private Vector3 LightColorFor(Vector3 absolute, Vector3 studio)
	{
		if (!LightUnits)
		{
			return studio;
		}
		if (LightNodeState.AtView(absolute) is { Unit: LightNodeState.DirectUnit })
		{
			return studio;
		}
		if (LightNodeState.AtView(absolute) is not { Intensity: > 0f } node)
		{
			// A project or effect light: Studio's units kept (intensity in lumen, NCWE-CE Elements.cs),
			// its colour taken to linear like the game lights' (the brightest channel unchanged).
			return LinearHue(studio);
		}
		int unit = Array.IndexOf(UnitNames, node.Unit);
		// LightStore.CandelaOf: the Inspector and the preview share one formula. The capsule
		// term counts for area lights only: a point light keeps areaShape ALS_Capsule from NewLight.
		float candela = GameExposed ? node.Intensity / (4f * MathF.PI) : (float)NCWE.Core.LightStore.CandelaOf(node.Intensity, node.Unit, node.SourceRadius, node.CapsuleLength,
			node.Type == "LT_Area" && node.AreaShape == "ALS_Capsule");
		if (unit < 0 || !float.IsFinite(candela))
		{
			return studio;
		}
		_unitCounts[unit]++;
		// The node's colour, times its temperature's blackbody colour when one is set (B2), in linear.
		Vector3 linear = LampColour.Of(node.Color, node.Temperature);
		return linear * candela * MathF.Pow(2f, node.EV) * CandelaColour;
	}

	// A candela in the colours of the uploaded lights.
	private static float CandelaColour => 4f * MathF.PI / 45f * LightUnitScale;

	// A colour scaled by an unknown intensity, to linear: c = k x d with the brightest channel of d
	// at 1 (true of Studio's Kelvin colours and of most authored colours), so linear = c x d^1.2.
	private static Vector3 LinearHue(Vector3 c)
	{
		float top = MathF.Max(c.X, MathF.Max(c.Y, c.Z));
		if (top <= 0f)
		{
			return c;
		}
		Vector3 d = c / top;
		return c * new Vector3(MathF.Pow(d.X, 1.2f), MathF.Pow(d.Y, 1.2f), MathF.Pow(d.Z, 1.2f));
	}

	// Called by UploadPreviewLights before its loop: last frame's counts to the readout.
	private void BeginLightUnits()
	{
		LightUnitCounts = string.Join(", ", UnitNames.Zip(_unitCounts).Where(p => p.Second > 0).Select(p => $"{p.First} x{p.Second}"));
		Array.Clear(_unitCounts);
	}
}
