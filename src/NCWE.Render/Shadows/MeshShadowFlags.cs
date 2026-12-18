// SPDX-License-Identifier: GPL-3.0-only
// Each mesh's shadow flags, read.
// The game decides per node whether a mesh casts into
// the sun's map (castShadows) and the lamps' maps (castLocalShadows): Default, Always or Never. Default defers to the mesh file's
// cooked flags (castGlobalShadowsCachedInCook, castLocalShadowsCachedInCook) [inferred from the names]. Each chunk of the mesh
// draws in the scene, in the shadow maps or both (rendChunk.renderMask: MCF_RenderInScene 1, MCF_RenderInShadows 2).
// Studio keeps none of it: its preview makes every mesh cast. Read here, with no carrier and no render change:
// - Node flags: SectorReader.Convert calls MeshShadowCapture.Capture first, with the decoded sector.
//   Each placement's pair is read from its node, or from its entry for a cooked node (worldCookedMeshInnerNode: castShadows,
//   castLocalShadows; an instanced mesh entry keeps them as Unknown6 and Unknown7). Only the pairs that are not Default are
//   kept, by (sector, placement index), the placement index being the one in Studio's placement id
//   ("s:<sector hash>:<node>:<placement>:<instance>"). A sector Studio reads back from its snapshot cache skips Convert: what was
//   captured is kept on disk.
// - Mesh flags: by mesh hash, off the UI thread on this file's own read chain at below-normal priority, through the archive
//   index's own CR2W read. Asked for by the shadow maps for their casters (SunShadow.cs, ShadowMaps.cs) and
//   by a request for the meshes it lists: only meshes within shadow reach are read. Nothing runs on a timer.
// - Disk: Cache\MeshShadows-v2.json in the state folder, tagged with the game build (FogDiskCache.GameTag): another build
//   starts empty. Written once after a burst of reads. Studio converts most sectors in its cache worker, a second process
//   (NCWE.Studio.exe --cache-worker): the worker captures and writes, Studio takes the file again when it meets a sector it
//   lacks and the file changed (at most every 2 s), and each merges the other's entries before writing. Deleting the file is
//   safe: what is missing reads as "not read", and a placement not read keeps Studio's behaviour, it casts.
// S2: the sun's map leaves out the placements that do not cast into it (castShadows Never, or Default on a mesh not cooked to
// cast), the light cubes the ones that do not cast into theirs (castLocalShadows), and both leave out a part whose chunk lacks
// MCF_RenderInShadows. A placement or a mesh not read yet casts. Decisions are kept per placement until the flags change
// (Version), which also redraws the maps (ShadowStamp). The sky maps are unchanged. Key: effects.mesh_shadow_flags (default on).
// S3: effects.shadow_mesh_quality picks the level of detail the maps draw (ShadowMaps.cs ShadowMeshQuality).
// Request: view_settings {"check_mesh_shadows": {"list": <metres>}} lists the mesh placements around the camera with their
// node flags, mesh flags, chunk masks and the decisions (sun, local); {"count": <metres>} counts them by node type. The reply's
// effects.mesh_shadows gives what was read.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NCWE.Core;
using Vector3 = System.Numerics.Vector3;

namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	// view_settings effects.mesh_shadow_flags (default on): the shadow maps honour the game's flags. Off: every mesh casts, as in 1.0.0.
	private static bool _meshShadowFlagsOn = true;

	public static bool MeshShadowFlagsOn
	{
		get => _meshShadowFlagsOn;
		set
		{
			if (value != _meshShadowFlagsOn)
			{
				_meshShadowFlagsOn = value;
				Touch();
			}
		}
	}

	// Casters left out of the last sun map and the last light cube, chunks left out since start.
	public static int SunCastersSkipped { get; private set; }

	public static int CubeCastersSkipped { get; private set; }

	public static long ShadowChunksSkipped { get; private set; }

	// The world's stamp for the shadow maps: the switch, a change of the flags read (MeshShadowFlags.Version) and the shadow mesh
	// quality (ShadowMaps.cs) redraw them as a world change does.
	private int ShadowStamp => unchecked(WorldStamp + (MeshShadowFlagsOn ? 1 + MeshShadowFlags.Version * 7919 : 0) + ShadowMeshQuality * 104729);

	// Decisions by placement, kept until the flags or the world change (render thread only). Keyed by reference: a string key
	// hashed each 30-character id at every lookup, 1.2 ms of CPU per sun map of 12 600 casters.
	private readonly Dictionary<RenderPlacement, (bool Sun, bool Local)> _casts = new(ReferenceEqualityComparer.Instance);

	private int _castsVersion = -1;

	private int _castersSkipped;

	private void BeginCasterCount() => _castersSkipped = 0;

	private int EndCasterCount() => _castersSkipped;

	private (bool Sun, bool Local) CastsOf(RenderPlacement p)
	{
		int version = ShadowStamp;
		if (version != _castsVersion)
		{
			_casts.Clear();
			_castsVersion = version;
		}
		if (!_casts.TryGetValue(p, out var casts))
		{
			casts = MeshShadowFlags.Casts(p.Id, p.MeshHash);
			_casts[p] = casts;
		}
		return casts;
	}

	private bool CastsSun(RenderPlacement p)
	{
		if (!MeshShadowFlagsOn || CastsOf(p).Sun)
		{
			return true;
		}
		_castersSkipped++;
		return false;
	}

	private bool CastsLocal(RenderPlacement p)
	{
		if (!MeshShadowFlagsOn || CastsOf(p).Local)
		{
			return true;
		}
		_castersSkipped++;
		return false;
	}

	// The chunks' render masks of a mesh, when read and when Studio's parts index its chunks (each part's lod mask equals its
	// chunk's); else null, and every part casts.
	private static ushort[]? ShadowChunkMasks(ulong mesh, GpuPart[] parts)
	{
		if (!MeshShadowFlagsOn || MeshShadowFlags.MeshFlagsOf(mesh) is not { } flags)
		{
			return null;
		}
		foreach (GpuPart part in parts)
		{
			if (part.Index < 0 || part.Index >= flags.RenderMasks.Length || flags.LodMasks[part.Index] != part.LodMask)
			{
				return null;
			}
		}
		return flags.RenderMasks;
	}
}
