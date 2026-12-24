// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NCWE.Core;

// The difference between two states of a project, object by object: for each collection of the
// change set (and the outliner's folders and entries, the source baselines, the name), the objects
// set to a new value and those removed (null). A collaboration session sends one for each edit and
// applies the others' in the server's order; applying the same delta twice changes nothing.
public sealed record ProjectDelta
{
    public string? Name { get; init; }
    public ImmutableDictionary<string, PlacementEdit?> Modified { get; init; } = ImmutableDictionary<string, PlacementEdit?>.Empty;
    public ImmutableDictionary<string, AuthoredPlacement?> Added { get; init; } = ImmutableDictionary<string, AuthoredPlacement?>.Empty;
    public ImmutableDictionary<string, RoadDefinition?> Roads { get; init; } = ImmutableDictionary<string, RoadDefinition?>.Empty;
    public ImmutableDictionary<string, AuthoredElement?> Elements { get; init; } = ImmutableDictionary<string, AuthoredElement?>.Empty;
    public ImmutableDictionary<string, AuthoredCollision?> Collisions { get; init; } = ImmutableDictionary<string, AuthoredCollision?>.Empty;
    public ImmutableDictionary<string, TrafficLaneEdit?> Traffic { get; init; } = ImmutableDictionary<string, TrafficLaneEdit?>.Empty;
    public ImmutableDictionary<string, CrowdProfile?> CrowdProfiles { get; init; } = ImmutableDictionary<string, CrowdProfile?>.Empty;
    public ImmutableDictionary<string, ElevatorDefinition?> Elevators { get; init; } = ImmutableDictionary<string, ElevatorDefinition?>.Empty;
    public ImmutableDictionary<string, Terrain.TerrainCellData?> Terrain { get; init; } = ImmutableDictionary<string, Terrain.TerrainCellData?>.Empty;
    public ImmutableDictionary<string, ProjectMaterial?> Materials { get; init; } = ImmutableDictionary<string, ProjectMaterial?>.Empty;
    public ImmutableDictionary<string, ProjectNote?> Notes { get; init; } = ImmutableDictionary<string, ProjectNote?>.Empty;
    public ImmutableDictionary<string, Navigation.NavZone?> NavZones { get; init; } = ImmutableDictionary<string, Navigation.NavZone?>.Empty;
    public ImmutableDictionary<string, Navigation.NavTileData?> NavTiles { get; init; } = ImmutableDictionary<string, Navigation.NavTileData?>.Empty;
    public ImmutableDictionary<string, OutlinerFolder?> Folders { get; init; } = ImmutableDictionary<string, OutlinerFolder?>.Empty;
    public ImmutableDictionary<string, OutlinerEntry?> Entries { get; init; } = ImmutableDictionary<string, OutlinerEntry?>.Empty;
    // Source baselines only ever grow: a delta adds them.
    public ImmutableDictionary<ulong, ResourceIdentity> Sources { get; init; } = ImmutableDictionary<ulong, ResourceIdentity>.Empty;
    // Room dividers set or removed (null); null when none changed (not written).
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImmutableDictionary<string, RoomDivider?>? RoomDividers { get; init; }
    // Splines set to a new value, and those removed (a JSON null); null when none changed (not written).
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImmutableDictionary<string, JsonElement>? Splines { get; init; }

    [JsonIgnore]
    public bool IsEmpty => (Splines is null || Splines.IsEmpty) && Name is null && Modified.IsEmpty && Added.IsEmpty && Roads.IsEmpty && Elements.IsEmpty && Collisions.IsEmpty && Traffic.IsEmpty
        && (RoomDividers is null || RoomDividers.IsEmpty) && CrowdProfiles.IsEmpty && Elevators.IsEmpty && Terrain.IsEmpty && Materials.IsEmpty && Notes.IsEmpty && NavZones.IsEmpty && NavTiles.IsEmpty && Folders.IsEmpty && Entries.IsEmpty && Sources.IsEmpty;

