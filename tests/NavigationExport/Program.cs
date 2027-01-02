// SPDX-License-Identifier: GPL-3.0-only
using NCWE.Core;
using NCWE.Core.Navigation;
using NCWE.Formats;
using NCWE.Formats.CustomMeshes;
using NCWE.Formats.Navigation;
using WolvenKit.Core.Compression;
using WolvenKit.RED4.Archive.Buffer;
using WolvenKit.RED4.Archive.CR2W;
using WolvenKit.RED4.Archive.IO;
using WolvenKit.RED4.Types;
using Vector3 = System.Numerics.Vector3;

CompressionSettings.Get().UseOodle = false;

static void Check(bool condition, string name)
{
    if (!condition) throw new Exception(name);
    Console.WriteLine($"PASS {name}");
}

// A tile with a square floor at each height (none: a tile with nothing walkable).
static NavTile Floors(NavAgent agent, int x, int y, params float[] heights)
{
    var vertices = new List<Vector3>(); var triangles = new List<NavTriangle>();
    float west = NavTile.Edge(x) + 4, south = NavTile.Edge(y) + 4;
    foreach (float up in heights)
    {
        int n = vertices.Count;
        vertices.AddRange([new(west, south, up), new(west + 20, south, up), new(west + 20, south + 20, up), new(west, south + 20, up)]);
        triangles.Add(new(n, n + 2, n + 1, NavArea.Regular)); triangles.Add(new(n, n + 3, n + 2, NavArea.Regular));
    }
    return NavTileBuilder.Build(x, y, NavAgentSettings.Of(agent), heights.Length == 0 ? 0 : heights.Min() - 3, heights.Length == 0 ? 3 : heights.Max() + 3, vertices, triangles, []);
}

static Dictionary<string, NavTileData> Project(params NavTile[] tiles) =>
    tiles.ToDictionary(t => new NavTileKey(t.Agent, t.X, t.Y, 0).ToString(), t => NavTileData.From(t, "zones"));

static CR2WFile Parse(byte[] bytes)
{
    using var reader = new CR2WReader(new MemoryStream(bytes));
    return reader.ReadFile(out var file) == EFileReadErrorCodes.NoError ? file! : throw new Exception("Unreadable sector");
}

static byte[] Bytes(CR2WFile file)
{
    using var output = new MemoryStream();
    using (var writer = new CR2WWriter(output, System.Text.Encoding.UTF8, true)) writer.WriteFile(file);
    return output.ToArray();
}

// The game: one sector, with people's navigation in block (0; 0) and a tile at (1; 1).
var gameTile = Floors(NavAgent.Human, 1, 1, 10);
string gamePath = GameNavigation.SectorPath(0, 0, 0), gameResource = GameNavigation.ResourcePath(NavAgent.Human, 0, 0);
var game = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
{
    var resource = new worldNavigationTileResource { LocalBoundingBox = new() { Min = new() { X = -81, Y = -81, Z = -20 }, Max = new() { X = 81, Y = 81, Z = 20 } } };
    resource.TilesData.Add(new worldNavigationTileData { TileX = 1, TileY = 1, TileIndex = 6, BufferIndex = 0 });
    resource.TileBuffers.Add(new DataBuffer(gameTile.Write()));
    var node = new worldNavigationNode { NavigationTileResource = new CResourceAsyncReference<worldNavigationTileResource>(gameResource, InternalEnums.EImportFlags.Embedded) };
    var sector = new worldStreamingSector { Version = NodeSetups.SectorVersion, Level = 3, Category = Enums.worldStreamingSectorCategory.Navigation };
    var setups = new worldNodeDataBuffer(); sector.NodeData.Buffer.Data = setups;
    sector.NodeData.Buffer.Parent = sector; sector.NodeData.Buffer.RootChunk = sector;
    sector.NodeData.Buffer.ParentTypes.Add("worldStreamingSector.transforms");
    setups.Add(NodeSetups.Authored(node, PlacementTransform.Identity with { Position = new(81, 81, 10) }, 1, 0, 100, false)); sector.Nodes.Add(new(node));
    using var file = new CR2WFile { RootChunk = sector };
    file.EmbeddedFiles.Add(new CR2WEmbedded { FileName = gameResource, Content = resource });
    game[gamePath] = Bytes(file);
}

