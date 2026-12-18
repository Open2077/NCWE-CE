// SPDX-License-Identifier: GPL-3.0-only
// The view_settings route of the mesh shadow flags (check_mesh_shadows, effects.mesh_shadow_flags,
// effects.shadow_mesh_quality) and their state in the api.view reply.
using System.Text.Json;
using System.Text.Json.Nodes;
using NCWE.Core;
using NCWE.Render;
using Vector3 = System.Numerics.Vector3;

namespace NCWE.Studio;

public static class MeshShadowChecks
{
	// view_settings check_mesh_shadows: {"list": metres} or {"count": metres}.
	public static JsonObject Request(JsonElement request)
	{
		try
		{
			bool list = request.TryGetProperty("list", out JsonElement radiusValue);
			if (!list && !request.TryGetProperty("count", out radiusValue) || radiusValue.ValueKind != JsonValueKind.Number)
			{
				return new JsonObject { ["error"] = "needs {\"list\": metres} or {\"count\": metres}" };
			}
			if (FogFeedState.LastDocument == null || !FogFeedState.LastDocument.TryGetTarget(out EditorDocument? document))
			{
				return new JsonObject { ["error"] = "no document seen yet (the fog feed runs with the 3D view)" };
			}
			float radius = radiusValue.GetSingle();
			Vector3 eye = FogFeedState.LastEye;
			var near = document.ResidentSectors.Values.SelectMany(s => s.Placements)
				.Where(p => p.Mesh is { Hash: not 0uL } && Vector3.Distance(p.Transform.Position, eye) <= radius)
				.OrderBy(p => Vector3.DistanceSquared(p.Transform.Position, eye))
				.ToArray();
			string[] names = { "Default", "Always", "Never" };
			var rows = new JsonArray();
			var counts = new SortedDictionary<string, int[]>(StringComparer.Ordinal);
			foreach (SourcePlacement p in near)
			{
				ulong mesh = p.Mesh!.Hash;
				(int Sun, int Local)? node = MeshShadowFlags.NodeFlags(p.Id);
				MeshShadowFlags.MeshFlags? m = MeshShadowFlags.MeshFlagsOf(mesh);
				(bool sun, bool local) = MeshShadowFlags.Casts(p.Id, mesh);
				if (!counts.TryGetValue(p.Source.NodeType, out int[]? c))
				{
					counts[p.Source.NodeType] = c = new int[6];
				}
				c[0]++;
				c[1] += sun ? 0 : 1;
				c[2] += local ? 0 : 1;
				c[3] += node == null ? 1 : 0;
				c[4] += m == null ? 1 : 0;
				c[5] += m != null && m.RenderMasks.Any(k => (k & 2) == 0) ? 1 : 0;
				if (list && rows.Count < 400)
				{
					rows.Add(new JsonObject
					{
						["id"] = p.Id,
						["type"] = p.Source.NodeType,
						["mesh"] = p.Mesh.Path,
						["distance"] = MathF.Round(Vector3.Distance(p.Transform.Position, eye), 1),
						["node_sun"] = node is { } a ? names[a.Sun] : "not read",
						["node_local"] = node is { } b ? names[b.Local] : "not read",
						["mesh_global"] = m == null ? "not read" : m.CastGlobal,
						["mesh_local"] = m == null ? "not read" : m.CastLocal,
						["chunks"] = m == null ? null : new JsonArray(m.RenderMasks.Select((k, i) => (JsonNode?)$"{i}: lod {m.LodMasks[i]} {(k & 1) switch { 0 => "", _ => "scene" }}{((k & 3) == 3 ? "+" : "")}{((k & 2) != 0 ? "shadows" : "")}").ToArray()),
						["casts_sun"] = sun,
						["casts_local"] = local,
					});
				}
			}
			var byType = new JsonObject();
			foreach (var (type, c) in counts)
			{
				byType[type] = new JsonObject { ["placements"] = c[0], ["no_sun"] = c[1], ["no_local"] = c[2], ["node_not_read"] = c[3], ["mesh_not_read"] = c[4], ["with_chunk_not_in_shadows"] = c[5] };
			}
			var answer = new JsonObject { ["radius"] = radius, ["placements"] = near.Length, ["by_type"] = byType, ["pending"] = MeshShadowFlags.Pending };
			if (list)
			{
				answer["list"] = rows;
			}
			return answer;
		}
		catch (Exception ex)
		{
			StudioLog.Error(MeshShadowFlags.Part, "mesh shadow request not answered", ex);
			return new JsonObject { ["error"] = ex.Message };
		}
	}

