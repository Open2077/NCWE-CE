// SPDX-License-Identifier: GPL-3.0-only
// What nodes surround the camera.
// view_settings {"check_scan": <radius in metres>} answers, in "scan", every node type of the
// resident sectors within that radius of the camera with its count, and the placements of the
// types that may mark an interior or change the lighting (areas, probes, GI, light channels,
// environment, fog, occluders), nearest first. Studio already reads every node of a sector as a
// placement (type, index, transform), so nothing is read from the archives here.
// view_settings {"check_scan": {"radius": <m>, "sector": "<part of a sector name>", "area_nodes": [["<sector name>", node], ...]}}
// reads what Studio's placements do not keep, on the archive read chain, and answers {"state": "started"};
// {"check_scan": {"result": true}} answers the last read: its state (running, done, failed) and, once done:
// - nodes: per node type of the mesh placements within the radius, the counts of castShadows and castLocalShadows (Default,
//   Always, Never), read from the sector itself, a cooked node through its entry;
// - meshes: the unique meshes of those placements, the counts of their cooked flags (castGlobalShadowsCachedInCook,
//   castLocalShadowsCachedInCook) and of their chunks by render mask (scene only, shadows only, both, neither); shadow_only lists the
//   meshes holding a chunk drawn in shadows only, with the parts Studio uploaded for each (lod mask, index);
// - parts: for each uploaded mesh, whether Studio's part count equals the mesh's chunk count (part index = chunk index);
// - sector_list: with "sector", every mesh placement of the matching sectors within the radius, with its flags;
// - areas: the environment areas within the radius, and the ones named by area_nodes, holding an SSAOAreaSettings, with its fields.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using NCWE.Core;
using NCWE.Formats;
using WolvenKit.RED4.Archive.Buffer;
using WolvenKit.RED4.Archive.CR2W;
using WolvenKit.RED4.Types;
using Vector3 = System.Numerics.Vector3;
using NCWE.Render;

namespace NCWE.Studio;

public static class NodeScan
{
	private static readonly Regex Candidate = new Regex("Area|Probe|GI|LightChannel|Interior|Env|Ambient|Fog|Occluder|Trigger|Shape", RegexOptions.Compiled);

	private const int MaxListed = 200;

	public static JsonObject Scan(float radius)
	{
		if (FogFeedState.LastDocument == null || !FogFeedState.LastDocument.TryGetTarget(out EditorDocument? document))
		{
			return new JsonObject { ["error"] = "no document seen yet (the fog feed runs with the 3D view)" };
		}
		Vector3 eye = FogFeedState.LastEye;
		var near = document.ResidentSectors.Values
			.SelectMany(sector => sector.Placements.Select(p => (Sector: sector.Resource.Path, Placement: p)))
			.Select(e => (e.Sector, e.Placement, Distance: Vector3.Distance(e.Placement.Transform.Position, eye)))
			.Where(e => e.Distance <= radius)
			.ToArray();
		var types = new JsonObject();
		near.GroupBy(e => e.Placement.Source.NodeType).OrderByDescending(g => g.Count()).ToList()
			.ForEach(g => types[g.Key] = g.Count());
		var listed = new JsonArray(near
			.Where(e => Candidate.IsMatch(e.Placement.Source.NodeType))
			.OrderBy(e => e.Distance)
			.Take(MaxListed)
			.Select(e => (JsonNode)new JsonObject
			{
				["type"] = e.Placement.Source.NodeType,
				["node"] = e.Placement.Source.NodeIndex,
				["sector"] = e.Sector,
				["distance"] = MathF.Round(e.Distance, 1),
				["position"] = new JsonArray(MathF.Round(e.Placement.Transform.Position.X, 1), MathF.Round(e.Placement.Transform.Position.Y, 1), MathF.Round(e.Placement.Transform.Position.Z, 1)),
				["scale"] = new JsonArray(MathF.Round(e.Placement.Transform.Scale.X, 2), MathF.Round(e.Placement.Transform.Scale.Y, 2), MathF.Round(e.Placement.Transform.Scale.Z, 2)),
			})
			.ToArray());
		return new JsonObject
		{
			["eye"] = new JsonArray(MathF.Round(eye.X, 1), MathF.Round(eye.Y, 1), MathF.Round(eye.Z, 1)),
			["radius"] = radius,
			["nodes"] = near.Length,
			["types"] = types,
			["candidates"] = listed,
		};
	}

