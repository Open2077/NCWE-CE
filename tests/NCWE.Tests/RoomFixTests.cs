// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using NCWE.Core;
using NCWE.Core.MeshEditing;

// Rooms moved, dressed, raised and parted: what goes with a room, doorways that are part of a wall piece,
// pieces that stand on each other, and corridors that meet.
internal static class RoomFixTests
{
    private const string Kit = @"base\test\int_test_a_wall_a_l", Look = "_b.mesh";
    private const float Floor = 7, High = 4;
    private static readonly RoomPlan.Wall[] Sizes = [.. new[] { 3f, 2, 1 }.Select(l => new RoomPlan.Wall(l, -l, 0, .2f))];

    public static void Run(Action<bool, string> check)
    {
        var failed = new List<string>();
        void Item(string name, Action<Action<bool, string>, float> test)
        {
            foreach (float turn in new[] { 0f, 30, 200 })
                try { test((ok, what) => { if (!ok) throw new Exception(what); check(true, $"{name} ({turn}): {what}"); }, turn); }
                catch (Exception ex) { failed.Add($"{name} ({turn}): {ex.Message}"); Console.WriteLine($"FAIL {failed[^1]}"); }
        }
        Item("move", Move); Item("look", Dress); Item("height", Raise); Item("stacked", Stacked); Item("part", Part);
        if (failed.Count > 0) throw new Exception($"{failed.Count} room checks failed");
    }

    // A place of the test's own axes, turned and away from the origin.
    private sealed class Place(float turn)
    {
        public readonly Quaternion Spin = new EulerAngles(turn, 0, 0).ToQuaternion();
        public Vector3 At(float x, float y, float z = Floor) => new Vector3(100, 50, 0) + Vector3.Transform(new Vector3(x, y, z), Spin);
        public PlacementTransform Stand(float x, float y, float z = Floor, float more = 0) => new(At(x, y, z), Quaternion.Normalize(Spin * new EulerAngles(more, 0, 0).ToQuaternion()), Vector3.One);
        public Vector2 Flat(Vector3 p) => Vector3.Transform(p - new Vector3(100, 50, 0), Quaternion.Inverse(Spin)) is var v ? new(v.X, v.Y) : default;
        // Pieces of wall over a straight way, the room on its left, the wall's depth outside.
        public IEnumerable<WallPull.Wall> Run(string name, Vector2 from, Vector2 to, float piece = 2, float low = Floor, float top = Floor + High)
        {
            var way = Vector2.Normalize(to - from); int count = (int)MathF.Round(Vector2.Distance(from, to) / piece); float yaw = MathF.Atan2(-way.Y, -way.X) * 180 / MathF.PI;
            for (int i = 0; i < count; i++) { var p = from + way * piece * i; yield return new($"a:{name}{i}", Stand(p.X, p.Y, low, yaw), piece, -piece, 0, .2f, 0, false, top); }
        }
        public List<WallPull.Wall> Around(params Vector2[] corners) => [.. corners.SelectMany((c, i) => Run($"s{i}_", c, corners[(i + 1) % corners.Length]))];
    }

    private static Bounds3 WallBox(float length) => new(new(-length, 0, 0), new(0, .2f, High));
    private static AuthoredCollision Loose(string name, PlacementTransform at, params CollisionShape[] shapes) => new(AuthoredCollision.NewId(), name, at, [.. shapes]);

    // --- 1. Moving ------------------------------------------------------------------------------------------

