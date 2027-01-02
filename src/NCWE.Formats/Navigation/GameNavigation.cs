// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using System.Globalization;
using NCWE.Core.Navigation;
using WolvenKit.RED4.Archive.Buffer;
using WolvenKit.RED4.Archive.CR2W;
using WolvenKit.RED4.Types;
using Vector3 = System.Numerics.Vector3;

namespace NCWE.Formats.Navigation;

// Where the game keeps its navigation mesh. Tiles (32.4 m) come by blocks of 5 × 5: one resource
// navigation_<x>_<y>_<mesh>.navmesh (mesh 0: people, 1: vehicles) for block (x; y), 162 m wide. A
// resource is not a file of its own: it is embedded in a streaming sector
// navigation_<x>_<y>_<z>_3.streamingsector (256 m cells, category Navigation), whose
// worldNavigationNode stands at the block's centre. A few blocks have a resource in two sectors
// one above the other; a tile place can also hold several tiles, one per state of a quest.
public sealed record NavBlockTile(NavTileKey Key, int DataIndex, NavTile Tile, bool HasVariants);

public sealed record NavBlockPart(string SectorPath, string ResourcePath, int NodeIndex, Vector3 Centre, float HalfHeight, ImmutableArray<NavBlockTile> Tiles);

public sealed record NavBlock(NavAgent Agent, int X, int Y, ImmutableArray<NavBlockPart> Parts)
{
    public IEnumerable<NavBlockTile> Tiles => Parts.SelectMany(p => p.Tiles);
    public bool IsEmpty => Parts.IsEmpty;
}

public static class GameNavigation
{
    public const string SectorFolder = @"base\worlds\03_night_city\_compiled\default\";
    public const string ResourceFolder = @"base\worlds\03_night_city\sectors\_generated\navigation\resources\";
    public const float SectorSize = 256;
    // Sector heights the game uses (cells of 256 m): from −512 m to 1024 m.
    private const int LowestSector = -2, HighestSector = 3;

    public static string ResourcePath(NavAgent agent, int blockX, int blockY)
        => string.Create(CultureInfo.InvariantCulture, $"{ResourceFolder}navigation_{blockX}_{blockY}_{(int)agent}.navmesh");

    public static string SectorPath(int x, int y, int z) => string.Create(CultureInfo.InvariantCulture, $"{SectorFolder}navigation_{x}_{y}_{z}_3.streamingsector");

    // The sectors that can hold a block's resource: the cell its centre falls in, at any height.
    public static IEnumerable<string> SectorCandidates(int blockX, int blockY)
    {
        int x = (int)Math.Floor((blockX * NavTile.BlockSize + NavTile.BlockSize / 2) / SectorSize), y = (int)Math.Floor((blockY * NavTile.BlockSize + NavTile.BlockSize / 2) / SectorSize);
        for (int z = LowestSector; z <= HighestSector; z++) yield return SectorPath(x, y, z);
    }

    // A block of one mesh as the game has it (no part: the game has no navigation there).
    public static NavBlock Read(GameArchiveIndex index, NavAgent agent, int blockX, int blockY) => Read(index.ReadFile, agent, blockX, blockY);

    // read: a file of the game by its path, null when it has none there.
    internal static NavBlock Read(Func<string, CR2WFile?> read, NavAgent agent, int blockX, int blockY)
    {
        string resource = ResourcePath(agent, blockX, blockY);
        var parts = ImmutableArray.CreateBuilder<NavBlockPart>();
        var slots = new Dictionary<(int, int), int>();
        foreach (string path in SectorCandidates(blockX, blockY))
        {
            using var file = read(path);
            if (file is null) continue;
            if (Part(file, path, resource, agent, slots) is { } part) parts.Add(part);
        }
        return new(agent, blockX, blockY, parts.ToImmutable());
    }

    private static NavBlockPart? Part(CR2WFile file, string sectorPath, string resourcePath, NavAgent agent, Dictionary<(int, int), int> slots)
    {
        if (file.RootChunk is not worldStreamingSector sector || Find(file, resourcePath) is not { } resource) return null;
        int node = NodeOf(sector, resourcePath);
        var centre = Vector3.Zero;
        if (sector.NodeData.Buffer.Data is worldNodeDataBuffer setups && setups.FirstOrDefault(s => s.NodeIndex() == node) is { } setup)
            centre = new(setup.Transform.Position.X, setup.Transform.Position.Y, setup.Transform.Position.Z);
        var tiles = ImmutableArray.CreateBuilder<NavBlockTile>(resource.TilesData.Count);
        for (int i = 0; i < resource.TilesData.Count; i++)
        {
            var data = resource.TilesData[i];
            int buffer = (int)(uint)data.BufferIndex;
            if (buffer >= resource.TileBuffers.Count) continue;
            var bytes = resource.TileBuffers[buffer].Buffer.GetBytes();
            if (!NavTile.IsTile(bytes)) continue;
            var tile = NavTile.Read(bytes);
            int slot = slots.GetValueOrDefault((tile.X, tile.Y));
            slots[(tile.X, tile.Y)] = slot + 1;
            tiles.Add(new(new(agent, tile.X, tile.Y, slot), i, tile, data.AllVariantIDs.Count > 0 || data.ActiveVariantIDs.Count > 0));
        }
        return new(sectorPath, resourcePath, node, centre, resource.LocalBoundingBox.Max.Z, tiles.ToImmutable());
    }

    // The resource of that path among the files a sector embeds.
    public static worldNavigationTileResource? Find(CR2WFile file, string resourcePath)
    {
        foreach (var embedded in file.EmbeddedFiles)
            if (embedded.Content is worldNavigationTileResource resource && string.Equals(embedded.FileName, resourcePath, StringComparison.OrdinalIgnoreCase)) return resource;
        return null;
    }

    private static int NodeOf(worldStreamingSector sector, string resourcePath)
    {
        for (int i = 0; i < sector.Nodes.Count; i++)
            if (sector.Nodes[i].Chunk is worldNavigationNode node && string.Equals(node.NavigationTileResource.DepotPath.GetResolvedText(), resourcePath, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }
}
