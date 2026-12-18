// SPDX-License-Identifier: GPL-3.0-only
// The game's volumes edited in place.
// NodeFamilies.WholeNode lists the fog, light channel, GI and performance volumes, and SectorReader.Marker hands each marker
// here: Marker below gives each of them, and each trigger area that carries a
// worldEnvAreaNotifier, a debug marker named by its node type. SectorReader then gives the placement NodeTransform
// support: Studio's icon picks it, its gizmo moves, turns and scales it, Delete removes it, undo and collaboration
// carry the PlacementEdit, and the export writes the in-place ArchiveXL nodeMutation (position, orientation, scale)
// or nodeDeletion (NCWE.Export ArchiveXlConfiguration.Build). No copy is made: the node keeps its index and NodeRef.
// The preview follows the edit: the fog boxes (FogFeed), the light channel volumes (InteriorFeed, LightChannels), the
// GI spaces (interior detection) and the volumes layer (GameVolumes) take the edited transform, and skip a deleted
// node (Effective).
// A node's fields (fog density, channels, a GI space's interior flag) are not edited here: ArchiveXL mutates only a
// node's transform and resource, so a field change needs the copy route.
// Switch: NCWE_VOLUME_EDIT=0 before Studio starts keeps them display-only, as in 1.0.0.
using System;
using System.Collections.Immutable;
using System.Linq;
using System.Numerics;
using NCWE.Core;
using WolvenKit.RED4.Types;
using Vector4 = System.Numerics.Vector4;

namespace NCWE.Formats;

public static class GameVolumeEdit
{
	// The colours by type: line, and the fill's alpha in W of the same colour.
	public static Vector4 ColourOf(VolumeType type, bool interior) => type switch
	{
		VolumeType.Fog => new Vector4(0.30f, 0.85f, 1.00f, 1f),
		VolumeType.Channel => new Vector4(1.00f, 0.70f, 0.20f, 1f),
		VolumeType.Gi => interior ? new Vector4(0.35f, 0.90f, 0.45f, 1f) : new Vector4(0.62f, 0.64f, 0.70f, 1f),
		VolumeType.Probe => new Vector4(0.45f, 0.52f, 1.00f, 1f),
		VolumeType.Performance => new Vector4(1.00f, 0.38f, 0.32f, 1f),
		_ => new Vector4(0.80f, 0.50f, 1.00f, 1f),
	};

	private const string Part = "volumes";

	public static readonly bool Enabled = Environment.GetEnvironmentVariable("NCWE_VOLUME_EDIT") != "0";

	private static int _logged;

	// Hook: every return of NCWE.Formats.SectorReader.Marker(node). Never throws: on a failure Studio's answer stands.
	public static DebugMarker? Marker(DebugMarker? marker, worldNode node)
	{
		if (marker != null || !Enabled || node == null)
		{
			return marker;
		}
		try
		{
			(VolumeType type, bool interior)? volume = node switch
			{
				worldStaticFogVolumeNode => (VolumeType.Fog, false),
				worldLightChannelVolumeNode or worldLightChannelShapeNode => (VolumeType.Channel, false),
				worldGISpaceNode g => (VolumeType.Gi, (bool)g.Interior),
				worldGIShapeNode g => (VolumeType.Gi, (bool)g.Interior),
				worldPerformanceAreaNode => (VolumeType.Performance, false),
				worldTriggerAreaNode t when t.GetType() == typeof(worldTriggerAreaNode) && (t.Notifiers?.Any(h => h.Chunk is worldEnvAreaNotifier) ?? false) => (VolumeType.Env, false),
				_ => null,
			};
			if (volume is not { } v)
			{
				return null;
			}
			if (System.Threading.Interlocked.Exchange(ref _logged, 1) == 0)
			{
				StudioLog.Info(Part, "game volumes get a marker: fog, light channel and GI volumes and environment areas are editable whole nodes");
			}
			return new DebugMarker(node.GetType().Name, GameVolumeEdit.ColourOf(v.type, v.interior), 0f);
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, $"{node.GetType().Name}: no marker, the node stays display-only", ex);
			return null;
		}
	}

	// The transform the project gives a game placement: its edit's, its own when unedited, null when deleted.
	internal static PlacementTransform? Effective(ImmutableDictionary<string, PlacementEdit>? edits, string id, PlacementTransform transform)
	{
		if (edits == null || !edits.TryGetValue(id, out PlacementEdit? edit))
		{
			return transform;
		}
		return edit.Deleted ? null : edit.Transform ?? transform;
	}
}

public enum VolumeType { Fog, Channel, Gi, Probe, Env, Performance }