var project = new Guid("6f0c2d4e-8a1b-4c3d-9e5f-102030405060");
NavigationExport Export(Dictionary<string, NavTileData> tiles) => NavigationExporter.Build(path => game.TryGetValue(path, out var bytes) ? Parse(bytes) : null, project, tiles);
string Own(int x, int y) => $@"ncwe\{project:N}\sectors\navigation_{x}_{y}.streamingsector";
// A sector's nodes with their placement and resource.
(worldStreamingSector Sector, (worldNavigationNode Node, worldCompiledNodeInstanceSetupInfo Setup, worldNavigationTileResource Resource)[] Nodes) Read(CookedFile file)
{
    var parsed = Parse(file.Bytes); var sector = (worldStreamingSector)parsed.RootChunk;
    return (sector, ((worldNodeDataBuffer)sector.NodeData.Buffer.Data!).Select(s =>
    {
        var node = (worldNavigationNode)sector.Nodes[s.NodeIndex()].Chunk!;
        return (node, s, GameNavigation.Find(parsed, node.NavigationTileResource.DepotPath.GetResolvedText()!)!);
    }).ToArray());
}
bool Holds(worldNavigationTileResource resource, params NavTile[] tiles) => resource.TilesData.Count == tiles.Length && tiles.All(t => resource.TilesData.Any(d =>
    d.TileX == t.X && d.TileY == t.Y && (uint)d.TileIndex == NavigationExporter.Place(t.X, t.Y) && resource.TileBuffers[(int)(uint)d.BufferIndex].Buffer.GetBytes().AsSpan().SequenceEqual(t.Write())));
bool Near(float a, float b) => MathF.Abs(a - b) < .01f;

// Far outside the game's world: tiles -465..-461 and 320..324 are block (-93; 64), its middle at (-14985; 10449).
var low = Floors(NavAgent.Human, -465, 324, 14905); var high = Floors(NavAgent.Human, -463, 322, 15445); var next = Floors(NavAgent.Human, -466, 324, 15000);
var apart = Export(Project(high, low, next));
Check(apart.Files.Select(f => f.Path).SequenceEqual([Own(-94, 64), Own(-93, 64)]) && apart.Sectors.Select(s => (s.Path, s.Tiles)).SequenceEqual([(Own(-94, 64), 1), (Own(-93, 64), 2)])
    && apart.Skipped.Count == 0 && apart.Tiles + apart.Added + apart.Removed == 0, "Each block the game has no navigation in gets a sector of the project's own");

var (tall, nodes) = Read(apart.Files[1]);
Check(tall.Category == Enums.worldStreamingSectorCategory.Navigation && tall.Level == 3 && tall.Version == NodeSetups.SectorVersion && tall.Nodes.Count == 1 && nodes.Length == 1
    && tall.LocalInplaceResource.Single().DepotPath == nodes[0].Node.NavigationTileResource.DepotPath, "The sector is a navigation sector as the game's");
var at = nodes[0].Setup;
Check(at.Position() == new Vector3(-14985, 10449, 15175), "Its node stands at the middle of the block and of its tiles' heights");
Check(at.NodeFlags == (Enums.ENodeFlags.FLAG_AllowForceStreamIn | Enums.ENodeFlags.FLAG_2DCheck | Enums.ENodeFlags.FLAG_Culling_IsCullable | Enums.ENodeFlags.FLAG_Culling_IsForceCulledAlways)
    && (float)at.StreamingDistance == 274.923126f && (float)at.SecondaryRefPointDistance == float.MaxValue && at.PlacementId() != 0, "Its node streams as the game's navigation nodes do");
var held = nodes[0].Resource;
Check(held.AgentSize == Enums.NavGenAgentSize.Human && held.LocalBoundingBox.Min.X == -81 && held.LocalBoundingBox.Max.Y == 81 && Near(held.LocalBoundingBox.Min.Z, -273) && Near(held.LocalBoundingBox.Max.Z, 273), "The resource's box holds its tiles");
Check(Holds(held, low, high) && Holds(Read(apart.Files[0]).Nodes.Single().Resource, next), "Each sector holds its block's tiles, byte for byte");

