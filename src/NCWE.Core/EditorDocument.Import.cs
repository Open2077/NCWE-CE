// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;

namespace NCWE.Core;

public sealed partial class EditorDocument
{
    // What an import brings (a World Builder project, an ArchiveXL mod...), added as one undo step:
    // new objects, elements and collisions, the changes to game nodes, and the folders they go in
    // (one named after the import, with the import's own groups under it). Every item is checked
    // before anything changes.
    // folders: for a new object's id, its groups from the outermost. hidden: the ids to hide.
    public IReadOnlyList<string> Import(string name, string folder, IEnumerable<AuthoredPlacement> objects, IEnumerable<AuthoredElement> elements, IEnumerable<AuthoredCollision> collisions,
        IEnumerable<PlacementEdit> edits, IReadOnlyDictionary<string, ImmutableArray<string>> folders, IReadOnlySet<string> hidden)
    {
        var changes = Project.Changes; var created = new List<string>();
        foreach (var item in objects)
        {
            if (item.Mesh.Hash == 0 || string.IsNullOrWhiteSpace(item.Mesh.Path)) throw new InvalidDataException("An added object requires a resource reference.");
            if (!item.Id.StartsWith("a:", StringComparison.Ordinal) || changes.Added.ContainsKey(item.Id)) throw new InvalidOperationException("An added object needs a new a: identity.");
            var validated = item with { Transform = item.Transform.Validated(), Occluder = item.Occluder?.Validated(), StreamingDistance = ValidStreamingDistance(item.StreamingDistance) };
            changes = changes with { Added = changes.Added.Add(validated.Id, validated) }; created.Add(validated.Id);
        }
        foreach (var element in elements)
        {
            var validated = element.Validated();
            if (changes.Elements.ContainsKey(validated.Id)) throw new InvalidOperationException("An element with this identity already exists.");
            changes = changes with { Elements = changes.Elements.Add(validated.Id, validated) }; created.Add(validated.Id);
        }
        foreach (var collision in collisions)
        {
            var validated = collision.Validated();
            if (changes.Collisions.ContainsKey(validated.Id)) throw new InvalidOperationException("A collision with this identity already exists.");
            changes = changes with { Collisions = changes.Collisions.Add(validated.Id, validated) }; created.Add(validated.Id);
        }
        int edited = 0;
        foreach (var edit in edits)
        {
            string id = edit.Source.ObjectId;
            changes.Modified.TryGetValue(id, out var existing);
            var shapes = (existing?.DisabledShapes.IsDefault == false ? existing.DisabledShapes : []).Union(edit.DisabledShapes.IsDefault ? [] : edit.DisabledShapes).Order().ToImmutableArray();
            var merged = new PlacementEdit(existing?.Source ?? edit.Source, edit.Transform?.Validated() ?? existing?.Transform, edit.Deleted || existing?.Deleted == true) { DisabledShapes = shapes };
            if (existing == merged) continue;
            changes = changes with { Modified = changes.Modified.SetItem(id, merged) }; edited++;
        }
        if (created.Count == 0 && edited == 0) return created;
        if (created.Count != 0)
        {
            // Under the outliner's active folder when there is one, like every new object.
            var outliner = changes.Outliner ?? ProjectOutliner.Empty;
            string? parent = DefaultFolder is { } active && outliner.Folders.ContainsKey(active) ? active : null;
            string root = ProjectOutliner.NewFolderId();
            outliner = outliner.AddFolder(root, string.IsNullOrWhiteSpace(folder) ? "Import" : folder, parent);
            var made = new Dictionary<string, string>(StringComparer.Ordinal);
            string FolderOf(ImmutableArray<string> path)
            {
                string at = root, key = "";
                foreach (string segment in path.IsDefault ? [] : path)
                {
                    key += "\u001f" + segment;
                    if (!made.TryGetValue(key, out string? next))
                    {
                        next = ProjectOutliner.NewFolderId();
                        outliner = outliner.AddFolder(next, string.IsNullOrWhiteSpace(segment) ? "Group" : segment, at);
                        made[key] = next;
                    }
                    at = next;
                }
                return at;
            }
            foreach (var group in created.GroupBy(id => FolderOf(folders.GetValueOrDefault(id))))
                outliner = outliner.MoveObjects(group, group.Key);
            var concealed = created.Where(hidden.Contains).ToArray();
            if (concealed.Length != 0) outliner = outliner.SetHidden(concealed, [], true);
            changes = changes with { Outliner = outliner.Validated() };
        }
        NodeReferences.ValidateProject(Project with { Changes = changes });
        Execute(name, changes, placeNew: false);
        return created;
    }
}
