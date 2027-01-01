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

// The render's rules ("render": only them).
GameExposureTests.Run(Check);
GameLightTests.Run(Check);
LampCellsTests.Run(Check); CubeFacesTests.Run(Check); DepthTilesTests.Run(Check);
OcclusionHistoryTests.Run(Check);
ProbeAmbientTests.Run(Check);
ProbeCoverageTests.Run(Check);
VolumeSolidTests.Run(Check);
if (args is ["render"]) return;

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
