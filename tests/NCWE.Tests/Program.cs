// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json.Nodes;
using NCWE.Core;
using NCWE.Core.MeshEditing;
using NCWE.Mcp;

static void Check(bool condition, string scenario)
{
    if (!condition) throw new Exception(scenario);
    Console.WriteLine($"PASS {scenario}");
}

// Two parts that can run at the same time: "rooms" and "rest".
if (args is ["rooms"]) { RoomFixTests.Run(Check); return; }

var sector = new ResourceIdentity(0xabcd, @"base\sample.streamingsector", "sample");
SourcePlacement Mesh(int n) => new(new(sector, n, n, -1, (ulong)n + 1, "worldMeshNode", 4, 0),
    $"Lamp {n}", new(42, @"base\lamp.mesh"), new(new(n, 0, 0), Quaternion.Identity, Vector3.One),
    PlacementSupport.NodeTransform) { Occluder = new("Default") };
var doc = new EditorDocument(ProjectData.Create("Restore"));
var snapshot = new SectorSnapshot(sector, 4, 1, "exterior", [Mesh(0), Mesh(1), Mesh(2), Mesh(3)], []);
doc.Attach(snapshot);
var ids = snapshot.Placements.Select(p => p.Id).ToArray();
var moved = new PlacementTransform(new(10, 0, 0), Quaternion.Identity, Vector3.One);
doc.TransformMany(new Dictionary<string, PlacementTransform> { [ids[1]] = moved });
doc.DeleteMany(ids.Take(3));
var (total, items) = doc.ListDeleted("ABCD", "mesh", "lamp", 1);
Check(total == 3 && items.Single().Id == ids[0] && doc.ListDeleted(name: "missing").Total == 0, "filtered and capped list");

var reopened = new EditorDocument(doc.Project);
Check(reopened.ListDeleted("sample").Total == 3 && reopened.Undelete([ids[0]]).Single().Status == "restored"
    && reopened.ListDeleted().Total == 2, "restore without loaded geometry");

reopened.ReadOnly = true;
try { reopened.Undelete([ids[1]]); throw new Exception("Viewer could edit"); }
catch (InvalidOperationException) { Check(reopened.ListDeleted().Total == 2, "read-only session"); }

var changes = doc.Project.Changes;
var actor = new SourceAnchor(sector, 3, 3, -1, 4, "worldCollisionNode", 4, 0);
var deletion = new PlacementEdit(actor, Deleted: true) { DisabledShapes = [1] };
var collision = new EditorDocument(doc.Project with
{
    Changes = changes with { Modified = changes.Modified.Add(actor.ObjectId, deletion) }
});
collision.RestoreMany([actor.ObjectId]);
Check(collision.Project.Changes.Modified[actor.ObjectId] == (deletion with { Deleted = false }), "keep disabled shapes");

var results = doc.Undelete([ids[0], ids[1], ids[0], "unknown", ids[3]]);
Check(results.Select(r => r.Status).SequenceEqual(["restored", "restored", "not_found", "not_deleted"]), "mixed batch");
var edits = doc.Project.Changes.Modified;
Check(!edits.ContainsKey(ids[0]) && edits[ids[1]].Transform == moved && !edits[ids[1]].Deleted
    && edits[ids[2]].Deleted, "preserve movement and unrelated deletion");
Check(doc.Undelete([ids[0]]).Single().Status == "not_deleted", "already restored");
doc.Undo();
Check(doc.ListDeleted().Total == 3, "one undo after no-op");
doc.Redo();
Check(doc.ListDeleted().Items.Single().Id == ids[2], "redo batch");

var copy = doc.SetOccluder(ids[3], new("None"));
doc.RestoreMany([ids[3]]);
Check(doc.ListDeleted().Items.Any(i => i.ReplacedBy == copy) &&
    doc.Undelete([ids[3]]).Single() == new UndeleteResult(ids[3], "replaced", copy), "protect replacement");
Check(doc.RestoreOriginal([copy]).Single() == ids[3] && !doc.Project.Changes.Added.ContainsKey(copy)
    && doc.Project.Changes.Modified[ids[2]].Deleted, "restore original only");
doc.Undo();
Check(doc.Project.Changes.Added.ContainsKey(copy), "undo original restore");
doc.Redo();
Check(!doc.Project.Changes.Added.ContainsKey(copy), "redo original restore");

var studio = new RecordingStudio();
var catalog = new ToolCatalog(studio, new());
var tools = catalog.ListJson();
foreach (var (name, op) in new[] { ("list_deleted", "api.deleted"), ("undelete", "api.undelete"), ("restore_original", "api.restore") })
{
    var tool = tools.Single(t => (string?)t!["name"] == name)!;
    var input = name == "list_deleted" ? new JsonObject { ["limit"] = 1 } : new JsonObject { ["ids"] = new JsonArray(ids[0]) };
    await catalog.CallAsync(name, input, default);
    Check((bool)tool["annotations"]!["readOnlyHint"]! == (name == "list_deleted")
        && (bool)tool["annotations"]!["destructiveHint"]! == (name == "restore_original")
        && studio.Operation == op && JsonNode.DeepEquals(input, studio.Input), $"discover and forward {name}");
}

// An opening belongs to its window: it follows the window, closes with it, and is copied with it.
{
    var wallAt = new PlacementTransform(new(-2210.5f, 1840.25f, 12), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, .7f), new(1, 1, 1.5f));
    var windowAt = new PlacementTransform(wallAt.Position + new Vector3(0, 0, 1), wallAt.Rotation, Vector3.One);
    AuthoredPlacement New(string id, ulong mesh, PlacementTransform at) => new(id, id, new(mesh, $@"base\{mesh}.mesh"), at);
    var house = new EditorDocument(ProjectData.Create("Openings"));
    house.AddBatch([New("a:wall", 7, wallAt), New("a:other", 7, wallAt with { Position = wallAt.Position + new Vector3(30, 0, 0) })], [], [], "Walls");
    ImmutableArray<MeshEditOp> Ops(string id) => house.Project.Changes.Added[id].MeshEdit?.Ops ?? [];
    CutBoxOp Cut(string id) => Ops(id).OfType<CutBoxOp>().Single();
    // The opening's centre in the world (game axes).
    Vector3 Where(string id) => Coordinates.ViewToGame(Vector3.Transform(Cut(id).Center, house.Project.Changes.Added[id].Transform.ViewMatrix));
    bool Near(Vector3 a, Vector3 b) => Vector3.Distance(a, b) < .002f;
    Matrix4x4.Invert(wallAt.ViewMatrix, out var toWall);
    var local = Vector3.Transform(Coordinates.GameToView(windowAt.Position), toWall);
    var box = new CutBoxOp(local, Quaternion.Identity, new(.6f, .5f, .3f));

    house.PlaceInWall("a:wall", New("a:window", 9, windowAt), null, windowAt, box, "Place window");
    Check(house.WallOf("a:window") == "a:wall" && OpeningLink.Same(Cut("a:wall"), box, 1e-4f) && Near(Where("a:wall"), windowAt.Position), "opening made for a window");
    house.Undo();
    Check(!house.Project.Changes.Added.ContainsKey("a:window") && house.Project.Changes.Added["a:wall"].MeshEdit is null, "window and opening are one undo step");
    house.Redo();

    var kept = Cut("a:wall");
    house.RenameObject("a:window", "Window 1");
    Check(ReferenceEquals(Cut("a:wall"), kept), "an unrelated edit leaves the opening alone");
    var slid = windowAt with { Position = windowAt.Position + new Vector3(.4f, .3f, .2f) };
    house.Transform("a:window", slid);
    Check(Near(Where("a:wall"), slid.Position), "opening follows the window");
    house.Transform("a:window", slid with { Scale = new(2, 1, 1) });
    Check(MathF.Abs(Cut("a:wall").HalfSize.X - 1.2f) < 1e-3f && MathF.Abs(Cut("a:wall").HalfSize.Y - .5f) < 1e-3f, "opening is resized with the window");
    house.Undo(); house.Undo();
    Check(Near(Where("a:wall"), windowAt.Position), "undo brings the opening back");

    var step = new Vector3(5, -3, 0);
    kept = Cut("a:wall");
    house.TransformMany(new Dictionary<string, PlacementTransform> { ["a:wall"] = wallAt with { Position = wallAt.Position + step }, ["a:window"] = windowAt with { Position = windowAt.Position + step } });
    Check(ReferenceEquals(Cut("a:wall"), kept), "wall and window moved together keep the same cut");
    house.Undo();

    var copies = house.DuplicateMany(["a:wall", "a:window"]);
    Check(house.WallOf(copies[1]) == copies[0] && house.WallOf("a:window") == "a:wall", "copied wall opens for the copied window");
    house.Transform("a:window", slid);
    Check(Near(Where("a:wall"), slid.Position) && Near(Where(copies[0]), windowAt.Position), "each window moves its own opening");
    house.Undo(); house.Undo();
    var alone = house.DuplicateMany(["a:wall"]).Single();
    Check(Ops(alone).Single() is CutBoxOp { Link: null } && house.WallOf("a:window") == "a:wall", "a wall copied alone keeps a plain opening");
    house.Undo();

    var file = System.Text.Json.JsonSerializer.Deserialize<ProjectData>(System.Text.Json.JsonSerializer.Serialize(house.Project, ProjectStorage.JsonOptions), ProjectStorage.JsonOptions)!;
    EditorDocument.ValidateProject(file);
    Check(file.Changes.Added["a:wall"].MeshEdit!.Ops.Single() is CutBoxOp { Link.Piece: "a:window" }, "link is kept in the project file");
    var edit = house.Project.Changes.Added["a:wall"].MeshEdit!;
    Check(MeshEdits.Signature(edit) == MeshEdits.Signature(edit with { Ops = [Cut("a:wall") with { Link = null }] })
        && !System.Text.Json.JsonSerializer.Serialize<MeshEditOp>(box, ProjectStorage.JsonOptions).Contains("Link"), "link changes neither the cooked mesh's name nor older projects");

    var there = windowAt with { Position = windowAt.Position + new Vector3(30, 0, 0) };
    house.PlaceInWall("a:other", null, "a:window", there, box, "Move window");
    Check(Ops("a:wall").IsEmpty && house.WallOf("a:window") == "a:other", "a window moved to another wall closes the first");
    house.Undo();

    house.Delete("a:window");
    Check(Ops("a:wall").IsEmpty, "deleting the window closes the wall");
    house.Undo();
    Check(Ops("a:wall").Length == 1, "undo opens it again");

    // Faces named by number after the cut would point elsewhere if it moved.
    house.EditMesh("a:wall", [new DeleteFacesOp([new(0, [0])])]);
    kept = Cut("a:wall");
    house.Transform("a:window", slid);
    Check(ReferenceEquals(Cut("a:wall"), kept), "an opening under later face edits stays");
    house.Delete("a:window");
    Check(Cut("a:wall").Link is null, "and becomes a plain opening when its window goes");
    house.Undo(); house.Undo(); house.Undo();
    Check(house.UnlinkOpening("a:window") && house.WallOf("a:window") is null && Ops("a:wall").Length == 1, "unlink keeps the opening");
}