    private static void Move(Action<bool, string> check, float turn)
    {
        var place = new Place(turn); var boxes = new Dictionary<ulong, Bounds3> { [200] = WallBox(2), [9] = new(new(-.5f, -.05f, 0), new(.5f, .05f, 2.1f)), [10] = new(new(-4, -3, 0), new(4, 3, .1f)), [11] = new(new(-1, -1, -.1f), new(1, 1, 0)), [12] = new(new(-.3f, -.3f, 0), new(.3f, .3f, 1)) };
        // Thick walls (0.4 m): the middle of a door in them is further from the room than what hangs on them.
        var own = place.Around(new(0, 0), new(6, 0), new(6, 4), new(0, 4)).Select(w => w with { At = w.At with { Scale = new(1, 2, 1) } }).ToList();
        // A neighbour on the right, against the wall at x = 6.
        var next = place.Run("n0_", new(6.4f, 0), new(10.4f, 0)).Concat(place.Run("n1_", new(10.4f, 0), new(10.4f, 4))).Concat(place.Run("n2_", new(10.4f, 4), new(6.4f, 4))).ToList();
        var walls = own.Concat(next).ToList();
        AuthoredPlacement Item(string id, ulong hash, PlacementTransform at, string path = @"base\test\thing.mesh") => new(id, id, new(hash, path), at);
        var inWall = Loose("in the place of a wall", own[0].At, CollisionShape.Box(WallBox(2).Size / 2, WallBox(2).Center));
        // Made apart: its own place, the middle of the wall.
        var apart = Loose("over a wall", place.Stand(2.97f + .03f, -.2f, Floor + 2), CollisionShape.Box(new(1, .15f, 2)));
        var floor = Loose("floor", place.Stand(3, 2, Floor - .1f), CollisionShape.Box(new(3, 2, .1f)));
        var shared = Loose("shared wall", own.First(w => w.Id == "a:s1_0").At, CollisionShape.Box(WallBox(2).Size / 2, WallBox(2).Center));
        var theirs = Loose("the neighbour's wall", next[^1].At, CollisionShape.Box(WallBox(2).Size / 2, WallBox(2).Center));
        var block = Loose("under the whole block", place.Stand(8, 2, Floor - .2f), CollisionShape.Box(new(12, 9, .1f)));
        var document = new EditorDocument(ProjectData.Create("Move"));
        document.AddBatch([.. walls.Select(w => Item(w.Id, 200, w.At, Kit + "200" + Look)), Item("a:tile", 11, place.Stand(1, 1)), Item("a:chair", 12, place.Stand(3, 2)),
            Item("a:door", 9, place.Stand(4, -.2f), @"base\test\some_door.mesh"), Item("a:gone", 12, place.Stand(4, 2)), Item("a:held", 12, place.Stand(2, 2)),
            Item("a:cover", 10, place.Stand(3, 2, Floor + High + .8f), @"base\test\box_invisible_shadows_on.mesh") with { Shadows = new("Always") }], [], [inWall, apart, floor, shared, theirs, block], "Room");
        var scene = new RoomScene(document, m => boxes[m.Hash], path => null) { Shown = id => id is not ("a:cover" or "a:gone"), Locked = id => id == "a:held" };
        var room = RoomShape.Find(walls, place.At(3, 2, Floor + .5f))!;
        check(room is not null && room.Shared.SetEquals(["a:s1_0", "a:s1_1"]), $"the wall between is shared: {string.Join(" ", room?.Shared ?? new HashSet<string>())}");
        var with = RoomContents.Read(scene, room!, [.. walls.Select(w => w.Id)], Floor, Floor + High); var all = with.Ids.Concat(with.Along).ToHashSet();
        check(all.Contains("a:chair"), "what stands in it goes");
        check(all.Contains(inWall.Id) && all.Contains(apart.Id) && all.Contains(floor.Id), "loose collisions in the place of its walls and floor go with it");
        check(all.Contains("a:door"), "a door in a thick wall goes with it");
        check(all.Contains("a:cover"), "the shadow box over its ceiling goes with it, hidden as it is");
        check(!all.Contains(theirs.Id) && !all.Contains(block.Id) && !all.Contains(shared.Id), "what is the neighbour's, or of the whole block, stays");
        check(with.Copied.Contains((shared.Id, "a:s1_0")), "the collision of a shared wall is copied with the wall");
        check(with.Left.Any(l => l.Id == block.Id) && with.Left.Any(l => l.Id == "a:gone") && with.Left.Any(l => l.Id == "a:held") && with.Left.All(l => l.Id != theirs.Id && !all.Contains(l.Id)), $"what stays behind is told: {string.Join(", ", with.Left.Select(l => l.Name + ": " + l.Why))}");
        // Moved as one step.
        var by = new Vector3(20, 0, 0); document.Reshape(all.ToDictionary(id => id, id => document.GetObject(id).Transform is var t ? t with { Position = t.Position + by } : default), [], [], [], "Move a room");
        var after = document.Project.Changes; check(Vector3.Distance(after.Collisions[inWall.Id].Transform.Position, after.Added[own[0].Id].Transform.Position) < .001f && after.Collisions[theirs.Id].Transform == theirs.Transform, "no invisible wall is left where it stood");
        document.Undo(); check(document.Project.Changes.Collisions[inWall.Id].Transform.Position == inWall.Transform.Position, "one undo takes it back");
    }