    [JsonIgnore]
    public int Count => (Name is null ? 0 : 1) + (RoomDividers?.Count ?? 0) + Modified.Count + Added.Count + Roads.Count + Elements.Count + Collisions.Count + Traffic.Count + Elevators.Count + Terrain.Count + Materials.Count + Notes.Count
        + CrowdProfiles.Count + NavZones.Count + NavTiles.Count + Folders.Count + Entries.Count + Sources.Count;

    // --- Difference --------------------------------------------------------------------------------

    public static ProjectDelta Between(ProjectData before, ProjectData after)
    {
        var b = before.Changes; var a = after.Changes;
        var outlinerBefore = b.Outliner ?? ProjectOutliner.Empty; var outlinerAfter = a.Outliner ?? ProjectOutliner.Empty;
        return ProjectSplineHooks.AfterBetween(WithReplacedNodes(new ProjectDelta
        {
            Name = before.Name == after.Name ? null : after.Name,
            Modified = Diff(b.Modified, a.Modified),
            Added = Diff(b.Added, a.Added),
            Roads = Diff(b.Roads, a.Roads),
            Elements = Diff(b.Elements, a.Elements),
            Collisions = Diff(b.Collisions, a.Collisions),
            Traffic = Diff(b.Traffic, a.Traffic),
            CrowdProfiles = Diff(b.CrowdProfiles, a.CrowdProfiles),
            Elevators = Diff(b.Elevators, a.Elevators),
            Terrain = Diff(b.Terrain, a.Terrain),
            Materials = Diff(b.Materials, a.Materials),
            Notes = Diff(b.Notes, a.Notes),
            RoomDividers = RoomDivider.OrNone(Diff(b.RoomDividers, a.RoomDividers)),
            NavZones = Diff(b.NavZones, a.NavZones),
            NavTiles = Diff(b.NavTiles, a.NavTiles),
            Folders = Diff(outlinerBefore.Folders, outlinerAfter.Folders),
            Entries = Diff(outlinerBefore.Entries, outlinerAfter.Entries),
            Sources = ReferenceEquals(before.Sources, after.Sources) ? ImmutableDictionary<ulong, ResourceIdentity>.Empty
                : after.Sources.Where(s => !before.Sources.TryGetValue(s.Key, out var old) || old != s.Value).ToImmutableDictionary()
        }, b, a), before, after);
    }

    // An object that replaces a game node only stands with that node deleted: a change to one carries the state of the
    // other, so that both come from the same edit when several people edit at once.
    private static ProjectDelta WithReplacedNodes(ProjectDelta delta, ChangeSet before, ChangeSet after)
    {
        var modified = delta.Modified;
        void Carry(ImmutableArray<string> replaces)
        {
            foreach (string id in replaces.IsDefault ? [] : replaces)
                if (!modified.ContainsKey(id) && after.Modified.TryGetValue(id, out var edit)) modified = modified.SetItem(id, edit);
        }
        foreach (var (id, item) in delta.Added) Carry((item ?? before.Added[id]).Replaces);
        foreach (var (id, item) in delta.Elements) Carry((item ?? before.Elements[id]).Replaces);
        foreach (var (id, item) in delta.Collisions) Carry((item ?? before.Collisions[id]).Replaces);
        foreach (var (id, item) in delta.Roads) Carry((item ?? before.Roads[id]).Replaces);
        return ReferenceEquals(modified, delta.Modified) ? delta : delta with { Modified = modified };
    }

