// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using System.Numerics;

namespace NCWE.Core;

public enum PopulationOverride { Default, Yes, No }
public enum WorkspotBody { Undefined, ManAverage, ManBig, ManFat, WomanAverage, WomanBig, ChildMale }

// An NPC spawned from a Character record, which supplies its AI and equipment as well as its body.
public sealed record NpcSpawnSettings
{
    public string CharacterRecord { get; init; } = "";
    public bool SpawnOnStart { get; init; } = true;
    public PopulationOverride AlwaysSpawned { get; init; }
    public PopulationOverride SpawnInView { get; init; }
    public bool PrefetchAppearance { get; init; } = true;

    public NpcSpawnSettings Validated()
    {
        PopulationRules.Record(CharacterRecord);
        PopulationRules.Policy(AlwaysSpawned); PopulationRules.Policy(SpawnInView);
        return this;
    }
}

// Native NPC AI spots are separate from NIF's player interactions. The resource contains the
// animation tree. References are resolved at export, so renaming a linked marker is safe.
public sealed record WorkspotSettings
{
    public WorkspotBody Body { get; init; }
    public bool Infinite { get; init; } = true;
    public bool Static { get; init; } = true;
    public bool Enabled { get; init; } = true;
    public bool SnapToGround { get; init; } = true;
    public bool DisableBumps { get; init; }
    public ImmutableArray<string> Markings { get; init; } = [];
    public string MasterSpotId { get; init; } = "";
    public string MasterNodeRef { get; init; } = "";
    public bool EnabledWhenMasterOccupied { get; init; }
    public string LookAtNodeRef { get; init; } = "";
    public bool UseClippingSpace { get; init; }
    public float ClippingSpaceOrientation { get; init; }
    public float ClippingSpaceRange { get; init; }
    public bool UseCrowdWhitelist { get; init; }
    public bool UseCrowdBlacklist { get; init; }
    public ImmutableArray<string> CrowdWhitelist { get; init; } = [];
    public ImmutableArray<string> CrowdBlacklist { get; init; } = [];

    public WorkspotSettings Validated()
    {
        if (!Enum.IsDefined(Body)) throw new InvalidDataException("Unknown workspot body type.");
        PopulationRules.Reference(MasterNodeRef); PopulationRules.Reference(LookAtNodeRef);
        if (MasterSpotId.Length > 0 && MasterNodeRef.Length > 0) throw new InvalidDataException("Choose either a master workspot or an external master NodeRef.");
        if (!float.IsFinite(ClippingSpaceOrientation) || !float.IsFinite(ClippingSpaceRange) || ClippingSpaceRange < 0 || ClippingSpaceRange > 1000)
            throw new InvalidDataException("Workspot clipping range must be between 0 and 1,000 m and its angle finite.");
        return this with { Markings = PopulationRules.Names(Markings), CrowdWhitelist = PopulationRules.Names(CrowdWhitelist), CrowdBlacklist = PopulationRules.Names(CrowdBlacklist) };
    }
}

// Hour is the exact native enum name. Named periods from imported communities are retained;
// new schedules can use explicit clock hours, avoiding assumptions about named presets.
public sealed record CommunityPeriod
{
    public string Hour { get; init; } = "Day";
    public int Quantity { get; init; } = 1;
    public bool Sequence { get; init; }
    public ImmutableArray<string> SpotIds { get; init; } = [];
    public ImmutableArray<string> ExternalSpotRefs { get; init; } = [];
    public ImmutableArray<string> Markings { get; init; } = [];

    public CommunityPeriod Validated()
    {
        if (!PopulationRules.Hours.Contains(Hour)) throw new InvalidDataException("Unknown community time period: " + Hour);
        if (Quantity < 0 || Quantity > ushort.MaxValue) throw new InvalidDataException("Community quantity must be between 0 and 65,535.");
        var references = PopulationRules.List(ExternalSpotRefs);
        foreach (string reference in references) PopulationRules.Reference(reference, required: true);
        return this with { SpotIds = PopulationRules.List(SpotIds), ExternalSpotRefs = references, Markings = PopulationRules.Names(Markings) };
    }
}

public sealed record CommunityPhase
{
    public string Name { get; init; } = "default";
    public ImmutableArray<string> Appearances { get; init; } = ["default"];
    public ImmutableArray<CommunityPeriod> Periods { get; init; } = [new()];
    public PopulationOverride AlwaysSpawned { get; init; }
    public bool PrefetchAppearance { get; init; } = true;

