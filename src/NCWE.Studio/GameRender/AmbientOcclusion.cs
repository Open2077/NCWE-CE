// SPDX-License-Identifier: GPL-3.0-only
// Ambient occlusion in the game render.
// The game's AmbientOcclusion (Off, Low, Medium, High)
// shades its ambient light by a screen-space occlusion at half resolution. Studio draws forward, with no G-buffer and no depth
// pre-pass, so the occlusion is computed at the end of each drawn frame from the depth the frame keeps anyway
// (ScreenReflections.cs CaptureKeptFrame), and the next drawn frame's material shader reads it back (AoAt):
// - The occlusion pass, once per level of the hierarchy, coarsest first: GTAO (Jimenez et al. 2016, "Practical Real-Time
//   Strategies for Accurate Indirect Occlusion"): per pixel, Slices directions turned by a 4 x 4 interleaved pattern, Steps
//   samples on each side within the level's radius, the horizon of each side, the cosine-weighted visibility of the slice.
//   Studio has no normal buffer: the normal is rebuilt from the depth, on each axis from the neighbour nearer in depth, so an
//   edge does not bend it. Output RG16F: x the visibility, y the texel's distance.
// - The hierarchy (Medium, High): the game's SSAOAreaSettings hierarchyDepth 3 with combineResolutionsWithMul and
//   combineResolutionsBeforeBlur [read, the master environment]. Level l runs at 1 / 2^(l+1) resolution on the kept depth's
//   mip l+1 (the nearest of each block) with the radius times 2^l, and samples only its outer half (the inner half is the finer
//   level's), so a small occluder is not counted twice. Each finer level multiplies its visibility by the coarser one, read
//   from the four coarse texels around it weighted by position and depth agreement. Then the blur, on the product.
// - The blur: separable over 4 texels (5 taps, the outer two halved: exactly one period of the pattern), weighted by depth
//   agreement. On High the vertical blur also blends in the last frame's occlusion (the temporal filter, 0.8 of the history):
//   each texel is projected into the last kept frame through one matrix (this frame's inverse view-projection, the origins'
//   offset, the last view-projection) and read there by position and depth agreement; a texel no history texel agrees with
//   (a disocclusion) keeps its own value. The pattern turns each frame on High, so the history averages its noise away.
// - The material shader projects its pixel into the kept frame, reads the four texels around it (GatherRed, GatherGreen of
//   t112) and weights them by bilinear position and depth agreement: a pixel no texel agrees with (a disocclusion, or a
//   hidden pixel Studio shades anyway) takes 1, no occlusion.
// - Where it applies: the sky's diffuse term, combined with the sky maps (SkyOcclusion.cs) by min so the two do not
//   darken a wall's foot twice (debug.ao_sky_product: by product, for the comparison); the lights-only ambient; the room's
//   environment colour and the fallback reflections (probes, sky) as specular occlusion. Never the sun, a lamp, emissive
//   surfaces, fog or particles, and not the screen reflection's hit, which is a visibility test already.
// - The lamps' highlight: the game's lightAoSpecularStrength, 0.5 in the master environment [read], takes that share of the
//   occlusion off each lamp's specular, lerp(1, ao, strength) [inferred: the formula is not read]. Its diffuse is not
//   occluded: lightAoDiffuseStrength is null there.
// - Strengths: the master environment's SSAOAreaSettings (cp2077_master_env_ep1_v006.env, constant curves), diffuse
//   ao^1.2, specular occlusion at 0.95, the lamps' specular at 0.5. An environment area holding the camera replaces them and caps the level
//   (AmbientOcclusionAreas.cs, AmbientOcclusionInForce, once per drawn frame).
// - The occlusion shown is one drawn frame old. A still view keeps drawing for StillFrames.ActiveMs after a change, so its
//   last frames carry the final pose's occlusion; the first valid pass asks one redraw. Nothing runs on a timer.
// - Off: no pass, no texture (released at the switch). In the shader, Light() shades exactly as before and only keeps its
//   ambient terms (moves); one uniform branch on StudioParams[28].x takes the occluded share off them. With the switch folded
//   to false, fxc gives the six material shaders the same instruction slots and temp registers as before AO2.
// Levels (AmbientOcclusionLevels): Low 1 slice x 4 steps, one level; Medium 2 x 6, two levels; High 3 x 8, three
// levels and the temporal filter. Textures: two half-resolution RG16F, a third on High (the history), one per coarser level.
// GPU time: frame_rate.ao_gpu_ms (marks AoBegin, AoEnd); the shader's read is part of scene_gpu_ms.
// Keys: effects.ao ("off", "low", "medium", "high", or 0 to 3; the game render sets GameAmbientOcclusionLevel), effects.ao_areas,
// effects.ao_debug (the occlusion alone in grey), debug.ao_sky_product.
using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using NCWE.Core;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using NCWE.Render;

namespace NCWE.Studio;