	private const string Part = "scan";

	private static readonly object FieldsGate = new object();

	private static JsonObject _fields = new JsonObject { ["state"] = "none" };

	private static readonly string[] ModeNames = { "Default", "Always", "Never" };

	// {"result": true} answers the last read; any other object starts one (see the header).
	public static JsonObject Fields(JsonElement request)
	{
		try
		{
			if (request.TryGetProperty("result", out _))
			{
				lock (FieldsGate)
				{
					return (JsonObject)_fields.DeepClone();
				}
			}
			if (FogFeedState.LastDocument == null || !FogFeedState.LastDocument.TryGetTarget(out EditorDocument? document) || LightNodeState.Index is not { } index)
			{
				return new JsonObject { ["error"] = "no document or game index seen yet (the fog feed runs with the 3D view)" };
			}
			float radius = request.TryGetProperty("radius", out JsonElement r) && r.ValueKind == JsonValueKind.Number ? r.GetSingle() : 60f;
			string? sectorFilter = request.TryGetProperty("sector", out JsonElement s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
			var areaNodes = new List<(string Sector, int Node)>();
			if (request.TryGetProperty("area_nodes", out JsonElement an) && an.ValueKind == JsonValueKind.Array)
			{
				foreach (JsonElement e in an.EnumerateArray())
				{
					if (e.ValueKind == JsonValueKind.Array && e.GetArrayLength() == 2 && e[0].ValueKind == JsonValueKind.String && e[1].TryGetInt32(out int node))
					{
						areaNodes.Add((e[0].GetString()!, node));
					}
				}
			}
			Vector3 eye = FogFeedState.LastEye;
			// The placements are taken here; the archives are read on the read chain, one reader at a time.
			var near = document.ResidentSectors.Values
				.Select(sector => (Sector: sector, Placements: sector.Placements.Where(p => Vector3.Distance(p.Transform.Position, eye) <= radius).ToArray()))
				.Where(e => e.Placements.Length > 0)
				.ToArray();
			lock (FieldsGate)
			{
				_fields = new JsonObject { ["state"] = "running" };
			}
			FogFeed.QueueRead(() => ReadFields(index, near, sectorFilter, areaNodes, eye, radius), "scan fields not read");
			return new JsonObject { ["state"] = "started", ["sectors"] = near.Length, ["placements"] = near.Sum(e => e.Placements.Length) };
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "scan fields not started", ex);
			return new JsonObject { ["error"] = ex.Message };
		}
	}