// Rooms drawn with a kit (RoomPlan): whole pieces, closed corners, faces the right way, a floor without gaps.
{
    var kit = new[] { new RoomPlan.Wall(3, -3, 0, .2f), new(2, -2, 0, .2f), new(1, -1, 0, .2f), new(6, -6, 0, .2f) };
    float[] Lengths(float span) => [.. RoomPlan.Fit(span, kit).Pieces.Select(i => kit[i].Length)];
    Check(Lengths(8.1f).SequenceEqual([6f, 2]) && Lengths(.1f).SequenceEqual([1f]) && Lengths(4.6f).SequenceEqual([3f, 2]), "a side is the nearest sum of whole pieces, the fewest");
    Check(RoomPlan.Fit(4.2f, [new(3, -3, 0, .2f)]).Total == 3, "a kit of one length keeps to it");
    var corner = new Vector3(100, 50, 7);
    foreach (float yaw in new[] { 0f, 30, 135 })
        foreach (var (a, b) in new[] { (5f, 4f), (-7f, 3f), (-4f, -8f) })
            foreach (bool outside in new[] { false, true })
            {
                var plan = RoomPlan.Room(kit, corner, yaw, a, b, outside, default);
                var middle = plan.Corner + plan.U * plan.Width / 2 + plan.V * plan.Depth / 2;
                // Each side in the room's frame: every piece's two ends on the outline, their lengths adding up to it.
                float run = 0; bool on = true, looks = true;
                foreach (var set in plan.Walls)
                {
                    var w = kit[set.Index]; float plane = outside ? w.Outer : w.Inner;
                    foreach (float x in new[] { w.Start, w.Start + w.Length })
                    {
                        var end = set.At.Position + Vector3.Transform(new(x, plane, 0), set.At.Rotation) - plan.Corner;
                        float p = Vector3.Dot(end, plan.U), q = Vector3.Dot(end, plan.V);
                        on &= p > -.001f && p < plan.Width + .001f && q > -.001f && q < plan.Depth + .001f
                            && MathF.Min(MathF.Min(MathF.Abs(p), MathF.Abs(p - plan.Width)), MathF.Min(MathF.Abs(q), MathF.Abs(q - plan.Depth))) < .001f;
                    }
                    run += w.Length;
                    looks &= Vector3.Dot(Vector3.Transform(Vector3.UnitY, set.At.Rotation), middle - set.At.Position) > 0 != outside;
                }
                Check(on && looks && MathF.Abs(run - 2 * (plan.Width + plan.Depth)) < .001f && MathF.Abs(plan.Width - MathF.Abs(a)) < .001f && MathF.Abs(plan.Depth - MathF.Abs(b)) < .001f,
                    $"a closed room ({a} x {b}, turned {yaw}, {(outside ? "outside" : "inside")})");
            }
    var line = RoomPlan.Room(kit, corner, 0, 5, .2f, false, corner + new Vector3(0, 9, 0));
    Check(line.Depth == 0 && line.Walls.Count == 2 && Vector3.Transform(Vector3.UnitY, line.Walls[0].At.Rotation).Y > .99f, "a drag along one side is a wall facing the viewer");
    var tiles = new[] { new RoomPlan.Tile(6, 3, -6, -3), new(3, 3, -3, -3), new(3, 2, -3, -2), new(3, 1, -3, -1), new(1, 1, -1, -1) };
    foreach (float yaw in new[] { 0f, 135 })
    {
        var room = RoomPlan.Room(kit, corner, yaw, 8, 5, false, default); var seen = new int[8, 5]; bool level = true;
        foreach (var set in RoomPlan.Fill(room, tiles, 7.5f))
        {
            var t = tiles[set.Index]; level &= set.At.Position.Z == 7.5f;
            for (int i = 0; i < t.Length; i++) for (int j = 0; j < t.Width; j++)
            {
                var c = set.At.Position + Vector3.Transform(new(t.StartX + i + .5f, t.StartY + j + .5f, 0), set.At.Rotation) - room.Corner;
                seen[(int)MathF.Floor(Vector3.Dot(c, room.U)), (int)MathF.Floor(Vector3.Dot(c, room.V))]++;
            }
        }
        Check(level && seen.Cast<int>().All(n => n == 1), $"the floor covers the room once (turned {yaw})");
    }
    // Around a floor: an L of two pieces, whatever their sizes, turned; and one with a hole.
    RoomPlan.Rect[] ell = [new(0, 0, 6, 3.3f), new(0, 3.31f, 2.6f, 7)];
    var outline = RoomPlan.Outline(ell);
    Check(outline.Count == 6 && outline.Count(e => e.InnerTo) == 1 && outline.Count(e => e.InnerFrom) == 1 && outline.All(e => outline.Any(o => Vector2.Distance(o.From, e.To) < .001f)), "the outline of an L closes and has one inner corner");
    Check(RoomPlan.Outline([new(0, 0, 3, 1), new(0, 2, 3, 3), new(0, 1, 1, 2), new(2, 1, 3, 2)]).Count == 8, "a hole has an edge too");
    foreach (float yaw in new[] { 0f, 37 })
        foreach (bool outside in new[] { false, true })
        {
            var around = RoomPlan.Around(kit, ell, corner, yaw, outside); var back = new EulerAngles(-yaw, 0, 0).ToQuaternion();
            // Each wall as the box it fills, in the floor's axes.
            var boxes = around.Walls.Select(p =>
            {
                Vector3 Of(float x, float y) => Vector3.Transform(p.At.Position + Vector3.Transform(new Vector3(x, y, 0) * p.At.Scale, p.At.Rotation) - corner, back);
                var a = Of(kit[p.Index].Start, 0); var b = Of(kit[p.Index].Start + kit[p.Index].Length, .2f); return (Min: Vector3.Min(a, b), Max: Vector3.Max(a, b));
            }).ToArray();
            bool On(float x, float y) => boxes.Any(b => x > b.Min.X - .001f && x < b.Max.X + .001f && y > b.Min.Y - .001f && y < b.Max.Y + .001f);
            bool closed = true; foreach (var e in outline) for (float t = 0; t <= 1; t += .01f) { var way = Vector2.Normalize(e.To - e.From); var at = Vector2.Lerp(e.From, e.To, t) + new Vector2(-way.Y, way.X) * .1f; closed &= On(at.X, at.Y); }
            Check(closed && On(2.7f, 3.2f) && boxes.All(b => b.Min.X > -.002f && b.Min.Y > -.002f && b.Max.X < 6.002f && b.Max.Y < 7.002f), $"walls around an L stand on it, without a gap ({yaw}, {outside})");
            Check(around.Walls.All(p => p.At.Scale.X is > .8f and < 1.25f && p.At.Scale.Y == 1), $"its pieces are hardly stretched ({yaw}, {outside})");
        }
    var raised = RoomPlan.Room(kit, corner, 0, 3, 3, false, default).Raised(1.35f);
    Check(raised.Walls.All(p => p.At.Scale == new Vector3(1, 1, 1.35f)), "a higher room is stretched in height alone");
    Check(RoomPlan.Fill(RoomPlan.Room(kit, corner, 0, 3, 3, false, default), [tiles[0]], 0).Count == 0, "no floor when the kit cannot fill it");
    // Without a tile of one metre, the smallest is squeezed into what is left.
    foreach (float turned in new[] { 0f, 30f })
    {
        var odd = RoomPlan.Room(kit, corner, turned, 5, 7, false, default); RoomPlan.Tile[] coarse = [new(3, 3, 0, -3), new(2, 1, -2, 0)]; var covered = new int[10, 14];
        var laid = RoomPlan.Fill(odd, coarse, 0);
        for (int i = 0; i < 10; i++) for (int j = 0; j < 14; j++)
        {
            var at = odd.Corner + odd.U * (i / 2f + .25f) + odd.V * (j / 2f + .25f);
            foreach (var set in laid)
            {
                var t = coarse[set.Index]; var p = Vector3.Transform(at with { Z = 0 } - set.At.Position with { Z = 0 }, Quaternion.Conjugate(set.At.Rotation)) / set.At.Scale;
                if (p.X > t.StartX && p.X < t.StartX + t.Length && p.Y > t.StartY && p.Y < t.StartY + t.Width) covered[i, j]++;
            }
        }
        Check(laid.Any(p => p.At.Scale.X < .6f) && covered.Cast<int>().All(n => n == 1), $"a floor without a tile of one metre covers the room once (turned {turned})");
    }
    // The catalog of looks: sizes as measured, one style whatever the size.
    var game = BuildCatalog.Styles;
    Check(game.Count > 250 && game.Select(s => (s.Kind, s.Name)).Distinct().Count() == game.Count && game.Select(s => (s.Kind, s.Key)).Distinct().Count() == game.Count && game.All(s => s.Name.Length > 0 && s.Pieces.All(p => p.Kind == s.Kind && BuildCatalog.KeyOf(p.Path) == s.Key)), "the game's looks of walls, floors and ceilings");
    Check(game.Where(s => s.Kind != BuildCatalog.Kind.Wall).All(s => RoomPlan.Fill(RoomPlan.Room(kit, corner, 0, 7, 5, false, default), [.. s.Pieces.Select(p => new RoomPlan.Tile((int)p.Length, (int)p.Width, 0, 0))], 0).Count > 0), "every floor and ceiling fills a room");
    const string wallMesh = @"base\environment\architecture\common\int\int_ent_industrial_a\int_ent_industrial_a_wall_gf_h400_l300_a.mesh";
    Check(BuildCatalog.Of(wallMesh) is { } known && known.Piece.Length == 3 && known.Style.Lengths.SequenceEqual([1, 2, 3, 6]) && known.Style.Heights.Count > 1 && !known.Style.Outside, "a wall's look has all its lengths and heights");
    Check(BuildCatalog.KeyOf(@"a\int_ent_office_a_wall_a_l100.mesh") == BuildCatalog.KeyOf(@"a\int_ent_office_a_wall_a_l300.mesh"), "a size at the end of the name does not make another look");
    Check(BuildCatalog.Measure(wallMesh, new(-3, 0, 0), new(0, .2f, 4)) is { Kind: BuildCatalog.Kind.Wall, Height: 4 } && BuildCatalog.Measure(wallMesh, new(-2, 0, 0), new(0, .2f, 4)) is null
        && BuildCatalog.Measure(@"a\x_wall_door_l300_a.mesh", new(-3, 0, 0), new(0, .2f, 4)) is null && BuildCatalog.Measure(@"a\x_floor_l300_w200_a.mesh", new(-3, -2, -.2f), new(0, 0, 0)) is { Length: 3, Width: 2 }, "a name that lies about the size, and a wall with a door, are left out");
    Check(BuildCatalog.Title("int_ent_industrial_a_wall_gf_h400_l300_a") == "Industrial A ground A (Entropism)" && BuildCatalog.Write(BuildCatalog.Read(BuildCatalog.Write(game[0].Pieces[0]))!) == BuildCatalog.Write(game[0].Pieces[0]), "looks have readable names");
    // Kits that give the length after a w, or not at all; and what a wall of the catalog measures by name.
    Check(BuildCatalog.Measure(@"a\wat_kab_building_a_wall_w200_h200_aa.mesh", new(0, 0, 0), new(2, .2f, 2)) is { Length: 2 } && BuildCatalog.Measure(@"a\room_a_wall_a.mesh", new(0, 0, 0), new(2.01f, .37f, 2.52f)) is { Length: 2 }
        && BuildCatalog.Measure(@"a\room_a_wall_a.mesh", new(0, 0, 0), new(2.2f, .37f, 2.52f)) is null && BuildCatalog.Measure(@"a\a_wall_w300_a_hole.mesh", new(0, 0, 0), new(3, .25f, 3.8f)) is null, "walls whose names give the length another way");
    Check(BuildCatalog.RunLength(wallMesh) == 300 && BuildCatalog.RunLength(@"a\x_wall_corner_l300_a.mesh") is null && game.Where(s => s.Kind == BuildCatalog.Kind.Wall).All(s => s.Pieces.All(p => BuildCatalog.RunLength(p.Path) is > 0)), "every wall of the catalog has a length to draw with");
    Check(BuildCatalog.PartOf(@"base\environment\architecture\a\int_ent_staircase_handrail_left_a.mesh") == BuildCatalog.Part.Railing && BuildCatalog.PartOf(@"base\environment\architecture\a\garage_roof_window_ae.mesh") == BuildCatalog.Part.Window
        && BuildCatalog.PartOf(@"base\environment\architecture\a\pillar_1m.mesh") == BuildCatalog.Part.Column && BuildCatalog.PartOf(@"base\environment\architecture\a\door_proxy.mesh") is null && BuildCatalog.PartOf(@"base\characters\door.mesh") is null, "pieces of a building by category");
    // The user's own: a wall from its box, whatever its name.
    const string mine = @"base\quests\some_panel.mesh";
    Check(BuildCatalog.FromBox(BuildCatalog.Kind.Wall, mine, new(-1.2f, 0, 0), new(1.2f, .1f, 3)) is { Length: > 2.39f and < 2.41f } && BuildCatalog.FromBox(BuildCatalog.Kind.Wall, mine, new(0, -1.2f, 0), new(.1f, 1.2f, 3)) is null
        && BuildCatalog.FromBox(BuildCatalog.Kind.Wall, mine, new(0, 0, 1), new(2, .1f, 3)) is null && BuildCatalog.FromBox(BuildCatalog.Kind.Floor, mine, new(0, 0, -.1f), new(4, 4, 0)) is { Length: 4 } && BuildCatalog.FromBox(BuildCatalog.Kind.Floor, mine, new(0, 0, -.1f), new(4, 2.5f, 0)) is null, "what the user calls a wall or a floor is drawn with when its shape allows it");
    BuildCatalog.SetOwn([(BuildCatalog.FromBox(BuildCatalog.Kind.Wall, mine, new(-1.2f, 0, 0), new(1.2f, .1f, 3))!, "Mine")]);
    Check(BuildCatalog.RunLength(mine) == 240 && BuildCatalog.Of(mine)?.Style.Name == "Mine", "a piece of the user's is found by its path"); BuildCatalog.SetOwn([]);
    Check(BuildCatalog.RunLength(mine) is null && RoomPlan.Fill(RoomPlan.Room(kit, corner, 0, 7, 5, false, default), [new(4, 4, 0, 0)], 0, float.PositiveInfinity).Count > 0, "and gone when it is taken out; a large tile of the user's still fills a room");
    var first = RoomPlan.Room(kit, corner, 30, 3, 3, false, default); var side = first.Walls[0];
    var near = first.Corner + first.U * 3.1f - first.V * .2f;
    Check(RoomPlan.Join(near, side.At, 30, -3, 3) is { } joined && Vector3.Distance(joined, first.Corner + first.U * 3) < .001f && RoomPlan.Join(near + first.U * 3, side.At, 30, -3, 3) is null, "the next room starts at the corner of the last");
}

