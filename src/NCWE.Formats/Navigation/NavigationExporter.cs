// SPDX-License-Identifier: GPL-3.0-only
using NCWE.Core;
using NCWE.Core.Navigation;
using NCWE.Formats.CustomMeshes;
using WolvenKit.Common.FNV1A;
using WolvenKit.RED4.Archive.Buffer;
using WolvenKit.RED4.Archive.CR2W;
using WolvenKit.RED4.Archive.IO;
using WolvenKit.RED4.Types;

namespace NCWE.Formats.Navigation;

// Files: every sector written. Sectors: those of them that are the project's own, which its
// streaming block has to list (WorldResourceWriter.Build).
public sealed record NavigationExport(IReadOnlyList<CookedFile> Files, int Tiles, int Removed, int Added, IReadOnlyList<string> Skipped, IReadOnlyList<NavigationSector> Sectors);

// A navigation sector of the project's own: its tiles, and the box the camera streams it in from.
public sealed record NavigationSector(string Path, int Tiles, Bounds3 Streaming);

// The project's navigation tiles, written in the game's navigation sectors. A tile's data is
// embedded in its sector (GameNavigation): each sector the project changes is written whole at
// its own depot path, the same file but for the changed tiles' buffers, so the mod's copy takes
// the game's place. A tile left with nothing walkable is taken out of its resource (the game has
// no tile where nothing is walkable); a tile made where the game had none is added to the
// resource of its block. Where the game has no navigation in the whole block (a place built
// outside its world), the block becomes a sector of the project's own.
public static class NavigationExporter
{
    // How far the game streams its navigation: the same on every node of its 3,811 navigation sectors.
    public const float StreamingRange = 274.923126f;
    public const byte SectorLevel = 3;

    // A sector the game has but that does not read is an error, not a place without navigation:
    // a sector of the project's own would lie over the game's.
    public static NavigationExport Build(GameArchiveIndex index, Guid project, IReadOnlyDictionary<string, NavTileData> tiles, CancellationToken cancellation = default)
        => Build(path => index.ReadFile(path) ?? (index.Contains(path) ? throw new InvalidDataException($"The game's navigation sector could not be read: {path}") : null), project, tiles, cancellation);