    // --- 2. Another look ------------------------------------------------------------------------------------

    private static IEnumerable<(Vector3, Vector3, Vector3)> Sheet(float x0, float x1, float z0, float z1)
    {
        Vector3 P(float x, float z) => new(x, .1f, z);
        yield return (P(x0, z0), P(x1, z0), P(x1, z1)); yield return (P(x0, z0), P(x1, z1), P(x0, z1));
    }

    private static void Dress(Action<bool, string> check, float turn)
    {
        const string door = @"base\test\int_test_a_wall_door_single_a_l200_b.mesh", plain = @"base\test\int_test_a_wall_a_l200_b.mesh"; var box = WallBox(2);
        (Vector3, Vector3, Vector3)[] full = [.. Sheet(-2, 0, 0, High)], gap = [.. Sheet(-2, -1.5f, 0, High), .. Sheet(-.5f, 0, 0, High), .. Sheet(-1.5f, -.5f, 2.2f, High)], slit = [.. Sheet(-2, -.05f, 0, High)];
        var hole = WallModule.Holes(gap, box);
        check(hole.Count == 1 && MathF.Abs(hole[0].Left + 1.5f) < .11f && MathF.Abs(hole[0].Right + .5f) < .11f && hole[0].Bottom < .11f && MathF.Abs(hole[0].Top - 2.2f) < .11f, $"the doorway of a piece is read from its mesh: {string.Join(" ", hole)}");
        check(WallModule.Holes(full, box).Count == 0 && WallModule.Holes(slit, box).Count == 0, "a full piece has none, nor one a little short at its end");
        check(WallModule.IsOpen(plain, hole) && WallModule.IsOpen(door, []) && !WallModule.IsOpen(plain, []) && WallModule.IsOpen(@"base\test\x_wall_window_a_l300.mesh", []) && !WallModule.IsOpen(@"base\test\x_wall_outdoor_a_l300.mesh", []), "told by the mesh or by the name");
        // Three metres, a door of two, one metre: in one line.
        var place = new Place(turn); var paths = new Dictionary<string, string>(); var run = new List<WallPull.Wall>(); float x = 0;
        foreach (var (id, length, path) in new[] { ("a:l", 3f, Kit + "300" + Look), ("a:door", 2f, door), ("a:r", 1f, Kit + "100" + Look) }) { x += length; run.Add(new(id, place.Stand(x, 0), length, -length, 0, .2f, 0, false, Floor + High)); paths[id] = path; }
        var kept = run.Where(w => WallModule.IsOpen(paths[w.Id], [])).Select(w => w.Id).ToHashSet();
        WallPull.Wall S(float l) => new("", default, l, -l, 0, .2f, 0, false);
        var same = WallRefit.Walls(run, [S(1), S(2), S(3)], 1, kept);
        check(same.Missing == 0 && !same.Swaps.ContainsKey("a:door") && !same.Dropped.Contains("a:door") && same.Swaps.ContainsKey("a:l") && same.Swaps.ContainsKey("a:r"), "the doorway keeps its piece, the walls beside it change");
        var laid = WallRefit.Walls(run, [S(1)], 1, kept); var pieces = laid.Swaps.Values.Select(s => s.At).Concat(laid.Added.Select(a => a.At)).Select(a => place.Flat(a.Position).X).Order().ToArray();
        check(laid.Missing == 0 && pieces.Length == 4 && pieces.Zip([1f, 2, 3, 6]).All(p => MathF.Abs(p.First - p.Second) < .01f), $"nor is it built over when the walls are laid again: {string.Join(" ", pieces)}");
        check(WallModule.InLook(door, @"base\test\int_test_a_wall_a_l300_c.mesh") == @"base\test\int_test_a_wall_door_single_a_l200_c.mesh" && WallModule.InLook(door, @"base\other\int_new_wall_a_l300.mesh") == @"base\other\int_new_wall_door_single_a_l200.mesh", "the same doorway in the other look is looked for by its name");
    }