// Floors 540 m apart in one block: whoever stands on either is well inside the box.
var world = WorldResourceWriter.Build(project, [], new Dictionary<ulong, ExportMeshInfo>(), navigation: apart.Sectors);
var block = (worldStreamingBlock)Parse(Bytes(world.Resources.Single(r => r.Path == world.BlockPath).File)).RootChunk;
var listed = block.Descriptors.Single(d => d.Data.DepotPath == Own(-93, 64)); var box = listed.StreamingBox;
Check(block.Descriptors.Count == 2 && listed.Category == Enums.worldStreamingSectorCategory.Navigation && listed.Level == 3 && listed.NumNodeRanges == 1 && listed.Data.Flags == InternalEnums.EImportFlags.Soft, "The project's streaming block lists the sectors");
Check(Near(box.Min.X, -14985 - 274.923f) && Near(box.Max.X, -14985 + 274.923f) && Near(box.Min.Y, 10449 - 274.923f) && Near(box.Max.Y, 10449 + 274.923f) && box.Min.W == 1 && box.Max.W == 1
    && Near(box.Min.Z, 14902 - 274.923f) && Near(box.Max.Z, 15448 + 274.923f), "A tall block streams in from the range below its lowest tile to the range above its highest");

var moved = Floors(NavAgent.Human, 1, 1, 12); var beside = Floors(NavAgent.Human, 2, 1, 12);
var inside = Export(Project(moved, beside)); var mixed = Export(Project(moved, beside, low));
Check(inside.Files.Single().Path == gamePath && inside.Sectors.Count == 0 && inside.Tiles == 1 && inside.Added == 1 && Holds(Read(inside.Files[0]).Nodes.Single().Resource, moved, beside),
    "A block the game has keeps its sector, new tiles included");
Check(mixed.Files.Select(f => f.Path).SequenceEqual([gamePath, Own(-93, 64)]) && mixed.Files[0].Bytes.AsSpan().SequenceEqual(inside.Files[0].Bytes) && mixed.Tiles == 1 && mixed.Added == 1
    && mixed.Sectors.Single().Tiles == 1 && Holds(Read(mixed.Files[1]).Nodes.Single().Resource, low), "A tile elsewhere leaves the game's sector as it was");

var people = Floors(NavAgent.Human, 3, 3, 12); var cars = Floors(NavAgent.Vehicle, 3, 3, 12);
var both = Export(Project(people, cars)); var vehicles = Read(both.Files[1]).Nodes.Single();
Check(both.Files.Select(f => f.Path).SequenceEqual([gamePath, Own(0, 0)]) && vehicles.Resource.AgentSize == Enums.NavGenAgentSize.Vehicle && vehicles.Resource.TilesData[0].AgentSize == Enums.NavGenAgentSize.Vehicle
    && Holds(vehicles.Resource, cars), "Vehicles get a sector where the game has navigation for people only");
var farCars = Floors(NavAgent.Vehicle, -465, 324, 15000); var pair = Export(Project(farCars, low)); var two = Read(pair.Files.Single()).Nodes;
Check(two.Length == 2 && Holds(two[0].Resource, low) && Holds(two[1].Resource, farCars) && two[1].Resource.AgentSize == Enums.NavGenAgentSize.Vehicle && two[0].Setup.PlacementId() != two[1].Setup.PlacementId()
    && Near(pair.Sectors.Single().Streaming.Min.Z, 14902 - 274.923f) && Near(pair.Sectors.Single().Streaming.Max.Z, 15003 + 274.923f), "People and vehicles share their block's sector, a node each");

var empty = Floors(NavAgent.Human, -462, 321);
var nothing = Export(Project(empty));
Check(nothing.Files.Count == 0 && nothing.Sectors.Count == 0 && nothing.Skipped.Count == 0 && Export([]).Files.Count == 0, "Nothing is written for tiles with nothing walkable, nor without tiles");
Check(Export(Project(empty, low)).Files.Single().Bytes.AsSpan().SequenceEqual(Export(Project(low)).Files.Single().Bytes), "A tile with nothing walkable is left out of its sector");

var again = Export(Project(next, low, high));
Check(again.Files.Zip(apart.Files).All(f => f.First.Path == f.Second.Path && f.First.Bytes.AsSpan().SequenceEqual(f.Second.Bytes)) && again.Sectors.SequenceEqual(apart.Sectors), "The same tiles give the same files");

var states = Project(low); states[new NavTileKey(NavAgent.Human, low.X, low.Y, 1).ToString()] = states.Values.Single();
var kept = Export(states);
Check(kept.Sectors.Single().Tiles == 1 && kept.Skipped.Single().Contains("-465; 324"), "A second tile at one place is left out and named");
