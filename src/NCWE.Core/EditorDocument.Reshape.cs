// SPDX-License-Identifier: GPL-3.0-only
using NCWE.Core.MeshEditing;

namespace NCWE.Core;

// Another mesh for an object that stays: Box is the new mesh's own (game axes), for the collision that follows it.
// TopCut: where the piece is cut off at the top, in its own height (its mesh's axes); infinity: nowhere. Null: as it was.
public sealed record MeshSwap(MeshReference Mesh, PlacementTransform At, Bounds3 Box, float? TopCut = null);

public sealed partial class EditorDocument
{
    // Objects moved, project meshes taken away and others put in their place: one undo step (a wall
    // pulled, WallPull). A new object goes to the folder and wears the tag of the one it is `Like`;
    // what goes takes its attached collision along. Returns the new objects.
    public IReadOnlyList<string> Reshape(IReadOnlyDictionary<string, PlacementTransform> moves, IReadOnlyCollection<string> dropped, IReadOnlyCollection<(AuthoredPlacement Item, string Like)> added,
        IReadOnlyCollection<AuthoredCollision> collisions, string name, IReadOnlyDictionary<string, MeshSwap>? swaps = null,
        IReadOnlyCollection<AuthoredCollision>? shaped = null, IReadOnlyCollection<RoomDivider>? dividers = null)
    {
        var changes = Project.Changes; var gone = dropped.ToHashSet(StringComparer.Ordinal);
        foreach (var (id, transform) in WithLinked(moves))
        {
            var item = RequireEditable(id); var validated = transform.Validated();
            if (item.Transform != validated) changes = WithTransform(changes, item, validated);
        }
        foreach (var (id, swap) in swaps ?? new Dictionary<string, MeshSwap>()) changes = WithSwap(changes, id, swap);
        // Collisions of another shape, and lines that part rooms, new or somewhere else.
        foreach (var collision in shaped ?? []) if (changes.Collisions.ContainsKey(collision.Id)) changes = changes with { Collisions = changes.Collisions.SetItem(collision.Id, collision.Validated()) };
        foreach (var divider in dividers ?? []) changes = changes with { RoomDividers = (changes.RoomDividers ?? System.Collections.Immutable.ImmutableDictionary<string, RoomDivider>.Empty).SetItem(divider.Id, divider.Validated()) };
        foreach (string id in gone)
        {
            if (!changes.Added.ContainsKey(id)) throw new InvalidOperationException("Only a mesh of the project can be replaced.");
            changes = changes with { Added = changes.Added.Remove(id) };
        }
        changes = changes with { Collisions = changes.Collisions.RemoveRange(changes.Collisions.Values.Where(c => c.AttachedTo is { } owner && gone.Contains(owner)).Select(c => c.Id).ToArray()) };
        var outliner = changes.Outliner ?? ProjectOutliner.Empty;
        foreach (var (item, like) in added)
        {
            if (item.Mesh.Hash == 0 || string.IsNullOrWhiteSpace(item.Mesh.Path)) throw new InvalidDataException("An added object requires a resource reference.");
            if (!item.Id.StartsWith("a:", StringComparison.Ordinal) || changes.Added.ContainsKey(item.Id)) throw new InvalidOperationException("An added object needs a new a: identity.");
            changes = changes with { Added = changes.Added.Add(item.Id, item with { Transform = item.Transform.Validated() }) };
            if (outliner.Entries.GetValueOrDefault(like) is { } entry) outliner = outliner.Update([item.Id], _ => entry with { Label = null });
            foreach (var collision in collisions.Where(c => c.AttachedTo == item.Id))
            {
                changes = changes with { Collisions = changes.Collisions.Add(collision.Id, collision.Validated()) };
                if (outliner.Entries.GetValueOrDefault(like) is { } beside) outliner = outliner.Update([collision.Id], _ => beside with { Label = null });
            }
        }
        // Those that follow nothing: copies of loose ones.
        foreach (var collision in collisions.Where(c => c.AttachedTo is null)) changes = changes with { Collisions = changes.Collisions.Add(collision.Id, collision.Validated()) };
        if (outliner != (changes.Outliner ?? ProjectOutliner.Empty)) changes = changes with { Outliner = outliner };
        if (changes != Project.Changes) Execute(name, changes);
        return [.. added.Select(a => a.Item.Id)];
    }