    private static ImmutableDictionary<string, T?> Diff<T>(ImmutableDictionary<string, T>? before, ImmutableDictionary<string, T>? after) where T : class
    {
        before ??= ImmutableDictionary<string, T>.Empty; after ??= ImmutableDictionary<string, T>.Empty;
        if (ReferenceEquals(before, after)) return ImmutableDictionary<string, T?>.Empty;
        var changes = ImmutableDictionary.CreateBuilder<string, T?>(StringComparer.Ordinal);
        foreach (var (key, value) in after)
            if (!before.TryGetValue(key, out var old) || (!ReferenceEquals(old, value) && !old.Equals(value))) changes[key] = value;
        foreach (var key in before.Keys)
            if (!after.ContainsKey(key)) changes[key] = null;
        return changes.ToImmutable();
    }

    // --- Application ---------------------------------------------------------------------------------

    public ProjectData ApplyTo(ProjectData project) => project with
    {
        Name = Name ?? project.Name,
        Changes = ApplyTo(project.Changes, null),
        Sources = Sources.IsEmpty ? project.Sources : project.Sources.SetItems(Sources)
    };

    // skip: keys left as they are (an undo step keeps its own objects when a remote edit is rebased in).
    public ChangeSet ApplyTo(ChangeSet changes, ProjectDelta? skip)
    {
        var outliner = changes.Outliner ?? ProjectOutliner.Empty;
        var folders = Apply(outliner.Folders, Folders, skip?.Folders);
        var entries = Apply(outliner.Entries, Entries, skip?.Entries);
        var nextOutliner = ReferenceEquals(folders, outliner.Folders) && ReferenceEquals(entries, outliner.Entries) ? outliner : new ProjectOutliner(folders, entries).Repaired();
        return ProjectSplineHooks.AfterApplyTo(changes with
        {
            Modified = Apply(changes.Modified, Modified, skip?.Modified),
            Added = Apply(changes.Added, Added, skip?.Added),
            Roads = Apply(changes.Roads, Roads, skip?.Roads),
            Elements = Apply(changes.Elements, Elements, skip?.Elements),
            Collisions = Apply(changes.Collisions, Collisions, skip?.Collisions),
            Traffic = Apply(changes.Traffic, Traffic, skip?.Traffic),
            CrowdProfiles = Apply(changes.CrowdProfiles, CrowdProfiles, skip?.CrowdProfiles),
            Elevators = Apply(changes.Elevators, Elevators, skip?.Elevators),
            Terrain = Apply(changes.Terrain, Terrain, skip?.Terrain),
            Materials = Apply(changes.Materials, Materials, skip?.Materials),
            Notes = Apply(changes.Notes, Notes, skip?.Notes),
            RoomDividers = RoomDividers is null ? changes.RoomDividers : RoomDivider.OrNone(Apply(changes.RoomDividers, RoomDividers, skip?.RoomDividers)),
            NavZones = Apply(changes.NavZones, NavZones, skip?.NavZones),
            NavTiles = Apply(changes.NavTiles, NavTiles, skip?.NavTiles),
            Outliner = nextOutliner
        }, this, skip);
    }

    private static ImmutableDictionary<string, T> Apply<T>(ImmutableDictionary<string, T>? target, ImmutableDictionary<string, T?> changes, ImmutableDictionary<string, T?>? skip) where T : class
    {
        target ??= ImmutableDictionary<string, T>.Empty;
        if (changes.IsEmpty) return target;
        var builder = target.ToBuilder();
        foreach (var (key, value) in changes)
        {
            if (skip?.ContainsKey(key) == true) continue;
            if (value is null) builder.Remove(key); else builder[key] = value;
        }
        return builder.ToImmutable();
    }