    // --- 3. Another height ----------------------------------------------------------------------------------

    private static void Raise(Action<bool, string> check, float turn)
    {
        var place = new Place(turn); float top = Floor + High; var run = new[] { ("a:l", 3f), ("a:door", 2f), ("a:r", 1f) }; float x = 0; var pieces = new List<WallHeight.Piece>();
        foreach (var (id, length) in run) { x += length; pieces.Add(new(id, new(id, place.Stand(x, 0), length, -length, 0, .2f, 0, false, top), Floor, top, top, id == "a:door", id == "a:door" ? Floor + 2.2f : null)); }
        var low = WallHeight.For(pieces, Floor, Floor + 3.2f);
        check(low.TooLow is null && MathF.Abs(low.Tall["a:l"] - 3.2f) < .001f && !low.Tall.ContainsKey("a:door") && low.Cut.TryGetValue("a:door", out var cut) && MathF.Abs(cut!.Value - Floor - 3.2f) < .001f && low.Fill.Count == 0, "lower: walls shrink, the piece with the doorway is cut off at the top and not squashed");
        var up = WallHeight.For(pieces, Floor, Floor + 4.6f);
        check(up.TooLow is null && MathF.Abs(up.Tall["a:r"] - 4.6f) < .001f && !up.Tall.ContainsKey("a:door") && up.Fill.Count == 1 && up.Fill[0].On == "a:door" && MathF.Abs(up.Fill[0].From - top) < .001f && MathF.Abs(up.Fill[0].Tall - .6f) < .001f, "higher: a plain piece goes on it");
        check(WallHeight.For(pieces, Floor, Floor + 2).TooLow == "a:door", "not lower than its doorway");
        // With the piece that was put on it: raised again, then lowered under it.
        List<WallHeight.Piece> stacked = [.. pieces, new("a:on", new("a:on", place.Stand(5, 0, top), 2, -2, 0, .2f, 0, false, top + .6f), top, top + .6f, top + .6f, false)];
        var more = WallHeight.For(stacked, Floor, Floor + 5); var less = WallHeight.For(stacked, Floor, Floor + 3.5f);
        check(MathF.Abs(more.Tall["a:on"] - 1) < .001f && more.Fill.Count == 0 && !more.Cut.ContainsKey("a:door") && less.Dropped.SequenceEqual(["a:on"]) && less.Cut.ContainsKey("a:door"), "and that piece grows, or goes, with the next height");

        var pillar = new Bounds3(new(-.2f, -.2f, 0), new(.2f, .2f, High)); var at = place.Stand(2, 2); var spans = WallHeight.Span(at, pillar, Floor, top, Floor + 3.2f);
        check(spans is { } s && MathF.Abs(s.Scale.Z - .8f) < .001f && s.Position == at.Position && s.Scale.X == 1, "a pillar from the floor to the ceiling goes along");
        check(WallHeight.Span(at, new(new(-.2f, -.2f, 0), new(.2f, .2f, 2)), Floor, top, Floor + 3.2f) is null, "a cupboard does not");
        // One box, and one put together around a doorway: two jambs and what is over it.
        var single = WallHeight.Collision(Loose("wall", place.Stand(3, 0), CollisionShape.Box(WallBox(3).Size / 2, WallBox(3).Center)), top, Floor + 3.2f);
        check(single is { } one && MathF.Abs(one.Shapes[0].Position.Z + one.Shapes[0].Size.Z - 3.2f) < .001f && MathF.Abs(one.Shapes[0].Position.Z - one.Shapes[0].Size.Z) < .001f, "a loose collision follows its wall");
        var framed = Loose("door wall", place.Stand(5, 0), CollisionShape.Box(new(.25f, .1f, 2), new(-1.75f, .1f, 2)), CollisionShape.Box(new(.25f, .1f, 2), new(-.25f, .1f, 2)), CollisionShape.Box(new(.5f, .1f, .9f), new(-1, .1f, 3.1f)));
        var lower = WallHeight.Collision(framed, top, Floor + 3.2f)!; var over = lower.Shapes[2];
        check(lower.Shapes.Length == 3 && MathF.Abs(over.Position.Z - over.Size.Z - 2.2f) < .001f && MathF.Abs(over.Position.Z + over.Size.Z - 3.2f) < .001f, "and one with a doorway keeps the way through as high as it was");

        // In the document: cut off, with its opening of the same size, and whole again.
        var document = new EditorDocument(ProjectData.Create("Height")); var box = WallBox(2); var mesh = new MeshReference(7, @"base\7.mesh"); var stand = place.Stand(2, 0);
        document.AddBatch([new("a:door", "door", mesh, stand)], [], [Loose("c", stand, CollisionShape.Box(box.Size / 2, box.Center)) with { AttachedTo = "a:door" }], "Wall");
        void To(float end) => document.Reshape(new Dictionary<string, PlacementTransform>(), [], [], [], "Change the height", new Dictionary<string, MeshSwap> { ["a:door"] = new(mesh, stand, box, end) });
        AuthoredPlacement Now() => document.Project.Changes.Added["a:door"]; float Tall() => WallHeight.TopOf(box, Now().MeshEdit); float Solid() => document.Project.Changes.Collisions.Values.Single().Shapes.Max(s => s.Position.Z + s.Size.Z);
        To(3.2f); check(MathF.Abs(Tall() - 3.2f) < .001f && Now().Transform.Scale == Vector3.One && MathF.Abs(Solid() - 3.2f) < .001f, $"cut off at 3.2 m, not squashed, its collision too: {Tall()} {Solid()}");
        To(3.5f); check(MathF.Abs(Tall() - 3.5f) < .001f && Now().MeshEdit!.Ops.Length == 1 && MathF.Abs(Solid() - 3.5f) < .001f, "another height takes the place of the first");
        To(float.PositiveInfinity); check(Now().MeshEdit is null && MathF.Abs(Solid() - High) < .001f, "and whole again it is the plain mesh");
    }

