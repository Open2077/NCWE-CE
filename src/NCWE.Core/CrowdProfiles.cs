// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;

namespace NCWE.Core;

public sealed record CrowdCharacter(string Record, float Weight = 1)
{
    public CrowdCharacter Validated()
    {
        // Shipping profiles contain null record slots. Keep them when copying/editing the
        // native pool; creation UI still requires a real character record.
        if (Record.Length > 0) PopulationRules.Record(Record);
        if (!float.IsFinite(Weight) || Weight < 0 || Weight > 100000) throw new InvalidDataException("Invalid crowd character weight.");
        return this;
    }
}

public sealed record CrowdProfilePeriod
{
    public float Density { get; init; } = 1;
    public string DensityPreset { get; init; } = "";
    public bool UseDensityPreset { get; init; }
    public float WorkspotsUsage { get; init; } = 1;
    public bool Override { get; init; }
    public ImmutableArray<CrowdCharacter> Characters { get; init; } = [];
    public ImmutableArray<CrowdCharacter> ReducedCharacters { get; init; } = [];
    public CrowdProfilePeriod Validated()
    {
        if (!float.IsFinite(Density) || Density < 0 || Density > 1000 || !float.IsFinite(WorkspotsUsage) || WorkspotsUsage < 0 || WorkspotsUsage > 1)
            throw new InvalidDataException("Invalid crowd density or workspot usage.");
        if (Characters.IsDefault || ReducedCharacters.IsDefault) throw new InvalidDataException("Missing crowd character pool.");
        foreach (var c in Characters.Concat(ReducedCharacters)) c.Validated();
        return this;
    }
}

// A source index replaces that native profile. A new profile is appended at export; routes keep
// its project ID instead of an array index, which would shift when another profile is added.
public sealed record CrowdProfile(string Id, string Name)
{
    public int? SourceIndex { get; init; }
    public string SourceFingerprint { get; init; } = "";
    public int TemplateIndex { get; init; }
    public ImmutableArray<CrowdProfilePeriod> Periods { get; init; } = [new(), new(), new(), new()];
    public CrowdProfile Validated()
    {
        if (!Id.StartsWith("crowd:", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(Name)) throw new InvalidDataException("Invalid crowd profile identity.");
        if (SourceIndex < 0 || TemplateIndex < 0) throw new InvalidDataException("Invalid native crowd profile index.");
        if (Periods.IsDefault || Periods.Length != 4) throw new InvalidDataException("A crowd profile needs four daily periods.");
        foreach (var p in Periods) p.Validated();
        return this;
    }
}

public sealed partial class EditorDocument
{
    public void UpdateCrowdProfile(CrowdProfile profile)
    {
        profile.Validated();
        Execute("Edit crowd profile", Project.Changes with { CrowdProfiles = Project.Changes.CrowdProfiles.SetItem(profile.Id, profile) });
    }
    public void RemoveCrowdProfile(string id)
    {
        if (Project.Changes.Traffic.Values.Any(e => !e.Deleted && e.State.Crowd?.Fragments.Any(f => f.ProfileId == id) == true))
            throw new InvalidOperationException("This profile is assigned to a route. Assign another profile first.");
        Execute("Remove crowd profile", Project.Changes with { CrowdProfiles = Project.Changes.CrowdProfiles.Remove(id) });
    }
}
