// SPDX-License-Identifier: GPL-3.0-only
using NCWE.Core;
using WolvenKit.RED4.Types;

namespace NCWE.Formats;

// A sector's placements (worldCompiledNodeInstanceSetupInfo, 144 bytes each). Cyberpunk 2.5
// (sector version 68) kept the 2.31 fields at their offsets under their real names:
//   2.31 (WolvenKit 9.0.1)        2.5
//   Id                            patchedNode         the placement's own id, unique in the world
//   QuestPrefabRefHash            globalNodeId        the global node reference (entities, quests)
//   UkHash1                       proxyMeshId         the distant proxy that stands for it
//   CookedPrefabData              externalInplaceResourceHash
//   Pivot                         secondaryRefPointPosition
//   Bounds.Min / Bounds.Max       streamingRefPoint / preboostStreamingRefPoint
//   MaxStreamingDistance          streamingDistance   the node's own range
//   UkFloat1                      secondaryRefPointDistance (99999999: always streamed)
// and packed the rest: node index (19 bits), node flags, streaming priority and time-of-day
// visibility in one word, then the instance index (the entry of a cooked node) and the data
// group (base game or Phantom Liberty).
public static class NodeSetups
{
    public const int SectorVersion = 68;

    public static int NodeIndex(this worldCompiledNodeInstanceSetupInfo setup) => checked((int)(ulong)setup.NodeIdx);
    public static int Entry(this worldCompiledNodeInstanceSetupInfo setup) => checked((int)(uint)setup.InstanceIndex);
    public static ulong PlacementId(this worldCompiledNodeInstanceSetupInfo setup) => (ulong)setup.PatchedNode;
    public static ulong GlobalRef(this worldCompiledNodeInstanceSetupInfo setup) => setup.GlobalNodeId?.Hash ?? 0;
    public static ulong ProxyRef(this worldCompiledNodeInstanceSetupInfo setup) => setup.ProxyMeshId?.Hash ?? 0;
    public static float Streaming(this worldCompiledNodeInstanceSetupInfo setup) => setup.StreamingDistance;
    public static System.Numerics.Vector3 Position(this worldCompiledNodeInstanceSetupInfo setup) =>
        new(setup.Transform.Position.X, setup.Transform.Position.Y, setup.Transform.Position.Z);

    public static PlacementTransform Placement(this worldCompiledNodeInstanceSetupInfo setup) => new(setup.Position(),
        new(setup.Transform.Orientation.I, setup.Transform.Orientation.J, setup.Transform.Orientation.K, setup.Transform.Orientation.R),
        new(setup.Scale.X, setup.Scale.Y, setup.Scale.Z));

    // Uncooked nodes (all the editor writes) have no entry: instance index 0xFFFFFFFF.
    public const uint NoEntry = uint.MaxValue;

    // The setup of a node the editor writes, as 2.5 ships its uncooked nodes: the reference points
    // at the placement, the range as given (the secondary one too, unlimited for what must always
    // stream), the flags and streaming priority of shipping nodes of the same kind.
    public static worldCompiledNodeInstanceSetupInfo Authored(worldNode node, PlacementTransform t, ulong placementId, ulong globalRef,
        float range, bool alwaysStreamed, bool unrotated = false)
    {
        var (flags, priority) = Streaming(node);
        var position = new Vector4 { X = t.Position.X, Y = t.Position.Y, Z = t.Position.Z, W = 0 };
        var point = new Vector3 { X = t.Position.X, Y = t.Position.Y, Z = t.Position.Z };
        return new worldCompiledNodeInstanceSetupInfo
        {
            Transform = new Transform { Position = position, Orientation = unrotated ? new Quaternion { R = 1 } : new Quaternion { I = t.Rotation.X, J = t.Rotation.Y, K = t.Rotation.Z, R = t.Rotation.W } },
            Scale = unrotated ? new Vector3 { X = 1, Y = 1, Z = 1 } : new Vector3 { X = t.Scale.X, Y = t.Scale.Y, Z = t.Scale.Z },
            SecondaryRefPointPosition = point, StreamingRefPoint = new Vector3 { X = point.X, Y = point.Y, Z = point.Z },
            PreboostStreamingRefPoint = new Vector3 { X = point.X, Y = point.Y, Z = point.Z },
            PatchedNode = (NodeRef)placementId, GlobalNodeId = new worldGlobalNodeID { Hash = globalRef }, ProxyMeshId = new worldGlobalNodeID(),
            StreamingDistance = range, SecondaryRefPointDistance = alwaysStreamed ? 99999999 : range,
            NodeFlags = flags, StreamingPriority = priority, TodvisMask = 0, InstanceIndex = NoEntry,
            DataGroup = Enums.worldStreamingDataGroup.Base
        };
    }

    // Measured on 2.5 (every 25th sector): the most common flags and priority of each kind.
    private static (Enums.ENodeFlags Flags, ulong Priority) Streaming(worldNode node)
    {
        const Enums.ENodeFlags Stream = Enums.ENodeFlags.FLAG_AllowForceStreamIn, Building = Enums.ENodeFlags.FLAG_Building,
            Cullable = Enums.ENodeFlags.FLAG_Culling_IsCullable, Boost = Enums.ENodeFlags.FLAG_AllowDistanceBoosting,
            Peripheral = Enums.ENodeFlags.FLAG_Culling_IsForceCulledNearPeripheral;
        return node switch
        {
            worldEntityNode => (Stream | Building | Cullable | Peripheral, 21),
            worldStaticLightNode => (Building, 1),
            worldCollisionNode => (Building, 1),
            worldStaticDecalNode => (Building | Cullable | Enums.ENodeFlags.FLAG_Culling_IsForceCulledAlways, 1),
            worldCableMeshNode => (Building | Cullable | Boost, 70),
            worldBendedMeshNode => (Enums.ENodeFlags.FLAG_Road | Cullable | Boost, 70),
            worldStaticOccluderMeshNode => (Stream | Building | Boost, 1),
            worldMeshNode => (Building | Cullable | Boost, 1),
            worldFoliageNode => (Stream | Cullable, 1),
            worldAISpotNode => (Stream | Building | Cullable | Peripheral | Enums.ENodeFlags.FLAG_FallbackDrop, 1),
            worldCompiledCommunityAreaNode => (Stream, 1),
            worldNavigationNode => (Stream | Enums.ENodeFlags.FLAG_2DCheck | Cullable | Enums.ENodeFlags.FLAG_Culling_IsForceCulledAlways, 1),
            worldTriggerAreaNode or worldAmbientAreaNode => (Stream | Building, 255),
            _ => (Stream | Building, 1)
        };
    }
}