    // --- 4. Pieces that stand on each other -----------------------------------------------------------------

    private static void Stacked(Action<bool, string> check, float turn)
    {
        var place = new Place(turn); var middle = place.At(3, 2, Floor + .5f); Vector2 a = new(0, 0), b = new(6, 0), c = new(6, 4), d = new(0, 4);
        List<WallPull.Wall> three = [.. place.Run("s1_", b, c), .. place.Run("s2_", c, d), .. place.Run("s3_", d, a)];
        var sill = place.Run("sill", a, b, low: Floor, top: Floor + .9f).ToList(); var upper = place.Run("up", a, b, low: Floor + 2.4f).ToList();
        WallStack.Other Window(float x) => new(new(new(-1, 0, 0), new(1, .1f, 1.5f)), place.Stand(x, -.15f, Floor + .9f));
        WallStack.Other[] windows = [Window(1), Window(3), Window(5)];
        // Without a sill that is called a wall: the windows alone say that nobody walks through.
        var standing = WallStack.Standing([.. three, .. upper, .. sill], Floor, windows); var room = RoomShape.Find(standing, middle);
        check(room is not null && upper.Concat(sill).All(w => room.Walls.Contains(w.Id)) && room.Shared.Count == 0 && room.Behind.Count == 0, $"sill, window and what is over it are one wall: {room?.Walls.Count} of {three.Count + 6}, {room?.Behind.Count} behind");
        check(room!.Walls.Max(id => standing.First(w => w.Id == id).Top) == Floor + High, "up to the ceiling");
        var high = place.Run("half", a, b, low: Floor + .88f).ToList();
        check(RoomShape.Find(WallStack.Standing([.. three, .. high], Floor, []), middle) is not null, "a piece nobody can walk under closes the room");
        check(RoomShape.Find(WallStack.Standing([.. three, .. upper], Floor, []), middle) is null, "a beam over an open way does not");
        // Pulled as one: what stands on a sill goes with it, and the stacked walls that end there grow.
        var floor = standing.Select(w => w.Id).ToHashSet(); IReadOnlyList<IReadOnlyList<WallPull.Size>> kits = [[new(2, -2), new(1, -1)]];
        var pulled = WallPull.Pull(standing, upper[0].Id, -1, kits, floor)!; var side = WallPull.Pull(standing, three.First(w => w.Id.StartsWith("a:s1_")).Id, -1, kits, floor)!;
        check(pulled.Side.ToHashSet().SetEquals(sill.Concat(upper).Select(w => w.Id)) && pulled.Distance != 0, $"pulled as one wall: {pulled.Side.Count} pieces, {pulled.Distance} m");
        check(side.Distance != 0 && side.Added.Any(p => MathF.Abs(p.At.Position.Z - Floor - 2.4f) < .01f) && side.Added.Any(p => MathF.Abs(p.At.Position.Z - Floor) < .01f), $"every piece of a stacked wall follows the one it ends at: {string.Join(" ", side.Added.Select(p => p.At.Position.Z))}");
        check(new[] { upper[0].Id, sill[0].Id }.All(id => MathF.Abs(WallStack.LevelOf([.. three, .. upper, .. sill], id, windows) - Floor) < .001f), "and belongs to its floor");
        // The storey above stands on these walls, and is not of this room.
        var full = place.Around(a, b, c, d); var above = full.Select(w => w with { Id = w.Id + "up", At = w.At with { Position = w.At.Position + new Vector3(0, 0, High) }, Top = Floor + 2 * High }).ToList();
        check(WallStack.Standing([.. full, .. above], Floor, []).Count == full.Count && WallStack.Standing([.. full, .. above], Floor + High, []).Select(w => w.Id).ToHashSet().SetEquals(above.Select(w => w.Id)), "the walls of the next storey are not of this one");
        // Another height: only what is on top changes.
        WallHeight.Piece Of(WallPull.Wall w) => new(w.Id, w, w.At.Position.Z, w.Top, w.Top, false);
        var plan = WallHeight.For([.. standing.Select(Of)], Floor, Floor + 3.4f);
        check(plan.TooLow is null && upper.All(w => MathF.Abs(plan.Tall[w.Id] - 1) < .001f) && !sill.Any(w => plan.Tall.ContainsKey(w.Id)) && three.All(w => MathF.Abs(plan.Tall[w.Id] - 3.4f) < .001f), "another height changes the piece over the window, not the sill");
        check(WallHeight.For([.. standing.Select(Of)], Floor, Floor + 2.4f).TooLow is { } held && upper.Any(w => w.Id == held), "nor lower than the window");
    }