    // The same object with another mesh: it keeps its id, so its openings, its folder and what points at
    // it stay. Boxes cut in it by hand stay where they are in the world.
    private static ChangeSet WithSwap(ChangeSet changes, string id, MeshSwap swap)
    {
        if (!changes.Added.TryGetValue(id, out var item) || item.Template is not null) throw new InvalidOperationException("Only a mesh of the project can be replaced.");
        if (swap.Mesh.Hash == 0 || string.IsNullOrWhiteSpace(swap.Mesh.Path)) throw new InvalidDataException("An added object requires a resource reference.");
        var at = swap.At.Validated(); bool other = item.Mesh.Hash != swap.Mesh.Hash; var edit = item.MeshEdit;
        if (edit is { Ops.IsDefaultOrEmpty: false } && (other || at != item.Transform))
        {
            if (other && edit.Ops.Any(op => op is not CutBoxOp)) throw new InvalidOperationException("A wall whose mesh was edited by hand cannot get another mesh.");
            edit = edit with { Ops = [.. edit.Ops.Select(op => op is not CutBoxOp cut ? op
                : cut.Link is { } link ? (changes.Added.TryGetValue(link.Piece, out var piece) ? piece.Transform : changes.Elements.TryGetValue(link.Piece, out var element) ? element.Transform : (PlacementTransform?)null) is { } stands ? link.Cut(stands, at, cut.Jambs) : cut
                : OpeningLink.Of("", item.Transform, cut, item.Transform).Cut(item.Transform, at, cut.Jambs) with { Link = null })] };
        }
        if (edit is not null && other) edit = edit with { Source = swap.Mesh, SourceFingerprint = null };
        if (swap.TopCut is { } end)
        {
            var ops = edit is { Ops.IsDefaultOrEmpty: false } ? edit.Ops : [];
            for (int i = ops.Length - 1; i >= 0; i--)
                if (WallHeight.IsTopCut(ops[i], swap.Box)) ops = !Pinned(ops, i) ? ops.RemoveAt(i) : throw new InvalidOperationException("A wall whose mesh was edited by hand cannot get another height.");
            if (end < swap.Box.Max.Z - .001f) ops = ops.Add(WallHeight.TopCut(swap.Box, end));
            edit = ops.IsEmpty ? null : (edit ?? new MeshEditDefinition(id, item.Name, swap.Mesh)) with { Ops = ops };
            if (edit is not null) MeshEdits.Validate(edit, swap.Mesh);
        }
        string plain = item.Mesh.Path[(item.Mesh.Path.LastIndexOf('\\') + 1)..], named = swap.Mesh.Path[(swap.Mesh.Path.LastIndexOf('\\') + 1)..];
        static string Stem(string file) => file.EndsWith(".mesh", StringComparison.OrdinalIgnoreCase) ? file[..^5] : file;
        // Project materials are for the slots of the mesh it had, and so is a destructible prop's behaviour.
        changes = changes with { Added = changes.Added.SetItem(id, item with { Mesh = swap.Mesh, Transform = at, MeshEdit = edit, Name = item.Name == Stem(plain) ? Stem(named) : item.Name,
            Materials = other ? [] : item.Materials, Physics = other ? null : item.Physics, StreamingDistance = other ? null : item.StreamingDistance }) };
        foreach (var collision in changes.Collisions.Values.Where(c => c.AttachedTo == id))
        {
            var whole = collision.Whole ?? (collision.Shapes.Length == 1 ? collision.Shapes[0] : null);
            // One shaped by hand is left alone.
            if (whole is null || !OpeningCollision.IsPlain(whole)) continue;
            var box = whole with { Position = swap.Box.Center, Size = System.Numerics.Vector3.Max(swap.Box.Size / 2, new(.02f)) };
            var shapes = OpeningCollision.Around(box, edit is null ? [] : edit.Ops.OfType<CutBoxOp>());
            changes = changes with { Collisions = changes.Collisions.SetItem(collision.Id, collision with { Transform = at, Shapes = shapes, Whole = shapes.Length == 1 && shapes[0] == box ? null : box }) };
        }
        return changes;
    }
}
