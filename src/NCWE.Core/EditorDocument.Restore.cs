// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;

namespace NCWE.Core;

public sealed record UndeleteResult(string Id, string Status, string? ReplacedBy = null);
public sealed record DeletedNodeInfo(string Id, string Name, SourceAnchor Source, System.Numerics.Vector3? Position, string? ReplacedBy);

public sealed partial class EditorDocument
{
    private IEnumerable<(string Id, ImmutableArray<string> Replaces)> Replacements() =>
        Project.Changes.Added.Values.Select(a => (a.Id, a.Replaces))
            .Concat(Project.Changes.Elements.Values.Select(a => (a.Id, a.Replaces)))
            .Concat(Project.Changes.Collisions.Values.Select(a => (a.Id, a.Replaces)))
            .Concat(Project.Changes.Roads.Values.Select(a => (a.Id, a.Replaces)));

    private Dictionary<string, string> ReplacementOwners()
    {
        var owners = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (id, replaces) in Replacements())
            if (!replaces.IsDefaultOrEmpty)
                foreach (var original in replaces) owners.TryAdd(original, id);
        return owners;
    }

    // Persisted deletions include sectors outside the loaded area.
    public (int Total, IReadOnlyList<DeletedNodeInfo> Items) ListDeleted(string? sector = null, string? type = null,
        string? name = null, int limit = 200)
    {
        static bool Matches(string value, string? filter) => string.IsNullOrWhiteSpace(filter)
            || value.Contains(filter.Trim(), StringComparison.OrdinalIgnoreCase);

        var owners = ReplacementOwners();
        var items = new List<DeletedNodeInfo>();
        int total = 0;
        limit = Math.Clamp(limit, 1, 2000);
        foreach (var (id, edit) in Project.Changes.Modified.Where(p => p.Value.Deleted)
            .OrderBy(p => p.Value.Source.Sector.Path, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.Value.Source.PlacementIndex).ThenBy(p => p.Value.Source.InstanceIndex))
        {
            var source = edit.Source;
            if (!Matches(source.Sector.Path, sector) && !Matches(source.Sector.Hash.ToString("x16"), sector)) continue;
            if (!Matches(source.NodeType, type)) continue;
            var item = TryGetObject(id);
            var label = item?.Name ?? $"{source.NodeType} #{source.PlacementIndex}"
                + (source.InstanceIndex >= 0 ? $" / {source.InstanceIndex}" : "");
            if (!Matches(label, name)) continue;
            total++;
            if (items.Count < limit)
                items.Add(new(id, label, source, edit.Transform?.Position ?? item?.Original?.Transform.Position, owners.GetValueOrDefault(id)));
        }
        return (total, items);
    }

    // Keep other edits. Only RestoreOriginal can remove a replacement and its linked overrides.
    public IReadOnlyList<UndeleteResult> Undelete(IEnumerable<string> ids)
    {
        var changes = Project.Changes;
        var owners = ReplacementOwners();
        var results = new List<UndeleteResult>();
        int restored = 0;
        foreach (var id in ids.Select(i => i.Trim()).Where(i => i.Length > 0).Distinct())
        {
            if (!changes.Modified.TryGetValue(id, out var edit) || !edit.Deleted)
            {
                results.Add(new(id, edit is null && TryGetObject(id) is null ? "not_found" : "not_deleted"));
                continue;
            }
            if (owners.TryGetValue(id, out var owner))
            {
                results.Add(new(id, "replaced", owner));
                continue;
            }
            changes = edit.Transform is null && edit.DisabledShapes.IsDefaultOrEmpty
                ? changes with { Modified = changes.Modified.Remove(id) }
                : changes with { Modified = changes.Modified.SetItem(id, edit with { Deleted = false }) };
            results.Add(new(id, "restored"));
            restored++;
        }
        if (restored > 0) Execute(restored == 1 ? "Restore object" : $"Restore {restored} objects", changes, placeNew: false);
        return results;
    }

    public bool CanRestoreOriginal(string id) => Project.Changes.Modified.ContainsKey(id)
        || Replacements().Any(a => a.Id == id && !a.Replaces.IsDefaultOrEmpty);

    // Removes the persisted overrides, including replacement meshes/materials/elements. No
    // undo history or resident geometry is required, so this also works after reopening a world.
    // A replacement may cover several originals: they must be restored together.
    public IReadOnlyList<string> RestoreOriginal(IEnumerable<string> ids)
    {
        RefuseWhenReadOnly();
        var requested = ids.Where(CanRestoreOriginal).ToHashSet(StringComparer.Ordinal);
        if (requested.Count == 0) return [];
        var originals = requested.Where(Project.Changes.Modified.ContainsKey).ToHashSet(StringComparer.Ordinal);
        var removed = new HashSet<string>(StringComparer.Ordinal);
        var replacements = Replacements().Where(a => !a.Replaces.IsDefaultOrEmpty).ToArray();
        bool changed;
        do
        {
            changed = false;
            foreach (var (id, replaces) in replacements)
                if (!removed.Contains(id) && (requested.Contains(id) || replaces.Any(originals.Contains)))
                {
                    removed.Add(id); originals.UnionWith(replaces); changed = true;
                }
            foreach (var id in originals.ToArray())
                foreach (var linked in LinkedTo(id).Concat(CollisionOf(id)).Concat(OccludersOf(id)))
                    if (Project.Changes.Modified.ContainsKey(linked) && originals.Add(linked)) changed = true;
            foreach (var collision in Project.Changes.Collisions.Values)
                if (collision.AttachedTo is { } owner && (removed.Contains(owner) || originals.Contains(owner)) && removed.Add(collision.Id))
                { originals.UnionWith(collision.Replaces.IsDefault ? [] : collision.Replaces); changed = true; }
        } while (changed);

        var before = Project.Changes;
        var outliner = before.Outliner ?? ProjectOutliner.Empty;
        var after = before with
        {
            Modified = before.Modified.RemoveRange(originals),
            Added = before.Added.RemoveRange(removed), Elements = before.Elements.RemoveRange(removed),
            Collisions = before.Collisions.RemoveRange(removed), Roads = before.Roads.RemoveRange(removed),
            Outliner = outliner with { Entries = outliner.Entries.RemoveRange(removed.Concat(originals)) }
        };
        // Validate before changing anything: other project references cannot be silently broken.
        ValidateProject(Project with { Changes = after });
        Execute("Restore original game objects", after, placeNew: false);
        return originals.ToArray();
    }
}