    internal static NavigationExport Build(Func<string, CR2WFile?> read, Guid project, IReadOnlyDictionary<string, NavTileData> tiles, CancellationToken cancellation = default)
    {
        var skipped = new List<string>();
        var own = new List<(NavTileKey Key, NavTile Tile, byte[] Bytes)>();
        // Tile → the sector and resource holding it (a new tile goes to its block's first resource).
        var bySector = new Dictionary<string, List<(NavTileKey Key, string Resource, int DataIndex, NavTile Tile, byte[] Bytes, float Centre)>>(StringComparer.OrdinalIgnoreCase);
        var blocks = new Dictionary<(NavAgent, int, int), NavBlock>();
        foreach (var (name, data) in tiles.OrderBy(t => t.Key, StringComparer.Ordinal))
        {
            cancellation.ThrowIfCancellationRequested();
            var key = NavTileKey.Parse(name);
            var (blockX, blockY) = key.Block;
            if (!blocks.TryGetValue((key.Agent, blockX, blockY), out var block)) blocks[(key.Agent, blockX, blockY)] = block = GameNavigation.Read(read, key.Agent, blockX, blockY);
            var bytes = data.Bytes(); var tile = NavTile.Read(bytes);
            NavBlockPart? part = null; int dataIndex = -1;
            foreach (var candidate in block.Parts)
                foreach (var existing in candidate.Tiles)
                    if (existing.Key == key) { part = candidate; dataIndex = existing.DataIndex; }
            if (part is null)
            {
                if (tile.GroundCount == 0) continue;
                if (block.Parts.IsEmpty)
                {
                    // A second tile at one place is a state of a quest the game no longer has there.
                    if (key.Slot == 0) own.Add((key, tile, bytes));
                    else skipped.Add($"tile {key.X}; {key.Y} ({(key.Agent == NavAgent.Vehicle ? "vehicles" : "people")}): it follows a quest state of the game's navigation, which is no longer there");
                    continue;
                }
                part = block.Parts[0];
            }
            if (!bySector.TryGetValue(part.SectorPath, out var list)) bySector[part.SectorPath] = list = [];
            list.Add((key, part.ResourcePath, dataIndex, tile, bytes, part.Centre.Z));
        }

        var files = new List<CookedFile>(); int written = 0, removed = 0, added = 0;
        foreach (var (sectorPath, changes) in bySector.OrderBy(s => s.Key, StringComparer.OrdinalIgnoreCase))
        {
            cancellation.ThrowIfCancellationRequested();
            using var file = read(sectorPath) ?? throw new InvalidDataException($"The navigation sector is no longer in the game: {sectorPath}");
            var expected = new List<(string Resource, int X, int Y, byte[] Bytes)>();
            foreach (var group in changes.GroupBy(c => c.Resource, StringComparer.OrdinalIgnoreCase))
            {
                var resource = GameNavigation.Find(file, group.Key) ?? throw new InvalidDataException($"The navigation resource is no longer in its sector: {group.Key}");
                var gone = new List<int>();
                foreach (var change in group)
                {
                    bool empty = change.Tile.GroundCount == 0;
                    if (change.DataIndex >= 0)
                    {
                        var entry = resource.TilesData[change.DataIndex];
                        if (entry.TileX != change.Key.X || entry.TileY != change.Key.Y) throw new InvalidDataException($"The game's navigation changed: tile {change.Key.X}; {change.Key.Y} is not where it was.");
                        if (empty) { gone.Add(change.DataIndex); removed++; continue; }
                        resource.TileBuffers[(int)(uint)entry.BufferIndex] = new DataBuffer(change.Bytes);
                        expected.Add((group.Key, change.Key.X, change.Key.Y, change.Bytes)); written++;
                    }
                    else
                    {
                        resource.TileBuffers.Add(new DataBuffer(change.Bytes));
                        resource.TilesData.Add(new worldNavigationTileData
                        {
                            TileX = change.Key.X, TileY = change.Key.Y, TileIndex = (uint)Place(change.Key.X, change.Key.Y), BufferIndex = (uint)(resource.TileBuffers.Count - 1),
                            AgentSize = change.Key.Agent == NavAgent.Vehicle ? Enums.NavGenAgentSize.Vehicle : Enums.NavGenAgentSize.Human, TileRef = (ulong)long.MaxValue,
                        });
                        expected.Add((group.Key, change.Key.X, change.Key.Y, change.Bytes)); added++;
                    }
                    Cover(resource, change.Tile, change.Centre);
                }
                // Tiles with nothing left: out of the resource with their data (unless another tile uses
                // the same), the buffers that follow moving up one place. A tile's own number is its
                // place in the block and does not change.
                foreach (int at in gone.OrderDescending())
                {
                    int buffer = (int)(uint)resource.TilesData[at].BufferIndex;
                    resource.TilesData.RemoveAt(at);
                    if (resource.TilesData.Any(t => (uint)t.BufferIndex == buffer)) continue;
                    resource.TileBuffers.RemoveAt(buffer);
                    foreach (var entry in resource.TilesData)
                        if ((uint)entry.BufferIndex > buffer) entry.BufferIndex = (uint)entry.BufferIndex - 1;
                }
            }
            files.Add(Write(sectorPath, file, expected));
        }

        var sectors = new List<NavigationSector>();
        foreach (var block in own.GroupBy(t => t.Key.Block).OrderBy(b => b.Key.X).ThenBy(b => b.Key.Y))
        {
            cancellation.ThrowIfCancellationRequested();
            var expected = new List<(string Resource, int X, int Y, byte[] Bytes)>();
            using var file = OwnSector(project, block.Key.X, block.Key.Y, block, expected, out var streaming);
            string path = OwnSectorPath(project, block.Key.X, block.Key.Y);
            files.Add(Write(path, file, expected)); sectors.Add(new(path, expected.Count, streaming));
        }
        return new(files, written, removed, added, skipped, sectors);
    }

