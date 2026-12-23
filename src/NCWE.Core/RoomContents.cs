// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using NCWE.Core.MeshEditing;

namespace NCWE.Core;

// What the editor knows of the things around a room: their boxes (game axes, null while a mesh is not
// loaded), which are hidden or locked, and which meshes are tiles.
public sealed record RoomScene(EditorDocument Document, Func<MeshReference, Bounds3?> Box, Func<string, (bool Floor, float Length, float Width)?> Tile)
{
    public Func<string, bool> Shown { get; init; } = _ => true;
    public Func<string, bool> Locked { get; init; } = _ => false;
}

// What goes with a room. Ids: what is selected with it. Along: what goes too without being selected (loose
// collisions, the shadow boxes over it, hidden or not). Copied: loose collisions of walls a neighbour keeps,
// for the copies of those walls. Left: what stays behind, and why (for a script: in English).
public sealed record RoomContents(IReadOnlyList<string> Ids, IReadOnlyList<string> Tiles, IReadOnlyList<string> Along, IReadOnlyList<(string Collision, string Wall)> Copied, IReadOnlyList<(string Id, string Name, string Why)> Left)
{
    // How far over its ceiling a room's shadow box may lie.
    private const float CoverReach = 2;

    // standing: every wall read on this floor, the neighbours' too.
    public static RoomContents Read(RoomScene scene, RoomShape room, IReadOnlyCollection<string> standing, float level, float top)
    {
        var document = scene.Document; var changes = document.Project.Changes;
        var own = room.Walls.Where(id => !room.Shared.Contains(id)).Concat(room.Behind).ToList();
        var ids = own.ToList(); var tiles = new List<string>(); var along = new List<string>(); var copied = new List<(string, string)>(); var left = new List<(string Id, string Name, string Why)>();
        var walls = standing.ToHashSet(StringComparer.Ordinal); var size = room.Max - room.Min;
        var theirs = room.Shared.SelectMany(document.OpeningPieces).ToHashSet(StringComparer.Ordinal); var ours = ids.SelectMany(document.OpeningPieces).ToHashSet(StringComparer.Ordinal);
        Solid? Of(string id) => changes.Added.TryGetValue(id, out var item) && scene.Box(item.Mesh) is { } box ? new(id, box, item.Transform) : null;
        Solid[] mine = [.. own.Select(Of).OfType<Solid>()], keptWalls = [.. room.Shared.Select(Of).OfType<Solid>()];
        // A door or a window stands in the wall, a picture on it.
        bool In(Solid[] of, Vector3 p) => of.Any(w => w.Holds(p, .01f, .3f));
        bool Level(float z) => z > level - .3f && z < top + .3f;

        foreach (var item in changes.Added.Values)
        {
            if (walls.Contains(item.Id)) continue;
            if (ours.Contains(item.Id) && scene.Shown(item.Id)) { ids.Add(item.Id); continue; }
            if (scene.Box(item.Mesh) is not { } mesh)
            {
                if (Level(item.Transform.Position.Z) && room.Near(item.Transform.Position, .15f)) left.Add((item.Id, item.Name, "its mesh is not loaded"));
                continue;
            }
            var (centre, half) = Around(mesh, item.Transform);
            if (IsCover(item, half, centre.Z > top))
            {
                float covers = centre.Z > level - .3f && centre.Z < top + CoverReach ? Over(room, mesh, item.Transform) : 0;
                if (covers >= .7f) (scene.Shown(item.Id) ? ids : along).Add(item.Id);
                else if (covers > .1f) left.Add((item.Id, item.Name, "a shadow box that covers more than this room"));
                continue;
            }
            if (scene.Tile(item.Mesh.Path) is var (floor, _, _))
            {
                if (!room.Contains(centre) || !(floor ? MathF.Abs(item.Transform.Position.Z - level) < .3f : item.Transform.Position.Z > level + 1.8f && item.Transform.Position.Z < top + .6f)) continue;
                if (scene.Shown(item.Id)) { tiles.Add(item.Id); ids.Add(item.Id); } else left.Add((item.Id, item.Name, "hidden"));
                continue;
            }
            if (centre.Z < level - .2f || centre.Z > top + .3f) continue;
            bool inside = In(mine, centre);
            if (!inside && !theirs.Contains(item.Id) && !room.Near(centre, .15f)) continue;
            if (!scene.Shown(item.Id)) left.Add((item.Id, item.Name, "hidden"));
            else if (theirs.Contains(item.Id) || !inside && WallFit.KindOf(item.Mesh.Path) is not null && In(keptWalls, centre)) left.Add((item.Id, item.Name, "in a wall the neighbour keeps"));
            // Not the hall the room is in.
            else if (half.X * 2 > size.X + 1 || half.Y * 2 > size.Y + 1) left.Add((item.Id, item.Name, "larger than the room"));
            else ids.Add(item.Id);
        }
        foreach (var element in changes.Elements.Values)
        {
            var p = element.Transform.Position; bool inside = Level(p.Z) && In(mine, p);
            if (!ours.Contains(element.Id) && !theirs.Contains(element.Id) && !inside && !(Level(p.Z) && room.Near(p, .15f))) continue;
            if (!scene.Shown(element.Id)) left.Add((element.Id, element.Name, "hidden"));
            else if (theirs.Contains(element.Id) || !inside && !ours.Contains(element.Id) && WallFit.KindOf(element.Properties.Resource ?? "") is not null && In(keptWalls, p)) left.Add((element.Id, element.Name, "in a wall the neighbour keeps"));
            else ids.Add(element.Id);
        }

        // Collisions that follow nothing: whose place they are in.
        Solid[] taken = [.. ids.Select(Of).OfType<Solid>()], rest = [.. walls.Where(id => !own.Contains(id) && !room.Shared.Contains(id)).Select(Of).OfType<Solid>()];
        foreach (var box in changes.Collisions.Values)
        {
            if (box.AttachedTo is { } owner && changes.Added.ContainsKey(owner)) continue;
            var (centre, half) = Extent(box);
            if (centre.X - half.X > room.Max.X + 1 || centre.X + half.X < room.Min.X - 1 || centre.Y - half.Y > room.Max.Y + 1 || centre.Y + half.Y < room.Min.Y - 1 || centre.Z - half.Z > top + CoverReach || centre.Z + half.Z < level - 1) continue;
            // Only what is by it: the samples are many.
            Solid[] By(Solid[] of) => [.. of.Where(s => s.Within(centre, half.Length() + .5f))]; Solid[] pieces = By(taken), kept = By(keptWalls), others = By(rest);
            int all = 0, here = 0, shared = 0, away = 0, within = 0; var on = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var p in Samples(box))
            {
                all++; if (Level(p.Z) && room.Contains(p)) within++;
                // In a piece itself first: walls back to back are within reach of each other.
                foreach (var (across, up) in new[] { (.002f, .002f), (.05f, .3f) })
                {
                    if (pieces.Any(s => s.Holds(p, across, up))) { here++; break; }
                    if (kept.FirstOrDefault(s => s.Holds(p, across, up)) is { } wall) { shared++; on[wall.Id] = on.GetValueOrDefault(wall.Id) + 1; break; }
                    if (others.Any(s => s.Holds(p, across, up))) { away++; break; }
                }
            }
            bool fits = half.X * 2 <= size.X + 1 && half.Y * 2 <= size.Y + 1;
            if (here * 2 >= all && here >= shared && here >= away || fits && within * 2 > all) { if (scene.Locked(box.Id)) left.Add((box.Id, box.Name, "locked")); else along.Add(box.Id); }
            else if (shared * 2 >= all) copied.Add((box.Id, on.MaxBy(w => w.Value).Key));
            else if (away * 2 < all && (here + shared + within) * 10 > all || own.Select(id => changes.Added[id].Transform.Position).Append(new(room.Inside, level)).Any(p => Meets(box, p with { Z = level }))) left.Add((box.Id, box.Name, "a collision that reaches past the room"));
        }
        foreach (string id in ids.Concat(along).Where(scene.Locked).Distinct()) left.Add((id, document.TryGetObject(id)?.Name ?? id, "locked"));
        return new([.. ids.Where(id => !scene.Locked(id)).Distinct()], tiles, [.. along.Where(id => !scene.Locked(id)).Distinct()], copied, [.. left.DistinctBy(l => l.Id)]);
    }

    // The collisions that follow nothing and are, for the most part, in the place of these pieces.
    public static IReadOnlyList<string> LooseOn(RoomScene scene, IEnumerable<string> pieces)
    {
        var changes = scene.Document.Project.Changes;
        Solid[] solids = [.. pieces.Select(id => changes.Added.TryGetValue(id, out var item) && scene.Box(item.Mesh) is { } box ? new Solid(id, box, item.Transform) : null).OfType<Solid>()];
        return [.. changes.Collisions.Values.Where(c => !(c.AttachedTo is { } owner && changes.Added.ContainsKey(owner)) && !scene.Locked(c.Id) && Samples(c).ToArray() is var at && at.Count(p => solids.Any(s => s.Holds(p, .05f, .3f))) * 2 >= at.Length).Select(c => c.Id)];
    }

    // An invisible box that only casts a shadow, to keep the sun out of a room.
    private static bool IsCover(AuthoredPlacement item, Vector3 half, bool over)
    {
        string name = item.Mesh.Path[(item.Mesh.Path.LastIndexOf('\\') + 1)..];
        return name.Contains("invisible", StringComparison.OrdinalIgnoreCase) && name.Contains("shadow", StringComparison.OrdinalIgnoreCase) || over && half.Z < .3f && item.Shadows is { Cast: "Always" };
    }

    // The part of a box, seen from above, that is over the room and what is right around it (0 to 1).
    private static float Over(RoomShape room, Bounds3 box, PlacementTransform at)
    {
        int over = 0;
        for (int i = -3; i <= 3; i++) for (int j = -3; j <= 3; j++)
            if (room.Near(at.Position + Vector3.Transform((box.Center + new Vector3(box.Size.X * i / 7, box.Size.Y * j / 7, 0)) * at.Scale, at.Rotation), 1)) over++;
        return over / 49f;
    }

    // A mesh's box where it stands.
    private sealed record Solid(string Id, Bounds3 Box, PlacementTransform At)
    {
        private readonly Quaternion _back = Quaternion.Inverse(At.Rotation);
        private readonly Vector3 _low = Vector3.Min(Box.Min * At.Scale, Box.Max * At.Scale), _high = Vector3.Max(Box.Min * At.Scale, Box.Max * At.Scale);
        public bool Within(Vector3 place, float reach) => Vector3.Distance(At.Position + Vector3.Transform((_low + _high) / 2, At.Rotation), place) < (_high - _low).Length() / 2 + reach;
        // Whether a place is in it, or within these metres of it.
        public bool Holds(Vector3 place, float across, float up)
        {
            var p = Vector3.Transform(place - At.Position, _back);
            return p.X >= _low.X - across && p.X <= _high.X + across && p.Y >= _low.Y - across && p.Y <= _high.Y + across && p.Z >= _low.Z - up && p.Z <= _high.Z + up;
        }
    }

    private static Vector3 Place(AuthoredCollision box, CollisionShape shape, Vector3 at) =>
        box.Transform.Position + Vector3.Transform((shape.Position + Vector3.Transform(shape.HalfExtents * at, shape.Rotation)) * box.Transform.Scale, box.Transform.Rotation);

    private static IEnumerable<Vector3> Samples(AuthoredCollision box)
    {
        foreach (var shape in box.Shapes)
            for (int i = -2; i <= 2; i++) for (int j = -2; j <= 2; j++) for (int k = -1; k <= 1; k++) yield return Place(box, shape, new(i * .45f, j * .45f, k * .8f));
    }

    private static (Vector3 Centre, Vector3 Half) Extent(AuthoredCollision box)
    {
        Vector3 low = new(float.PositiveInfinity), high = new(float.NegativeInfinity);
        foreach (var shape in box.Shapes)
            for (int i = 0; i < 8; i++) { var p = Place(box, shape, new((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1)); low = Vector3.Min(low, p); high = Vector3.Max(high, p); }
        return ((low + high) / 2, (high - low) / 2);
    }

    // Whether a collision is at a place on the floor, or right under it.
    private static bool Meets(AuthoredCollision box, Vector3 place) => box.Shapes.Any(shape => new Solid("", new(shape.Position - shape.HalfExtents, shape.Position + shape.HalfExtents), box.Transform).Holds(place, .1f, .5f));

    private static (Vector3 Centre, Vector3 Half) Around(Bounds3 box, PlacementTransform at)
    {
        var half = Vector3.Zero; var extent = box.Size / 2 * Vector3.Abs(at.Scale);
        foreach (var axis in new[] { Vector3.UnitX * extent.X, Vector3.UnitY * extent.Y, Vector3.UnitZ * extent.Z }) half += Vector3.Abs(Vector3.Transform(axis, at.Rotation));
        return (at.Position + Vector3.Transform(box.Center * at.Scale, at.Rotation), half);
    }
}