// Rooms read from the walls that stand (RoomShape), and their pieces exchanged (WallRefit).
foreach (float turn in new[] { 0f, 30, 90, 200 })
{
    var kit = new[] { 3f, 2, 1 }.Select(l => new RoomPlan.Wall(l, -l, 0, .2f)).ToArray(); int next = 0; string of = $"({turn})";
    var spin = new EulerAngles(turn, 0, 0).ToQuaternion(); var origin = new Vector3(100, 50, 7);
    Vector3 W(float x, float y) => origin + Vector3.Transform(new Vector3(x, y, .5f), spin);
    List<WallPull.Wall> Room(float x, float y, float w, float d) => [.. RoomPlan.Room(kit, W(x, y) with { Z = 7 }, turn, w, d, false, default).Walls.Select(p => new WallPull.Wall($"w{next++}", p.At, kit[p.Index].Length, kit[p.Index].Start, 0, .2f, 0, false))];
    var one = Room(0, 0, 6, 4); var found = RoomShape.Find(one, W(3, 2));
    Check(found is not null && found.Walls.Count == one.Count && found.Shared.Count == 0 && found.Contains(W(1, 1)) && !found.Contains(W(7, 2)) && found.Area is > 17 and < 25, $"a room is found from a point in it {of}: {found?.Walls.Count} of {one.Count}, {found?.Area}");
    Check(found!.Contains(new(found.Inside, 7)), $"its inside is in it {of}");
    Check(RoomShape.Find(one, W(9, 2)) is null && RoomShape.Find(one, W(3, -1.5f)) is null, $"outside is no room {of}");
    Check(RoomShape.Find([.. one.Skip(1)], W(3, 2)) is null, $"a room with a wall missing is open {of}");
    // A neighbour against its right side: that wall is of both.
    float Across(WallPull.Wall w) => Vector3.Dot(w.At.Position - W(6, 0), Vector3.Transform(Vector3.UnitX, spin));
    var both = one.Concat(Room(6, 0, 3, 4).Where(b => MathF.Abs(Across(b)) > .3f || MathF.Abs(Vector3.Dot(Vector3.Transform(Vector3.UnitX, b.At.Rotation), Vector3.Transform(Vector3.UnitX, spin))) > .5f)).ToList();
    var first = RoomShape.Find(both, W(3, 2)); var second = RoomShape.Find(both, W(7.5f, 2));
    Check(first is not null && second is not null && first.Shared.Count > 0 && first.Shared.All(second.Walls.Contains), $"a wall between two rooms is shared {of}: {first?.Shared.Count}, {second?.Shared.Count}");

    // The same lengths: the pieces are exchanged one for one, where they stand.
    WallPull.Wall S(float l, float start, float back) => new("", default, l, start, back, back + .2f, 0, false);
    var sizes = new[] { S(1, -1, 0), S(2, -2, 0), S(3, -3, 0) }; var same = WallRefit.Walls(one, sizes, 1.5f);
    Check(same.Swaps.Count == one.Count && same.Added.Count == 0 && same.Dropped.Count == 0 && same.Missing == 0 && one.All(w => Vector3.Distance(same.Swaps[w.Id].At.Position, w.At.Position) < .002f && same.Swaps[w.Id].At.Scale.Z == 1.5f), $"pieces of the same lengths go one for one {of}");
    // A kit that starts at its origin and has 1 m pieces alone.
    var ones = new[] { S(1, 0, 0) }; var laid = WallRefit.Walls(one, ones, 1);
    var ends = laid.Swaps.Values.Select(v => v.At).Concat(laid.Added.Select(a => a.At)).ToList();
    Check(laid.Missing == 0 && ends.Count == 20 && laid.Swaps.Count == one.Count, $"other lengths lay the run again {of}: {ends.Count}");
    var again = ends.Select((at, i) => new WallPull.Wall($"n{i}", at, 1, 0, 0, .2f, 0, false)).ToList();
    Check(RoomShape.Find(again, W(3, 2)) is { } still && still.Walls.Count == 20, $"and it is still a room {of}");
    var back = WallRefit.Walls(again, sizes, 1);
    Check(back.Missing == 0 && back.Swaps.Count == 20, $"back again {of}");
    Check(WallRefit.Walls(one, [S(5, -5, 0)], 1).Missing > 0, $"pieces that do not make it up are refused {of}");

    var tile = new WallPull.Tile("t", new(W(0, 0) with { Z = 7 }, spin, Vector3.One), 4, 4, -4, 0, 0);
    var tiles = WallRefit.Tiles([(tile, 0)], [(new RoomPlan.Tile(2, 2, -2, 0), .1f)]);
    Check(tiles.Swaps.Count == 1 && tiles.Added.Count == 3 && tiles.Added.All(t => MathF.Abs(t.At.Position.Z - 6.9f) < .001f), $"a tile of 4 m by four of 2 m, tops level {of}");
}

// Rooms put together by hand: walls thinned, thickened or cut short by their scale, linings, and where a room is open.
{
    const string mesh = @"base\environment\architecture\common\int\int_ent_office_a\int_ent_office_a_wall_a_l300_b.mesh"; var plain = PlacementTransform.Identity;
    foreach (var scale in new Vector3[] { new(1, .3f, 1), new(1, .96f, 1), new(.38f, 1, 1), new(.38f, .3f, 1), new(3, 1, 1.2f) })
        Check(WallPull.Check(mesh, plain with { Scale = scale }) == WallPull.Refusal.None, $"a wall scaled {scale} is a wall");
    Check(WallPull.Check(mesh, plain with { Scale = new(-1, 1, 1) }) == WallPull.Refusal.Mirrored && WallPull.Check(mesh, plain with { Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, .2f) }) == WallPull.Refusal.Tilted
        && WallPull.Check(@"a\x_wall_corner_l300_a.mesh", plain) == WallPull.Refusal.NotStraight, "a mirrored, a tilted and a corner piece are told apart");
}
foreach (float turn in new[] { 0f, 30, 45, 200 })
{
    var kit = new[] { 3f, 2, 1 }.Select(l => new RoomPlan.Wall(l, -l, 0, .2f)).ToArray(); int next = 0; string of = $"({turn})";
    var spin = new EulerAngles(turn, 0, 0).ToQuaternion(); var origin = new Vector3(100, 50, 7); var u = Vector3.Transform(Vector3.UnitX, spin); var v = Vector3.Transform(Vector3.UnitY, spin);
    Vector3 W(float x, float y) => origin + Vector3.Transform(new Vector3(x, y, .5f), spin);
    Vector2 Flat(Vector3 p) => new(Vector3.Dot(p - W(0, 0), u), Vector3.Dot(p - W(0, 0), v));
    List<WallPull.Wall> Room(float x, float y, float w, float d) => [.. RoomPlan.Room(kit, W(x, y) with { Z = 7 }, turn, w, d, false, default).Walls.Select(p => new WallPull.Wall($"w{next++}", p.At, kit[p.Index].Length, kit[p.Index].Start, 0, .2f, 0, false, 11))];
    WallPull.Wall Scaled(WallPull.Wall w, Vector3 by) => w with { At = w.At with { Scale = by } };
    var room = Room(0, 0, 6, 4);
    foreach (float thick in new[] { .3f, .96f, 1.4f })
    {
        var made = room.Select(w => Scaled(w, new(1, thick, 1))).ToList(); var found = RoomShape.Find(made, W(3, 2));
        Check(found is not null && found.Walls.Count == made.Count && found.Shared.Count == 0 && found.Behind.Count == 0, $"a room of walls {thick} thick {of}: {found?.Walls.Count} of {made.Count}");
        // Another look: as thick as they were, on the same line.
        var other = WallRefit.Walls(made, [new("", default, 3, 0, 0, .4f, 0, false), new("", default, 1, 0, 0, .4f, 0, false)], 1); var ends = other.Swaps.Values.Select(s => s.At).Concat(other.Added.Select(a => a.At)).ToList();
        Check(other.Missing == 0 && ends.All(a => MathF.Abs(a.Scale.Y * .4f - thick * .2f) < .001f), $"walls {thick} thick keep it in another look {of}");
    }
    // The last bit of a side, a piece cut to .38 and one to .62 in the place of a whole one.
    var whole = room.First(w => w.Length == 3); var along = Vector3.Transform(Vector3.UnitX, whole.At.Rotation);
    List<WallPull.Wall> filled = [.. room.Where(w => w.Id != whole.Id), Scaled(whole, new(.38f, 1, 1)) with { Id = "short" }, Scaled(whole, new(.62f, 1, 1)) with { Id = "rest", At = whole.At with { Scale = new(.62f, 1, 1), Position = whole.At.Position - along * 3 * .38f } }];
    var short1 = RoomShape.Find(filled, W(3, 2));
    Check(short1 is not null && short1.Walls.Contains("short") && short1.Walls.Contains("rest"), $"a wall cut short closes its room {of}");
    // Without the short one: open there, 1.14 m, between the two pieces beside it.
    var gap = filled.Where(w => w.Id != "short").ToList(); var open = RoomShape.Leaks(gap, W(3, 2)); var middle = Flat(whole.At.Position - along * .57f);
    Check(RoomShape.Find(gap, W(3, 2)) is null && open.InWall is null && open.Leaks.Count == 1 && MathF.Abs(open.Leaks[0].Width - 1.14f) < .3f && Vector2.Distance(Flat(new(open.Leaks[0].At, 7.5f)), middle) < .35f && (open.Leaks[0].From == "rest" || open.Leaks[0].To == "rest"),
        $"where a room is open {of}: {open.Leaks.Count}, {open.Leaks.FirstOrDefault()}, {middle}");
    // Two gaps on different sides: both.
    var far = gap.Where(w => MathF.Abs(Vector3.Dot(Vector3.Transform(Vector3.UnitX, w.At.Rotation), along)) < .5f && w.Length == 1).Concat(gap.Where(w => MathF.Abs(Vector3.Dot(Vector3.Transform(Vector3.UnitX, w.At.Rotation), along)) < .5f)).First();
    Check(RoomShape.Leaks([.. gap.Where(w => w.Id != far.Id)], W(3, 2)).Leaks.Count == 2, $"two openings are both told {of}: {string.Join(" ", RoomShape.Leaks([.. gap.Where(w => w.Id != far.Id)], W(3, 2)).Leaks)}");
    // A whole side missing.
    var side = room.Where(w => MathF.Abs(Vector3.Dot(Vector3.Transform(Vector3.UnitX, w.At.Rotation), u)) < .5f && Flat(w.At.Position).X < 3).Select(w => w.Id).ToHashSet();
    var wide = RoomShape.Leaks([.. room.Where(w => !side.Contains(w.Id))], W(3, 2));
    Check(side.Count > 0 && wide.Leaks.Count >= 1 && Flat(new(wide.Leaks[0].At, 7.5f)) is { X: < 1.5f and > -1.5f, Y: > .5f and < 3.5f } && wide.Leaks[0].Width > 2.5f, $"a side with no wall is told {of}: {string.Join(" ", wide.Leaks.Select(l => $"{Flat(new(l.At, 7.5f))} {l.Width}"))}");
    Check(RoomShape.Leaks(room, W(3, 2)).Leaks.Count == 0 && RoomShape.Leaks(room, whole.At.Position - along + Vector3.Transform(new Vector3(0, .1f, 0), whole.At.Rotation)).InWall == whole.Id, $"a closed room has no opening, and a point in a wall is told {of}");

    // A lining .06 thick inside the room, on the full walls, which are the neighbour's on one side.
    var middleOf = W(3, 2) with { Z = 7 };
    List<WallPull.Wall> lined = [.. room.Select(w =>
    {
        var n = Vector3.Transform(Vector3.UnitY, w.At.Rotation); var face = w.At.Position + n * .1f; bool front = Vector3.Dot(middleOf - face, n) > 0;
        return w with { Id = "l" + w.Id, At = w.At with { Position = w.At.Position + n * (front ? .2f : -.06f), Scale = new(1, .3f, 1) } };
    })];
    var both = room.Concat(lined).ToList(); var seen = RoomShape.Find(both, W(3, 2));
    Check(seen is not null && seen.Walls.ToHashSet().SetEquals(lined.Select(w => w.Id)) && seen.Shared.Count == 0 && seen.Behind.ToHashSet().SetEquals(room.Select(w => w.Id)), $"a lining is the room's wall, what it stands on is behind {of}: {seen?.Walls.Count} {seen?.Shared.Count} {seen?.Behind.Count} of {lined.Count}");
    // A low panel hides nothing.
    var low = RoomShape.Find([.. room, .. lined.Select(w => w with { Top = 8 })], W(3, 2));
    Check(low is not null && room.All(w => low.Walls.Contains(w.Id)) && low.Behind.Count == 0, $"nor does a low panel hide its wall {of}");
    var next1 = Room(6, 0, 3, 4).Where(b => MathF.Abs(Flat(b.At.Position).X - 6) > .3f || MathF.Abs(Vector3.Dot(Vector3.Transform(Vector3.UnitX, b.At.Rotation), u)) > .5f);
    both.AddRange(next1); seen = RoomShape.Find(both, W(3, 2)); var beside = RoomShape.Find(both, W(7.5f, 2)); var between = seen is null || beside is null ? [] : beside.Walls.Where(id => room.Any(w => w.Id == id)).ToArray();
    Check(between.Length > 0 && seen!.Shared.Count == 0 && !seen.Walls.Concat(seen.Behind).Intersect(between).Any(), $"the wall behind a lining that another room has is that room's {of}: {between.Length} {seen?.Shared.Count}");
}

if (args is not ["rest"]) RoomFixTests.Run(Check);

