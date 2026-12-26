// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using NCWE.Core;
using WolvenKit.RED4.Types;
using Vector3 = System.Numerics.Vector3;

namespace NCWE.Formats;

// Builds and reads shipping-style spawn point markers: a worldStaticMarkerNode whose Data is a
// worldSpawnPointMarker (type 0 on all 996 vanilla spawn markers) and whose Tags redTagList holds
// the spawn tags matched by gsmGameDefinition.spawnPointTags (e.g. "#q000_spwn_start"). Exported
// in an AlwaysLoaded sector so the game sees the marker before any exterior sector streams in.
public static class SpawnPointNodes
{
    public const float DefaultStreamingDistance = 512;

    public static PreparedNode Create(AuthoredElement element, worldNode? template = null, string? globalReference = null)
    {
        var settings = (element.Properties.SpawnPoint ?? new SpawnPointSettings()).Validated();
        var marker = template as worldStaticMarkerNode ?? new worldStaticMarkerNode
        {
            IsEnabled = settings.Enabled,
            IsHostOnly = false,
            IsVisibleInGame = true
        };
        marker.DebugName = element.Name;
        marker.IsEnabled = settings.Enabled;
        if (marker.Data?.Chunk is worldSpawnPointMarker existing)
            existing.Type = MarkerTypeValue(settings.MarkerType);
        else
            marker.Data = new CHandle<worldIMarker>(new worldSpawnPointMarker { Type = MarkerTypeValue(settings.MarkerType) });
        var tags = new CArray<CName>();
        foreach (var tag in settings.Tags) tags.Add(tag);
        marker.Tags = new redTagList { Tags = tags };

        var transform = element.Transform.Validated() with { Scale = Vector3.One };
        var bounds = new Bounds3(transform.Position - new Vector3(1), transform.Position + new Vector3(1, 1, 2));
        string? reference = !string.IsNullOrEmpty(globalReference) ? NodeReferences.Validate(globalReference)
            : !string.IsNullOrEmpty(element.NodeReference) ? NodeReferences.Validate(element.NodeReference) : null;
        return new PreparedNode(element.Id, marker, transform, reference, bounds)
        {
            AlwaysLoaded = true,
            AlwaysStreamed = true,
            StreamingDistance = DefaultStreamingDistance
        };
    }

    public static SpawnPointSettings Read(worldStaticMarkerNode marker)
    {
        var tags = ImmutableArray.CreateBuilder<string>();
        if (marker.Tags?.Tags is { } list)
            foreach (var item in list)
            {
                var text = item.GetResolvedText();
                if (string.IsNullOrEmpty(text) && (ulong)item != 0) text = $"CName.x{(ulong)item:X16}";
                if (!string.IsNullOrEmpty(text) && text != "None") tags.Add(text);
            }
        uint markerType = marker.Data?.Chunk is worldSpawnPointMarker spawn ? ReadMarkerType(spawn) : 0u;
        return new SpawnPointSettings
        {
            Tags = tags.ToImmutable(),
            Enabled = marker.IsEnabled,
            MarkerType = markerType
        }.Validated();
    }

    // worldSpawnPointMarker.Type is CUInt32 (0 in all vanilla spawn markers).
    private static CUInt32 MarkerTypeValue(uint value) => value;

    private static uint ReadMarkerType(worldSpawnPointMarker spawn) => spawn.Type;
}