    public static string OwnSectorPath(Guid project, int blockX, int blockY)
        => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{WorldResourceWriter.Namespace(project)}\\sectors\\navigation_{blockX}_{blockY}.streamingsector");

    // A block as the game writes its own (the values are those of all its 17,244 navigation nodes):
    // for each mesh, people then vehicles, a node at the middle of the block and of its tiles'
    // heights, and the resource with the tiles embedded in the sector.
    private static CR2WFile OwnSector(Guid project, int blockX, int blockY, IEnumerable<(NavTileKey Key, NavTile Tile, byte[] Bytes)> tiles,
        List<(string Resource, int X, int Y, byte[] Bytes)> expected, out Bounds3 streaming)
    {
        const float Half = NavTile.BlockSize / 2;
        float x = blockX * NavTile.BlockSize + Half, y = blockY * NavTile.BlockSize + Half;
        var sector = new worldStreamingSector
        {
            CookingPlatform = Enums.ECookingPlatform.PLATFORM_PC, Version = NodeSetups.SectorVersion, Level = SectorLevel, Category = Enums.worldStreamingSectorCategory.Navigation
        };
        sector.VariantIndices.Add(0);
        var setups = new worldNodeDataBuffer(); sector.NodeData.Buffer.Data = setups;
        sector.NodeData.Buffer.Parent = sector; sector.NodeData.Buffer.RootChunk = sector;
        sector.NodeData.Buffer.ParentTypes.Add("worldStreamingSector.transforms");
        var file = new CR2WFile { RootChunk = sector };
        float lowest = float.PositiveInfinity, highest = float.NegativeInfinity;
        foreach (var mesh in tiles.GroupBy(t => t.Key.Agent).OrderBy(m => m.Key))
        {
            string name = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{blockX}_{blockY}_{(int)mesh.Key}"), resourcePath = $"{WorldResourceWriter.Namespace(project)}\\navigation\\navigation_{name}.navmesh";
            var agent = mesh.Key == NavAgent.Vehicle ? Enums.NavGenAgentSize.Vehicle : Enums.NavGenAgentSize.Human;
            float low = mesh.Min(t => t.Tile.Minimum.Z), high = mesh.Max(t => t.Tile.Maximum.Z), middle = (low + high) / 2, reach = MathF.Max(high - middle, middle - low);
            lowest = MathF.Min(lowest, low); highest = MathF.Max(highest, high);
            var resource = new worldNavigationTileResource
            {
                CookingPlatform = Enums.ECookingPlatform.PLATFORM_PC, AgentSize = agent,
                LocalBoundingBox = new() { Min = new() { X = -Half, Y = -Half, Z = -reach, W = 0 }, Max = new() { X = Half, Y = Half, Z = reach, W = 0 } }
            };
            foreach (var (key, _, bytes) in mesh.OrderBy(t => t.Key.X).ThenBy(t => t.Key.Y))
            {
                resource.TilesData.Add(new worldNavigationTileData { TileX = key.X, TileY = key.Y, TileIndex = (uint)Place(key.X, key.Y), BufferIndex = (uint)resource.TileBuffers.Count, AgentSize = agent });
                resource.TileBuffers.Add(new DataBuffer(bytes));
                expected.Add((resourcePath, key.X, key.Y, bytes));
            }
            var node = new worldNavigationNode
            {
                DebugName = "navNode_" + name, SourcePrefabHash = FNV1A64HashAlgorithm.HashString($"ncwe:{project:N}:navigation"),
                NavigationTileResource = new CResourceAsyncReference<worldNavigationTileResource>(resourcePath, InternalEnums.EImportFlags.Embedded)
            };
            var setup = NodeSetups.Authored(node, PlacementTransform.Identity with { Position = new(x, y, middle) }, FNV1A64HashAlgorithm.HashString($"ncwe:{project:N}:navigation:{name}"), 0, StreamingRange, false);
            setup.SecondaryRefPointPosition = new WolvenKit.RED4.Types.Vector3(); setup.SecondaryRefPointDistance = float.MaxValue;
            setup.NodeIdx = (ulong)sector.Nodes.Count;
            setups.Add(setup); sector.Nodes.Add(new(node));
            sector.LocalInplaceResource.Add(new CResourceReference<CResource>(resourcePath, InternalEnums.EImportFlags.Embedded));
            file.EmbeddedFiles.Add(new CR2WEmbedded { FileName = resourcePath, Content = resource });
        }
        // The game's box is its nodes' range in height too, even where its ground reaches 340 m
        // past it (the nodes themselves are checked in 2D). A place of the project's own can have
        // floors hundreds of metres apart in one block: here the range counts from the lowest and
        // the highest tile, so that the sector is there on every floor.
        streaming = new(new(x - StreamingRange, y - StreamingRange, lowest - StreamingRange), new(x + StreamingRange, y + StreamingRange, highest + StreamingRange));
        return file;
    }

