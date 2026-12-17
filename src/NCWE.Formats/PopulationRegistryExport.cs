// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using System.Text;
using NCWE.Core;
using NCWE.Formats.CustomMeshes;
using WolvenKit.RED4.Archive.IO;
using WolvenKit.RED4.Types;

namespace NCWE.Formats;

public sealed record PopulationExport(ImmutableArray<PreparedNode> Nodes, ImmutableArray<CookedFile> Files, IReadOnlyDictionary<string, uint> CrowdIndices);

public static class PopulationRegistryExport
{
    public static PopulationExport Build(GameArchiveIndex index, ProjectData project,
        IReadOnlyDictionary<ulong, SectorSnapshot> sources, IReadOnlyDictionary<string, worldNode> templates)
    {
        bool needsRegistry = project.Changes.CrowdProfiles.Count > 0 || project.Changes.Elements.Values.Any(e => e.NativePopulationId != 0)
            || project.Changes.Modified.Values.Any(e => e.Source.NodeType is "worldAISpotNode" or "worldCompiledCommunityAreaNode" or "worldCompiledCommunityAreaNode_Streamable");
        if (!needsRegistry) return new(PopulationNodes.Build(project, templates), [], new Dictionary<string, uint>());
        using var file = CrowdProfiles.ReadSector(index.ReadBytes(CrowdProfiles.RegistryPath) ?? throw new FileNotFoundException(CrowdProfiles.RegistryPath));
        var sector = (worldStreamingSector)file.RootChunk;
        var nodes = Apply(sector, project, sources, templates);
        var indices = CrowdProfiles.Apply(sector, project.Changes.CrowdProfiles.Values);
        using var stream = new MemoryStream();
        using (var writer = new CR2WWriter(stream, Encoding.UTF8, true)) writer.WriteFile(file);
        var bytes = stream.ToArray();
        using var check = CrowdProfiles.ReadSector(bytes);
        var actual = (worldStreamingSector)check.RootChunk;
        var before = Registry(sector); var after = Registry(actual);
        if (actual.Nodes.Count != sector.Nodes.Count || before.CommunitiesData.Count != after.CommunitiesData.Count
            || before.WorkspotsPersistentData.Count != after.WorkspotsPersistentData.Count
            || CrowdProfiles.Registry(actual).CreationData.Count != CrowdProfiles.Registry(sector).CreationData.Count)
            throw new InvalidDataException("The population registry changed during native export.");
        foreach (uint target in indices.Values)
            if (CrowdProfiles.Fingerprint(CrowdProfiles.Registry(actual).CreationData[(int)target]) != CrowdProfiles.Fingerprint(CrowdProfiles.Registry(sector).CreationData[(int)target]))
                throw new InvalidDataException("A crowd profile changed during native export.");
        return new(nodes, [new(CrowdProfiles.RegistryPath, bytes)], indices);
    }

    public static worldCommunityRegistryNode Registry(worldStreamingSector sector) => sector.Nodes.Select(n => n.Chunk)
        .OfType<worldCommunityRegistryNode>().Single(n => n.CommunitiesData.Count > 0 || n.WorkspotsPersistentData.Count > 0);

