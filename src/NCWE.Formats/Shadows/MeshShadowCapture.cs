// SPDX-License-Identifier: GPL-3.0-only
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
using WolvenKit.RED4.Archive.CR2W;
using WolvenKit.RED4.Archive.Buffer;
using WolvenKit.RED4.Types;
using Vector3 = System.Numerics.Vector3;

namespace NCWE.Formats;

// The capture half of MeshShadowFlags: each placement's shadow flags at the head of SectorReader.Convert, and a
// mesh's flags read by hash.
public static class MeshShadowCapture
{
	// Called at the head of SectorReader.Convert, on Studio's sector reading thread. Never throws.
	public static void Capture(worldStreamingSector sector, ResourceIdentity source)
	{
		long started = System.Diagnostics.Stopwatch.GetTimestamp();
		try
		{
			if (sector?.NodeData?.Buffer?.Data is not worldNodeDataBuffer setups || source == null)
			{
				return;
			}
			var found = new byte[setups.Count];
			Array.Fill(found, MeshShadowFlags.NoMesh);
			for (int i = 0; i < setups.Count; i++)
			{
				ulong nodeIndex = (ulong)setups[i].NodeIdx;
				int node = nodeIndex < (ulong)sector.Nodes.Count ? (int)nodeIndex : -1;
				if (node < 0 || node >= sector.Nodes.Count || sector.Nodes[node].Chunk is not worldNode n || NodePair(n, setups[i]) is not { } pair)
				{
					continue;
				}
				found[i] = (byte)(pair.Sun | pair.Local << 2);
			}
			MeshShadowFlags.EnsureLoaded();
			if (!MeshShadowFlags.Sectors.ContainsKey(source.Hash))
			{
				Interlocked.Add(ref MeshShadowFlags._placementsKept, found.Length);
			}
			MeshShadowFlags.Sectors[source.Hash] = found;
			MeshShadowFlags.SectorsCaptured++;
			Interlocked.Increment(ref MeshShadowFlags._version);
			MeshShadowFlags.MarkDirty();
		}
		catch (Exception ex)
		{
			StudioLog.Error(MeshShadowFlags.Part, $"{source?.Path}: shadow flags not read, its meshes keep casting", ex);
		}
		finally
		{
			MeshShadowFlags.CaptureTicks += System.Diagnostics.Stopwatch.GetTimestamp() - started;
		}
	}

	// A node's (castShadows, castLocalShadows): 0 Default, 1 Always, 2 Never; null for a node that draws no mesh.
	private static (int Sun, int Local)? NodePair(worldNode node, worldCompiledNodeInstanceSetupInfo setup)
	{
		// Read unchecked: a node without an entry carries 0xFFFFFFFF, which NodeSetups.Entry() refuses with an overflow.
		int entry = (int)Math.Min((uint)setup.InstanceIndex, int.MaxValue);
		switch (node)
		{
			case worldInstancedMeshNode instanced:
				return (instanced.Buffer?.Data as worldInstancedMeshNode_Buffer)?.Unknown1 is { } instances && entry < instances.Count
					? (Mode(instances[entry].Unknown6), Mode(instances[entry].Unknown7)) : null;
			case worldCookedStaticMeshNode cooked:
				return (cooked.Buffer?.Data as worldCookedStaticMeshNode_Buffer)?.Unknown1 is { } meshes && entry < meshes.Count
					? (Mode(meshes[entry].Unknown8), Mode(meshes[entry].Unknown9)) : null;
			case worldCookedGenericProxyMeshNode proxy:
				return (proxy.Buffer?.Data as worldCookedGenericProxyMeshNode_Buffer)?.Unknown1 is { } proxies && entry < proxies.Count
					&& (object)proxies[entry] is worldCookedMeshNode_Class1 p ? (Mode(p.Unknown8), Mode(p.Unknown9)) : null;
			case worldCookedBendedMeshNode bended:
				return (bended.Buffer?.Data as worldCookedBendedMeshNode_Buffer)?.Unknown1 is { } bends && entry < bends.Count
					? (Mode(bends[entry].Unknown6), Mode(bends[entry].Unknown7)) : null;
			case worldMeshNode mesh:
				return (Mode(mesh.CastShadows), Mode(mesh.CastLocalShadows));
			case worldBendedMeshNode plain:
				return (Mode(plain.CastShadows), Mode(plain.CastLocalShadows));
			default:
				return null;
		}
	}

	private static int Mode(CEnum<Enums.shadowsShadowCastingMode> value) => Math.Clamp((int)(Enums.shadowsShadowCastingMode)value, 0, 2);

	// Read by hash through GameArchiveIndex.WithResource. index is the GameArchiveIndex the hook hands over as object.
	public static MeshShadowFlags.MeshFlags? ReadMesh(object index, ulong hash)
	{
		Func<CR2WFile, MeshShadowFlags.MeshFlags?> read = file =>
		{
			if (file.RootChunk is not CMesh mesh)
			{
				return null;
			}
			var infos = (mesh.RenderResourceBlob?.Chunk as rendRenderMeshBlob)?.Header?.RenderChunkInfos;
			byte[] lods = infos?.Select(c => (byte)c.LodMask).ToArray() ?? Array.Empty<byte>();
			ushort[] masks = infos?.Select(c => (ushort)(Enums.EMeshChunkFlags)c.RenderMask).ToArray() ?? Array.Empty<ushort>();
			return new MeshShadowFlags.MeshFlags((bool)mesh.CastGlobalShadowsCachedInCook, (bool)mesh.CastLocalShadowsCachedInCook, (bool)mesh.IsShadowMesh, lods, masks);
		};
		return ((GameArchiveIndex)index).WithResource(hash, read);
	}
}
