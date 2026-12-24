// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using System.Numerics;
using NCWE.Core.MeshEditing;

namespace NCWE.Core;

// Openings that belong to a window or a door (CutBoxOp.Link). Every edit passes through
// SettleOpenings before it becomes an undo step, so the opening follows its piece, and closes when
// the piece is deleted, in the same step, whichever tool made the edit.
public sealed partial class EditorDocument
{
    // Copies made together are paired again when the piece still fits its opening this closely (metres).
    private const float OpeningMatch = .005f;

    // The wall a piece has its opening in, or null.
    public string? WallOf(string piece) => Project.Changes.Added.Values.FirstOrDefault(w => Openings(w).Any(c => c.Link!.Piece == piece))?.Id;

    // The pieces that have an opening in this wall.
    public IReadOnlyList<string> OpeningPieces(string wall) => Project.Changes.Added.TryGetValue(wall, out var added)
        ? Openings(added).Select(c => c.Link!.Piece).Distinct(StringComparer.Ordinal).ToArray() : [];

    // The openings of these pieces: their wall, and the opening's box in the piece's mesh space.
    public IReadOnlyList<(string Wall, string Piece, OpeningLink Link)> OpeningsOf(IEnumerable<string> pieces)
    {
        var ids = pieces.ToHashSet(StringComparer.Ordinal);
        return [.. Project.Changes.Added.Values.SelectMany(w => Openings(w).Where(c => ids.Contains(c.Link!.Piece)).Select(c => (w.Id, c.Link!.Piece, c.Link!)))];
    }

    // Puts a piece in a wall and opens the wall for it: one undo step. The piece is new, or an object
    // already placed (it moves; an opening it had elsewhere closes). The cut is in the wall's mesh
    // space; `moves` are other objects moved along; a new piece may be an element (a working door),
    // and bring its collision. `beside` are the other modules of the wall it reaches: each is opened
    // too. Returns the wall's id (a game wall becomes a project copy) and the piece's.
    public (string Wall, string Piece) PlaceInWall(string wallId, AuthoredPlacement? created, string? pieceId, PlacementTransform at, CutBoxOp cut, string name, IReadOnlyDictionary<string, PlacementTransform>? moves = null,
        AuthoredElement? element = null, AuthoredCollision? collision = null, IReadOnlyCollection<(string Wall, CutBoxOp Cut)>? beside = null, string? insteadOf = null)
    {
        at = at.Validated();
        if ((created is null ? 0 : 1) + (pieceId is null ? 0 : 1) + (element is null ? 0 : 1) != 1) throw new ArgumentException("A new piece or a placed one, not both.");
        var opened = new List<(string Wall, CutBoxOp Cut)> { (wallId, cut) }; opened.AddRange(beside ?? []);
        if (opened.Any(o => o.Wall == pieceId)) throw new InvalidOperationException("A wall cannot be its own window.");
        var changes = Project.Changes;
        // A window in the place of another: that one goes, its opening closes.
        if (insteadOf is not null)
        {
            if (!changes.Added.ContainsKey(insteadOf) && !changes.Elements.ContainsKey(insteadOf)) throw new InvalidOperationException("Only a piece of the project can be exchanged.");
            changes = WithoutOpenings(changes, insteadOf);
            changes = changes with { Added = changes.Added.Remove(insteadOf), Elements = changes.Elements.Remove(insteadOf), Collisions = changes.Collisions.RemoveRange(changes.Collisions.Values.Where(c => c.AttachedTo == insteadOf).Select(c => c.Id).ToArray()) };
        }
        if (created is not null)
        {
            if (!created.Id.StartsWith("a:", StringComparison.Ordinal) || changes.Added.ContainsKey(created.Id)) throw new InvalidOperationException("An added object needs a new a: identity.");
            if (created.Mesh.Hash == 0 || string.IsNullOrWhiteSpace(created.Mesh.Path)) throw new InvalidDataException("An added object requires a resource reference.");
            var before = changes;
            changes = PlaceNewObjects(before, before with { Added = before.Added.Add(created.Id, created with { Transform = at }) });
            pieceId = created.Id;
        }
        else if (element is not null)
        {
            var validated = (element with { Transform = at }).Validated(); var before = changes;
            if (changes.Elements.ContainsKey(validated.Id)) throw new InvalidOperationException("An element with this identity already exists.");
            changes = PlaceNewObjects(before, before with { Elements = before.Elements.Add(validated.Id, validated) });
            pieceId = validated.Id;
        }
        else
        {
            changes = WithoutOpenings(changes, pieceId!);
            var all = new Dictionary<string, PlacementTransform>(moves ?? new Dictionary<string, PlacementTransform>()) { [pieceId!] = at };
            foreach (var (id, transform) in WithLinked(all))
            {
                var placed = RequireEditable(id); var validated = transform.Validated();
                if (placed.Transform != validated) changes = WithTransform(changes, placed, validated);
            }
        }
        if (collision is not null)
        {
            var validated = (collision with { AttachedTo = pieceId, Transform = at }).Validated(); var before = changes;
            changes = PlaceNewObjects(before, before with { Collisions = before.Collisions.Add(validated.Id, validated) });
        }
        string first = "";
        // It goes to the folder of the one it takes the place of.
        if (insteadOf is not null && (changes.Outliner ?? ProjectOutliner.Empty) is var tree && tree.Entries.GetValueOrDefault(insteadOf) is { } entry)
            changes = changes with { Outliner = tree.Update([pieceId!, .. changes.Collisions.Values.Where(c => c.AttachedTo == pieceId).Select(c => c.Id)], _ => entry with { Label = null }) };
        foreach (var (id, own) in opened)
        {
            (changes, string wall) = WithMeshEdit(changes, id); if (first.Length == 0) first = wall;
            var item = changes.Added[wall];
            var edit = item.MeshEdit ?? new MeshEditDefinition(wall, item.Name, item.Mesh);
            var linked = own with { Link = OpeningLink.Of(pieceId!, at, own, item.Transform) };
            var next = edit with { Ops = (edit.Ops.IsDefault ? [] : edit.Ops).Add(linked) };
            MeshEdits.Validate(next, item.Mesh);
            changes = changes with { Added = changes.Added.SetItem(wall, item with { MeshEdit = next }) };
        }
        Execute(name, WithLooseCollisions(changes, opened.Select(o => o.Wall)), placeNew: false);
        return (first, pieceId!);
    }