// A wall that gets another mesh keeps its opening, its collision and its id; a window gives its place to another.
{
    var refit = new EditorDocument(ProjectData.Create("Refit")); var stand = PlacementTransform.Identity; var small = new Bounds3(new(-3, 0, 0), new(0, .2f, 3)); var tall = new Bounds3(new(-3, 0, 0), new(0, .3f, 4));
    refit.AddBatch([new("a:w", "w", new(7, @"base\7.mesh"), stand)], [], [new AuthoredCollision(AuthoredCollision.NewId(), "c", stand, [CollisionShape.Box(small.Size / 2, small.Center)]) { AttachedTo = "a:w" }], "Wall");
    var at = stand with { Position = new(-1.5f, 0, 1) };
    refit.PlaceInWall("a:w", new("a:p", "p", new(9, @"base\9.mesh"), at), null, at, new CutBoxOp(new(-1.5f, 1.5f, -.1f), Quaternion.Identity, new(.5f, .5f, .3f)), "Place window");
    int solids = refit.Project.Changes.Collisions.Values.Single().Shapes.Length;
    refit.Reshape(new Dictionary<string, PlacementTransform>(), [], [], [], "Change the look", new Dictionary<string, MeshSwap> { ["a:w"] = new(new(8, @"base\8.mesh"), stand with { Scale = new(1, 1, 1.25f) }, tall) });
    var now = refit.Project.Changes.Added["a:w"]; var cut = now.MeshEdit!.Ops.OfType<CutBoxOp>().Single();
    Check(now.Mesh.Hash == 8 && now.MeshEdit.Source.Hash == 8 && refit.WallOf("a:p") == "a:w" && MathF.Abs(cut.Center.Y * 1.25f - 1.5f) < .001f && MathF.Abs(cut.HalfSize.Y * 1.25f - .5f) < .001f, $"another mesh in the wall's place keeps the opening where the window is: {now.Mesh.Hash} {now.MeshEdit.Source.Hash} {refit.WallOf("a:p")} {cut.Center} {cut.HalfSize}");
    var solid = refit.Project.Changes.Collisions.Values.Single();
    Check(solids > 1 && solid.Shapes.Length > 1 && solid.Whole!.Size.Y == .15f && solid.Transform.Scale.Z == 1.25f, "and its collision, with the hole");
    refit.PlaceInWall("a:w", new("a:q", "q", new(10, @"base\10.mesh"), at), null, at, new CutBoxOp(new(-1.5f, 1.5f, -.1f), Quaternion.Identity, new(.8f, .5f, .3f)), "Exchange a piece", insteadOf: "a:p");
    Check(!refit.Project.Changes.Added.ContainsKey("a:p") && refit.WallOf("a:q") == "a:w" && refit.Project.Changes.Added["a:w"].MeshEdit!.Ops.Length == 1, "a window takes the place of another, with one opening");
    refit.Undo(); Check(refit.WallOf("a:p") == "a:w" && !refit.Project.Changes.Added.ContainsKey("a:q"), "one undo takes the exchange back");
    refit.Undo(); Check(refit.Project.Changes.Added["a:w"].Mesh.Hash == 7, "and one the look");
    var copies = refit.DuplicateMany(["a:w", "a:p", refit.Project.Changes.Collisions.Keys.Single()], t => t with { Position = t.Position + new Vector3(10, 0, 0) });
    Check(refit.WallOf(copies.Single(id => refit.Project.Changes.Added.TryGetValue(id, out var c) && c.Mesh.Hash == 9)) is { } theirs && theirs != "a:w" && refit.Project.Changes.Added[theirs].Transform.Position.X == 10
        && refit.Project.Changes.Collisions.Values.Count(c => c.AttachedTo == theirs) == 1, "a wall copied beside comes with its window, opening and collision");
}

// A wall pulled along its normal (WallPull): the walls that end at it and the tiles follow.
foreach (float turn in new[] { 0f, 30, 90, 200 })
foreach (bool outside in new[] { false, true })
{
    string of = $"({turn}, {(outside ? "outer" : "inner")})";
    // Pieces of 1, 2 and 3 m, 0.2 thick, that run from -L to 0 with their back at the origin.
    var kit = new[] { 3f, 2, 1 }.Select(l => new RoomPlan.Wall(l, -l, 0, .2f)).ToArray();
    IReadOnlyList<IReadOnlyList<WallPull.Size>> sizes = [[.. kit.Select(k => new WallPull.Size(k.Length, k.Start))]];
    int next = 0; var spin = new EulerAngles(turn, 0, 0).ToQuaternion(); var origin = new Vector3(100, 50, 7);
    Vector3 W(float x, float y) => origin + Vector3.Transform(new Vector3(x, y, 0), spin);
    List<WallPull.Wall> Room(float x, float y, float w, float d) => [.. RoomPlan.Room(kit, W(x, y), turn, w, d, outside, default).Walls.Select(p => new WallPull.Wall($"w{next++}", p.At, kit[p.Index].Length, kit[p.Index].Start, 0, .2f, 0, false))];
    List<WallPull.Wall> After(List<WallPull.Wall> walls, WallPull.Plan plan) => [.. walls.Where(w => !plan.Dropped.Contains(w.Id)).Select(w => plan.Side.Contains(w.Id) ? w with { At = w.At with { Position = w.At.Position + plan.Move } } : w),
        .. plan.Added.Select(p => new WallPull.Wall($"w{next++}", p.At, kit[p.Size].Length, kit[p.Size].Start, 0, .2f, 0, false))];
    // What the walls cover, in tenths of a metre, whatever the pieces are.
    HashSet<(int, int, int)> Cover(IEnumerable<WallPull.Wall> walls)
    {
        var set = new HashSet<(int, int, int)>(); var back = Quaternion.Inverse(spin);
        foreach (var w in walls) for (float x = w.Start + .05f; x < w.Start + w.Length; x += .1f)
            if (Vector3.Transform(w.At.Position + Vector3.Transform(new Vector3(x, .1f, 0), w.At.Rotation) - origin, back) is var p) set.Add(((int)MathF.Floor(p.X * 10 + .001f), (int)MathF.Floor(p.Y * 10 + .001f), 0));
        return set;
    }
    float Length(IEnumerable<WallPull.Wall> walls) => walls.Sum(w => w.Length);
    // The piece of the far side of a room (its line at y) whose middle is at x.
    string Far(List<WallPull.Wall> walls, float x, float y) => walls.OrderBy(w => Vector3.Distance(w.At.Position + Vector3.Transform(new Vector3(w.Start + w.Length / 2, .1f, 0), w.At.Rotation), W(x, y))).First().Id;
    float Out(List<WallPull.Wall> walls, string id) => Vector3.Dot(Vector3.Transform(Vector3.UnitY, walls.First(w => w.Id == id).At.Rotation), Vector3.Transform(Vector3.UnitY, spin));
    foreach (float pull in new[] { 1f, 4, -1, -2 })
    {
        var room = Room(0, 0, 6, 4); string id = Far(room, 1.5f, 4); float face = Out(room, id) > 0 ? 1 : -1;
        var plan = WallPull.Pull(room, id, pull * face + .1f, sizes)!; var made = After(room, plan); var wanted = Room(0, 0, 6, 4 + pull);
        Check(MathF.Abs(plan.Distance - pull * face) < .001f && plan.Side.Count == 2 && Cover(made).SetEquals(Cover(wanted)) && MathF.Abs(Length(made) - Length(wanted)) < .01f, $"a wall pulled {pull} m is the room drawn that size {of}");
        // Back again: the room as it was.
        var again = WallPull.Pull(made, id, -pull * face, sizes)!;
        Check(Cover(After(made, again)).SetEquals(Cover(room)), $"and pushed back it is the first room {of}");
    }
    {
        // Two rooms side by side, a wall each along x = 6: only the first one's far wall goes, and what is between them reaches it.
        var a = Room(0, 0, 6, 4); var b = Room(6, 0, 3, 4); var both = a.Concat(b).ToList(); string id = Far(a, 1.5f, 4); float face = Out(a, id) > 0 ? 1 : -1;
        var plan = WallPull.Pull(both, id, 2 * face, sizes)!; var made = After(both, plan);
        Check(MathF.Abs(plan.Distance - 2 * face) < .001f && plan.Side.All(s => a.Any(w => w.Id == s)) && Cover(made).IsSupersetOf(Cover(Room(0, 0, 6, 6))) && Cover(made).IsSupersetOf(Cover(b)), $"the next room keeps its wall {of}");
        plan = WallPull.Pull(both, id, -2 * face, sizes)!; made = After(both, plan);
        Check(MathF.Abs(plan.Distance + 2 * face) < .001f && Cover(made).IsSupersetOf(Cover(b)), $"nor is it opened by a push {of}");
        // The wall between them, both faces: one room gains what the other loses.
        string mid = Far(a, 6, 2); face = Vector3.Dot(Vector3.Transform(Vector3.UnitY, a.First(w => w.Id == mid).At.Rotation), Vector3.Transform(Vector3.UnitX, spin)) > 0 ? 1 : -1;
        plan = WallPull.Pull(both, mid, face, sizes)!; made = After(both, plan);
        Check(MathF.Abs(plan.Distance - face) < .001f && Cover(made).SetEquals(Cover(Room(0, 0, 7, 4).Concat(Room(7, 0, 2, 4)))), $"the wall between two rooms moves both faces {of}");
    }
    {
        // A door in the wall beside: it can be left behind but not eaten.
        var room = Room(0, 0, 6, 6); string id = Far(room, 1.5f, 6), door = Far(room, 0, 4.5f), low = Far(room, 0, 1.5f); float face = Out(room, id) > 0 ? 1 : -1;
        var held = room.Select(w => w.Id == low ? w with { Fixed = true } : w).ToList();
        var plan = WallPull.Pull(held, id, -5 * face, sizes)!;
        Check(MathF.Abs(plan.Distance + 3 * face) < .001f && !plan.Dropped.Contains(low), $"a door stops the wall {of}");
        plan = WallPull.Pull([.. room.Select(w => w with { Fixed = true })], id, -5 * face, sizes)!;
        Check(plan.Distance == 0 && plan.Dropped.Count == 0 && WallPull.Pull(room, "none", 1, sizes) is null, $"held on all sides it stays {of}");
        plan = WallPull.Pull([.. room, .. RoomPlan.Line(kit, W(0, 9), Vector3.Transform(Vector3.UnitX, spin), 6, false, W(3, 0)).Walls.Select(p => new WallPull.Wall($"w{next++}", p.At, kit[p.Index].Length, kit[p.Index].Start, 0, .2f, 0, false))], id, 8 * face, sizes)!;
        Check(MathF.Abs(plan.Distance) is > 1 and < 3, $"the next wall stops it too {of}");
        _ = door;
    }
    {
        // The floor: tiles of 3, 2 and 1 m laid as the room was drawn.
        var tiles = new RoomPlan.Tile[] { new(3, 3, 0, 0), new(2, 2, 0, 0), new(1, 1, 0, 0) };
        var drawn = RoomPlan.Room(kit, W(0, 0), turn, 6, 4, outside, default);
        WallPull.Tile Of(RoomPlan.Piece p, string name) => new(name, p.At, tiles[p.Index].Length, tiles[p.Index].Width, 0, 0, 0);
        var floor = RoomPlan.Fill(drawn, tiles, 7).Select((p, i) => Of(p, $"t{i}")).ToList(); var room = drawn.Walls.Select(p => new WallPull.Wall($"w{next++}", p.At, kit[p.Index].Length, kit[p.Index].Start, 0, .2f, 0, false)).ToList();
        string id = Far(room, 1.5f, 4); float face = Out(room, id) > 0 ? 1 : -1;
        bool Covers(IReadOnlyList<WallPull.Tile> laid, float depth)
        {
            var count = new Dictionary<(int, int), int>(); var back = Quaternion.Inverse(spin);
            foreach (var t in laid) for (float x = .25f; x < t.Length; x += .5f) for (float y = .25f; y < t.Width; y += .5f)
                if (Vector3.Transform(t.At.Position + Vector3.Transform(new Vector3(x, y, 0) * t.At.Scale, t.At.Rotation) - origin, back) is var p && ((int)MathF.Floor(p.X * 2), (int)MathF.Floor(p.Y * 2)) is var k) count[k] = count.GetValueOrDefault(k) + 1;
            return count.Count == (int)(6 * depth * 4) && count.Values.All(c => c == 1) && count.Keys.All(k => k.Item1 is >= 0 and < 12 && k.Item2 >= 0 && k.Item2 < depth * 2);
        }
        foreach (float pull in new[] { 3f, -1, -3 })
        {
            var plan = WallPull.Pull(room, id, pull * face, sizes)!; var (dropped, laid) = WallPull.Tiles(plan, floor);
            var made = floor.Where(t => !dropped.Contains(t.Id)).Concat(laid.SelectMany(l => RoomPlan.Fill(new([], l.Width, l.Depth, l.Corner, plan.Frame.T, plan.Frame.N), tiles, 7).Select(p => Of(p, "n")))).ToArray();
            Check(Covers(floor, 4) && Covers(made, 4 + pull), $"the floor follows {pull} m {of}");
        }
    }
}