    public CommunityPhase Validated()
    {
        PopulationRules.Name(Name); PopulationRules.Policy(AlwaysSpawned);
        if (Periods.IsDefaultOrEmpty || Periods.Length > PopulationRules.Hours.Length) throw new InvalidDataException("A community phase needs one schedule per chosen time period.");
        var periods = Periods.Select(p => p.Validated()).ToImmutableArray();
        PopulationRules.Unique(periods.Select(p => p.Hour), "time period");
        var appearances = PopulationRules.Names(Appearances);
        if (appearances.Length == 0) appearances = ["default"];
        return this with { Appearances = appearances, Periods = periods };
    }
}

public sealed record CommunityEntry
{
    public string Name { get; init; } = "resident";
    public string CharacterRecord { get; init; } = "";
    public string InitialPhase { get; init; } = "default";
    public bool ActiveOnStart { get; init; } = true;
    public PopulationOverride SpawnInView { get; init; }
    public ImmutableArray<CommunityPhase> Phases { get; init; } = [new()];

    public CommunityEntry Validated()
    {
        PopulationRules.Name(Name); PopulationRules.Record(CharacterRecord); PopulationRules.Policy(SpawnInView);
        if (Phases.IsDefaultOrEmpty || Phases.Length > 256) throw new InvalidDataException("A community entry needs between 1 and 256 phases.");
        var phases = Phases.Select(p => p.Validated()).ToImmutableArray();
        PopulationRules.Unique(phases.Select(p => p.Name), "phase name");
        if (!phases.Any(p => p.Name == InitialPhase)) throw new InvalidDataException($"Entry '{Name}' has no initial phase '{InitialPhase}'.");
        return this with { Phases = phases };
    }
}

public sealed record CommunitySettings
{
    public ImmutableArray<CommunityEntry> Entries { get; init; } = [];
    public float StreamingDistance { get; init; } = 200;
    public string SpawnSetReference { get; init; } = "";

    public CommunitySettings Validated()
    {
        if (!float.IsFinite(StreamingDistance) || StreamingDistance < 1 || StreamingDistance > 10000) throw new InvalidDataException("Community streaming distance must be between 1 and 10,000 m.");
        if (SpawnSetReference.Length > 0) PopulationRules.Name(SpawnSetReference);
        var entries = Entries.IsDefault ? [] : Entries;
        if (entries.Length > 4096) throw new InvalidDataException("A community supports up to 4,096 entries.");
        entries = entries.Select(e => e.Validated()).ToImmutableArray();
        PopulationRules.Unique(entries.Select(e => e.Name), "entry name");
        return this with { Entries = entries };
    }
}

public sealed record CrowdExclusionSettings
{
    public ImmutableArray<Vector3> Outline { get; init; } = ZoneSettings.Box;
    public float Height { get; init; } = 1;
    public bool Enabled { get; init; } = true;
    public bool ForBlockade { get; init; }

    public CrowdExclusionSettings Validated()
    {
        var shape = Shape().Validated();
        return this with { Outline = shape.Outline, Height = shape.Height };
    }
    public ZoneSettings Shape() => new() { Outline = Outline, Height = Height };
}

