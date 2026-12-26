// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using System.Text.Json.Nodes;
using NCWE.Core;
using NCWE.Formats;
using NCWE.Mcp;
using WolvenKit.RED4.Archive.Buffer;
using WolvenKit.RED4.Archive.CR2W;
using WolvenKit.RED4.Archive.IO;
using WolvenKit.RED4.Types;
using Quaternion = System.Numerics.Quaternion;
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using EulerAngles = NCWE.Core.EulerAngles;
using CollisionShape = NCWE.Core.CollisionShape;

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

// SpawnPoint element: validation, node generation, AlwaysLoaded sector/block export, CR2W round-trip, and MCP schema.
var spSettings = new SpawnPointSettings { Tags = ["  #example_spawn ", "#example_spawn", "#alt_tag"], Enabled = true, MarkerType = 0u }.Validated();
Check(spSettings.Tags.SequenceEqual(["#example_spawn", "#alt_tag"]), "spawn point settings trim and deduplicate tags");
try { _ = new SpawnPointSettings { Tags = ["   "] }.Validated(); throw new Exception("Empty tag accepted"); }
catch (InvalidDataException) { Check(true, "spawn point settings reject blank tags"); }

var projectId = Guid.Parse("6769fe49-3ed0-4df5-a3f0-3bf70f7d213e");
var spElement = new AuthoredElement(
    AuthoredElement.NewId(),
    "Example spawn",
    ElementProperties.Preset(ElementKind.SpawnPoint) with { SpawnPoint = spSettings },
    new PlacementTransform(new(-1934.22f, -1067.95f, 9.11f), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI), Vector3.One))
{
    NodeReference = "$/mod/ncwe_example_spawn_marker"
}.Validated();
try { _ = (spElement with { Transform = spElement.Transform with { Scale = new(2) } }).Validated(); throw new Exception("Scaled spawn point accepted"); }
catch (InvalidDataException) { Check(true, "spawn point rejects non-unit scale"); }

var spNode = SpawnPointNodes.Create(spElement);
Check(spNode.AlwaysLoaded && spNode.Node is worldStaticMarkerNode markerNode
    && markerNode.Data?.Chunk is worldSpawnPointMarker markerData
    && (uint)markerData.Type == 0u
    && markerNode.IsEnabled && markerNode.IsVisibleInGame && !markerNode.IsHostOnly
    && markerNode.Tags?.Tags.Select(t => t.GetResolvedText()).SequenceEqual(["#example_spawn", "#alt_tag"]) == true,
    "spawn point builds vanilla worldStaticMarkerNode + worldSpawnPointMarker + redTagList");

var world = WorldResourceWriter.Build(projectId, [], new Dictionary<ulong, ExportMeshInfo>(), elements: [(spElement, null, null)]);
var spSectorRes = world.Resources.Single(r => r.Path.EndsWith(".streamingsector", StringComparison.Ordinal));
var blockRes = world.Resources.Single(r => r.Path.EndsWith(".streamingblock", StringComparison.Ordinal));
var spSector = (worldStreamingSector)spSectorRes.File.RootChunk;
var spBlock = (worldStreamingBlock)blockRes.File.RootChunk;
Check(spSector.Category == Enums.worldStreamingSectorCategory.AlwaysLoaded && spSector.Level == 255
    && spSector.Nodes.Count == 1 && spSector.Nodes[0].Chunk is worldStaticMarkerNode
    && spSector.NodeRefs.Count == 1,
    "spawn point exports into an AlwaysLoaded level-255 sector with NodeRef");
Check(spBlock.Descriptors.Count == 1
    && spBlock.Descriptors[0].Category == Enums.worldStreamingSectorCategory.AlwaysLoaded
    && spBlock.Descriptors[0].Level == 0,
    "streaming block emits AlwaysLoaded sector descriptor (vanilla level 0) for spawn point");

// Full CR2W write -> read -> SectorReader round-trip verification (same gate ModExporter runs).
byte[] written;
using (var ms = new MemoryStream())
{
    using (var writer = new CR2WWriter(ms)) writer.WriteFile(spSectorRes.File);
    written = ms.ToArray();   // ToArray works after close (the writer disposes the stream)
}
using (var reader = new CR2WReader(new MemoryStream(written)))
{
    var code = reader.ReadFile(out var roundTripped);
    Check(code == EFileReadErrorCodes.NoError && roundTripped?.RootChunk is worldStreamingSector rtSector, "spawn point sector CR2W round-trip reads cleanly");
    var actualSector = (worldStreamingSector)roundTripped!.RootChunk;
    var rtMarker = actualSector.Nodes[0].Chunk as worldStaticMarkerNode;
    Check(rtMarker is not null && rtMarker.Data?.Chunk is worldSpawnPointMarker rtData && (uint)rtData.Type == 0u
        && rtMarker.Tags?.Tags.Select(t => t.GetResolvedText()).SequenceEqual(["#example_spawn", "#alt_tag"]) == true,
        "spawn point marker payload and tags survive CR2W round-trip");
    var id = new ResourceIdentity(1, spSectorRes.Path, "roundtrip");
    var before = SectorReader.Convert(spSector, id, _ => null);
    var after = SectorReader.Convert(actualSector, id, _ => null);
    var rtProps = after.Placements.Length == 1 ? after.Placements[0].Element : null;
    Check(rtProps is { Kind: ElementKind.SpawnPoint, SpawnPoint: not null }
        && rtProps.SpawnPoint!.Tags.SequenceEqual(["#example_spawn", "#alt_tag"]) && rtProps.SpawnPoint.Enabled,
        "spawn point sector survives SectorReader round-trip equality check");
    var rtSetups = actualSector.NodeData.Buffer.Data as worldNodeDataBuffer;
    Check(rtSetups is { Count: 1 } && rtSetups[0].SecondaryRefPointDistance == float.MaxValue,
        "spawn point setup carries the vanilla always-in-memory secondary distance");
}

var addElTool = tools.Single(t => (string?)t!["name"] == "add_elements")!;
var kindEnum = addElTool["inputSchema"]!["properties"]!["items"]!["items"]!["properties"]!["kind"]!["enum"]!.AsArray().Select(n => (string)n!).ToArray();
Check(kindEnum.Contains("spawn_point") && addElTool["inputSchema"]!["properties"]!["items"]!["items"]!["properties"]!.AsObject().ContainsKey("spawn_point"),
    "MCP add_elements schema exposes spawn_point kind and settings");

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
