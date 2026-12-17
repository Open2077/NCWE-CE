// SPDX-License-Identifier: GPL-3.0-only
using WolvenKit.RED4.Types;
using Matrix4x4 = System.Numerics.Matrix4x4;

namespace NCWE.Formats;

// Cyberpunk 2.5 cooks the world: the static meshes, decals, bended meshes, cables, generic proxies
// and collision of a sector are each packed into one worldCooked* node (and the instanced meshes
// into one worldInstancedMeshNode), whose binary entries hold what the 2.31 nodes held. Every
// placement keeps its own setup and picks its entry by its instance index; several placements of
// one mesh share an entry. Field meanings follow the 2.31 nodes, in their order (measured on 2.5:
// lod scales 0xFFFFFFFF, wind on, rain map off, as worldMeshNode's defaults).
public static class CookedNodes
{
    public static T? Entry<T>(IList<T>? entries, worldCompiledNodeInstanceSetupInfo setup) where T : class
    {
        int at = setup.Entry();
        return entries is not null && at < entries.Count ? entries[at] : null;
    }

    // An instanced placement's world transforms: its entry's run of the node's buffer.
    public static (worldInstancedMeshNode_Class1 Entry, IReadOnlyList<RenderProxyTransform> Transforms)? Instances(worldInstancedMeshNode node, worldCompiledNodeInstanceSetupInfo setup)
    {
        int at = setup.Entry();
        if (node.Buffer.Data is not worldInstancedMeshNode_Buffer data || at >= data.Unknown1.Count || at >= data.Unknown2.Count
            || node.CookedWorldTransformsBuffer?.Data is not WolvenKit.RED4.Archive.Buffer.WorldTransformsBuffer buffer) return null;
        int start = (ushort)data.Unknown2[at].Unknown1, count = (ushort)data.Unknown2[at].Unknown2;
        return start + count > buffer.Transforms.Count ? null : (data.Unknown1[at], buffer.Transforms.Skip(start).Take(count).ToArray());
    }

    public static string Appearance(CName name) => name.ToString() is { Length: > 0 } text && text != "None" ? text : "default";

    public static Matrix4x4 Frame(CMatrix m) => new(m.X.X, m.X.Y, m.X.Z, m.X.W, m.Y.X, m.Y.Y, m.Y.Z, m.Y.W,
        m.Z.X, m.Z.Y, m.Z.Z, m.Z.W, m.W.X, m.W.Y, m.W.Z, m.W.W);

    // One placement of a cooked node as the standalone node 2.31 shipped for it: a copy of a game
    // object keeps its properties, and an authored sector never carries a whole cooked node.
    public static worldNode Uncook(worldNode node, worldCompiledNodeInstanceSetupInfo setup) =>
        TryUncook(node, setup) ?? throw new NotSupportedException($"{node.GetType().Name} cannot be copied yet.");

    public static worldNode? TryUncook(worldNode node, worldCompiledNodeInstanceSetupInfo setup) => node switch
    {
        worldCookedStaticMeshNode n when Entry(n.Buffer.Data is worldCookedStaticMeshNode_Buffer b ? b.Unknown1 : null, setup) is { } e
            => Mesh(new worldStaticMeshNode(), n, e),
        worldCookedGenericProxyMeshNode n when Entry(n.Buffer.Data is worldCookedGenericProxyMeshNode_Buffer b ? b.Unknown1 : null, setup) is { } e
            => Mesh(new worldStaticMeshNode(), n, e),
        worldCookedStaticDecalNode n when n.Buffer.Data is worldCookedStaticDecalNode_Buffer b && Entry(b.Unknown1, setup) is { } e => Decal(n, e, b),
        worldCookedBendedMeshNode n when n.Buffer.Data is worldCookedBendedMeshNode_Buffer b && Entry(b.Unknown1, setup) is { } e => Bended(n, e, b, setup),
        worldCookedCollisionNode n => Collision(n, setup),
        worldCookedNode or worldInstancedMeshNode => null,
        _ => node
    };

    // Collision entries are the worldCollisionNode counts of 2.31 in the order of their data
    // (actors, shape infos, positions, rotations, scales, materials, presets, shape indices,
    // material indices), then the sector hash of the geometry cache group, the offset of the
    // placement's run of the node's compiled data (the 2.31 compiled data, 16-byte aligned), its
    // extents and lod. The run is read as the node it was.
    public static worldCollisionNode? Collision(worldCookedCollisionNode node, worldCompiledNodeInstanceSetupInfo setup)
    {
        if (node.Buffer.Data is not worldCookedCollisionNode_Buffer data || Entry(data.Unknown1, setup) is not { } e) return null;
        var bytes = node.CompiledData?.Buffer.GetBytes() ?? [];
        long start = (uint)e.Unknown3, end = bytes.Length;
        foreach (var other in data.Unknown1) if ((uint)other.Unknown3 > start && (uint)other.Unknown3 < end) end = (uint)other.Unknown3;
        if (start >= end) return null;
        var plain = new worldCollisionNode
        {
            DebugName = node.DebugName, IsVisibleInGame = node.IsVisibleInGame,
            NumActors = e.Unknown4, NumShapeInfos = e.Unknown5, NumShapePositions = e.Unknown6, NumShapeRotations = e.Unknown7, NumScales = e.Unknown8,
            NumMaterials = e.Unknown9, NumPresets = e.Unknown10, NumShapeIndices = e.Unknown11, NumMaterialIndices = e.Unknown12,
            SectorHash = e.Unknown2, Lod = e.Unknown13,
            Extents = new Vector4 { X = e.Unknown1[0], Y = e.Unknown1[1], Z = e.Unknown1[2], W = e.Unknown1[3] }
        };
        var slice = bytes.AsSpan((int)start, (int)(end - start)).ToArray();
        var buffer = RedBuffer.CreateBuffer(0, slice); buffer.Parent = plain;
        using (var reader = new WolvenKit.RED4.Archive.IO.CollisionReader(new MemoryStream(slice)))
            if (reader.ReadBuffer(buffer) != WolvenKit.RED4.Archive.IO.EFileReadErrorCodes.NoError) return null;
        plain.CompiledData = new DataBuffer { Buffer = buffer };
        return plain;
    }

