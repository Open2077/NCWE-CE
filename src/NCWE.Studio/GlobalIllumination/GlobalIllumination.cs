// SPDX-License-Identifier: GPL-3.0-only
// The game's own global illumination in the game render.
// The game without ray tracing lights its scene
// with a probe GI that cannot be switched off (GlobaIlluminationRange High or Ultra). Its data is baked per 64 m cell in
// basegame_3_nightcity_gi.archive (base\worlds\03_night_city\sectors\_generated\global_illumination\x_y_z.gidata): no
// light, only geometry, albedo, visibility and transfer weights, relit by the game while it runs. The fields read follow
// WolvenKit's CGIDataReader.
// - GiCells (below) reads the cells whose centre lies within the game's streaming distance of the camera (153 m, the
//   worldGINode streamingDistance), on its own below-normal thread, through Studio's archive reader. It wakes only when
//   a drawn frame's camera moved by a few metres: no timer. A cell is decoded once: its bricks (4 m, one normal each, the
//   mean albedo of their palette runs), its probes (position, six ambient-cube faces, each a list of factors into the
//   bricks and a sky visibility), its tetrahedra (four probes, four neighbours) and its 32³ lookup grid. The surfels are
//   not kept: their position is not decoded, so each brick is lit as one sample (A-brick).
// - The GPU set: the cells of a 7 x 7 x 7 window around the camera's cell, in structured buffers (t1 to t5 of the pass,
//   ready-state layer "gi").
// - Up to four nets of tetrahedra a cell, the open air's and the interiors' of each group, chosen per pixel by the GI volume it stands in
//   (GiVolumes.cs), as the game's shader m_shaderGICalculate does. Left out of that shader: how much each probe counts by its
//   distance, its direction and the walls between (the constants were not read), except the probes a tetrahedron marks as walled off.
// - Relight, only when the cell set, the sun, the sun's map or the lamps change: BrickCS lights each brick by the sun with one
//   tap of the sun map (SunShadow.cs), albedo / pi x sun x N.L, and by the lamps; GatherCS sums each probe face's
//   factors (weight / 4096) into the face's bounce and keeps its sky visibility (dead probes, with neither, are marked -1).
// - The lamps, as the game's m_giLitBrickLights does: the lights Studio uploads this frame
//   (UploadPreviewLights hands each one to KeepGiLight, units, outdoor lamps off by day and area cones applied), except the
//   emissive stand-ins (the game's emissiveScale is 0), each times its node's scaleGI / 100 (a light with 0 is left out) and
//   the environment's localLightsScale. A brick takes the first 32 lamps whose radius + 3 m holds it; each lights a 3 x 3 grid
//   over the brick's 4 m face: windowed inverse square (1 - (d^2/r^2)^2)^2 / (d^2 + s^2), or 1 - d/r for a linear light,
//   times N.L and the spot's cone, no shadow and no light channel (the game's shader has neither). Brick radiance adds
//   (albedo / pi + lightScaleCompensation) x the lamps' irradiance. By day the lamps' part is divided by the day gain, as
//   the material counts lamps against the sun. The lamp list (at most 256, those reaching the loaded cells) is rebuilt only
//   when an uploaded light, a light node or the light-shape settings change.
// - The lamps' scale, so that a lamp's bounce keeps the game's ratio to its direct light:
//   [read] game, CPU (exe 2.5 at 0x14349a91a-0x14349a95a): a GI lamp's colour is the light's colour x 1/(4 pi) x scaleGI x
//   0.01; lamps with a radius of 0.25 m or less are left out (0x14349a922).
//   [read] game, m_giLitBrickLights (blob 00668_00b8dff8): each lamp adds colour / 64 x N.L x falloff x cone, the sum times
//   a constant (localLightsScale); the sun's term in the same sum also takes / 64, and both feed (albedo / pi +
//   compensation). So / 64 is a scale of the bricks' whole irradiance, not of the lamps against the sun.
//   [inferred] 1/(4 pi) turns the light's flux into the intensity its direct light uses (the same constant scales light
//   colours in place at 0x1435ba91a and 0x1435bb2a2; the direct shader was not read). The bounce's irradiance is then the
//   direct irradiance a surface at the brick would get, x scaleGI / 100 x localLightsScale.
//   Studio: PreviewLight.Color is linear colour x candela x 2^EV x 4 pi / 45 (LightUnits.cs), and its direct light
//   on a surface is pi x Color x falloff x N.L (the shader's BRDF line, diffuse / pi x Color x ... x pi). So a lamp here
//   is pi x Color x scaleGI / 100 x localLightsScale, with the falloff Studio's direct light uses: s is the source radius it
//   floors the distance with: what caps the falloff at LampClamp for a lamp with clampAttenuation, else its source radius, at least
//   5 cm; 1 m for a light without a node or with the shapes off. The game floors d^2 at 1e-4 only (blob, FMax before the
//   division), on surfels that lie on geometry; a brick's grid point can sit on the lamp, where 1e-4 would multiply its
//   light by up to 10^4.
// - The pass, once per drawn frame after the kept depth (ScreenReflections.cs CaptureKeptFrame), at half resolution
//   (Ultra: full): each texel's position and normal from the kept depth, its cell, the lookup grid's tetrahedron, a walk
//   through the neighbours of at most 9 steps, the barycentric weights of the four probes, each probe's three faces chosen
//   by the normal (ambient cube). Output: rgb the sun bounce, a the sky visibility over an open field's (sides 0.5, up 1),
//   and a second target with the texel's distance and its coverage (0 outside the loaded cells, faded out from 120 to
//   150 m). A pass whose camera, set and light are those of the last one is not drawn again.
// - Shading: the material shader reads it back through the kept camera with a depth-aware upsample (as the
//   ambient occlusion). By day the bounce replaces the sky term's ground half (Studio's fixed stand-in for it), the sky
//   half takes min(sky maps, probes' sky visibility) so the two occlusions do not darken a pixel twice, and the ambient
//   occlusion multiplies both. In the lights-only view the probes' sky visibility takes its share (half) of the flat
//   night ambient and the lamps' bounce is added, cut by the occlusion like the day's. The sun, the lamps' direct light and
//   the reflections are unchanged.
// - Off: no thread work, no buffer, no texture (released at the switch). In the shader one uniform branch on
//   StudioParams[30].x; with it folded to false, fxc gives the material entries the slots and temps of the build before.
// Guards: every shader loop has a constant bound (the walk 9 steps, a probe face 4096 factors); a cell whose indices or
// floats do not check out is not used and is logged once; a pass whose size or camera is not finite is skipped and logged
// once.
// Keys: effects.gi ("off", "high", "ultra", or 0 to 2; the game render sets high), effects.gi_strength (0 to 2, the
// bounce's gain, 1 = the game's weights), effects.gi_lamps (the lamps' bounce, default on), debug.gi_view ("off", "bounce",
// "sky", or 0 to 2), debug.gi_every_frame (the pass on every drawn frame, for timing).
// GPU time: frame_rate.gi_gpu_ms (the pass), frame_rate.gi_light_gpu_ms (the last relight); state under effects.gi_state.
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using NCWE.Core;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using WolvenKit.RED4.Archive.CR2W;
using WolvenKit.RED4.Types;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;
using NCWE.Render;
using NCWE.Formats;