// A window over the seam of two modules opens both; the last opening gone, the wall is plain again.
foreach (float turn in new[] { 0f, .7f, 2.4f })
{
    var spin = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, turn); var origin = new Vector3(2600, -2590, 180);
    PlacementTransform At(float x, float y, float z) => new(origin + Vector3.Transform(new(x, y, z), spin), spin, Vector3.One);
    // Modules 3 m long, 4 high and 0.2 thick, from -3 to 0 along X, in view axes.
    var module = new Bounds3(new(-3, 0, -.2f), new(0, 4, 0));
    var opening = new CutBoxOp(new(0, .7f, 0), Quaternion.Identity, new(.5f, .7f, .3f)); var half = new Vector2(.5f, .7f);
    var windowAt = At(0.1f, .1f, 1);
    (Vector3 Min, Vector3 Max) Span(PlacementTransform at) => WallFit.Span(module, at, opening, windowAt);
    var left = Span(At(0, 0, 0)); var right = Span(At(3, 0, 0));
    Check(MathF.Abs(WallFit.Taken(left, half) - .4f) < .01f && MathF.Abs(WallFit.Taken(right, half) - .6f) < .01f && WallFit.Taken(Span(At(6, 0, 0)), half) == 0, $"each module gives its part ({turn})");
    Check(WallFit.SameRow(left, right) && !WallFit.SameRow(left, Span(At(3, .2f, 0))) && !WallFit.SameRow(left, Span(At(0, 0, 0) with { Rotation = spin * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2) })), $"back to back and corner walls are others ({turn})");

    var seam = new EditorDocument(ProjectData.Create("Seam"));
    AuthoredPlacement New(string id, ulong mesh, PlacementTransform at) => new(id, id, new(mesh, $@"base\{mesh}.mesh"), at);
    seam.AddBatch([New("a:l", 7, At(0, 0, 0)), New("a:r", 7, At(3, 0, 0)), New("a:far", 7, At(6, 0, 0))], [], [], "Walls");
    CutBoxOp In(string wall, PlacementTransform at) => OpeningLink.Of("a:window", at, opening, at).Cut(at, seam.Project.Changes.Added[wall].Transform, true) with { Link = null };
    string Open() => string.Join(' ', seam.OpeningsOf(["a:window"]).Select(o => o.Wall).Order());
    seam.PlaceInWall("a:l", New("a:window", 9, windowAt), null, windowAt, In("a:l", windowAt), "Place window", beside: [("a:r", In("a:r", windowAt))]);
    Check(Open() == "a:l a:r", $"both modules open ({turn})");
    var slid = At(.2f, .1f, 1.2f); seam.Transform("a:window", slid);
    Check(OpeningLink.Same(seam.Project.Changes.Added["a:l"].MeshEdit!.Ops.OfType<CutBoxOp>().Single(), In("a:l", slid), 1e-3f) && OpeningLink.Same(seam.Project.Changes.Added["a:r"].MeshEdit!.Ops.OfType<CutBoxOp>().Single(), In("a:r", slid), 1e-3f), $"both openings follow ({turn})");
    var copies = seam.DuplicateMany(["a:l", "a:r", "a:window"]);
    Check(seam.OpeningsOf([copies[2]]).Select(o => o.Wall).Order().SequenceEqual(new[] { copies[0], copies[1] }.Order()) && Open() == "a:l a:r", $"copies keep both ({turn})");
    seam.Undo();
    var there = At(4.5f, .1f, 1); seam.PlaceInWall("a:r", null, "a:window", there, In("a:r", there), "Move window");
    Check(Open() == "a:r" && seam.Project.Changes.Added["a:l"].MeshEdit is null, $"the module left is plain again ({turn})");
    seam.Undo();
    Check(Open() == "a:l a:r", $"one undo opens both again ({turn})");
    seam.Delete("a:window");
    Check(seam.Project.Changes.Added["a:l"].MeshEdit is null && seam.Project.Changes.Added["a:r"].MeshEdit is null, $"both close with the window ({turn})");
    seam.Undo();
    Check(Open() == "a:l a:r", $"and open with it ({turn})");
}

// The construction view (ConstructionCut): one storey, without the walls in front.
{
    // A module 3 m long, 0.2 thick, 4 high, in view axes, turned about the upright.
    var module = new Bounds3(new(-1.5f, 0, -.1f), new(1.5f, 4, .1f));
    Matrix4x4 At(float x, float y, float z, float turn = 0) => Matrix4x4.CreateRotationY(turn * MathF.PI / 180) * Matrix4x4.CreateTranslation(x, y, z);
    ConstructionCut.Wall Wall(string id, Matrix4x4 at) => ConstructionCut.AsWall(id, module, at)!.Value;
    bool Bounded(ConstructionCut cut, Bounds3 b, Matrix4x4 at) => cut.Hides(InstanceBounds.From(b, at));
    Check(ConstructionCut.AsWall("s", new(new(-1, 0, -.4f), new(1, .9f, .4f)), At(0, 0, 0)) is null && ConstructionCut.AsWall("f", new(new(-1.5f, -.2f, -1.5f), new(1.5f, 0, 1.5f)), At(0, 0, 0)) is null, "furniture and floors are no walls");
    Check(ConstructionCut.AsWall("l", new(new(-1.5f, -.1f, 0), new(1.5f, .1f, 4)), Matrix4x4.CreateRotationX(-MathF.PI / 2)) is { } raised && MathF.Abs(raised.High - raised.Low - 4) < .01f, "a wall made lying down is a wall once raised");
    foreach (float turn in new[] { 0f, 45, 100 })
    {
        // A room 3 x 3 on the ground and one on it, all turned about the middle.
        var spin = Matrix4x4.CreateRotationY(turn * MathF.PI / 180);
        (string Id, Matrix4x4 At)[] sides = [("near", At(0, 0, 1.5f)), ("far", At(0, 0, -1.5f)), ("left", At(-1.5f, 0, 0, 90)), ("right", At(1.5f, 0, 0, 90))];
        var walls = sides.Select(s => Wall(s.Id, s.At * spin)).Concat(sides.Select(s => Wall(s.Id + "2", s.At * spin * Matrix4x4.CreateTranslation(0, 4.2f, 0)))).ToArray();
        // Under a roof seen from above, on a floor between two others, and where no wall stands.
        var middle = Vector3.Zero; bool Is(float a, float b) => MathF.Abs(a - b) < .01f;
        Check(Is(ConstructionCut.FloorAt(walls, new(0, .1f, 0)), 0) && Is(ConstructionCut.FloorAt(walls, new(0, 8.2f, 0)), 4.2f) && Is(ConstructionCut.FloorAt(walls, new(0, 2, 0)), 0) && Is(ConstructionCut.FloorAt(walls, new(40, 2, 0)), 2), $"the floor under what is looked at ({turn})");
        Check(Is(ConstructionCut.TopOf(0, walls, middle), 4) && Is(ConstructionCut.TopOf(4.2f, walls, middle), 8.2f) && Is(ConstructionCut.TopOf(1.5f, walls, middle), 4) && Is(ConstructionCut.TopOf(30, walls, middle), 34), $"the cut is where the walls around the floor end, a landing's too ({turn})");
        var plan = ConstructionCut.Sides(walls, 0);
        // How the room looks from a side (degrees from +Z towards +X, before the room is turned).
        string Low(IReadOnlyList<ConstructionCut.Side> sides, WallView view, float from) => string.Join(' ', ConstructionCut.Lowered(sides, view, ConstructionCut.Sector((from + turn) * MathF.PI / 180)).Select(w => w.Id).Order());
        Check(plan.Count == 4 && plan.All(s => !s.Between && s.Outer is { } outer && Vector3.Dot(outer, s.Wall.Center) > 0), $"a room's walls know the way out ({turn})");
        Check(Low(plan, WallView.Full, 0) == "" && Low(plan, WallView.Low, 0) == "far left near right", $"whole, all lowered ({turn})");
        Check(Low(plan, WallView.Front, 0).Contains("near") && !Low(plan, WallView.Front, 0).Contains("far") && Low(plan, WallView.Front, 180).Contains("far") && !Low(plan, WallView.Front, 180).Contains("near"), $"the walls facing the camera are lowered ({turn})");
        if (turn != 100) Check(Low(plan, WallView.Front, 0) == "near" && Low(plan, WallView.Front, 45) == "near right" && Low(plan, WallView.Front, 20) == "near" && Low(plan, WallView.Front, 270) == "left", $"by eighths of a turn ({turn})");
        // A second room behind: the wall they share is between rooms, from any side. An alley is outside.
        var two = walls.Concat(new[] { ("far3", At(0, 0, -4.5f)), ("left3", At(-1.5f, 0, -3, 90)), ("right3", At(1.5f, 0, -3, 90)), ("near4", At(0, 0, 4.5f)), ("far4", At(0, 0, 7.5f)), ("left4", At(-1.5f, 0, 6, 90)), ("right4", At(1.5f, 0, 6, 90)) }.Select(w => Wall(w.Item1, w.Item2 * spin))).ToArray();
        var both = ConstructionCut.Sides(two, 0);
        Check(string.Join(' ', both.Where(s => s.Between).Select(s => s.Wall.Id)) == "far" && both.All(s => s.Between || s.Outer is not null), $"the shared wall is between rooms, the alley is not a room ({turn})");
        // Without one of its walls it is still a room; a wall by itself is not.
        Check(ConstructionCut.Sides(two.Where(w => w.Id is "near" or "far" or "left"), 0).Count(s => s.Outer is not null) == 3 && ConstructionCut.Sides([walls[0]], 0).Single() is { Between: false, Outer: null } && ConstructionCut.Sides([], 0).Count == 0, $"loose walls stay whole ({turn})");
        ConstructionCut From(Vector3 eye) => new(default, 40, 0, 4.2f, [walls[0]]);
        var cut = From(new(0, 9, 9));
        Check(sides.All(s => Bounded(cut, module, s.At * spin) == (s.Id == "near")) && sides.All(s => Bounded(cut, module, s.At * spin * Matrix4x4.CreateTranslation(0, 4.2f, 0))), $"one storey's walls stay ({turn})");
        var its = InstanceBounds.From(module, sides[0].At * spin);
        Check(cut.Stub("near", its) == ConstructionCut.StubHeight && cut.Stub("far", InstanceBounds.From(module, sides[1].At * spin)) is null && cut.Stub("near", InstanceBounds.From(module, At(9, 0, 9))) is null, $"a stub of the lowered wall stays ({turn})");
        // A door and a picture go with their wall; the floor, the sofa against it and another wall's picture stay.
        Check(Bounded(cut, new(new(-.5f, 0, -.12f), new(.5f, 2.6f, .12f)), At(.4f, 0, 1.5f) * spin) && Bounded(cut, new(new(-.4f, -.3f, -.02f), new(.4f, .3f, .02f)), At(0, 1.6f, 1.37f) * spin), $"what is in or on the wall goes with it ({turn})");
        Check(!Bounded(cut, new(new(-.5f, -.2f, -.5f), new(.5f, 0, .5f)), At(0, 0, 1) * spin) && !Bounded(cut, new(new(-1, 0, -.4f), new(1, .9f, .4f)), At(0, 0, .95f) * spin) && !Bounded(cut, new(new(-.4f, -.3f, -.02f), new(.4f, .3f, .02f)), At(0, 1.6f, -1.37f) * spin), $"the floor and the furniture stay ({turn})");
        Check(Bounded(cut, new(new(-1.5f, 0, -1.5f), new(1.5f, .1f, 1.5f)), At(0, 3.9f, 0) * spin) && !Bounded(cut, module, At(60, 4.2f, 0)), $"the ceiling goes, what is far stays ({turn})");
    }
    var over = new ConstructionCut(default, 10, 0, 4, []);
    Check(over.Gone(new(new(0, 9, 0), -Vector3.UnitY)) is { From: 0, To: 5 } && over.Gone(new(new(0, 2, 0), -Vector3.UnitY)) is null && over.Gone(new(new(30, 9, 0), -Vector3.UnitY)) is null, "the part of a ray that is cut away");
    Check(over.Gone(new(new(0, 9, 0), -Vector3.UnitY), .5f) is { From: 0, To: 8.5f }, "over a stub the ray goes on");
    Check(!over.Keeps("a:~build") && new ConstructionCut(default, 10, 0, 4, []) { Keep = "a:~build" } is var kept && kept.Keeps("a:~build#0") && !kept.Keeps("a:1"), "the piece on the cursor stays in sight");
    Check(Enumerable.Range(-9, 19).All(n => ConstructionCut.Sector(n * MathF.PI / 4) == ((n % 8) + 8) % 8) && ConstructionCut.Sector(.38f) == 0 && ConstructionCut.Sector(.41f) == 1, "eighths of a turn");
    // A roof at 6 m and a floor at 0: the cursor meets the floor; outside the cut, the roof.
    float? Roofed(Ray3 r) => r.Origin.Y > 6 ? r.Origin.Y - 6 : r.Origin.Y > 0 ? r.Origin.Y : null;
    Check(over.Through(new(new(0, 4, 0), -Vector3.UnitY), new(0, 5, 0), r => Roofed(r with { Origin = r.Origin + new Vector3(0, 5, 0) })) is { } low && MathF.Abs(low - 9) < .001f && over.Through(new(new(30, 9, 0), -Vector3.UnitY), default, Roofed) == 3, "the cursor goes through a roof that is cut away");
}

