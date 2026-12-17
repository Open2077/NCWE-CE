// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;

namespace NCWE.Core;

// A lane can cross several crowd regions. Native slots are stored per fragment in the order
// Morning, Day, Evening, Night. Fractional endpoints follow a route when its geometry changes.
public sealed record CrowdLanePeriod(float Slots, float DensityCoefficient, float MountedDensityCoefficient)
{
    public CrowdLanePeriod Validated()
    {
        if (!float.IsFinite(Slots) || Slots < 0 || Slots > 100000 || !float.IsFinite(DensityCoefficient) || DensityCoefficient < 0 || DensityCoefficient > 1000
            || !float.IsFinite(MountedDensityCoefficient) || MountedDensityCoefficient < 0 || MountedDensityCoefficient > 1000)
            throw new InvalidDataException("Crowd slot counts and density coefficients must be finite and non-negative.");
        return this;
    }
}
public sealed record CrowdLaneFragment(float Start, float End, uint Profile, ImmutableArray<CrowdLanePeriod> Periods)
{
    public string? ProfileId { get; init; }
    public CrowdLaneFragment Validated()
    {
        if (!float.IsFinite(Start) || !float.IsFinite(End) || Start < 0 || End > 1.00001f || End <= Start)
            throw new InvalidDataException("A crowd fragment must cover a positive part of its lane (0 to 1).");
        if (Periods.IsDefault || Periods.Length != 4) throw new InvalidDataException("A crowd fragment needs Morning, Day, Evening and Night settings.");
        foreach (var p in Periods) p.Validated();
        return this;
    }
    public bool Equals(CrowdLaneFragment? other) => other is not null && Start == other.Start && End == other.End && Profile == other.Profile && ProfileId == other.ProfileId && Periods.AsSpan().SequenceEqual(other.Periods.AsSpan());
    public override int GetHashCode() => HashCode.Combine(Start, End, Profile);
}
public sealed record CrowdLaneSettings(ImmutableArray<CrowdLaneFragment> Fragments)
{
    public static readonly ImmutableArray<string> Hours = ["Morning", "Day", "Evening", "Night"];
    public CrowdLaneSettings Validated()
    {
        if (Fragments.IsDefault || Fragments.Length > 4096) throw new InvalidDataException("Invalid crowd fragments.");
        foreach (var fragment in Fragments) fragment.Validated();
        return this;
    }
    public float Slots(int period) => Fragments.Sum(f => f.Periods[period].Slots);
    public CrowdLaneSettings WithSlots(int period, float slots)
    {
        if (period is < 0 or > 3 || !float.IsFinite(slots) || slots < 0 || slots > 100000) throw new InvalidDataException("Invalid crowd count.");
        if (Fragments.IsEmpty) throw new InvalidOperationException("Choose a crowd profile for this route before setting its population.");
        float total = Slots(period), length = Fragments.Sum(f => f.End - f.Start);
        return this with { Fragments = [.. Fragments.Select(f => f with { Periods = f.Periods.SetItem(period,
            f.Periods[period] with { Slots = slots * (total > 1e-6f ? f.Periods[period].Slots / total : (f.End - f.Start) / length) }) })] };
    }
    public bool Equals(CrowdLaneSettings? other) => other is not null && Fragments.AsSpan().SequenceEqual(other.Fragments.AsSpan());
    public override int GetHashCode() => Fragments.IsDefault ? 0 : Fragments.Length;
}