	private static void ReadFields(object index, (SectorSnapshot Sector, SourcePlacement[] Placements)[] near, string? sectorFilter, List<(string Sector, int Node)> areaNodes, Vector3 eye, float radius)
	{
		long started = System.Diagnostics.Stopwatch.GetTimestamp();
		try
		{
			// Per node type: Default, Always, Never for the sun, the same for local lights, then placements whose node was not read.
			var nodeCounts = new SortedDictionary<string, int[]>(StringComparer.Ordinal);
			var meshUse = new Dictionary<ulong, (string Path, int Count)>();
			var sectorList = new JsonArray();
			var areas = new JsonArray();
			int sectorsRead = 0;
			foreach (var (sector, placements) in near)
			{
				worldStreamingSector? streaming = ReadSector(index, sector.Resource.Path);
				if (streaming == null)
				{
					continue;
				}
				sectorsRead++;
				var setups = streaming.NodeData?.Buffer?.Data as worldNodeDataBuffer;
				bool listed = sectorFilter != null && sector.Resource.Path.Contains(sectorFilter, StringComparison.OrdinalIgnoreCase);
				foreach (SourcePlacement p in placements)
				{
					if (p.Mesh is { Hash: not 0uL } mesh)
					{
						int at = p.Source.PlacementIndex;
						(int Sun, int Local)? flags = setups != null && at >= 0 && at < setups.Count ? NodeShadow(streaming, setups[at]) : null;
						if (!nodeCounts.TryGetValue(p.Source.NodeType, out int[]? counts))
						{
							nodeCounts[p.Source.NodeType] = counts = new int[7];
						}
						if (flags is { } f)
						{
							counts[f.Sun]++;
							counts[3 + f.Local]++;
						}
						else
						{
							counts[6]++;
						}
						meshUse[mesh.Hash] = (mesh.Path, meshUse.TryGetValue(mesh.Hash, out var used) ? used.Count + 1 : 1);
						if (listed)
						{
							Vector3 at3 = p.Transform.Position;
							sectorList.Add(new JsonObject
							{
								["sector"] = System.IO.Path.GetFileNameWithoutExtension(sector.Resource.Path),
								["node"] = p.Source.NodeIndex,
								["placement"] = at,
								["type"] = p.Source.NodeType,
								["mesh"] = mesh.Path,
								["sun"] = flags is { } g ? ModeNames[g.Sun] : "unread",
								["local"] = flags is { } h ? ModeNames[h.Local] : "unread",
								["position"] = new JsonArray(MathF.Round(at3.X, 2), MathF.Round(at3.Y, 2), MathF.Round(at3.Z, 2)),
							});
						}
					}
					else if (p.Source.NodeType == "worldTriggerAreaNode" && AreaSsao(streaming, p.Source.NodeIndex) is { } area)
					{
						area["sector"] = sector.Resource.Path;
						area["distance"] = MathF.Round(Vector3.Distance(p.Transform.Position, eye), 1);
						areas.Add(area);
					}
				}
			}
			foreach (var (name, node) in areaNodes)
			{
				string path = name.Contains('\\') ? name : $"base\\worlds\\03_night_city\\_compiled\\default\\{name}.streamingsector";
				JsonObject? area = ReadSector(index, path) is { } streaming ? AreaSsao(streaming, node) : null;
				areas.Add(area != null ? area : new JsonObject { ["node"] = node, ["error"] = "no SSAOAreaSettings on this node, or the sector was not read" });
				area?.Add("sector", path);
			}

			// The meshes: their cooked flags, their chunks by render mask, Studio's parts.
			int[] chunks = new int[4];
			int global = 0, noGlobal = 0, local = 0, noLocal = 0, shadowMeshes = 0, unread = 0, partsEqual = 0, partsDiffer = 0, notUploaded = 0, shadowOnlyDrawn = 0;
			var shadowOnly = new JsonArray();
			var differ = new JsonArray();
			foreach (var (hash, (path, count)) in meshUse)
			{
				MeshShadowFlags.MeshFlags? m = MeshShadowCapture.ReadMesh(index, hash);
				if (m == null)
				{
					unread++;
					continue;
				}
				_ = m.CastGlobal ? global++ : noGlobal++;
				_ = m.CastLocal ? local++ : noLocal++;
				shadowMeshes += m.IsShadowMesh ? 1 : 0;
				int onlyShadow = 0;
				for (int i = 0; i < m.RenderMasks.Length; i++)
				{
					bool scene = (m.RenderMasks[i] & 1) != 0, shadow = (m.RenderMasks[i] & 2) != 0;
					chunks[scene && shadow ? 2 : scene ? 0 : shadow ? 1 : 3]++;
					onlyShadow += !scene && shadow ? 1 : 0;
				}
				(uint LodMask, int Index)[]? parts = PartsOf(hash);
				if (parts == null)
				{
					notUploaded++;
				}
				else if (parts.Length == m.RenderMasks.Length)
				{
					partsEqual++;
					shadowOnlyDrawn += parts.Count(part => part.Index < m.RenderMasks.Length && (m.RenderMasks[part.Index] & 1) == 0);
				}
				else
				{
					partsDiffer++;
					if (differ.Count < 20)
					{
						differ.Add(new JsonObject { ["mesh"] = path, ["chunks"] = m.RenderMasks.Length, ["parts"] = parts.Length });
					}
				}
				if (onlyShadow > 0 && shadowOnly.Count < 30)
				{
					shadowOnly.Add(new JsonObject
					{
						["mesh"] = path,
						["placements"] = count,
						["cast_global"] = m.CastGlobal,
						["cast_local"] = m.CastLocal,
						["chunks"] = new JsonArray(m.RenderMasks.Select((mask, i) => (JsonNode?)$"{i}: lod {m.LodMasks[i]} {(Enums.EMeshChunkFlags)mask}").ToArray()),
						["studio_parts"] = parts == null ? null : new JsonArray(parts.Select(part => (JsonNode?)$"{part.Index}: lod {part.LodMask}").ToArray()),
						// S4: what Studio's scene pass does with each part (D3DRenderer.SceneDrawOf), for the chunks drawn in shadows only.
						["studio_scene"] = new JsonArray(Enumerable.Range(0, m.RenderMasks.Length).Where(i => (m.RenderMasks[i] & 1) == 0).Select(i => (JsonNode?)$"{i}: {SceneDrawOf(hash, i)}").ToArray()),
					});
				}
			}
			var nodes = new JsonObject();
			foreach (var (type, c) in nodeCounts)
			{
				nodes[type] = new JsonObject
				{
					["sun"] = new JsonObject { ["Default"] = c[0], ["Always"] = c[1], ["Never"] = c[2] },
					["local"] = new JsonObject { ["Default"] = c[3], ["Always"] = c[4], ["Never"] = c[5] },
					["unread"] = c[6],
				};
			}
			var result = new JsonObject
			{
				["state"] = "done",
				["eye"] = new JsonArray(MathF.Round(eye.X, 1), MathF.Round(eye.Y, 1), MathF.Round(eye.Z, 1)),
				["radius"] = radius,
				["sectors_read"] = sectorsRead,
				["ms"] = Math.Round(System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds),
				["nodes"] = nodes,
				["meshes"] = new JsonObject
				{
					["count"] = meshUse.Count,
					["unread"] = unread,
					["cast_global_in_cook"] = new JsonObject { ["true"] = global, ["false"] = noGlobal },
					["cast_local_in_cook"] = new JsonObject { ["true"] = local, ["false"] = noLocal },
					["is_shadow_mesh"] = shadowMeshes,
					["chunks"] = new JsonObject { ["scene_only"] = chunks[0], ["shadows_only"] = chunks[1], ["both"] = chunks[2], ["neither"] = chunks[3] },
					["shadow_only"] = shadowOnly,
				},
				["parts"] = new JsonObject
				{
					["equal_to_chunks"] = partsEqual,
					["differ"] = partsDiffer,
					["not_uploaded"] = notUploaded,
					["shadow_only_chunks_drawn"] = shadowOnlyDrawn,
					["differ_list"] = differ,
				},
				["sector_list"] = sectorList,
				["areas"] = areas,
			};
			lock (FieldsGate)
			{
				_fields = result;
			}
			StudioLog.Info(Part, $"scan fields: {sectorsRead} sector(s), {meshUse.Count} mesh(es), {areas.Count} area(s) in {result["ms"]} ms");
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "scan fields not read", ex);
			lock (FieldsGate)
			{
				_fields = new JsonObject { ["state"] = "failed", ["error"] = ex.Message };
			}
		}
	}

	// A placement's (castShadows, castLocalShadows): 0 Default, 1 Always, 2 Never; null when its node is not a mesh node.
	internal static (int Sun, int Local)? NodeShadow(worldStreamingSector sector, worldCompiledNodeInstanceSetupInfo setup)
	{
		int nodeIndex = setup.NodeIndex();
		return nodeIndex >= 0 && nodeIndex < sector.Nodes.Count && sector.Nodes[nodeIndex].Chunk is worldNode node ? NodeShadow(node, setup) : null;
	}

	// The instanced mesh's entry keeps castShadows and castLocalShadows as Unknown6 and Unknown7 (the order of worldMeshNode's
	// fields); a cooked mesh or bended mesh entry is read through Studio's own CookedNodes.TryUncook.
	internal static (int Sun, int Local)? NodeShadow(worldNode node, worldCompiledNodeInstanceSetupInfo setup)
	{
		switch (node)
		{
			case worldInstancedMeshNode instanced:
			{
				var entries = (instanced.Buffer?.Data as worldInstancedMeshNode_Buffer)?.Unknown1;
				int entry = setup.Entry();
				return entries != null && entry < entries.Count ? (Mode(entries[entry].Unknown6), Mode(entries[entry].Unknown7)) : null;
			}
			case worldCookedNode:
				return CookedNodes.TryUncook(node, setup) is { } plain && plain is not worldCookedNode ? NodeShadow(plain, setup) : null;
			case worldMeshNode mesh:
				return (Mode(mesh.CastShadows), Mode(mesh.CastLocalShadows));
			case worldBendedMeshNode bended:
				return (Mode(bended.CastShadows), Mode(bended.CastLocalShadows));
			default:
				return null;
		}
	}

	private static int Mode(CEnum<Enums.shadowsShadowCastingMode> value) => Math.Clamp((int)(Enums.shadowsShadowCastingMode)value, 0, 2);

	// How Studio's scene pass draws a part of a mesh (S4's check), read off the render thread like PartsOf.
	private static string SceneDrawOf(ulong mesh, int part)
	{
		try
		{
			return D3DRenderer.Current?.SceneDrawOf(mesh, part) ?? "no renderer";
		}
		catch (Exception ex)
		{
			StudioLog.Debug(Part, $"scene draw of mesh {mesh:x16} part {part} not read: {ex.Message}");
			return "not read";
		}
	}

	// Studio's uploaded parts of a mesh, read off the render thread: a diagnostic, so an upload racing it only costs this answer.
	private static (uint LodMask, int Index)[]? PartsOf(ulong mesh)
	{
		try
		{
			return D3DRenderer.Current?.PartsOf(mesh);
		}
		catch (Exception ex)
		{
			StudioLog.Debug(Part, $"parts of mesh {mesh:x16} not read: {ex.Message}");
			return null;
		}
	}

	internal static worldStreamingSector? ReadSector(object index, string path)
	{
		if (((GameArchiveIndex)index).ReadBytes(path) is not byte[] bytes)
		{
			StudioLog.Warn(Part, $"{path}: not in the archives");
			return null;
		}
		using var input = new System.IO.MemoryStream(bytes);
		using var reader = new WolvenKit.RED4.Archive.IO.CR2WReader(input);
		reader.ParsingError += SectorReading.Tolerate;
		if (reader.ReadFile(out CR2WFile? file) != WolvenKit.RED4.Archive.IO.EFileReadErrorCodes.NoError || file?.RootChunk is not worldStreamingSector streaming)
		{
			StudioLog.Warn(Part, $"{path}: not readable as a streaming sector");
			return null;
		}
		return streaming;
	}

	// An environment area's SSAOAreaSettings, every field: a curve as its [hour, value] keys, an empty curve as null (engine default).
	private static JsonObject? AreaSsao(worldStreamingSector sector, int nodeIndex)
	{
		if (nodeIndex < 0 || nodeIndex >= sector.Nodes.Count || sector.Nodes[nodeIndex].Chunk is not worldTriggerAreaNode area)
		{
			return null;
		}
		worldEnvAreaNotifier? env = area.Notifiers?.Select(h => h.Chunk).OfType<worldEnvAreaNotifier>().FirstOrDefault();
		object? settings = env?.Params?.AreaParameters?.Select(h => (object?)h.Chunk).FirstOrDefault(c => c?.GetType().Name == "SSAOAreaSettings");
		if (env == null || settings == null)
		{
			return null;
		}
		var fields = new JsonObject();
		// Reflection stays: every field of WolvenKit's area settings is listed by name, whatever its build holds.
		foreach (PropertyInfo prop in settings.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance).OrderBy(p => p.Name, StringComparer.Ordinal))
		{
			fields[prop.Name] = Describe(prop.GetValue(settings));
		}
		return new JsonObject
		{
			["node"] = nodeIndex,
			["debug_name"] = area.DebugName.GetResolvedText() ?? "",
			["priority"] = (uint)(byte)env.Priority,
			["horizontal_fade"] = (float)env.HorizontalFadeDistance,
			["vertical_fade"] = (float)env.VerticalFadeDistance,
			["settings"] = new JsonArray(env.Params?.AreaParameters?.Select(h => (JsonNode?)(h.Chunk?.GetType().Name ?? "")).ToArray() ?? Array.Empty<JsonNode?>()),
			["ssao"] = fields,
		};
	}

	private static JsonNode? Describe(object? value)
	{
		if (value is IEnumerable list and not string)
		{
			var keys = new JsonArray();
			foreach (object? point in list)
			{
				// Reflection stays: WolvenKit's curve points come in several generic types, each with Point and Value.
				Type? t = point?.GetType();
				object? at = t?.GetProperty("Point")?.GetValue(point);
				object? v = t?.GetProperty("Value")?.GetValue(point);
				keys.Add(new JsonArray(Describe(at), Describe(v)));
			}
			return keys.Count == 0 ? null : keys;
		}
		string? text = value?.ToString();
		return text == null ? null : double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double number) ? JsonValue.Create(number) : JsonValue.Create(text);
	}
}