    // Replacements keep their game's identity, so quests and existing communities still find
    // them. Their data belongs in the original registry, not a second registry with duplicate IDs.
    public static ImmutableArray<PreparedNode> Apply(worldStreamingSector sector, ProjectData project,
        IReadOnlyDictionary<ulong, SectorSnapshot> sources, IReadOnlyDictionary<string, worldNode> templates)
    {
        var registry = Registry(sector);
        var communities = registry.CommunitiesData.GroupBy(c => (ulong)c.CommunityId.EntityId.Hash).ToDictionary(g => g.Key, g => g.ToArray());
        var spots = registry.WorkspotsPersistentData.GroupBy(s => (ulong)s.GlobalNodeId.Hash).ToDictionary(g => g.Key, g => g.ToArray());
        var communityTemplates = new Dictionary<string, worldCommunityRegistryItem>(StringComparer.Ordinal);
        var replacements = new HashSet<ulong>();
        foreach (var e in project.Changes.Elements.Values.Where(e => e.NativePopulationId != 0))
        {
            var source = Source(e.Template!, sources);
            if (source.PopulationId != e.NativePopulationId) throw new InvalidDataException("The population identity no longer matches its source: " + e.Name);
            if (e.ReplacesNativePopulation && !replacements.Add(e.NativePopulationId)) throw new InvalidDataException("Two population elements replace the same native identity.");
            if (e.Properties.Community is not null)
            {
                if (!communities.TryGetValue(e.NativePopulationId, out var original)) throw new InvalidDataException("The native community is missing: " + e.Name);
                communityTemplates.Add(e.Id, (worldCommunityRegistryItem)original[0].DeepCopy());
            }
        }
        var result = PopulationNodes.Build(project, templates, communityTemplates);
        var added = result.Select(p => p.Node).OfType<worldCommunityRegistryNode>().SingleOrDefault();
        foreach (var edit in project.Changes.Modified.Values)
        {
            if (edit.Source.NodeType is not ("worldAISpotNode" or "worldCompiledCommunityAreaNode" or "worldCompiledCommunityAreaNode_Streamable")) continue;
            ulong id = Source(edit.Source, sources).PopulationId;
            if (id == 0) throw new InvalidDataException("The native population node has no registered identity: " + edit.Source.ObjectId);
            if (replacements.Contains(id)) continue;
            if (edit.Source.NodeType == "worldAISpotNode")
            {
                if (!spots.TryGetValue(id, out var entries)) throw new InvalidDataException("The native workspot is missing from its registry.");
                foreach (var spot in entries)
                    if (edit.Deleted) spot.IsEnabled = false;
                    else if (edit.Transform is { } transform) SetPosition(spot, transform);
            }
            else if (edit.Deleted && communities.TryGetValue(id, out var community))
            {
                foreach (var item in community) registry.CommunitiesData.Remove(item);
                RemoveSpawnSet(registry, id);
            }
        }
        if (added is not null)
        {
            foreach (var spot in added.WorkspotsPersistentData.ToArray())
            {
                ulong id = spot.GlobalNodeId.Hash;
                if (!replacements.Contains(id)) continue;
                if (!spots.TryGetValue(id, out var original)) throw new InvalidDataException("The replaced native workspot is missing from its registry.");
                foreach (var entry in original) { entry.WorldPosition = spot.WorldPosition; entry.Yaw = spot.Yaw; entry.IsEnabled = spot.IsEnabled; }
                added.WorkspotsPersistentData.Remove(spot);
            }
            foreach (var community in added.CommunitiesData.ToArray())
            {
                ulong id = community.CommunityId.EntityId.Hash;
                if (!replacements.Contains(id)) continue;
                if (!communities.TryGetValue(id, out var original)) throw new InvalidDataException("The replaced native community is missing from its registry.");
                foreach (var entry in original) registry.CommunitiesData[registry.CommunitiesData.IndexOf(entry)] = (worldCommunityRegistryItem)community.DeepCopy();
                added.CommunitiesData.Remove(community);
                RemoveSpawnSet(registry, id);
                foreach (var mapping in added.SpawnSetNameToCommunityID.Entries.Where(m => (ulong)m.CommunityId.EntityId.Hash == id).ToArray())
                {
                    registry.SpawnSetNameToCommunityID.Entries.Add(mapping);
                    added.SpawnSetNameToCommunityID.Entries.Remove(mapping);
                }
            }
        }
        return [.. result.Where(p => p.Node is not worldCommunityRegistryNode r || r.CommunitiesData.Count + r.WorkspotsPersistentData.Count > 0)];
    }

    private static SourcePlacement Source(SourceAnchor anchor, IReadOnlyDictionary<ulong, SectorSnapshot> sources) =>
        sources.TryGetValue(anchor.Sector.Hash, out var sector) && sector.Placements.FirstOrDefault(p => p.Id == anchor.ObjectId) is { } source
            ? source : throw new InvalidDataException("The population source is missing: " + anchor.ObjectId);
    private static void RemoveSpawnSet(worldCommunityRegistryNode registry, ulong id)
    {
        foreach (var mapping in registry.SpawnSetNameToCommunityID.Entries.Where(m => (ulong)m.CommunityId.EntityId.Hash == id).ToArray())
            registry.SpawnSetNameToCommunityID.Entries.Remove(mapping);
    }
    private static void SetPosition(AISpotPersistentData spot, PlacementTransform transform)
    {
        static FixedPoint Fixed(float value) => new() { Bits = checked((int)Math.Floor((double)value * 131072)) };
        var p = transform.Position; var forward = System.Numerics.Vector3.Transform(System.Numerics.Vector3.UnitY, transform.Rotation);
        spot.WorldPosition = new() { X = Fixed(p.X), Y = Fixed(p.Y), Z = Fixed(p.Z) };
        spot.Yaw = MathF.Atan2(-forward.X, forward.Y) * 180 / MathF.PI;
    }
}