// A wall's collision opens with it (OpeningCollision).
{
    var wall = new AuthoredPlacement(EditorDocument.NewObjectId(), "wall", new(1, "wall.mesh"), new(new(5, 6, 7), new EulerAngles(40, 0, 0).ToQuaternion(), Vector3.One));
    var box = CollisionShape.Box(new(1.5f, .1f, 2), new(-1.5f, .1f, 2));
    var document = new EditorDocument(ProjectData.Create("collision"));
    document.AddBatch([wall], [], [new(AuthoredCollision.NewId(), "wall collision", wall.Transform, [box]) { AttachedTo = wall.Id }], "add");
    AuthoredCollision Now() => document.Project.Changes.Collisions.Values.Single(c => c.AttachedTo == wall.Id);
    bool Solid(Vector3 p) => Now().Shapes.Any(s => { var d = Vector3.Abs(p - s.Position); return d.X < s.Size.X && d.Y < s.Size.Y && d.Z < s.Size.Z; });
    // A door 1 x 2.1 m in the middle of the wall, on the floor.
    CutBoxOp Hole(float x) => new(Coordinates.GameToView(new Vector3(x, .1f, 1.05f)), Quaternion.Identity, new(.5f, 1.05f, .3f));
    var at = wall.Transform with { Position = wall.Transform.Position + Vector3.Transform(new(-1.5f, .1f, 0), wall.Transform.Rotation) };
    var door = document.PlaceInWall(wall.Id, new(EditorDocument.NewObjectId(), "door", new(2, "door.mesh"), at), null, at, Hole(-1.5f), "door").Piece;
    Check(!Solid(new(-1.5f, .1f, 1)) && Solid(new(-.5f, .1f, 1)) && Solid(new(-2.5f, .1f, 1)) && Solid(new(-1.5f, .1f, 3)) && Now().Whole == box, "a door's way through is open in the wall's collision");
    document.Undo(); Check(Now().Shapes.Single() == box && Now().Whole is null, "undo closes it");
    document.Redo(); document.Delete(door);
    Check(Now().Shapes.Single() == box && Now().Whole is null, "deleting the door closes the collision too");
}

// A door opens every layer of the wall it goes through, wherever their modules meet, and the boxes in their place (WallFit.Through).
foreach (float turn in new[] { 0f, .7f, 2.4f })
{
    var spin = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, turn); var origin = new Vector3(2600, -2590, 180);
    // Modules 3 m long, 4 high and 0.2 thick, from x-3 to x and from y to y+0.2 (thin: 0.06).
    var module = new Bounds3(new(-3, 0, -.2f), new(0, 4, 0));
    PlacementTransform At(float x, float y, float thick = 1, float high = 1, float yaw = 0) => new(origin + Vector3.Transform(new(x, y, 0), spin), spin * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, yaw), new(1, thick, high));
    var opening = new CutBoxOp(new(0, 1.05f, 0), Quaternion.Identity, new(.5f, 1.05f, .3f)); var half = new Vector2(.5f, 1.05f); var doorAt = At(.1f, .1f);
    var stands = new Dictionary<string, PlacementTransform>
    {
        ["full1"] = At(0, 0), ["full2"] = At(3, 0), ["full3"] = At(6, 0), // Meet at 0, in the door.
        ["thin1"] = At(.4f, .2f, .3f), ["thin2"] = At(3.4f, .2f, .3f), // Meet at 0.4, in the door too.
        ["across"] = At(1.5f, 1.8f), ["low"] = At(1.5f, .26f, .3f, .25f), ["corner"] = At(.65f, .26f, 1, 1, -MathF.PI / 2),
    };
    WallFit.Crossed Seen(string id, PlacementTransform at, bool layer = false) => new(id, WallFit.Span(module, stands[id], opening, at), WallFit.Across(module, stands[id], opening, at), layer);
    IReadOnlyList<WallFit.Crossed> Through(string[] ids, PlacementTransform? at = null, string? only = null, string layers = "") => WallFit.Through([.. ids.Select(i => Seen(i, at ?? doorAt, layers.Contains(i)))], half, only);
    string Names(IReadOnlyList<WallFit.Crossed> walls) => string.Join(' ', walls.Select(w => w.Id).Order());
    string[] all = [.. stands.Keys];
    Check(Names(Through(all)) == "full1 full2 thin1 thin2" && Through(all)[0].Id == "full1", $"every layer opens, whatever its seams ({turn})");
    Check(Names(Through(["thin1", .. all.Where(i => i != "thin1")])) == "full1 full2 thin1 thin2", $"from the lining's side too ({turn})");
    Check(Names(Through(all, only: "full2")) == "full1 full2 thin1 thin2" && Through(all, only: "full2")[0].Id == "full2" && Through(all, only: "none").Count == 0, $"the wall that was named comes first ({turn})");
    Check(Names(Through(all, layers: "thin1 thin2")) == "full1 full2 thin1 thin2" && Through(["thin1", "thin2"], layers: "thin1 thin2").Count == 0, $"a layer opens with its wall, never by itself ({turn})");
    Check(!Seen("corner", doorAt).Faces && Seen("thin1", doorAt).Faces && Seen("across", doorAt).Faces, $"a corner wall is no layer ({turn})");
    Check(Names(Through(all, At(-1.5f, .1f))) == "full1 thin1" && Names(Through(["full1", "full2", "across"])) == "full1 full2", $"only the modules in the way, not the wall across the corridor ({turn})");
    // Two full walls back to back: the opening comes out on the far side.
    stands["back"] = At(1.5f, .24f); var pair = Through(["full1", "full2", "back"]); var deep = WallFit.Deepened(opening, doorAt, pair);
    Check(Names(pair) == "back full1 full2" && deep.HalfSize.Z > .34f && WallFit.Deepened(opening, doorAt, Through(["full1", "full2"])) == opening, $"as deep as the layers ({turn})");

    var document = new EditorDocument(ProjectData.Create("Layers"));
    AuthoredPlacement New(string id, ulong mesh, PlacementTransform at) => new("a:" + id, id, new(mesh, $@"base\{mesh}.mesh"), at);
    var plain = CollisionShape.Box(new(1.5f, .1f, 2), new(-1.5f, .1f, 2));
    string[] walls = ["full1", "full2", "thin1", "thin2", "across"];
    // full1 has its box attached, the others' stand loose in their place, one with its rotation written the other way round.
    AuthoredCollision Of(string id) => new("c:" + id, id + " collision", id == "thin1" ? stands[id] with { Rotation = -stands[id].Rotation } : stands[id], [plain]) { AttachedTo = id == "full1" ? "a:full1" : null };
    var edited = Of("across") with { Id = "c:edited", Name = "a crate", Transform = At(.3f, -.3f) with { Scale = new(.2f, 1, .5f) } };
    document.AddBatch([.. walls.Select(w => New(w, 7, stands[w]))], [], [.. walls.Select(Of), edited], "Walls");
    var before = document.Project.Changes;
    (string, CutBoxOp)[] Cuts(PlacementTransform at) { var opened = Through(walls, at); var cut = WallFit.Deepened(opening, at, opened); return [.. opened.Select(w => ("a:" + w.Id, OpeningLink.Of("piece", at, cut, at).Cut(at, stands[w.Id], true) with { Link = null }))]; }
    string Open() => string.Join(' ', document.OpeningsOf(["a:door"]).Select(o => o.Wall[2..]).Order());
    float Shut(string id, PlacementTransform at, float near = -.19f, float far = .13f) => OpeningCollision.Blocked(document.Project.Changes.Collisions["c:" + id], opening, at, near, far);
    Check(Shut("full1", doorAt) is > .3f and < .7f && Shut("thin1", doorAt) > .5f && Shut("across", doorAt) == 0 && Shut("across", doorAt, -1.9f) > .9f && Shut("edited", doorAt) == 0 && Shut("edited", doorAt, -.19f, .5f) > .1f, $"what a collision closes ({turn})");
    var cuts = Cuts(doorAt); document.PlaceInWall(cuts[0].Item1, New("door", 9, doorAt), null, doorAt, cuts[0].Item2, "Place door", beside: cuts[1..]);
    var state = document.Project.Changes;
    Check(Open() == "full1 full2 thin1 thin2" && walls[..4].All(w => Shut(w, doorAt) == 0 && state.Collisions["c:" + w] is { Whole: not null } c && c.AttachedTo == "a:" + w), $"the boxes open too, attached or loose ({turn})");
    Check(state.Added["a:across"].MeshEdit is null && state.Collisions["c:across"] == before.Collisions["c:across"] && state.Collisions["c:edited"] == before.Collisions["c:edited"], $"the wall across the corridor and what stands elsewhere are left alone ({turn})");
    var slid = At(-1.2f, .1f); var ahead = Cuts(slid); document.PlaceInWall(ahead[0].Item1, null, "a:door", slid, ahead[0].Item2, "Move door", beside: ahead[1..]);
    state = document.Project.Changes;
    Check(Open() == "full1 thin1" && Shut("full1", slid) == 0 && Shut("thin1", slid) == 0 && new[] { "full2", "thin2" }.All(w => state.Added["a:" + w].MeshEdit is null && state.Collisions["c:" + w].Shapes.Single() == plain), $"moved, every layer left closes ({turn})");
    document.Undo(); Check(Open() == "full1 full2 thin1 thin2" && Shut("thin2", doorAt) == 0, $"one undo brings them back ({turn})");
    document.Delete("a:door"); state = document.Project.Changes;
    Check(walls.All(w => state.Added["a:" + w].MeshEdit is null && state.Collisions["c:" + w] is { Whole: null } c && c.Shapes.Single() == plain), $"deleted, every layer and box is whole ({turn})");
    document.Undo(); document.Undo(); state = document.Project.Changes;
    Check(walls.All(w => state.Added["a:" + w].MeshEdit is null && state.Collisions["c:" + w].Shapes.Single() == plain && state.Collisions["c:" + w].AttachedTo == before.Collisions["c:" + w].AttachedTo), $"undone, the loose boxes are loose again ({turn})");
    // Two pieces in one place: the box may be the other's.
    document.AddBatch([New("twin", 8, stands["thin1"])], [], [], "Twin"); cuts = Cuts(doorAt);
    document.PlaceInWall(cuts[0].Item1, New("door", 9, doorAt), null, doorAt, cuts[0].Item2, "Place door", beside: cuts[1..]);
    Check(document.Project.Changes.Collisions["c:thin1"].AttachedTo is null && Shut("thin1", doorAt) > .5f, $"a box that may be another piece's stays, and shows as closed ({turn})");
}

// A collision that follows its wall from another place opens where the wall does.
{
    var wall = new AuthoredPlacement("a:w", "wall", new(1, "wall.mesh"), new(new(5, 6, 7), new EulerAngles(40, 0, 0).ToQuaternion(), new(1.2f, .3f, 1)));
    var middle = wall.Transform.Position + Vector3.Transform(new(-1.8f, .03f, 2), wall.Transform.Rotation);
    var document = new EditorDocument(ProjectData.Create("collision"));
    document.AddBatch([wall], [], [new("c:wall", "box", new(middle, wall.Transform.Rotation, Vector3.One), [CollisionShape.Box(new(1.8f, .03f, 2))]) { AttachedTo = "a:w" }], "add");
    var at = new PlacementTransform(wall.Transform.Position + Vector3.Transform(new(-1, .03f, 0), wall.Transform.Rotation), wall.Transform.Rotation, Vector3.One); var hole = new CutBoxOp(new(0, 1.05f, 0), Quaternion.Identity, new(.5f, 1.05f, .3f));
    document.PlaceInWall("a:w", new("a:door", "door", new(2, "door.mesh"), at), null, at, OpeningLink.Of("piece", at, hole, at).Cut(at, wall.Transform, true) with { Link = null }, "door");
    var box = document.Project.Changes.Collisions["c:wall"]; var beside = at with { Position = at.Position + Vector3.Transform(new(-1.2f, 0, 0), at.Rotation) };
    Check(OpeningCollision.Blocked(box, hole, at, -.1f, .1f) == 0 && OpeningCollision.Blocked(box, hole, beside, -.1f, .1f) > .9f, "a collision set elsewhere opens where the door is");
    document.Delete("a:door"); Check(document.Project.Changes.Collisions["c:wall"] is { Whole: null, Shapes.Length: 1 }, "and closes with it");
}