public static class PopulationRules
{
    public static readonly ImmutableArray<string> Hours = ["Morning", "Day", "Evening", "Night", "Midnight", .. Enumerable.Range(1, 23).Select(h => h == 12 ? "_12_00___Noon" : $"_{h}_00")];
    public static bool IsPopulation(ElementKind kind) => kind is ElementKind.NpcSpawner or ElementKind.Workspot or ElementKind.Community or ElementKind.CrowdExclusion;
    public static bool Unscaled(ElementKind kind) => kind is ElementKind.NpcSpawner or ElementKind.Workspot or ElementKind.Community;
    public static void Policy(PopulationOverride value) { if (!Enum.IsDefined(value)) throw new InvalidDataException("Unknown spawn policy."); }
    public static void Name(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 255 || value.Any(char.IsControl) || value != value.Trim()) throw new InvalidDataException("Population names must have 1 to 255 characters without surrounding spaces or control characters.");
    }
    public static void Record(string value)
    {
        if (!ZoneSettings.IsRecord(value)) throw new InvalidDataException("An NPC needs a Character record, for example Character.Judy.");
    }
    public static string Reference(string value, bool required = false)
    {
        if (value.StartsWith("NodeRef.x", StringComparison.Ordinal) && ulong.TryParse(value.AsSpan(9), System.Globalization.NumberStyles.HexNumber, null, out ulong raw) && raw != 0) return value;
        if (required && value.Length == 0) throw new InvalidDataException("A workspot reference cannot be empty.");
        return NodeReferences.Validate(value);
    }
    internal static ImmutableArray<string> List(ImmutableArray<string> values) => values.IsDefault ? [] : [.. values.Select(v => v.Trim()).Where(v => v.Length > 0).Distinct(StringComparer.Ordinal)];
    internal static ImmutableArray<string> Names(ImmutableArray<string> values)
    {
        var list = List(values);
        if (list.Length > 4096) throw new InvalidDataException("Too many population names.");
        foreach (string name in list) Name(name);
        return list;
    }
    internal static void Unique(IEnumerable<string> names, string what)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string name in names) if (!seen.Add(name)) throw new InvalidDataException($"Duplicate community {what}: {name}");
    }

    public static string SpotReference(ProjectData project, string id)
    {
        if (!project.Changes.Elements.TryGetValue(id, out var element) || element.Properties.Kind != ElementKind.Workspot)
            throw new InvalidDataException("Linked workspot no longer exists: " + id);
        return NodeReferences.Of(project, id);
    }

    public static void ValidateMasters(ProjectData project)
    {
        var finished = new HashSet<string>(StringComparer.Ordinal);
        foreach (var spot in project.Changes.Elements.Values.Where(e => e.Properties.Workspot is not null))
        {
            var chain = new HashSet<string>(StringComparer.Ordinal); string id = spot.Id;
            while (id.Length > 0 && !finished.Contains(id))
            {
                if (!chain.Add(id)) throw new InvalidDataException("Workspot master links form a cycle: " + spot.Name);
                _ = SpotReference(project, id);
                id = project.Changes.Elements[id].Properties.Workspot!.MasterSpotId;
            }
            finished.UnionWith(chain);
        }
    }

    // The same resolved references feed the template's schedules and the area's hash table.
    public static ImmutableArray<string> Resolve(ProjectData project, CommunityPeriod period, bool inherited = false)
    {
        var refs = new List<string>();
        foreach (string id in period.SpotIds) refs.Add(SpotReference(project, id));
        refs.AddRange(period.ExternalSpotRefs);
        foreach (string marking in period.Markings)
        {
            var matches = project.Changes.Elements.Values.Where(e => e.Properties.Kind == ElementKind.Workspot && e.Properties.Workspot!.Markings.Contains(marking)).OrderBy(e => e.Id, StringComparer.Ordinal).ToArray();
            if (matches.Length == 0 && (!inherited || refs.Count == 0 && period.Quantity > 0)) throw new InvalidDataException("No workspot has the marking: " + marking);
            refs.AddRange(matches.Select(e => NodeReferences.Of(project, e.Id)));
        }
        if (period.Quantity > 0 && refs.Count == 0) throw new InvalidDataException($"The {period.Hour} schedule spawns {period.Quantity} NPCs but has no workspots.");
        return [.. refs.Distinct(StringComparer.Ordinal)];
    }

    public static ElementProperties Remap(ElementProperties properties, IReadOnlyDictionary<string, string> copies, IReadOnlyDictionary<string, string>? references = null)
    {
        string Ref(string reference) => references?.GetValueOrDefault(reference, reference) ?? reference;
        if (properties.Workspot is { } spot) properties = properties with { Workspot = spot with { MasterSpotId = copies.GetValueOrDefault(spot.MasterSpotId, spot.MasterSpotId), MasterNodeRef = Ref(spot.MasterNodeRef), LookAtNodeRef = Ref(spot.LookAtNodeRef) } };
        if (properties.Community is { } community) properties = properties with { Community = community with { SpawnSetReference = "", Entries = [.. community.Entries.Select(e => e with {
            Phases = [.. e.Phases.Select(p => p with { Periods = [.. p.Periods.Select(t => t with { SpotIds = [.. t.SpotIds.Select(id => copies.GetValueOrDefault(id, id))], ExternalSpotRefs = [.. t.ExternalSpotRefs.Select(Ref)] })] })] })] } };
        return properties;
    }
}
