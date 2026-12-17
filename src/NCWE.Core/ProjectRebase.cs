// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NCWE.Core;

// A game update rewrites sectors: their fingerprints change, and the placements an edit addresses
// can move to another index (Cyberpunk 2.5 cooks the static meshes, decals, roads and collision of
// a sector into one node per kind, and keeps the order of the placements). The setups' ids do not
// survive an update (2.31 and 2.5 store a pointer of the game's cooker there), so an edit follows
// its object by what it is: the sector as the project saw it (a baseline snapshot, SnapshotBaselines)
// names the object's mesh and transform, found again in the new sector. Without a baseline, an edit
// keeps its placement index when the sector still holds as many placements of the same kind there
// (unverified).
public static class ProjectRebase
{
    // The 2.31 node kinds 2.5 cooks, and what they became.
    private static readonly Dictionary<string, string> Cooked = new(StringComparer.Ordinal)
    {
        ["worldStaticMeshNode"] = "worldCookedStaticMeshNode", ["worldStaticDecalNode"] = "worldCookedStaticDecalNode",
        ["worldCollisionNode"] = "worldCookedCollisionNode", ["worldBendedMeshNode"] = "worldCookedBendedMeshNode",
        ["worldCableMeshNode"] = "worldCookedCableMeshNode", ["worldGenericProxyMeshNode"] = "worldCookedGenericProxyMeshNode",
    };

    public static bool SameKind(string before, string after) =>
        before == after || (Cooked.TryGetValue(before, out var cooked) && cooked == after);

    public enum Outcome { Same, Moved, Unverified, Missing, Ambiguous }

    private const float Near = .02f;

    // The anchor of the object the old anchor named, in the current sector; null when it is gone or
    // cannot be told apart from another.
    public static (SourceAnchor? Anchor, Outcome Outcome) Match(SourceAnchor old, SectorSnapshot current, SectorSnapshot? before)
    {
        if (before?.Find(old.ObjectId) is { } was) return ByContent(old, was, current);
        return ByIndex(old, current);
    }

    private static (SourceAnchor?, Outcome) ByContent(SourceAnchor old, SourcePlacement was, SectorSnapshot current)
    {
        List<SourceAnchor> found = [];
        if (was.IsCollisionActor)
        {
            foreach (var a in current.CollisionActors)
                if (SameKind(old.NodeType, a.NodeType ?? NodeFamilies.CollisionNode) && Close(a.Transform, was.Transform) && a.Shapes.Length == (was.Collision?.Shapes.Length ?? -1))
                    found.Add(current.CollisionPlacement(a).Source);
        }
        else
            foreach (var p in current.Placements)
                if (SameKind(old.NodeType, p.Source.NodeType) && (p.Source.InstanceIndex >= 0) == (old.InstanceIndex >= 0)
                    && string.Equals(p.Mesh?.Path, was.Mesh?.Path, StringComparison.OrdinalIgnoreCase) && string.Equals(p.Entity?.Template, was.Entity?.Template, StringComparison.OrdinalIgnoreCase)
                    && Close(p.Transform, was.Transform))
                    found.Add(p.Source);
        // Objects placed twice at one spot: the one at the same place in the list.
        if (found.Count > 1) found = found.Where(a => a.PlacementIndex == old.PlacementIndex && a.InstanceIndex == old.InstanceIndex).ToList();
        if (found.Count != 1) return (null, found.Count == 0 ? Outcome.Missing : Outcome.Ambiguous);
        return (found[0], Same(old, found[0]) ? Outcome.Same : Outcome.Moved);
    }