    // This delta without the objects the others change (a remote edit merged while local ones are
    // still on their way: those come later in the server's order and keep their objects).
    public ProjectDelta Except(IEnumerable<ProjectDelta> others)
    {
        var result = this;
        foreach (var other in others)
            result = result with
            {
                Name = other.Name is null ? result.Name : null,
                Modified = Without(result.Modified, other.Modified), Added = Without(result.Added, other.Added), Roads = Without(result.Roads, other.Roads),
                Elements = Without(result.Elements, other.Elements), Collisions = Without(result.Collisions, other.Collisions),
                Traffic = Without(result.Traffic, other.Traffic), Elevators = Without(result.Elevators, other.Elevators), Terrain = Without(result.Terrain, other.Terrain), Materials = Without(result.Materials, other.Materials), Notes = Without(result.Notes, other.Notes),
                CrowdProfiles = Without(result.CrowdProfiles, other.CrowdProfiles),
                RoomDividers = result.RoomDividers is null || other.RoomDividers is null ? result.RoomDividers : RoomDivider.OrNone(Without(result.RoomDividers, other.RoomDividers)),
                NavZones = Without(result.NavZones, other.NavZones), NavTiles = Without(result.NavTiles, other.NavTiles),
                Folders = Without(result.Folders, other.Folders), Entries = Without(result.Entries, other.Entries),
                Sources = result.Sources.RemoveRange(other.Sources.Keys)
            };
        return result;
    }

    // This delta with the objects another one names, as a project holds them now (the objects a merge settles).
    internal ProjectDelta WithValuesOf(ProjectDelta named, ChangeSet now) => this with
    {
        Modified = Named(Modified, named.Modified, now.Modified), Added = Named(Added, named.Added, now.Added), Roads = Named(Roads, named.Roads, now.Roads),
        Elements = Named(Elements, named.Elements, now.Elements), Collisions = Named(Collisions, named.Collisions, now.Collisions)
    };

    private static ImmutableDictionary<string, T?> Named<T>(ImmutableDictionary<string, T?> entries, ImmutableDictionary<string, T?> named, ImmutableDictionary<string, T> now) where T : class
        => entries.SetItems(named.Keys.Select(key => KeyValuePair.Create(key, now.GetValueOrDefault(key))));

    private static ImmutableDictionary<string, T?> Without<T>(ImmutableDictionary<string, T?> entries, ImmutableDictionary<string, T?> others) where T : class
        => entries.IsEmpty || others.IsEmpty ? entries : entries.RemoveRange(others.Keys);

    // --- Wire format ---------------------------------------------------------------------------------

    // 64-bit integers (resource hashes, node ids) travel as strings: a JavaScript relay (the
    // collaboration Worker) parses numbers as doubles and would round them past 2^53.
    public static readonly JsonSerializerOptions Json = new(ProjectStorage.JsonOptions)
    {
        WriteIndented = false, DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Converters = { new ExactUInt64Converter(), new ExactInt64Converter() }
    };

