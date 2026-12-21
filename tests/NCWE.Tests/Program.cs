// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using System.Text.Json.Nodes;
using NCWE.Core;
using NCWE.Mcp;

static void Check(bool condition, string scenario)
{
    if (!condition) throw new Exception(scenario);
    Console.WriteLine($"PASS {scenario}");
}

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

// Carry attached collisions: duplicate takes the attached project collisions along and re-attaches them.
var carry = new EditorDocument(ProjectData.Create("Restore"));
var carrySnapshot = new SectorSnapshot(sector, 2, 1, "exterior", [Mesh(0), Mesh(1)], []);
carry.Attach(carrySnapshot);
var lampIds = carrySnapshot.Placements.Select(p => p.Id).ToArray();
carry.AddCollision(new AuthoredCollision(AuthoredCollision.NewId(), "Lamp 0 collision",
    carry.TryGetObject(lampIds[0])!.Transform, [CollisionShape.Box(new(.5f))]) { AttachedTo = lampIds[0] });
var plain = carry.DuplicateMany([lampIds[0]]);
Check(plain.Count == 1 && carry.Project.Changes.Collisions.Values.Count(c => c.AttachedTo == plain.Single()) == 0,
    "duplicate without carry stays mesh-only");
carry.Undo();
var carried = carry.DuplicateMany([lampIds[0]], carryAttachedCollisions: true);
var meshCopy = carried.Select(id => carry.TryGetObject(id)).OfType<ScenePlacement>().Single(o => o.Mesh is not null);
var collisionCopy = carried.Select(id => carry.Project.Changes.Collisions.GetValueOrDefault(id)).OfType<AuthoredCollision>().Single();
Check(carried.Count == 2 && collisionCopy.AttachedTo == meshCopy.Id, "duplicate with carry attaches the collision copy to the mesh copy");
carry.Undo();
var boxId = carry.AttachedCollisions(lampIds[0]).Single();
var both = carry.DuplicateMany([lampIds[0], boxId], carryAttachedCollisions: true);
Check(both.Count == 2 && carry.Project.Changes.Collisions.GetValueOrDefault(both[1])!.AttachedTo == both[0],
    "a selected attached collision is carried once, attached to the mesh copy");
carry.Undo();
var orphan = carry.DuplicateMany([boxId], carryAttachedCollisions: true);
Check(orphan.Count == 1 && carry.Project.Changes.Collisions[orphan[0]].AttachedTo is null,
    "carried collision without its mesh stays detached");
carry.Undo();
// Same-batch attachment: what prefab paste (PlacePrefabs → AddBatch) relies on.
var batchMeshId = "a:" + Guid.NewGuid().ToString("N");
carry.AddBatch([new AuthoredPlacement(batchMeshId, "batch mesh", new(42, @"base\lamp.mesh"), new(new(5, 0, 0), Quaternion.Identity, Vector3.One))],
    [], [new AuthoredCollision(AuthoredCollision.NewId(), "batch collision", new(new(5, 0, 0), Quaternion.Identity, Vector3.One), [CollisionShape.Box(new(.5f))]) { AttachedTo = batchMeshId }], "batch");
Check(carry.Project.Changes.Collisions.Values.Any(c => c.AttachedTo == batchMeshId), "collision attaches to a mesh added in the same batch");

// A game collision actor bound to a game mesh (exact transform — CollisionOf) is carried as a project copy.
var game = new EditorDocument(ProjectData.Create("Restore"));
var gameSnapshot = new SectorSnapshot(sector, 2, 1, "exterior", [Mesh(0)], [])
{
    CollisionActors = [new CollisionActorRecord(1, 0, 7, 0, 1, "worldCookedCollisionNode", new(new(0, 0, 0), Quaternion.Identity, Vector3.One), [CollisionShape.Box(new(.4f))], 0)]
};
game.Attach(gameSnapshot);
var gameMeshId = gameSnapshot.Placements.Select(p => p.Id).Single();
Check(game.CollisionOf(gameMeshId).Count == 1, "the game actor is bound to the mesh at the same transform");
var gamePlain = game.DuplicateMany([gameMeshId]);
Check(gamePlain.Count == 1, "a game mesh duplicates alone without carry");
game.Undo();
var gameCarried = game.DuplicateMany([gameMeshId], carryAttachedCollisions: true);
var gameMeshCopy = gameCarried.Select(id => game.TryGetObject(id)).OfType<ScenePlacement>().Single(o => o.Mesh is not null);
var gameCopy = gameCarried.Select(id => game.Project.Changes.Collisions.GetValueOrDefault(id)).OfType<AuthoredCollision>().Single();
Check(gameCarried.Count == 2 && gameCopy.AttachedTo == gameMeshCopy.Id && gameCopy.Shapes.Length == 1,
    "the bound game actor is carried as a project collision attached to the mesh copy");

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