namespace NCWE.Studio;

public static class GlobalIllumination
{
	// view_settings keys (RenderSettings.Apply).
	public static void ApplySettings(JsonElement command, List<JsonObject> ignored)
	{
		if (Find(command, "effects", "gi") is { } gi)
		{
			int level = gi.ValueKind == JsonValueKind.String ? Array.IndexOf(D3DRenderer.GlobalIlluminationNames, gi.GetString()?.ToLowerInvariant())
				: gi.ValueKind == JsonValueKind.Number && gi.TryGetInt32(out int n) ? n : -1;
			if (level >= 0 && level < D3DRenderer.GlobalIlluminationNames.Length)
			{
				D3DRenderer.GlobalIlluminationLevel = level;
			}
			else
			{
				ignored.Add(Ignored("effects.gi", "needs \"off\", \"high\", \"ultra\" or 0 to 2"));
			}
		}
		if (Find(command, "effects", "gi_strength") is { } strength)
		{
			if (strength.ValueKind == JsonValueKind.Number && strength.TryGetDouble(out double s) && double.IsFinite(s) && s >= 0 && s <= 2)
			{
				D3DRenderer.GlobalIlluminationStrength = (float)s;
			}
			else
			{
				ignored.Add(Ignored("effects.gi_strength", "needs a number from 0 to 2"));
			}
		}
		if (Find(command, "effects", "gi_lamps") is { } lamps)
		{
			if (lamps.ValueKind is JsonValueKind.True or JsonValueKind.False)
			{
				D3DRenderer.GlobalIlluminationLamps = lamps.GetBoolean();
			}
			else
			{
				ignored.Add(Ignored("effects.gi_lamps", "needs true or false"));
			}
		}
		if (Find(command, "debug", "gi_view") is { } view)
		{
			int v = view.ValueKind == JsonValueKind.String ? Array.IndexOf(D3DRenderer.GlobalIlluminationViews, view.GetString()?.ToLowerInvariant())
				: view.ValueKind == JsonValueKind.Number && view.TryGetInt32(out int n) ? n : -1;
			if (v >= 0 && v < D3DRenderer.GlobalIlluminationViews.Length)
			{
				D3DRenderer.GlobalIlluminationView = v;
			}
			else
			{
				ignored.Add(Ignored("debug.gi_view", "needs \"off\", \"bounce\", \"sky\" or 0 to 2"));
			}
		}
		if (Find(command, "debug", "gi_every_frame") is { } every)
		{
			if (every.ValueKind is JsonValueKind.True or JsonValueKind.False)
			{
				D3DRenderer.GlobalIlluminationEveryFrame = every.GetBoolean();
			}
			else
			{
				ignored.Add(Ignored("debug.gi_every_frame", "needs true or false"));
			}
		}
	}