// A piece on the cursor (PlaceFit): what it rests on, and that it touches it without entering it.
{
    var sofa = new Bounds3(new(-1, -.4f, 0), new(1, .5f, .9f)); var picture = new Bounds3(new(-.02f, -.5f, -.4f), new(.02f, .5f, .4f)); var lamp = new Bounds3(new(-.2f, -.2f, -.6f), new(.2f, .2f, 0));
    (Vector3 Min, Vector3 Max) Box(Bounds3 b, PlacementTransform t)
    {
        Vector3 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
        for (int i = 0; i < 8; i++) { var c = t.Position + Vector3.Transform(new((i & 1) == 0 ? b.Min.X : b.Max.X, (i & 2) == 0 ? b.Min.Y : b.Max.Y, (i & 4) == 0 ? b.Min.Z : b.Max.Z), t.Rotation); min = Vector3.Min(min, c); max = Vector3.Max(max, c); }
        return (min, max);
    }
    bool Near(float a, float b) => MathF.Abs(a - b) < .002f;
    Check(PlaceFit.On(Vector3.UnitZ, sofa.Size) == PlaceSurface.Floor && PlaceFit.On(Vector3.UnitX, sofa.Size) == PlaceSurface.AgainstWall
        && PlaceFit.On(Vector3.UnitX, picture.Size) == PlaceSurface.OnWall && PlaceFit.On(-Vector3.UnitZ, lamp.Size) == PlaceSurface.Ceiling, "what a piece rests on");
    var point = new Vector3(10, 20, 5);
    Check(Near(Box(lamp, PlaceFit.Rest(lamp, point, Vector3.UnitZ, 45, 0)).Min.Z, 5) && Near(Box(lamp, PlaceFit.Rest(lamp, point, -Vector3.UnitZ, 0, 0)).Max.Z, 5), "on the floor by its underside, under the ceiling by its top");
    foreach (float turn in new[] { 0f, 45, 90, 200 })
    {
        var (min, _) = Box(sofa, PlaceFit.Rest(sofa, point, Vector3.UnitX, turn, 0, floor: 4));
        Check(Near(min.X, 10) && Near(min.Z, 4), $"against the wall, on the floor, turned {turn}");
    }
    var (low, high) = Box(picture, PlaceFit.Rest(picture, point, Vector3.UnitY, 0, 0, floor: 3));
    Check(Near(low.Y, 20) && Near(high.Y, 20.04f) && Near((low.X + high.X) / 2, 10) && Near((low.Z + high.Z) / 2, 5), "a picture flat on the wall, its middle at the cursor");
    Check(Near(Box(sofa, PlaceFit.Rest(sofa, point, Vector3.UnitX, 0, .25f, floor: -9)).Min.Z, 5.25f), "a floor storeys below is not its floor; raised by hand");
    Check(PlaceFit.Rest(sofa, new(10.3f, 20.2f, 5), Vector3.UnitZ, 0, 0, step: .5f).Position is { X: 10.5f, Y: 20 }, "by steps of the grid");
    var corner = new Bounds3(new(-2, 0, 0), new(0, 1, 1)); var (a, b) = Box(corner, PlaceFit.Rest(corner, point, Vector3.UnitZ, 30, 0, centred: true));
    Check(Near((a.X + b.X) / 2, 10) && Near((a.Y + b.Y) / 2, 20), "furniture turns about its middle, wherever its origin is");
}

// Windows and doors placed with the cursor (WallFit): what they are, the wall under the ray, where they stand.
{
    Check(WallFit.KindOf(@"base\doors\window_frame_w100_a.mesh") == WallPieceKind.Window && WallFit.KindOf(@"base\x\door_frame_single_a.mesh") == WallPieceKind.Door
        && WallFit.KindOf(@"base\doors\doorbell_a.mesh") is null && WallFit.KindOf(@"base\windows\chair_a.mesh") is null && WallFit.KindOf(@"base\outdoor_lamp.mesh") is null, "windows and doors by their file name");
    // A wall 4 m long, 3 m high and 0.2 m thick in mesh space (Y up), turned and far from the origin.
    var wall = new EditableMesh { Parts = [new EditablePart()] };
    var part = wall.Parts[0]; Vector3 half = new(2, 1.5f, .1f);
    for (int i = 0; i < 8; i++) part.Positions.Add(new((i & 1) == 0 ? -half.X : half.X, (i & 2) == 0 ? -half.Y : half.Y, (i & 4) == 0 ? -half.Z : half.Z));
    foreach (int i in new[] { 0, 1, 3, 0, 3, 2, 4, 7, 5, 4, 6, 7, 0, 4, 5, 0, 5, 1, 2, 3, 7, 2, 7, 6, 0, 2, 6, 0, 6, 4, 1, 5, 7, 1, 7, 3 }) part.Indices.Add(i);
    foreach (float turn in new[] { 0f, .7f, 2.4f, -1.9f })
    {
        var at = new PlacementTransform(new(-2210.5f, 1840.25f, 12), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, turn), Vector3.One);
        var outward = Vector3.Transform(Vector3.UnitY, at.Rotation);
        var eye = at.Position + outward * 5;
        var hit = WallFit.Hit(wall, at.ViewMatrix, new(Coordinates.GameToView(eye), Coordinates.GameToView(-outward)));
        Check(hit is { } h && MathF.Abs(h.Distance - 4.9f) < .01f && Vector3.Dot(h.Normal, outward) > .999f, $"the wall's face under the ray, facing the viewer ({turn})");
        var face = at.Position + outward * .1f;
        Check(MathF.Abs(WallFit.Thickness(wall, at.ViewMatrix, face, outward) - .2f) < .01f, $"the wall's thickness ({turn})");
        var along = Vector3.Cross(Vector3.UnitZ, outward); var (from, to) = WallFit.Extent(wall, at.ViewMatrix, along);
        Check(MathF.Abs(to - from - 4) < .01f && MathF.Abs(WallFit.Within(to, 1, from, to) - (to - .5f)) < .001f && MathF.Abs(WallFit.Within(to, 9, from, to) - (from + to) / 2) < .001f, $"a piece stays whole within the wall ({turn})");
        // Pieces thin along Y and along X, their origin away from their middle.
        foreach (var box in new[] { new Bounds3(new(0, -.05f, 0), new(1, .05f, 1.4f)), new Bounds3(new(-.05f, 0, .2f), new(.05f, 1, 1.6f)) })
        {
            var stands = WallFit.Stand(box, Vector3.One, at.Position, 10.9f, outward);
            var turned = WallFit.Stand(box, Vector3.One, at.Position, 10.9f, outward, flip: true);
            Vector3 Middle(PlacementTransform t) => t.Position + Vector3.Transform(box.Center, t.Rotation);
            var thin = box.Size.Y < box.Size.X ? Vector3.UnitY : Vector3.UnitX;
            var wanted = new Vector3(at.Position.X, at.Position.Y, 10.9f + box.Size.Z / 2);
            Check(Vector3.Distance(Middle(stands), wanted) < .002f && Vector3.Distance(Middle(turned), wanted) < .002f
                && Vector3.Dot(Vector3.Transform(thin, stands.Rotation), outward) > .999f && Vector3.Dot(Vector3.Transform(thin, turned.Rotation), outward) < -.999f, $"a piece stands in the wall, facing out, or in when turned round ({turn}, {(thin.X > 0 ? "X" : "Y")})");
        }
    }

    // A working door drawn open, its keypad on the wall: the frame gives the opening.
    Check(WallFit.OpeningParts([(@"d\door_leaf.mesh", new(1.4f, .1f, 2.5f)), (@"d\door_frame_a.mesh", new(1.6f, .3f, 2.6f)), (@"d\keypad.mesh", new(.2f, .1f, .4f)), (@"d\keypad_frame.mesh", new(.2f, .1f, .4f))]).SequenceEqual([1])
        && WallFit.OpeningParts([(@"d\leaf_l.mesh", new(1, .1f, 2.5f)), (@"d\leaf_r.mesh", new(1, .1f, 2.5f)), (@"d\keypad.mesh", new(.2f, .1f, .4f))]).SequenceEqual([0, 1]), "a working door opens the wall to its frame");
    Check(WallFit.OpeningParts([(@"d\door_frame_single_a.mesh", new(1.66f, .03f, 2.63f)), (@"d\door_sliding_casing_single_a.mesh", new(1.5f, .4f, 2.55f)), (@"d\door_sliding_c.mesh", new(1.41f, .1f, 2.47f))]).SequenceEqual([1]), "to its casing when it has one: the frame covers the edge");

    // A window with its collision, or a working door, and the opening: one undo step.
    var doc2 = new EditorDocument(ProjectData.Create("Building"));
    var stand = PlacementTransform.Identity;
    doc2.AddBatch([new("a:w", "w", new(7, @"base\7.mesh"), stand)], [], [], "Wall");
    var hole = new CutBoxOp(Vector3.Zero, Quaternion.Identity, new(.5f, .5f, .3f));
    var solid = new AuthoredCollision(AuthoredCollision.NewId(), "c", stand, [CollisionShape.Box(new(.5f), Vector3.Zero)]);
    doc2.PlaceInWall("a:w", new("a:p", "p", new(9, @"base\9.mesh"), stand), null, stand, hole, "Place window", collision: solid);
    Check(doc2.WallOf("a:p") == "a:w" && doc2.Project.Changes.Collisions.Values.Single().AttachedTo == "a:p", "a window comes with its collision");
    doc2.Undo();
    Check(doc2.WallOf("a:p") is null && doc2.Project.Changes.Collisions.IsEmpty && doc2.Project.Changes.Added.Count == 1, "one undo takes all of it back");
    var door = new AuthoredElement(AuthoredElement.NewId(), "door", ElementProperties.Preset(ElementKind.Door) with { Resource = @"base\door.ent", Door = new DoorSettings() }, stand);
    var made = doc2.PlaceInWall("a:w", null, null, stand, hole, "Place door", element: door);
    Check(doc2.WallOf(made.Piece) == "a:w" && doc2.Project.Changes.Elements.ContainsKey(made.Piece), "a working door opens the wall");
    doc2.Undo();
    Check(doc2.Project.Changes.Elements.IsEmpty && doc2.WallOf(made.Piece) is null, "and one undo takes it back");
}

// Walls drawn corner by corner (RoomPlan.Chain, Cover, Crosses).
{
    var kit = new RoomPlan.Wall[] { new(3, -3, 0, .2f), new(2, -2, 0, .2f), new(1, -1, 0, .2f) };
    // Where a wall piece really is, from above: its body's corners.
    static (Vector3 A, Vector3 B, Vector3 Face) Body(RoomPlan.Wall wall, PlacementTransform at)
    {
        Vector3 Of(float x, float y) => at.Position + Vector3.Transform(new Vector3(x * at.Scale.X, y, 0), at.Rotation);
        return (Of(wall.Start, wall.Inner), Of(wall.Start + wall.Length, wall.Inner), Vector3.Transform(Vector3.UnitY, at.Rotation));
    }
    var square = new Vector3[] { new(0, 0, 5), new(6, 0, 5), new(6, 4, 5), new(0, 4, 5) };
    var closed = RoomPlan.Chain(kit, square, true, false, false);
    Check(closed.Sides.Count == 4 && closed.Width == 6 && closed.Depth == 4, "Chain: a closed outline is a room of its size");
    Check(closed.Walls.All(w => { var b = Body(kit[w.Index], w.At); return Vector3.Dot(new Vector3(3, 2, 5) - b.A, b.Face) > 0; }), "Chain: the faces of a closed one look in");
    var other = RoomPlan.Chain(kit, [.. square.Reverse()], true, false, false);
    Check(other.Walls.All(w => { var b = Body(kit[w.Index], w.At); return Vector3.Dot(new Vector3(3, 2, 5) - b.A, b.Face) > 0; }), "Chain: also when drawn the other way round");
    var outside = RoomPlan.Chain(kit, square, true, true, false);
    Check(outside.Walls.All(w => Vector3.Dot(new Vector3(3, 2, 5) - w.At.Position, Vector3.Transform(Vector3.UnitY, w.At.Rotation)) < 0), "Chain: facades look out");
    var open = RoomPlan.Chain(kit, [new(0, 0, 0), new(4, 0, 0), new(4, 3, 0)], false, false, false);
    Check(open.Depth == 0 && open.Sides.Count == 2 && open.Walls.Sum(w => kit[w.Index].Length * w.At.Scale.X) is > 6.99f and < 7.01f, "Chain: an open one has its walls and no room");
    var askew = RoomPlan.Chain(kit, [new(0, 0, 0), new(2.5f, 0, 0)], false, false, false);
    Check(MathF.Abs(askew.Walls.Sum(w => kit[w.Index].Length * w.At.Scale.X) - 2.5f) < .001f, "Chain: a length the kit does not have is stretched to end there");
    var turned = RoomPlan.Chain(kit, [new(0, 0, 0), new(4, 0, 0), new(4, -3, 0)], false, false, false);
    Check(turned.Walls.Sum(w => kit[w.Index].Length * w.At.Scale.X) is > 7.39f and < 7.41f, "Chain: turning away from their side, both walls go on by their depth");
    var ell = RoomPlan.Cover([new(0, 0), new(6, 0), new(6, 3), new(3, 3), new(3, 5), new(0, 5)]);
    Check(ell is { Count: 2 } && MathF.Abs(ell.Sum(r => (r.X1 - r.X0) * (r.Y1 - r.Y0)) - 24) < .01f, "Cover: an L is two rectangles of its area");
    Check(RoomPlan.Cover([new(0, 0), new(4, 0), new(4, 4), new(0, 4)]) is { Count: 1 }, "Cover: a square is one");
    Check(RoomPlan.Cover([new(0, 0), new(4, 0), new(2, 3)]) is null, "Cover: slanted walls have none");
    Check(RoomPlan.Crosses([new(0, 0, 0), new(4, 0, 0), new(4, 4, 0), new(2, 4, 0), new(2, -1, 0)]), "Crosses: through the first wall");
    Check(!RoomPlan.Crosses([new(0, 0, 0), new(4, 0, 0), new(4, 4, 0), new(2, 4, 0), new(2, 1, 0)]), "Crosses: not when it stops before it");
    Check(!RoomPlan.Crosses([.. square, square[0]]), "Crosses: not when it closes the outline");
    Check(RoomPlan.Crosses([new(0, 0, 0), new(4, 0, 0), new(1, 0, 0)]), "Crosses: straight back over itself");
}
{
    // Furniture told from the names of the game's files: kinds, rooms, and words that only look alike.
    const string deco = @"base\environment\decoration\", furniture = deco + @"furniture\";
    foreach (var (file, kind) in new (string, FurnitureKind)[]
    {
        (furniture + @"bedroom\x\neokitsch_double_bed_a.mesh", FurnitureKind.Bed),
        (furniture + @"bedroom\x\poor_furniture_wardrobe_a.mesh", FurnitureKind.Wardrobe),
        (furniture + @"living_room\x\sofa_01_a.mesh", FurnitureKind.Sofa),
        (furniture + @"living_room\x\kitsch_sofa_b_armchair.mesh", FurnitureKind.Armchair),
        (furniture + @"living_room\x\rich_asian_side_table_a.mesh", FurnitureKind.Nightstand),
        (furniture + @"living_room\x\poor_residential_chair_a.mesh", FurnitureKind.Chair),
        (furniture + @"office\x\corpo_office_chair_a.mesh", FurnitureKind.OfficeChair),
        (furniture + @"office\x\entropy_file_cabinet_a.mesh", FurnitureKind.FilingCabinet),
        (furniture + @"kitchen\x\kitsch_fridge_a.mesh", FurnitureKind.Fridge),
        (furniture + @"kitchen\x\kitchen_table_a.mesh", FurnitureKind.Table),
        (furniture + @"bathroom\x\rich_toilet_a.mesh", FurnitureKind.Toilet),
        (furniture + @"bathroom\x\neokitsch_shower_a.mesh", FurnitureKind.Shower),
        (furniture + @"outdoor\x\neokitsch_deck_chair_a.mesh", FurnitureKind.Lounger),
        (deco + @"textiles\bedding\x\sofa_pillow_b.mesh", FurnitureKind.Bedding),
        (deco + @"lighting\residential\x\poor_desk_lamp_a.mesh", FurnitureKind.Lamp),
        (deco + @"lighting\street\x\street_lamp_c.mesh", FurnitureKind.StreetLamp),
        (deco + @"misc\music\x\keyboard_a.mesh", FurnitureKind.Music),
        (deco + @"electronics\devices\x\entropy_keyboard_a.mesh", FurnitureKind.Computer),
        (deco + @"garbage\bins\x\poor_trash_can_small_a.mesh", FurnitureKind.Bin),
        (deco + @"containers\packaging\x\cardboard_box_01_a.mesh", FurnitureKind.Box),
        (furniture + @"lab\x\morgue_sink_a.mesh", FurnitureKind.Lab)
    }) Check(FurnitureCatalog.Of(file) == kind, $"{file[(file.LastIndexOf('\\') + 1)..]} is furniture of kind {kind}");
    foreach (var file in new[]
    {
        furniture + @"x\embedded_panel_a.mesh", furniture + @"x\metal_tube_a.mesh", furniture + @"x\horse_stable_a.mesh", furniture + @"x\tablet_a.mesh",
        furniture + @"x\poor_sofa_a_destroyed.mesh", furniture + @"x\chair_proxy.mesh", deco + @"electronics\devices\x\electric_box_a.mesh", deco + @"garbage\trash\x\chair_leftovers.mesh",
        @"base\environment\architecture\x\wall_shelf_a.mesh", @"base\vehicles\x\seat_bed_a.mesh", deco + @"food\x\table_snack_a.mesh"
    }) Check(FurnitureCatalog.Of(file) is null, $"{file[(file.LastIndexOf('\\') + 1)..]} is not furniture");

    Check(FurnitureCatalog.Rooms(FurnitureKind.Chair).SequenceEqual([FurnitureRoom.Living, FurnitureRoom.Kitchen, FurnitureRoom.Office]), "a chair is in several rooms");
    Check(Enum.GetValues<FurnitureKind>().All(k => FurnitureCatalog.Rooms(k).Count > 0), "every kind of furniture has a room");
    Check(FurnitureCatalog.IsPart(furniture + @"x\entropy_fridge_a_door_l.mesh") && !FurnitureCatalog.IsPart(furniture + @"x\entropy_fridge_a.mesh"), "a door of a fridge is a part of it");
    Check(!FurnitureCatalog.IsPart(furniture + @"x\rich_asian_side_table_a.mesh"), "a side table is a whole table");
    Check(FurnitureCatalog.Names(["fri"], "Fridge") && FurnitureCatalog.Names(["door"], "Doors") && !FurnitureCatalog.Names(["door"], "Outdoors"), "typed words name a category by the start of its words");
}

