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
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using NCWE.Core;
using Vector3 = System.Numerics.Vector3;

namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	// What the scene pass (D3DRenderer.cs, the material draw list) does with a part: hidden (its material's kind), transparent (the
	// transparent pass), material (drawn with it), flat (no material ready: drawn untextured, as Studio does), or not uploaded.
	internal string SceneDrawOf(ulong mesh, int part)
	{
		if (!_worldLods.ContainsKey(mesh))
		{
			return "not uploaded";
		}
		SurfaceEntry? entry = ReadySurface(mesh);
		GpuMaterial?[]? materials = entry?.Surface != null ? MaterialsFor(entry, null) : null;
		GpuMaterial? material = materials != null && part < materials.Length ? materials[part] : null;
		if (material == null)
		{
			return entry == null ? "flat (surface not read)" : "flat (no material)";
		}
		return material.Source.Kind == SurfaceKind.Hidden ? "hidden" : material.Source.Transparent ? "transparent" : $"material ({material.Source.Kind})";
	}

	// The parts Studio uploaded for a mesh, with each part's lod mask and index (NodeScan's probe of part index against chunk index).
	internal (uint LodMask, int Index)[]? PartsOf(ulong mesh)
	{
		if (!_worldLods.TryGetValue(mesh, out uint[]? lods))
		{
			return null;
		}
		return lods.SelectMany(lod => _lodParts.TryGetValue((mesh, lod), out GpuPart[]? parts) ? parts.Select(p => (p.LodMask, p.Index)) : Enumerable.Empty<(uint, int)>())
			.OrderBy(p => p.Item2).ToArray();
	}
}