    private static worldStaticMeshNode Mesh(worldStaticMeshNode target, worldNode source, worldCookedMeshNode_Class1 e)
    {
        target.DebugName = source.DebugName; target.IsVisibleInGame = source.IsVisibleInGame; target.IsHostOnly = source.IsHostOnly;
        target.Mesh = e.Unknown1; target.MeshAppearance = Appearance(e.Unknown2);
        target.ForceAutoHideDistance = e.Unknown3; target.LodLevelScales = e.Unknown4;
        target.OccluderType = e.Unknown5; target.OccluderAutohideDistanceScale = e.Unknown6; target.RenderSceneLayerMask = e.Unknown7;
        target.CastShadows = e.Unknown8; target.CastLocalShadows = e.Unknown9;
        target.CastRayTracedGlobalShadows = e.Unknown10; target.CastRayTracedLocalShadows = e.Unknown11;
        target.WindImpulseEnabled = e.Unknown12; target.RemoveFromRainMap = e.Unknown13;
        return target;
    }

    // Entry floats: auto-hide distance, forced auto-hide distance, alpha, normal threshold,
    // roughness scale (alpha in 0-1, threshold in degrees, scale around 1 on 2.5 data); the color
    // is the node's list entry the decal names.
    public static worldStaticDecalNode Decal(worldNode source, worldCookedStaticDecalNode_Class1 e, worldCookedStaticDecalNode_Buffer data)
    {
        var flags = (Enums.CookedStaticDecalNodeEntryData_EMiscFlags)e.Unknown12;
        int color = (ushort)e.Unknown8;
        return new worldStaticDecalNode
        {
            DebugName = source.DebugName, IsVisibleInGame = source.IsVisibleInGame, Material = e.Unknown1,
            AutoHideDistance = e.Unknown2, ForcedAutoHideDistance = e.Unknown3, Alpha = e.Unknown4, NormalThreshold = e.Unknown5, RoughnessScale = e.Unknown6,
            OrderNo = (byte)(ushort)e.Unknown7, SurfaceType = e.Unknown9, DecalRenderMode = e.Unknown10, NormalsBlendingMode = e.Unknown11,
            DiffuseColorScale = color < data.Unknown2.Count ? data.Unknown2[color] : new HDRColor { Red = 1, Green = 1, Blue = 1, Alpha = 1 },
            IsStretchingEnabled = flags.HasFlag(Enums.CookedStaticDecalNodeEntryData_EMiscFlags.IsStretchingEnabled),
            VerticalFlip = flags.HasFlag(Enums.CookedStaticDecalNodeEntryData_EMiscFlags.VerticalFlip),
            HorizontalFlip = flags.HasFlag(Enums.CookedStaticDecalNodeEntryData_EMiscFlags.HorizontalFlip),
            EnableNormalTreshold = flags.HasFlag(Enums.CookedStaticDecalNodeEntryData_EMiscFlags.EnableNormalTreshold),
            ShouldCollectWithRayTracing = flags.HasFlag(Enums.CookedStaticDecalNodeEntryData_EMiscFlags.ShouldCollectWithRayTracing)
        };
    }

    // Bended entries: mesh, appearance, the run of deformation frames (first, count), shadows,
    // isBendedRoad (true on roads, false on cables), rain map; the node keeps a deformed box per entry.
    private static worldBendedMeshNode Bended(worldCookedBendedMeshNode source, worldCookedBendedMeshNode_Class1 e, worldCookedBendedMeshNode_Buffer data, worldCompiledNodeInstanceSetupInfo setup)
    {
        worldBendedMeshNode target = source is worldCookedCableMeshNode ? new worldCableMeshNode() : new worldBendedMeshNode();
        target.DebugName = source.DebugName; target.IsVisibleInGame = source.IsVisibleInGame;
        target.Mesh = e.Unknown1; target.MeshAppearance = Appearance(e.Unknown2);
        foreach (var frame in data.Unknown2.Skip((int)(uint)e.Unknown3).Take((int)(uint)e.Unknown4)) target.DeformationData.Add(frame);
        if (setup.Entry() < data.Unknown3.Count) target.DeformedBox = data.Unknown3[setup.Entry()];
        target.CastShadows = e.Unknown6; target.CastLocalShadows = e.Unknown7; target.IsBendedRoad = e.Unknown8; target.RemoveFromRainMap = e.Unknown9;
        if (target is worldCableMeshNode cable && e is worldCookedCableMeshNode_Class1 c)
        { cable.DestructionHashes[0] = (ulong)c.Unknown10[0]; cable.DestructionHashes[1] = (ulong)c.Unknown10[1]; }
        return target;
    }
}
