// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;

namespace NCWE.Core;

// Settings for a spawn point marker (ElementKind.SpawnPoint): exported as a worldStaticMarkerNode
// carrying a worldSpawnPointMarker (Data) and a redTagList (Tags) in an AlwaysLoaded sector,
// matching the game's shipping spawn markers (#q000_spwn_start, #sq004_spwn, etc.).
public sealed record SpawnPointSettings : IEquatable<SpawnPointSettings>
{
    public const int MaxTags = 32;
    public const int MaxTagLength = 200;

    // Tags on worldStaticMarkerNode.Tags (e.g. "#q000_spwn_start"), matched by gsmGameDefinition.spawnPointTags.
    public ImmutableArray<string> Tags { get; init; } = [];
    // worldStaticMarkerNode.IsEnabled.
    public bool Enabled { get; init; } = true;
    // worldSpawnPointMarker.Type (CUInt32; 0 on all shipping spawn markers).
    public uint MarkerType { get; init; }

    public SpawnPointSettings Validated()
    {
        if (Tags.IsDefault) return this with { Tags = [] };
        if (Tags.Length > MaxTags) throw new InvalidDataException($"A spawn point can have at most {MaxTags} tags.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var clean = ImmutableArray.CreateBuilder<string>(Tags.Length);
        foreach (var raw in Tags)
        {
            var tag = (raw ?? "").Trim();
            if (tag.Length == 0) throw new InvalidDataException("Spawn point tags cannot be empty.");
            if (tag.Length > MaxTagLength) throw new InvalidDataException($"Spawn point tag '{tag[..Math.Min(tag.Length, 24)]}…' exceeds {MaxTagLength} characters.");
            if (tag.Any(char.IsControl)) throw new InvalidDataException("Spawn point tags cannot contain control characters.");
            if (seen.Add(tag)) clean.Add(tag);
        }
        return this with { Tags = clean.ToImmutable() };
    }

    public string Summary() => Tags.IsDefaultOrEmpty ? "no tags" : string.Join(", ", Tags);

    public bool Equals(SpawnPointSettings? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;
        return Enabled == other.Enabled && MarkerType == other.MarkerType && TagsEqual(Tags, other.Tags);
    }

    public override int GetHashCode()
    {
        var hc = new HashCode();
        hc.Add(Enabled);
        hc.Add(MarkerType);
        if (!Tags.IsDefault)
            foreach (var tag in Tags) hc.Add(tag, StringComparer.Ordinal);
        return hc.ToHashCode();
    }

    private static bool TagsEqual(ImmutableArray<string> a, ImmutableArray<string> b)
    {
        if (a.IsDefault && b.IsDefault) return true;
        if (a.IsDefault || b.IsDefault || a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
            if (!string.Equals(a[i], b[i], StringComparison.Ordinal)) return false;
        return true;
    }
}