    // Where a wall and the box made for it stand, when they are not linked: the same place, to a rounding.
    private static bool Together(PlacementTransform a, PlacementTransform b) => Vector3.Distance(a.Position, b.Position) < .01f && MathF.Abs(Quaternion.Dot(a.Rotation, b.Rotation)) > .99998f && Vector3.Distance(a.Scale, b.Scale) < .01f;

    // The plain box made for a wall that stands in its very place without following it follows it from the
    // wall's first opening on: it opens and closes with the wall.
    private static ChangeSet WithLooseCollisions(ChangeSet changes, IEnumerable<string> walls)
    {
        foreach (string id in walls)
        {
            if (!changes.Added.TryGetValue(id, out var wall) || changes.Added.Values.Any(o => o.Id != id && Together(o.Transform, wall.Transform))) continue;
            foreach (var box in changes.Collisions.Values.Where(c => c.AttachedTo is null && c.Shapes.Length == 1 && OpeningCollision.IsPlain(c.Shapes[0]) && Together(c.Transform, wall.Transform)).ToArray())
                if (OpeningCollision.Around(box.Shapes[0], Openings(wall)) is var open && (open.Length != 1 || open[0] != box.Shapes[0]))
                    changes = changes with { Collisions = changes.Collisions.SetItem(box.Id, box with { AttachedTo = id }) };
        }
        return changes;
    }

    // The cuts of a wall in the axes of a collision that follows it from another place.
    private static CutBoxOp[] CutsIn(CutBoxOp[] cuts, PlacementTransform wall, PlacementTransform collision) =>
        Together(wall, collision) ? cuts : [.. cuts.Select(c => OpeningLink.Of("", wall, c, wall).Cut(wall, collision, c.Jambs))];

    // Keeps a piece's opening as an ordinary cut: from now on they move apart.
    public bool UnlinkOpening(string piece)
    {
        var changes = Project.Changes;
        foreach (var wall in changes.Added.Values.Where(w => Openings(w).Any(c => c.Link!.Piece == piece)))
            changes = changes with { Added = changes.Added.SetItem(wall.Id, WithOps(wall, [.. wall.MeshEdit!.Ops.Select(op => op is CutBoxOp { Link: { } link } cut && link.Piece == piece ? cut with { Link = null } : op)])) };
        if (changes == Project.Changes) return false;
        Execute("Unlink opening", changes, placeNew: false);
        return true;
    }