    private sealed class ExactUInt64Converter : JsonConverter<ulong>
    {
        public override ulong Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => reader.TokenType == JsonTokenType.String
            ? ulong.Parse(reader.GetString()!, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture)
            : reader.GetUInt64();
        public override void Write(Utf8JsonWriter writer, ulong value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        public override ulong ReadAsPropertyName(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
            => ulong.Parse(reader.GetString()!, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture);
        public override void WriteAsPropertyName(Utf8JsonWriter writer, ulong value, JsonSerializerOptions options) => writer.WritePropertyName(value.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private sealed class ExactInt64Converter : JsonConverter<long>
    {
        public override long Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => reader.TokenType == JsonTokenType.String
            ? long.Parse(reader.GetString()!, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture)
            : reader.GetInt64();
        public override void Write(Utf8JsonWriter writer, long value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        public override long ReadAsPropertyName(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
            => long.Parse(reader.GetString()!, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture);
        public override void WriteAsPropertyName(Utf8JsonWriter writer, long value, JsonSerializerOptions options) => writer.WritePropertyName(value.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public static ProjectDelta FromJson(string json) => JsonSerializer.Deserialize<ProjectDelta>(json, Json) ?? new ProjectDelta();

    public static ProjectDelta FromJson(JsonElement json) => json.Deserialize<ProjectDelta>(Json) ?? new ProjectDelta();

    // Pieces that each serialise to about maxBytes at most (a collaboration op has a size limit);
    // applied in order they give the same result as the whole.
    public IReadOnlyList<ProjectDelta> Split(int maxBytes)
    {
        if (Count <= 1 || System.Text.Encoding.UTF8.GetByteCount(ToJson()) <= maxBytes) return ProjectSplineHooks.AfterSplit([this], this);
        var pieces = new List<ProjectDelta>();
        var current = new ProjectDelta { Name = Name, Sources = Sources };
        int size = System.Text.Encoding.UTF8.GetByteCount(current.ToJson());
        void Flush() { if (!current.IsEmpty) pieces.Add(current); current = new ProjectDelta(); size = 2; }
        void Add<T>(ImmutableDictionary<string, T?> entries, Func<ProjectDelta, ImmutableDictionary<string, T?>> get,
            Func<ProjectDelta, ImmutableDictionary<string, T?>, ProjectDelta> set, Func<T, ImmutableArray<string>>? replaces = null) where T : class
        {
            foreach (var (key, value) in entries)
            {
                // The nodes it replaces travel in its own piece: another edit can come between two pieces.
                var nodes = value is null || replaces is null || replaces(value) is not { IsDefaultOrEmpty: false } ids ? []
                    : ids.Where(Modified.ContainsKey).Select(id => (Id: id, Edit: Modified[id], Size: EntryBytes(id, Modified[id]))).ToArray();
                int entry = EntryBytes(key, value);
                if (size + entry + nodes.Where(n => !current.Modified.ContainsKey(n.Id)).Sum(n => n.Size) > maxBytes && !current.IsEmpty) Flush();
                current = set(current, get(current).SetItem(key, value));
                size += entry;
                foreach (var node in nodes)
                    if (!current.Modified.ContainsKey(node.Id)) { current = current with { Modified = current.Modified.SetItem(node.Id, node.Edit) }; size += node.Size; }
            }
        }
        static int EntryBytes<T>(string key, T? value) where T : class
            => System.Text.Encoding.UTF8.GetByteCount(key) + System.Text.Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(value, Json)) + 8;
        // Folders before entries, sources first, materials before the meshes wearing them: a piece never refers to what a later one adds.
        Add(Folders, d => d.Folders, (d, v) => d with { Folders = v });
        Add(Materials, d => d.Materials, (d, v) => d with { Materials = v });
        Add(Notes, d => d.Notes, (d, v) => d with { Notes = v });
        Add(Modified, d => d.Modified, (d, v) => d with { Modified = v });
        Add(Added, d => d.Added, (d, v) => d with { Added = v }, a => a.Replaces);
        Add(Roads, d => d.Roads, (d, v) => d with { Roads = v }, r => r.Replaces);
        Add(Elements, d => d.Elements, (d, v) => d with { Elements = v }, e => e.Replaces);
        Add(Collisions, d => d.Collisions, (d, v) => d with { Collisions = v }, c => c.Replaces);
        Add(CrowdProfiles, d => d.CrowdProfiles, (d, v) => d with { CrowdProfiles = v });
        Add(Traffic, d => d.Traffic, (d, v) => d with { Traffic = v });
        Add(Elevators, d => d.Elevators, (d, v) => d with { Elevators = v });
        Add(Terrain, d => d.Terrain, (d, v) => d with { Terrain = v });
        Add(RoomDividers ?? ImmutableDictionary<string, RoomDivider?>.Empty, d => d.RoomDividers ?? ImmutableDictionary<string, RoomDivider?>.Empty, (d, v) => d with { RoomDividers = v });
        Add(NavZones, d => d.NavZones, (d, v) => d with { NavZones = v });
        Add(NavTiles, d => d.NavTiles, (d, v) => d with { NavTiles = v });
        Add(Entries, d => d.Entries, (d, v) => d with { Entries = v });
        Flush();
        return ProjectSplineHooks.AfterSplit(pieces, this);
    }
}