    private static (SourceAnchor?, Outcome) ByIndex(SourceAnchor old, SectorSnapshot current)
    {
        if (old.ExpectedNodes != current.NodeCount) return (null, Outcome.Missing);
        SourceAnchor? anchor = null;
        if (NodeFamilies.IsCollision(old.NodeType))
        {
            var actor = current.CollisionActors.FirstOrDefault(a => a.PlacementIndex == old.PlacementIndex && a.ActorIndex == old.InstanceIndex);
            if (actor is not null && actor.ActorCount == old.ExpectedInstances) anchor = current.CollisionPlacement(actor).Source;
        }
        else anchor = current.Placements.FirstOrDefault(p => p.Source.PlacementIndex == old.PlacementIndex && p.Source.InstanceIndex == old.InstanceIndex)?.Source;
        if (anchor is null || !SameKind(old.NodeType, anchor.NodeType) || (old.InstanceIndex >= 0 && anchor.ExpectedInstances != old.ExpectedInstances)) return (null, Outcome.Missing);
        return (anchor, Outcome.Unverified);
    }

    private static bool Close(PlacementTransform a, PlacementTransform b) => Vector3.Distance(a.Position, b.Position) < Near
        && MathF.Abs(Quaternion.Dot(Quaternion.Normalize(a.Rotation), Quaternion.Normalize(b.Rotation))) > .9995f && Vector3.Distance(a.Scale, b.Scale) < 1e-3f;

    private static bool Same(SourceAnchor a, SourceAnchor b) => a.NodeIndex == b.NodeIndex && a.PlacementIndex == b.PlacementIndex && a.InstanceIndex == b.InstanceIndex
        && a.NodeType == b.NodeType && a.ExpectedNodes == b.ExpectedNodes && a.ExpectedInstances == b.ExpectedInstances;

    public sealed record Result(ProjectData Project, int Sectors, int Kept, int Moved, int Unverified, ImmutableArray<string> Dropped)
    {
        public bool Changed => Sectors > 0;
    }

    // The sectors whose fingerprint is not the one the project's edits were made against.
    public static IReadOnlyList<ResourceIdentity> Outdated(ProjectData project, Func<ulong, ResourceIdentity?> installed) =>
        project.Sources.Values.Where(s => installed(s.Hash) is not { } now || now.Fingerprint != s.Fingerprint).OrderBy(s => s.Path, StringComparer.Ordinal).ToList();

    // The project with its game edits on the installed sectors (current: null when a sector is
    // gone). Edits whose object is not found are left out and listed; a copy or element whose
    // game template is gone keeps its own data and loses the template.
    public static Result Rebase(ProjectData project, Func<ulong, SectorSnapshot?> current, Func<ResourceIdentity, SectorSnapshot?> baseline)
    {
        var map = new Dictionary<string, SourceAnchor?>(StringComparer.Ordinal);
        var identities = new Dictionary<ulong, ResourceIdentity>();
        var dropped = ImmutableArray.CreateBuilder<string>();
        var root = JsonSerializer.SerializeToNode(project, ProjectStorage.JsonOptions)!;
        var anchors = new List<SourceAnchor>();
        Collect(root, anchors);
        int kept = 0, moved = 0, unverified = 0, sectors = 0;
        foreach (var source in project.Sources.Values)
        {
            var now = current(source.Hash);
            if (now is not null && now.Resource.Fingerprint == source.Fingerprint) continue;
            sectors++;
            var before = baseline(source);
            if (now is not null) identities[source.Hash] = now.Resource;
            foreach (var old in anchors.Where(a => a.Sector.Hash == source.Hash).DistinctBy(a => a.ObjectId))
            {
                var (anchor, outcome) = now is null ? (null, Outcome.Missing) : Match(old, now, before);
                map[old.ObjectId] = anchor;
                switch (outcome)
                {
                    case Outcome.Same: kept++; break;
                    case Outcome.Moved: moved++; break;
                    case Outcome.Unverified: unverified++; break;
                    default: dropped.Add($"{Path.GetFileName(source.Path)}: {old.NodeType} #{old.PlacementIndex}{(old.InstanceIndex >= 0 ? "/" + old.InstanceIndex : "")} ({(now is null ? "sector gone" : outcome == Outcome.Ambiguous ? "several matches" : "not found")})"); break;
                }
            }
        }
        if (sectors == 0) return new(project, 0, 0, 0, 0, []);
        var rewritten = Rewrite(root, map)!;
        DropOrphanSounds(rewritten, dropped);
        var sourcesNode = rewritten["Sources"]!.AsObject();
        foreach (var (hash, identity) in identities) sourcesNode[hash.ToString()] = JsonSerializer.SerializeToNode(identity, ProjectStorage.JsonOptions);
        var result = rewritten.Deserialize<ProjectData>(ProjectStorage.JsonOptions) ?? throw new InvalidDataException("The rebased project could not be read.");
        EditorDocument.ValidateProject(result);
        return new(result, sectors, kept, moved, unverified, dropped.ToImmutable());
    }

