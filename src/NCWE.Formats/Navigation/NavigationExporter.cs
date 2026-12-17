// SPDX-License-Identifier: GPL-3.0-only
using NCWE.Core.Navigation;
using NCWE.Formats.CustomMeshes;
using WolvenKit.RED4.Archive.CR2W;
using WolvenKit.RED4.Archive.IO;
using WolvenKit.RED4.Types;

namespace NCWE.Formats.Navigation;

public sealed record NavigationExport(IReadOnlyList<CookedFile> Files, int Tiles, int Removed, int Added, IReadOnlyList<string> Skipped);

// The project's navigation tiles, written in the game's navigation sectors. A tile's data is
// embedded in its sector (GameNavigation): each sector the project changes is written whole at
// its own depot path, the same file but for the changed tiles' buffers, so the mod's copy takes
// the game's place. A tile left with nothing walkable is taken out of its resource (the game has
// no tile where nothing is walkable); a tile made where the game had none is added to the
// resource of its block.
public static class NavigationExporter
{
    public static NavigationExport Build(GameArchiveIndex index, IReadOnlyDictionary<string, NavTileData> tiles, CancellationToken cancellation = default)
    {
        var skipped = new List<string>();
        // Tile → the sector and resource holding it (a new tile goes to its block's first resource).
        var bySector = new Dictionary<string, List<(NavTileKey Key, string Resource, int DataIndex, NavTile Tile, byte[] Bytes, float Centre)>>(StringComparer.OrdinalIgnoreCase);
        var blocks = new Dictionary<(NavAgent, int, int), NavBlock>();
        foreach (var (name, data) in tiles.OrderBy(t => t.Key, StringComparer.Ordinal))
        {
            cancellation.ThrowIfCancellationRequested();
            var key = NavTileKey.Parse(name);
            var (blockX, blockY) = key.Block;
            if (!blocks.TryGetValue((key.Agent, blockX, blockY), out var block)) blocks[(key.Agent, blockX, blockY)] = block = GameNavigation.Read(index, key.Agent, blockX, blockY);
            var bytes = data.Bytes(); var tile = NavTile.Read(bytes);
            NavBlockPart? part = null; int dataIndex = -1;
            foreach (var candidate in block.Parts)
                foreach (var existing in candidate.Tiles)
                    if (existing.Key == key) { part = candidate; dataIndex = existing.DataIndex; }
            if (part is null)
            {
                if (block.Parts.IsEmpty) { skipped.Add($"tile {key.X}; {key.Y} ({(key.Agent == NavAgent.Vehicle ? "vehicles" : "people")}): the game has no navigation there to add it to"); continue; }
                if (tile.GroundCount == 0) continue;
                part = block.Parts[0];
            }
            if (!bySector.TryGetValue(part.SectorPath, out var list)) bySector[part.SectorPath] = list = [];
            list.Add((key, part.ResourcePath, dataIndex, tile, bytes, part.Centre.Z));
        }

        var files = new List<CookedFile>(); int written = 0, removed = 0, added = 0;
        foreach (var (sectorPath, changes) in bySector.OrderBy(s => s.Key, StringComparer.OrdinalIgnoreCase))
        {
            cancellation.ThrowIfCancellationRequested();
            using var file = index.ReadFile(sectorPath) ?? throw new InvalidDataException($"The navigation sector is no longer in the game: {sectorPath}");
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
            using var stream = new MemoryStream();
            using (var writer = new CR2WWriter(stream, System.Text.Encoding.UTF8, true)) writer.WriteFile(file);
            var bytes = stream.ToArray();
            Verify(sectorPath, bytes, expected);
            files.Add(new(sectorPath, bytes));
        }
        return new(files, written, removed, added, skipped);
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