    private static IEnumerable<CutBoxOp> Openings(AuthoredPlacement wall) =>
        wall.MeshEdit is { Ops.IsDefaultOrEmpty: false } edit ? edit.Ops.OfType<CutBoxOp>().Where(c => c.Link is not null) : [];

    // A wall whose last opening closed is the plain mesh again.
    private static AuthoredPlacement WithOps(AuthoredPlacement wall, ImmutableArray<MeshEditOp> ops) => wall with { MeshEdit = ops.IsEmpty ? null : wall.MeshEdit! with { Ops = ops } };

    // Operations after a cut that name faces or vertices by number: moving the cut would renumber them.
    private static bool Pinned(ImmutableArray<MeshEditOp> ops, int cut)
    {
        for (int i = cut + 1; i < ops.Length; i++)
            if (ops[i] is not (CutBoxOp or AddTrianglesOp or TwoSidedOp { All: true } or UvSeamsOp or UvPinsOp)) return true;
        return false;
    }

    private static ChangeSet WithoutOpenings(ChangeSet changes, string piece)
    {
        foreach (var wall in changes.Added.Values.Where(w => Openings(w).Any(c => c.Link!.Piece == piece)))
        {
            var ops = wall.MeshEdit!.Ops;
            for (int i = ops.Length - 1; i >= 0; i--)
                if (ops[i] is CutBoxOp { Link: { } link } cut && link.Piece == piece)
                    ops = Pinned(ops, i) ? ops.SetItem(i, cut with { Link = null }) : ops.RemoveAt(i);
            changes = changes with { Added = changes.Added.SetItem(wall.Id, WithOps(wall, ops)) };
        }
        return changes;
    }

    private enum PieceState { Standing, Gone, Unknown }

    // Where a piece stands in a change set. A game object replaced by a project copy goes on as the
    // copy; one in a sector that is not loaded is unknown, and its opening is left alone.
    private (PieceState State, string Id, PlacementTransform At) PieceIn(ChangeSet changes, string id)
    {
        if (changes.Added.TryGetValue(id, out var added)) return (PieceState.Standing, id, added.Transform);
        if (changes.Elements.TryGetValue(id, out var element)) return (PieceState.Standing, id, element.Transform);
        if (!id.StartsWith("s:", StringComparison.Ordinal)) return (PieceState.Gone, id, default);
        if (changes.Modified.TryGetValue(id, out var edit) && edit.Deleted)
        {
            if (changes.Added.Values.FirstOrDefault(a => !a.Replaces.IsDefaultOrEmpty && a.Replaces.Contains(id)) is { } copy) return (PieceState.Standing, copy.Id, copy.Transform);
            if (changes.Elements.Values.FirstOrDefault(e => !e.Replaces.IsDefaultOrEmpty && e.Replaces.Contains(id)) is { } turned) return (PieceState.Standing, turned.Id, turned.Transform);
            return (PieceState.Gone, id, default);
        }
        if (edit?.Transform is { } moved) return (PieceState.Standing, id, moved);
        return PlacementOf(id) is { } original ? (PieceState.Standing, id, original.Transform) : (PieceState.Unknown, id, default);
    }