    // --- 5. Rooms parted ------------------------------------------------------------------------------------

    private static void Part(Action<bool, string> check, float turn)
    {
        // Two corridors two metres wide that meet at a corner.
        var place = new Place(turn); var walls = place.Around(new(0, 0), new(8, 0), new(8, 2), new(2, 2), new(2, 8), new(0, 8)); Vector3 one = place.At(6, 1, Floor + .5f), two = place.At(1, 6, Floor + .5f);
        var whole = RoomShape.Find(walls, one)!; check(whole.Contains(two) && whole.Dividers.Count == 0, "two corridors that meet are one room");
        var lines = RoomShape.Splits(walls, whole);
        check(lines.Count == 2 && lines.All(l => Vector2.Distance(l.A, l.B) is > 1.8f and < 2.5f), $"it can be parted at its inner corner, two ways: {string.Join(" ", lines.Select(l => $"{place.Flat(new(l.A, 0))}-{place.Flat(new(l.B, 0))}"))}");
        foreach (var (from, to) in lines)
        {
            var divider = new RoomDivider(RoomDivider.NewId(), from, to, Floor); var first = RoomShape.Find(walls, one, [divider]); var second = RoomShape.Find(walls, two, [divider]);
            check(first is not null && second is not null && !first.Contains(two) && !second.Contains(one) && first.Area > 8 && second.Area > 8, $"a line makes them two: {first?.Area} {second?.Area}");
            check(first!.Dividers.SequenceEqual([divider.Id]) && second!.Dividers.SequenceEqual([divider.Id]) && MathF.Abs(first.Area + second.Area - whole.Area) < 1, "each knows the line, and nothing between them is lost");
            // A tile right on the line is of one of them.
            var on = new Vector3((from + to) / 2, Floor + .5f); check(first.Contains(on) != second!.Contains(on), "what stands on the line is of one of them");
            check(first.Walls.Intersect(second.Walls).All(id => first.Shared.Contains(id)) && first.Walls.Union(second.Walls).Count() == walls.Count, "a wall that goes on past the line is shared");
            check(RoomShape.Find(walls, one, [divider with { Level = Floor + 4 }])!.Contains(two), "a line on another floor parts nothing here");
        }
        // A wall pulled away since: the line goes on to it; one that is over the line ends it.
        var wide = place.Around(new(0, 0), new(8, 0), new(8, 2), new(2, 2), new(2, 8), new(0, 8)).Select(w => w.Id.StartsWith("a:s0_") ? w with { At = w.At with { Position = w.At.Position - place.At(0, 1, 0) + place.At(0, 0, 0) } } : w).ToList();
        wide.AddRange(place.Run("e0_", new(8, -1), new(8, 0), 1)); wide.AddRange(place.Run("e1_", new(0, 0), new(0, -1), 1));
        var across = lines.Select(l => (l.A, l.B)).OrderBy(l => MathF.Abs(place.Flat(new(l.A, 0)).X - place.Flat(new(l.B, 0)).X)).First();
        check(RoomShape.Find(wide, one) is not null && !RoomShape.Find(wide, one, [new(RoomDivider.NewId(), across.A, across.B, Floor)])!.Contains(two), "a line goes on to a wall that was pulled away");
        // Moved, copied and deleted with its room.
        var lined = new EditorDocument(ProjectData.Create("Lines")); lined.AddBatch(walls.Select(w => new AuthoredPlacement(w.Id, w.Id, new(200, Kit + "200" + Look), w.At)), [], [], "Walls"); string line = lined.AddRoomDivider(new(RoomDivider.NewId(), lines[0].A, lines[0].B, Floor));
        lined.DuplicateMany([walls[0].Id], null, [lined.RoomDividers[line] with { Id = RoomDivider.NewId() }]); check(lined.RoomDividers.Count == 2, "a copy of a room has its line"); lined.Undo();
        lined.Reshape(new Dictionary<string, PlacementTransform>(), [], [], [Loose("copy", walls[0].At, CollisionShape.Box(Vector3.One))], "Move", dividers: [lined.RoomDividers[line] with { Level = Floor + 1 }]);
        check(lined.RoomDividers.Count == 1 && lined.RoomDividers[line].Level == Floor + 1 && lined.Project.Changes.Collisions.Count == 1, "a room that moves takes it along, with copies of loose collisions");
        lined.DeleteMany([walls[0].Id], [line]); check(lined.RoomDividers.Count == 0 && lined.Project.Changes.RoomDividers is null, "and it goes with the room");
        // Kept in the project.
        var document = new EditorDocument(ProjectData.Create("Part")); string plain = System.Text.Json.JsonSerializer.Serialize(document.Project, ProjectStorage.JsonOptions); var before = document.Project;
        string kept = document.AddRoomDivider(new(RoomDivider.NewId(), lines[0].A, lines[0].B, Floor));
        string file = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".ncwe");
        try
        {
            ProjectStorage.WriteAtomic(file, document.Project); check(new EditorDocument(ProjectStorage.Read(file)).RoomDividers[kept] == document.RoomDividers[kept], "saved with the project and read again");
        }
        finally { File.Delete(file); }
        var delta = ProjectDelta.Between(before, document.Project); check(!plain.Contains("RoomDividers") && !delta.IsEmpty && delta.Count == 1 && delta.ApplyTo(before).Changes.RoomDividers!.ContainsKey(kept) && ProjectDelta.Between(document.Project, before).ApplyTo(document.Project).Changes.RoomDividers is null, "sent to others, and not written when there is none");
        document.RemoveRoomDividers([kept]); check(document.RoomDividers.Count == 0, "joined again"); document.Undo(); check(document.RoomDividers.ContainsKey(kept), "with an undo");
    }
}
