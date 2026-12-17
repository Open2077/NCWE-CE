// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;

namespace NCWE.Core;

public sealed partial class EditorDocument
{
    private IEnumerable<(string Id, ImmutableArray<string> Replaces)> Replacements() =>
        Project.Changes.Added.Values.Select(a => (a.Id, a.Replaces))
            .Concat(Project.Changes.Elements.Values.Select(a => (a.Id, a.Replaces)))
            .Concat(Project.Changes.Collisions.Values.Select(a => (a.Id, a.Replaces)))
            .Concat(Project.Changes.Roads.Values.Select(a => (a.Id, a.Replaces)));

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