	// The reply's effects.mesh_shadows.
	public static JsonObject State() => new JsonObject
	{
		["sectors_captured"] = MeshShadowFlags.SectorsCaptured,
		["sectors_known"] = MeshShadowFlags.Sectors.Count,
		["placements_kept"] = Interlocked.Read(ref MeshShadowFlags._placementsKept),
		["capture_ms"] = Math.Round(MeshShadowFlags.CaptureTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency, 1),
		["meshes_known"] = MeshShadowFlags.Meshes.Count,
		["shadow_only_meshes"] = MeshShadowFlags.ShadowOnly.Count,
		["shadow_only_parts_hidden"] = D3DRenderer.ShadowOnlyPartsHidden,
		["meshes_read"] = MeshShadowFlags.MeshesRead,
		["mesh_read_ms"] = Math.Round(MeshShadowFlags.MeshReadMs),
		["pending"] = MeshShadowFlags.Pending,
		["flags"] = D3DRenderer.MeshShadowFlagsOn ? "on" : "off",
		["sun_casters_skipped"] = D3DRenderer.SunCastersSkipped,
		["cube_casters_skipped"] = D3DRenderer.CubeCastersSkipped,
		["chunks_skipped"] = D3DRenderer.ShadowChunksSkipped,
		["sun_map_cpu_ms"] = Math.Round(D3DRenderer.LastSunCpuMs, 2),
	};

	private static JsonObject? _answer;

	// view_settings (RenderSettings.Apply): a check_mesh_shadows request is answered in the next reply.
	public static void ApplySettings(JsonElement command, List<JsonObject> ignored)
	{
		// effects.mesh_shadow_flags (bool, default on): the shadow maps honour the flags (S2).
		JsonElement? key = command.TryGetProperty("effects", out JsonElement effects) && effects.ValueKind == JsonValueKind.Object
			&& effects.TryGetProperty("mesh_shadow_flags", out JsonElement nested) ? nested
			: command.TryGetProperty("effects.mesh_shadow_flags", out JsonElement dotted) ? dotted : null;
		if (key is { } value)
		{
			if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
			{
				D3DRenderer.MeshShadowFlagsOn = value.GetBoolean();
			}
			else
			{
				ignored.Add(new JsonObject { ["key"] = "effects.mesh_shadow_flags", ["why"] = "needs true or false" });
			}
		}
		// effects.shadow_mesh_quality ("low", "medium", "high" or 0 to 2, default medium): the shadow maps' level of detail (S3).
		JsonElement? quality = command.TryGetProperty("effects", out JsonElement group) && group.ValueKind == JsonValueKind.Object
			&& group.TryGetProperty("shadow_mesh_quality", out JsonElement inner) ? inner
			: command.TryGetProperty("effects.shadow_mesh_quality", out JsonElement flat) ? flat : null;
		if (quality is { } q)
		{
			int level = q.ValueKind == JsonValueKind.String ? Array.IndexOf(D3DRenderer.ShadowMeshQualityNames, q.GetString()?.ToLowerInvariant())
				: q.ValueKind == JsonValueKind.Number && q.TryGetInt32(out int n) ? n : -1;
			if (level >= 0 && level < D3DRenderer.ShadowMeshQualityNames.Length)
			{
				D3DRenderer.ShadowMeshQuality = level;
			}
			else
			{
				ignored.Add(new JsonObject { ["key"] = "effects.shadow_mesh_quality", ["why"] = "needs \"low\", \"medium\", \"high\" or 0 to 2" });
			}
		}
		// effects.shadow_only_chunks_hidden (S4, ShadowOnlyChunks.cs).
		ShadowOnlyChunks.ApplySettings(command, ignored);
		if (command.TryGetProperty("check_mesh_shadows", out JsonElement request))
		{
			JsonObject answer = Request(request);
			Volatile.Write(ref _answer, answer);
		}
	}

	// The api.view reply: effects.mesh_shadows, and mesh_shadow_list once after a request.
	public static void Reply(JsonObject reply)
	{
		try
		{
			if (reply["effects"] is JsonObject effects)
			{
				effects["mesh_shadows"] = State();
				effects["shadow_mesh_quality"] = D3DRenderer.ShadowMeshQualityNames[D3DRenderer.ShadowMeshQuality];
				effects["sun_triangles"] = D3DRenderer.SunTriangles;
			}
			if (Interlocked.Exchange(ref _answer, null) is { } answer)
			{
				reply["mesh_shadow_list"] = answer;
			}
		}
		catch (Exception ex)
		{
			StudioLog.Error(MeshShadowFlags.Part, "mesh shadow state not added to the reply", ex);
		}
	}
}
