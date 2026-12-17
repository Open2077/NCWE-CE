// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Frozen;
using System.Collections.Immutable;
using NCWE.Core;
using WolvenKit.RED4.Types;
using Vector3 = System.Numerics.Vector3;

namespace NCWE.Formats;

public sealed record NativeWorkspotState(ulong Id, Vector3 Position, float Yaw, bool Enabled);

// Compact source data used by streaming. Native template graphs are read fresh for export;
// this cache retains only editor settings and persistent workspot state.
public sealed class NativePopulationCatalog
{
    public FrozenDictionary<ulong, CommunitySettings> Communities { get; }
    public FrozenDictionary<ulong, NativeWorkspotState> Workspots { get; }
    public NativePopulationCatalog(worldCommunityRegistryNode registry)
    {
        Communities = registry.CommunitiesData.Where(c => c.Template?.Chunk is not null)
            .GroupBy(c => (ulong)c.CommunityId.EntityId.Hash).ToFrozenDictionary(g => g.Key, g => PopulationNodes.ReadCommunity(g.First()));
        Workspots = registry.WorkspotsPersistentData.GroupBy(s => (ulong)s.GlobalNodeId.Hash).ToFrozenDictionary(g => g.Key, g => {
            var s = g.First(); return new NativeWorkspotState(g.Key, new(s.WorldPosition.X.Bits / 131072f, s.WorldPosition.Y.Bits / 131072f, s.WorldPosition.Z.Bits / 131072f), s.Yaw, s.IsEnabled);
        });
    }
    public static NativePopulationCatalog Load(GameArchiveIndex index)
    {
        using var file = CrowdProfiles.ReadSector(index.ReadBytes(CrowdProfiles.RegistryPath) ?? throw new FileNotFoundException(CrowdProfiles.RegistryPath));
        var registry = ((worldStreamingSector)file.RootChunk).Nodes.Select(n => n.Chunk).OfType<worldCommunityRegistryNode>().Single(n => n.CommunitiesData.Count > 0);
        return new(registry);
    }

    public CommunitySettings? Community(worldCompiledCommunityAreaNode node)
    {
        if (!Communities.TryGetValue(node.SourceObjectId.Hash, out var settings) || node.Area?.Chunk is not { } area) return null;
        // The compiler resolves workspot tags into the area's IDs. Many shipping templates
        // have no explicit SpotNodeRefs, so using the registry template alone loses activities.
        return settings with { StreamingDistance = node is worldCompiledCommunityAreaNode_Streamable streamable ? Math.Clamp(streamable.StreamingDistance, 1, 10000) : 200,
            Entries = [.. settings.Entries.Select(entry => {
                var nativeEntry = area.EntriesData.FirstOrDefault(e => PopulationNodes.Text(e.EntryName) == entry.Name);
                return entry with { Phases = [.. entry.Phases.Select(phase => {
                    var nativePhase = nativeEntry?.PhasesData.FirstOrDefault(p => PopulationNodes.Text(p.EntryPhaseName) == phase.Name);
                    return phase with { Periods = [.. phase.Periods.Select(period => {
                        var nativePeriod = nativePhase?.TimePeriodsData.FirstOrDefault(p => PopulationNodes.Text(p.PeriodName) == period.Hour);
                        return period with { ExternalSpotRefs = [.. period.ExternalSpotRefs.Concat(nativePeriod?.SpotNodeIds.Select(id => PopulationNodes.RawRef((NodeRef)(ulong)id.Hash)).Where(r => r.Length > 0) ?? []).Distinct()] };
                    })] };
                })] };
            })] };
    }
}

public sealed partial class GameArchiveIndex
{
    private NativePopulationCatalog? _nativePopulation;
    private readonly object _nativePopulationLock = new();
    public NativePopulationCatalog NativePopulation()
    {
        lock (_nativePopulationLock) return _nativePopulation ??= NativePopulationCatalog.Load(this);
    }
    private ElementProperties? PopulationOf(worldNode node, ulong reference)
    {
        ElementProperties? p;
        if (node is worldCompiledCommunityAreaNode area)
        {
            var community = NativePopulation().Community(area);
            p = community is { Entries.Length: > 0 } ? new(ElementKind.Community) { Community = community } : null;
        }
        else
        {
            p = PopulationNodes.Read(node);
            if (p?.Workspot is { } workspot)
            {
                if (!NativePopulation().Workspots.TryGetValue(reference, out var persistent)) return null;
                p = p with { Workspot = workspot with { Enabled = persistent.Enabled } };
            }
        }
        if (p is null) return null;
        try { return p.Validated(); }
        catch (InvalidDataException) { return null; } // An unmodeled native variant stays read-only.
    }
}