// The way up a stair and the floor over it (StairFit), and the hole in that floor's collision.
{
    // 4 m up along +Y over 6 m, 2 m wide, 20 steps, with a handrail 5 cm wide a metre over them; view axes.
    static MeshAsset Stair(bool rail)
    {
        var at = new List<MeshVertex>(); var index = new List<uint>();
        void Level(float x0, float y0, float x1, float y1, float z)
        {
            uint n = (uint)at.Count;
            foreach (var (x, y) in new[] { (x0, y0), (x1, y0), (x1, y1), (x0, y1) }) at.Add(new(Coordinates.GameToView(new Vector3(x, y, z)), Vector3.UnitY));
            index.AddRange([n, n + 1, n + 2, n, n + 2, n + 3]);
        }
        for (int i = 0; i < 20; i++) { Level(0, i * .3f, 2, (i + 1) * .3f, (i + 1) * .2f); if (rail) Level(0, i * .3f, .05f, (i + 1) * .3f, (i + 1) * .2f + 1); }
        var part = new MeshPart("stair", 1, [.. at], [.. index]);
        return new("", "", [part], Bounds3.From(at.Select(v => v.Position)), "", 0);
    }
    var up = StairFit.Of(Stair(true));
    Check(up is not null && MathF.Abs(up.Top - 4) < .25f && up.Bottom < .5f, $"Stairs: the handrail is no step ({up?.Bottom} to {up?.Top})");
    var open = up!.Opening(3.8f)!.Value;
    Check(open.Y0 is > 2.1f and < 2.8f && MathF.Abs(open.Y1 - 6) < .11f && MathF.Abs(open.X1 - 2) < .11f, $"Stairs: the floor goes over the steps that leave less than the headroom (from {open.Y0})");
    Check(up.Opening(7) is null, "Stairs: a high ceiling stays whole");
    var slope = StairFit.Of(Stair(false))!.Slope();
    Check(slope is { } s && Vector3.Transform(Vector3.UnitY, s.Rotation).Z > .5f && MathF.Abs(s.Size.X - 1) < .06f && MathF.Abs(s.Position.Y - 3) < .2f, "Stairs: a slope to walk on goes up the way the steps do");
    Check(StairFit.Of(Stair(false) with { Parts = [new("flat", 1, [new(new(0, 0, 0), Vector3.UnitY), new(new(2, 0, 0), Vector3.UnitY), new(new(0, 0, 2), Vector3.UnitY)], [0, 1, 2])] }) is null, "Stairs: a landing goes nowhere");
    var origin = PlacementTransform.Identity; var turned = origin with { Position = new(5, 0, 0), Rotation = new EulerAngles(90, 0, 0).ToQuaternion() };
    Check(StairFit.Overlap(new(0, 0, 2, 6), origin, new(0, 0, 3, 4), turned) && !StairFit.Overlap(new(0, 0, 1, 6), origin, new(0, 0, 3, 4), turned), "Stairs: over each other from above, whatever way they are turned");

    // A floor tile of 6 by 3 m, 20 cm thick, with a hole of 2 by 3.6 m that goes past its edge.
    var tile = CollisionShape.Box(new(3, 1.5f, .1f), new(3, 1.5f, -.1f));
    var hole = new CutBoxOp(Coordinates.GameToView(new Vector3(2, 2.2f, 0)), Quaternion.Identity, Vector3.Abs(Coordinates.GameToView(new Vector3(1, 1.8f, 1))));
    var left = OpeningCollision.Around(tile, [hole]); float area = left.Sum(b => b.Size.X * b.Size.Y * 4);
    Check(left.Length == 3 && MathF.Abs(area - (18 - 2 * 2.6f)) < .01f && left.All(b => MathF.Abs(b.Size.Z - .1f) < .001f && MathF.Abs(b.Position.Z + .1f) < .001f), $"Floor collision: open where the stair comes up ({left.Length} boxes, {area} m2)");
    Check(OpeningCollision.Around(tile, [hole with { Center = Coordinates.GameToView(new Vector3(20, 2, 0)) }]) is [var same] && same == tile, "Floor collision: a hole elsewhere leaves it");
    var all = OpeningCollision.Around(tile, [hole with { Center = Coordinates.GameToView(tile.Position), HalfSize = new(9, 9, 9) }]);
    Check(all.Length == 1 && all[0].Size.Length() < .05f, "Floor collision: a tile that is all hole is not in the way");
    var plate = new EditableMesh { Parts = [new EditablePart { Positions = [new(0, 0, 0), new(1, 0, 0), new(1, 0, 1), new(0, 0, 1)], Normals = [Vector3.UnitY, Vector3.UnitY, Vector3.UnitY, Vector3.UnitY], Uv0 = [new(0, 0), new(1, 0), new(1, 1), new(0, 1)], Indices = [0, 1, 2, 0, 2, 3] }] };
    var speck = plate.Speck(); var speckSize = speck.Bounds.Size;
    Check(speck.TriangleCount == 1 && speckSize.X > 0 && speckSize.Y > 0 && speckSize.Z > 0 && speckSize.Length() < .005f && plate.TriangleCount == 2, "Floor mesh: a tile that is all hole leaves a speck, for the export");
}

// How doors open: the drawing follows the path read from the game.
{
    PlacementTransform At(float x, float y, float z, float yaw = 0) => new(new(x, y, z), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, yaw * MathF.PI / 180), Vector3.One);
    ImmutableArray<PlacementTransform> Way(Func<float, PlacementTransform> at) => [.. Enumerable.Range(0, 13).Select(i => at(i / 12f))];
    // A leaf whose mesh runs from its pivot to +X, 1.4 m wide, and its glass.
    var leaf = new Bounds3(new(0, -.05f, 0), new(1.4f, .05f, 2.4f)); var glass = new Bounds3(new(.2f, -.02f, 1), new(1.2f, .02f, 2));
    bool Near(Vector3 a, Vector3 b) => Vector3.Distance(a, b) < .01f;

    var slide = Way(s => At(-1.4f + 1.39f * s, 0, 0));
    var sliding = DoorSweep.Of([(leaf, [slide]), (glass, [slide])]);
    Check(sliding is [{ Kind: DoorSweepKind.Slides } one] && Near(one.Travel, new(1.39f, 0, 0)) && Near(one.Open()[0], new(-.01f, 0, 0)) && Near(one.Open()[2], new(1.39f, 0, 2.4f)),
        "Door: panel and glass that slide together are one leaf, open beside the doorway");
    var (points, across) = sliding[0].Pocket();
    Check(points.Length == 15 && points.All(p => p.X is > 0 and < 1.39f && p.Z is > 0 and < 2.4f) && across == Vector3.UnitY, "Door: the wall is asked for where the open leaf is, not in the doorway");
    Check(sliding[0].Arrow() is { Length: 7 } arrow && arrow[3].X > arrow[0].X + 1.3f, "Door: the arrow points the way the leaf goes");

    var turned = DoorSweep.Of([(leaf, [Way(s => At(-1.4f, 0, 0, 0)), Way(s => At(0, 0, 0, 180 + 90 * s))])]);
    Check(turned is [{ Kind: DoorSweepKind.Turns } back] && MathF.Abs(back.Angle - 90) < .1f, "Door: a way that does not move is not drawn");
    var (hinge, edge) = turned[0].Floor();
    Check(hinge.X == Math.Clamp(hinge.X, -.01f, .01f) && edge[0].X < -1.39f && MathF.Abs(edge[^1].X) < .01f && edge[^1].Y < -1.39f, "Door: a turning leaf sweeps from its hinge");
    Check(turned[0].Pocket().Points.Length == 0, "Door: a turning leaf needs no wall");
    var both = DoorSweep.Of([(leaf, [Way(s => At(0, 0, 0, 90 * s)), Way(s => At(0, 0, 0, -90 * s))])]);
    Check(both.Count == 2 && both[0].Floor().Edge[^1].Y > 1.3f && both[1].Floor().Edge[^1].Y < -1.3f, "Door: one that opens either way sweeps both sides");

    var pair = DoorSweep.Of([(leaf, [Way(s => At(-1.4f - 1.39f * s, 0, 0))]), (leaf, [Way(s => At(1.39f * s, 0, 0))])]);
    Check(pair.Count == 2 && pair[0].Travel.X < -1.3f && pair[1].Travel.X > 1.3f && pair[0].Pocket().Points.All(p => p.X < -1.4f), "Door: the leaves of a double door each go to their side");
    var up = DoorSweep.Of([(leaf, [Way(s => At(0, 0, 2.4f * s))])]);
    Check(up is [{ Kind: DoorSweepKind.Rises }] && up[0].Arrow()[3].Z > 3.5f, "Door: a gate that rises has its arrow up");
    var turnedSide = DoorSweep.Of([(new Bounds3(new(-.05f, 0, 0), new(.05f, 1.4f, 2.4f)), [Way(s => At(0, 1.39f * s, 0))])]);
    Check(turnedSide[0].Pocket() is { Points.Length: 15, Across: var side } && side == Vector3.UnitX, "Door: a leaf built along Y looks for its wall across X");
}

sealed class RecordingStudio : IStudio
{
    public string? Operation;
    public JsonObject? Input;
    public Task<JsonObject> CallAsync(string op, JsonObject? args, TimeSpan timeout, CancellationToken cancellation)
    {
        Operation = op;
        Input = args;
        return Task.FromResult(new JsonObject { ["ok"] = true });
    }
}