    private ChangeSet SettleOpenings(ChangeSet before, ChangeSet after)
    {
        if (ReferenceEquals(before.Added, after.Added) && ReferenceEquals(before.Elements, after.Elements) && ReferenceEquals(before.Modified, after.Modified)) return after;
        var walls = after.Added;
        foreach (var wall in after.Added.Values)
        {
            if (!Openings(wall).Any()) continue;
            var ops = wall.MeshEdit!.Ops;
            before.Added.TryGetValue(wall.Id, out var stood);
            for (int i = ops.Length - 1; i >= 0; i--)
            {
                if (ops[i] is not CutBoxOp { Link: { } link } cut) continue;
                if (stood is null)
                {
                    // A new wall (a copy, a paste, a prefab): its opening goes with the piece copied along.
                    if (PieceOfCopy(before, after, wall, cut, link) is not { } piece) { ops = ops.SetItem(i, cut with { Link = null }); continue; }
                    if (piece != link.Piece) ops = ops.SetItem(i, cut with { Link = link with { Piece = piece } });
                    continue;
                }
                var now = PieceIn(after, link.Piece);
                if (now.State == PieceState.Unknown) continue;
                bool pinned = Pinned(ops, i);
                if (now.State == PieceState.Gone) { ops = pinned ? ops.SetItem(i, cut with { Link = null }) : ops.RemoveAt(i); continue; }
                if (now.Id != link.Piece) ops = ops.SetItem(i, cut = cut with { Link = link = link with { Piece = now.Id } });
                var was = PieceIn(before, link.Piece);
                if (pinned || was.State == PieceState.Standing && was.At == now.At && stood.Transform == wall.Transform) continue;
                var moved = link.Cut(now.At, wall.Transform, cut.Jambs);
                if (!OpeningLink.Same(moved, cut, 1e-4f)) ops = ops.SetItem(i, moved);
            }
            if (ops != wall.MeshEdit.Ops) walls = walls.SetItem(wall.Id, WithOps(wall, ops));
        }
        return SettleCollisions(before, ReferenceEquals(walls, after.Added) ? after : after with { Added = walls });
    }

    // The box that follows a wall opens and closes with it. One whose shapes were edited by hand is left alone.
    private static ChangeSet SettleCollisions(ChangeSet before, ChangeSet after)
    {
        static CutBoxOp[] Cuts(AuthoredPlacement wall) => wall.MeshEdit is { Ops.IsDefaultOrEmpty: false } edit ? [.. edit.Ops.OfType<CutBoxOp>()] : [];
        if (ReferenceEquals(before.Added, after.Added)) return after;
        var collisions = after.Collisions;
        foreach (var collision in after.Collisions.Values)
        {
            if (collision.AttachedTo is not { } owner || !after.Added.TryGetValue(owner, out var wall) || !before.Added.TryGetValue(owner, out var stood) || ReferenceEquals(wall.MeshEdit, stood.MeshEdit)) continue;
            var cuts = CutsIn(Cuts(wall), wall.Transform, collision.Transform); var had = CutsIn(Cuts(stood), wall.Transform, collision.Transform);
            if (cuts.Length == 0 && had.Length == 0) continue;
            if (collision.Whole is null && collision.Shapes.Length != 1) continue;
            var whole = collision.Whole ?? collision.Shapes[0];
            if (!OpeningCollision.IsPlain(whole) || collision.Whole is not null && !collision.Shapes.SequenceEqual(OpeningCollision.Around(whole, had))) continue;
            var shapes = OpeningCollision.Around(whole, cuts);
            if (shapes.SequenceEqual(collision.Shapes)) continue;
            collisions = collisions.SetItem(collision.Id, collision with { Shapes = shapes, Whole = shapes.Length == 1 && shapes[0] == whole ? null : whole });
        }
        return ReferenceEquals(collisions, after.Collisions) ? after : after with { Collisions = collisions };
    }

    // The piece a new wall's opening belongs to: one that came with the wall and fits the opening,
    // else its own piece while no wall that stood before has it (modules that replace a wall share its
    // window; a game wall turned into the project's is no copy:
    // one piece may open several modules).
    private string? PieceOfCopy(ChangeSet before, ChangeSet after, AuthoredPlacement wall, CutBoxOp cut, OpeningLink link)
    {
        bool Fits(PlacementTransform at) => OpeningLink.Same(link.Cut(at, wall.Transform, cut.Jambs), cut, OpeningMatch);
        foreach (var item in after.Added.Values) if (item.Id != wall.Id && !before.Added.ContainsKey(item.Id) && Fits(item.Transform)) return item.Id;
        foreach (var item in after.Elements.Values) if (!before.Elements.ContainsKey(item.Id) && Fits(item.Transform)) return item.Id;
        var own = PieceIn(after, link.Piece);
        return own.State == PieceState.Standing && Fits(own.At) && (!wall.Replaces.IsDefaultOrEmpty || !after.Added.Values.Any(w => w.Id != wall.Id && before.Added.ContainsKey(w.Id) && Openings(w).Any(c => c.Link!.Piece == own.Id))) ? own.Id : null;
    }
}