    // A sound emitter only exists as a copy of a game one (its audio settings come from it): one
    // whose template is gone cannot be kept, unlike lights or decals that carry their own data.
    private static void DropOrphanSounds(JsonNode root, ImmutableArray<string>.Builder dropped)
    {
        if (root["Changes"]?["Elements"] is not JsonObject elements) return;
        foreach (var (id, node) in elements.ToList())
        {
            if (node is not JsonObject element || element["Template"] is not null) continue;
            if (element["Properties"]?["Kind"]?.GetValue<int>() != (int)ElementKind.Sound) continue;
            elements.Remove(id);
            dropped.Add($"sound \"{element["Name"]?.GetValue<string>() ?? id}\" (its game template is gone)");
        }
    }

    private static bool IsAnchor(JsonObject o) => o.ContainsKey("Sector") && o.ContainsKey("PlacementIndex") && o.ContainsKey("PlacementId") && o.ContainsKey("NodeType");

    private static void Collect(JsonNode node, List<SourceAnchor> found)
    {
        if (node is JsonObject o)
        {
            if (IsAnchor(o) && o.Deserialize<SourceAnchor>(ProjectStorage.JsonOptions) is { } anchor) found.Add(anchor);
            foreach (var (_, child) in o) if (child is not null) Collect(child, found);
        }
        else if (node is JsonArray a) foreach (var child in a) if (child is not null) Collect(child, found);
    }

    // A copy of the tree with anchors and ids moved; what was dropped goes: an edit (keyed by its
    // id), a replaced id, a template (set to null).
    private static JsonNode? Rewrite(JsonNode? node, Dictionary<string, SourceAnchor?> map)
    {
        switch (node)
        {
            case JsonObject o when IsAnchor(o):
            {
                var anchor = o.Deserialize<SourceAnchor>(ProjectStorage.JsonOptions)!;
                if (!map.TryGetValue(anchor.ObjectId, out var moved)) return o.DeepClone();
                return moved is null ? null : JsonSerializer.SerializeToNode(moved, ProjectStorage.JsonOptions);
            }
            case JsonObject o:
            {
                var copy = new JsonObject();
                foreach (var (name, child) in o)
                {
                    string key = name;
                    if (map.TryGetValue(name, out var renamed)) { if (renamed is null) continue; key = renamed.ObjectId; }
                    var value = Rewrite(child, map);
                    // An edit whose object is gone is left out.
                    if (value is null && child is JsonObject { } edit && edit["Source"] is JsonObject source && IsAnchor(source)) continue;
                    if (value is null && child is JsonObject { } inner && IsAnchor(inner) && name == "Source") return null;
                    copy[key] = value;
                }
                return copy;
            }
            case JsonArray a:
            {
                var copy = new JsonArray();
                foreach (var child in a)
                {
                    if (child is JsonValue v && v.TryGetValue<string>(out var text) && map.TryGetValue(text, out var renamed))
                    { if (renamed is not null) copy.Add(JsonValue.Create(renamed.ObjectId)); continue; }
                    var value = Rewrite(child, map);
                    if (value is null && child is JsonObject) continue;
                    copy.Add(value);
                }
                return copy;
            }
            case JsonValue v when v.TryGetValue<string>(out var text) && map.TryGetValue(text, out var renamed):
                return renamed is null ? JsonValue.Create(text) : JsonValue.Create(renamed.ObjectId);
            default:
                return node?.DeepClone();
        }
    }
}