	// The api.view reply: effects.gi, effects.gi_state, frame_rate.gi_gpu_ms and gi_light_gpu_ms.
	public static void Reply(JsonObject reply)
	{
		if (reply["effects"] is JsonObject effects)
		{
			effects["gi"] = D3DRenderer.GlobalIlluminationNames[D3DRenderer.GlobalIlluminationLevel];
			effects["gi_strength"] = Math.Round(D3DRenderer.GlobalIlluminationStrength, 3);
			effects["gi_lamps"] = D3DRenderer.GlobalIlluminationLamps;
			GiSet? set = GiCells.Set;
			effects["gi_state"] = new JsonObject
			{
				["volumes"] = D3DRenderer.GlobalIlluminationVolumes,
				["cells_wanted"] = GiCells.WantedCells,
				["cells_loaded"] = GiCells.LoadedCells,
				["cells_in_window"] = set?.CellCount ?? 0,
				["cells_rejected"] = GiCells.RejectedCells,
				["bricks"] = set?.BrickCount ?? 0,
				["probes"] = (set?.FaceCount ?? 0) / 6,
				["dead_probes"] = GiCells.DeadProbes,
				["factors"] = set?.FactorCount ?? 0,
				["tetrahedra"] = set?.TetCount ?? 0,
				["max_factors_per_face"] = GiCells.MaxFactorsSeen,
				["sky_mean_per_face"] = new JsonArray(GiCells.SkyMeans.Select(v => (JsonNode?)JsonValue.Create(Math.Round(v, 3))).ToArray()),
				["ram_mb"] = Math.Round(GiCells.RamBytes / 1048576.0, 1),
				["vram_mb"] = Math.Round(D3DRenderer.GlobalIlluminationMegabytes, 1),
				["set_ms"] = Math.Round(GiCells.LastSetMs, 1),
				["cells_read_last"] = GiCells.LastCellsRead,
				["cell_read_ms_median"] = Math.Round(GiCells.LastCellReadMsMedian, 1),
				["cell_read_ms_max"] = Math.Round(GiCells.LastCellReadMsMax, 1),
				["cell_decode_ms_median"] = Math.Round(GiCells.LastDecodeMsMedian, 1),
				["upload_ms"] = Math.Round(D3DRenderer.LastGiUploadMs, 1),
				["lamps"] = D3DRenderer.GlobalIlluminationLampCount,
				["lamps_scale_gi_not_100"] = D3DRenderer.GlobalIlluminationLampsScaled,
				["relights"] = D3DRenderer.GlobalIlluminationRelights,
				["passes"] = D3DRenderer.GlobalIlluminationPasses,
				["view"] = D3DRenderer.GlobalIlluminationViews[D3DRenderer.GlobalIlluminationView],
			};
		}
		if (reply["frame_rate"] is JsonObject frames)
		{
			frames["gi_gpu_ms"] = double.IsNaN(D3DRenderer.LastGiGpuMs) ? null : Math.Round(D3DRenderer.LastGiGpuMs, 3);
			frames["gi_light_gpu_ms"] = double.IsNaN(D3DRenderer.LastGiLightGpuMs) ? null : Math.Round(D3DRenderer.LastGiLightGpuMs, 3);
		}
	}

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