public static class AmbientOcclusion
{
	// view_settings keys (RenderSettings.Apply).
	public static void ApplySettings(JsonElement command, System.Collections.Generic.List<JsonObject> ignored)
	{
		if (Find(command, "effects", "ao") is { } ao)
		{
			int level = ao.ValueKind == JsonValueKind.String ? Array.IndexOf(D3DRenderer.AmbientOcclusionNames, ao.GetString()?.ToLowerInvariant())
				: ao.ValueKind == JsonValueKind.Number && ao.TryGetInt32(out int n) ? n : -1;
			if (level >= 0 && level < D3DRenderer.AmbientOcclusionNames.Length)
			{
				D3DRenderer.AmbientOcclusionLevel = level;
			}
			else
			{
				ignored.Add(Ignored("effects.ao", "needs \"off\", \"low\", \"medium\", \"high\" or 0 to 3"));
			}
		}
		if (Find(command, "effects", "ao_debug") is { } debug)
		{
			if (debug.ValueKind is JsonValueKind.True or JsonValueKind.False)
			{
				D3DRenderer.AmbientOcclusionDebug = debug.GetBoolean();
			}
			else
			{
				ignored.Add(Ignored("effects.ao_debug", "needs true or false"));
			}
		}
		if (Find(command, "effects", "ao_areas") is { } areas)
		{
			if (areas.ValueKind is JsonValueKind.True or JsonValueKind.False)
			{
				AmbientOcclusionAreaState.On = areas.GetBoolean();
			}
			else
			{
				ignored.Add(Ignored("effects.ao_areas", "needs true or false"));
			}
		}
		if (Find(command, "debug", "ao_sky_product") is { } product)
		{
			if (product.ValueKind is JsonValueKind.True or JsonValueKind.False)
			{
				D3DRenderer.AmbientOcclusionSkyProduct = product.GetBoolean();
			}
			else
			{
				ignored.Add(Ignored("debug.ao_sky_product", "needs true or false"));
			}
		}
	}

	// The api.view reply: effects.ao, effects.ao_debug, effects.ao_state and frame_rate.ao_gpu_ms.
	public static void Reply(JsonObject reply)
	{
		if (reply["effects"] is JsonObject effects)
		{
			effects["ao"] = D3DRenderer.AmbientOcclusionNames[D3DRenderer.AmbientOcclusionLevel];
			effects["ao_debug"] = D3DRenderer.AmbientOcclusionDebug ? "on" : "off";
			effects["ao_areas"] = AmbientOcclusionAreaState.On ? "on" : "off";
			var force = D3DRenderer.AmbientOcclusionForce;
			effects["ao_state"] = new JsonObject
			{
				// The level after the area's cap, the strengths and the area in force ("" for the master environment's).
				["level_in_force"] = D3DRenderer.AmbientOcclusionNames[force.Level],
				["diffuse"] = Math.Round(force.Diffuse, 3),
				["specular"] = Math.Round(force.Specular, 3),
				["light_specular"] = Math.Round(force.LightSpecular, 3),
				["area"] = force.Area,
				["areas_read"] = AmbientOcclusionAreaState.Count,
				["nearest_area"] = AmbientOcclusionAreaState.Nearest(FogFeedState.LastEye),
				["passes"] = D3DRenderer.AmbientOcclusionPasses,
				["levels"] = D3DRenderer.AmbientOcclusionLevelsDrawn,
				["temporal"] = D3DRenderer.AmbientOcclusionTemporalDrawn,
				["mb"] = Math.Round(D3DRenderer.AmbientOcclusionMegabytes, 1),
				["sky_combine"] = D3DRenderer.AmbientOcclusionSkyProduct ? "product" : "min",
			};
		}
		if (reply["frame_rate"] is JsonObject frames)
		{
			frames["ao_gpu_ms"] = double.IsNaN(D3DRenderer.LastAoGpuMs) ? null : Math.Round(D3DRenderer.LastAoGpuMs, 3);
			// The GPU timer's frames read and dropped (GpuTimer.cs): a reading is fresh once the count moved.
			frames["gpu_timer_reads"] = D3DRenderer.GpuTimerReads;
			frames["gpu_timer_misses"] = D3DRenderer.GpuTimerMisses;
		}
	}

	// A key nested ({"effects": {"ao": ...}}) or dotted ({"effects.ao": ...}), as RenderSettings reads them.
	private static JsonElement? Find(JsonElement command, string group, string key)
	{
		if (command.TryGetProperty(group, out JsonElement nested) && nested.ValueKind == JsonValueKind.Object && nested.TryGetProperty(key, out JsonElement inner))
		{
			return inner;
		}
		return command.TryGetProperty(group + "." + key, out JsonElement dotted) ? dotted : null;
	}

	private static JsonObject Ignored(string key, string why) => new JsonObject { ["key"] = key, ["why"] = why };
}