    private static CookedFile Write(string path, CR2WFile file, List<(string Resource, int X, int Y, byte[] Bytes)> expected)
    {
        using var stream = new MemoryStream();
        using (var writer = new CR2WWriter(stream, System.Text.Encoding.UTF8, true)) writer.WriteFile(file);
        var bytes = stream.ToArray();
        Verify(path, bytes, expected);
        return new(path, bytes);
    }

    // The number the game gives a tile: its place in its block of 5 x 5 (every one of its 421,404 tiles follows it).
    public static int Place(int tileX, int tileY) => (tileX - NavTile.Block(tileX) * NavTile.PerBlock) * NavTile.PerBlock + tileY - NavTile.Block(tileY) * NavTile.PerBlock;

    // A resource's box (around its node, whose centre stays) holds its tiles' heights: a tile
    // that reaches lower or higher than the game's widens it.
    private static void Cover(worldNavigationTileResource resource, NavTile tile, float centre)
    {
        if (tile.Vertices.Length == 0) return;
        var box = resource.LocalBoundingBox;
        float half = MathF.Max(MathF.Abs(box.Max.Z), MathF.Abs(box.Min.Z)), needed = MathF.Max(tile.Maximum.Z - centre, centre - tile.Minimum.Z);
        if (needed <= half + .001f) return;
        box.Min.Z = -needed; box.Max.Z = needed;
    }

    // The written sector reads back with every changed tile's data in its resource.
    private static void Verify(string path, byte[] bytes, List<(string Resource, int X, int Y, byte[] Bytes)> expected)
    {
        using var stream = new MemoryStream(bytes); using var reader = new CR2WReader(stream);
        if (reader.ReadFile(out var file) != EFileReadErrorCodes.NoError || file is null) throw new InvalidDataException($"The navigation sector written does not read back: {path}");
        using (file)
        {
            if (file.RootChunk is not worldStreamingSector sector || sector.Nodes.Count == 0) throw new InvalidDataException($"The navigation sector written lost its nodes: {path}");
            foreach (var (resourcePath, x, y, tile) in expected)
            {
                var resource = GameNavigation.Find(file, resourcePath) ?? throw new InvalidDataException($"The navigation sector written lost a resource: {resourcePath}");
                bool found = false;
                foreach (var entry in resource.TilesData)
                    if (entry.TileX == x && entry.TileY == y && resource.TileBuffers[(int)(uint)entry.BufferIndex].Buffer.GetBytes().AsSpan().SequenceEqual(tile)) found = true;
                if (!found) throw new InvalidDataException($"The navigation sector written does not hold tile {x}; {y} as made: {path}");
            }
        }
    }
}
