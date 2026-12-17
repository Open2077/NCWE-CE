// SPDX-License-Identifier: GPL-3.0-only
using System.Globalization;
using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;

namespace NCWE.Core.Navigation;

// What a navigation zone does to the game's navigation mesh inside its box:
// - Rebuild: the mesh is generated again from the collision found there (the world as the project
//   leaves it: its own collisions, roads and ground included);
// - Block: no navigation at all (nobody walks or drives through);
// - Walkable: the box's floor is walkable, whatever the collision says;
// - Area: what is there changes kind (road, pavement, stairs...).
// A tile changes only inside the zones that touch it; the rest stays the game's own, triangle
// for triangle.
public enum NavZoneKind { Rebuild, Block, Walkable, Area }

[Flags]
public enum NavAgents { None = 0, Human = 1, Vehicle = 2, Both = 3 }

// A box in game space: its centre, its full size along its own axes, turned around the vertical.
public sealed record NavZone(string Id, string Name, NavZoneKind Kind, Vector3 Position, Vector3 Size, float Yaw)
{
    // Walkable: the kind of ground made; Area: the kind given.
    public NavArea Area { get; init; } = NavArea.Regular;
    public NavAgents Agents { get; init; } = NavAgents.Both;

    public const float MinimumSize = 0.2f, MaximumSize = 600;
    public static string NewId() => "n:" + Guid.NewGuid().ToString("N");
    public static bool IsZoneId(string? id) => id is not null && id.StartsWith("n:", StringComparison.Ordinal);

    public bool For(NavAgent agent) => (Agents & (agent == NavAgent.Vehicle ? NavAgents.Vehicle : NavAgents.Human)) != 0;
    [System.Text.Json.Serialization.JsonIgnore] public float Bottom => Position.Z - Size.Z / 2;
    [System.Text.Json.Serialization.JsonIgnore] public float Top => Position.Z + Size.Z / 2;

    public NavZone Validated()
    {
        if (!IsZoneId(Id)) throw new InvalidDataException("A navigation zone has an invalid identity.");
        if (!Enum.IsDefined(Kind)) throw new InvalidDataException("A navigation zone has an unknown kind.");
        if (!float.IsFinite(Position.X + Position.Y + Position.Z + Size.X + Size.Y + Size.Z + Yaw)) throw new InvalidDataException("A navigation zone must be finite.");
        if ((Agents & NavAgents.Both) == 0) throw new InvalidDataException("A navigation zone must apply to people, vehicles or both.");
        if (!WalkableAreas.Contains(Area)) throw new InvalidDataException("A navigation zone has an unknown kind of ground.");
        var size = Vector3.Clamp(Vector3.Abs(Size), new(MinimumSize), new(MaximumSize));
        float yaw = Yaw % 360;
        return this with { Name = string.IsNullOrWhiteSpace(Name) ? "Navigation zone" : Name.Trim(), Size = size, Yaw = yaw < 0 ? yaw + 360 : yaw, Agents = Agents & NavAgents.Both };
    }

    // The kinds of ground a zone can make: what the game's generator gives walkable surfaces.
    public static readonly IReadOnlyList<NavArea> WalkableAreas = [NavArea.Regular, NavArea.Road, NavArea.Pavement, NavArea.Terrain, NavArea.Stairs, NavArea.Crouchable, NavArea.Drones];

    // Point → the box's own axes (its centre at the origin).
    public Vector3 ToLocal(Vector3 point)
    {
        var (sin, cos) = MathF.SinCos(-Yaw * MathF.PI / 180);
        var d = point - Position;
        return new(d.X * cos - d.Y * sin, d.X * sin + d.Y * cos, d.Z);
    }

    public Vector3 ToWorld(Vector3 local)
    {
        var (sin, cos) = MathF.SinCos(Yaw * MathF.PI / 180);
        return Position + new Vector3(local.X * cos - local.Y * sin, local.X * sin + local.Y * cos, local.Z);
    }

    public bool ContainsFlat(float x, float y)
    {
        var local = ToLocal(new(x, y, Position.Z));
        return MathF.Abs(local.X) <= Size.X / 2 && MathF.Abs(local.Y) <= Size.Y / 2;
    }

    public bool Contains(Vector3 point) => point.Z >= Bottom && point.Z <= Top && ContainsFlat(point.X, point.Y);

    // The four corners of its footprint, counter-clockwise seen from above.
    public Vector2[] Footprint()
    {
        float x = Size.X / 2, y = Size.Y / 2;
        return [Flat(ToWorld(new(-x, -y, 0))), Flat(ToWorld(new(x, -y, 0))), Flat(ToWorld(new(x, y, 0))), Flat(ToWorld(new(-x, y, 0)))];
        static Vector2 Flat(Vector3 v) => new(v.X, v.Y);
    }

    public (Vector2 Minimum, Vector2 Maximum) FlatBounds()
    {
        var corners = Footprint();
        Vector2 low = corners[0], high = corners[0];
        foreach (var c in corners) { low = Vector2.Min(low, c); high = Vector2.Max(high, c); }
        return (low, high);
    }

    // The tiles its footprint touches.
    public IEnumerable<(int X, int Y)> Tiles()
    {
        var (low, high) = FlatBounds();
        var (x0, y0) = NavTile.At(low.X, low.Y); var (x1, y1) = NavTile.At(high.X, high.Y);
        for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++) yield return (x, y);
    }
}

// A tile of the game's navigation as the project leaves it (ChangeSet.NavTiles): its key names the
// mesh, the tile and, where the game keeps several tiles at one place (one per state of a quest),
// which of them. The data is the tile as the game stores it, compressed; Source tells which zones
// it was worked out for (NavZones.Signature), so a tile that no longer follows its zones is seen.
// Immutable: undo snapshots share it.
public sealed record NavTileData(byte[] Data, string Source)
{
    [System.Text.Json.Serialization.JsonIgnore] public string Hash => _hash ??= Convert.ToHexString(SHA256.HashData(Data))[..16];
    private string? _hash;

    public static NavTileData From(NavTile tile, string source)
    {
        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true)) deflate.Write(tile.Write());
        return new(output.ToArray(), source);
    }

    public NavTile Read() => NavTile.Read(Bytes());

    public byte[] Bytes()
    {
        using var input = new DeflateStream(new MemoryStream(Data), CompressionMode.Decompress);
        using var output = new MemoryStream();
        input.CopyTo(output);
        return output.ToArray();
    }

    public bool Equals(NavTileData? other) => other is not null && Source == other.Source && (ReferenceEquals(Data, other.Data) || Data.AsSpan().SequenceEqual(other.Data));
    public override int GetHashCode() => Hash.GetHashCode(StringComparison.Ordinal);
}

public static class NavZones
{
    // The zones that change a tile of a mesh, in the order they apply: rebuilt ground first, then
    // floors added by hand, then what is blocked, then kinds of ground.
    public static NavZone[] For(IEnumerable<NavZone> zones, NavAgent agent, int x, int y)
    {
        float west = NavTile.Edge(x), south = NavTile.Edge(y), east = west + NavTile.Size, north = south + NavTile.Size;
        return zones.Where(z => z.For(agent) && Touches(z, west, south, east, north))
            .OrderBy(z => z.Kind switch { NavZoneKind.Rebuild => 0, NavZoneKind.Walkable => 1, NavZoneKind.Block => 2, _ => 3 }).ThenBy(z => z.Id, StringComparer.Ordinal).ToArray();
    }

    private static bool Touches(NavZone zone, float west, float south, float east, float north)
    {
        var (low, high) = zone.FlatBounds();
        return low.X < east && high.X > west && low.Y < north && high.Y > south;
    }

    // What a tile was worked out for: the zones that change it, whatever their names.
    public static string Signature(IEnumerable<NavZone> zones)
    {
        var text = new System.Text.StringBuilder("ncwe-nav-1");
        foreach (var z in zones)
            text.Append(CultureInfo.InvariantCulture, $"|{z.Id}:{(int)z.Kind}:{z.Position.X:R}:{z.Position.Y:R}:{z.Position.Z:R}:{z.Size.X:R}:{z.Size.Y:R}:{z.Size.Z:R}:{z.Yaw:R}:{(int)z.Area}:{(int)z.Agents}");
        return Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text.ToString())))[..16];
    }
}

// "h_-10_-5_0": the people's mesh, tile (−10; −5), the first tile the game keeps there.
public readonly record struct NavTileKey(NavAgent Agent, int X, int Y, int Slot)
{
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{(Agent == NavAgent.Vehicle ? 'v' : 'h')}_{X}_{Y}_{Slot}");

    public static NavTileKey Parse(string key)
    {
        var parts = key.Split('_');
        if (parts.Length != 4 || parts[0] is not ("h" or "v") || !int.TryParse(parts[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int x)
            || !int.TryParse(parts[2], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int y) || !int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out int slot))
            throw new FormatException($"Not a navigation tile key: {key}");
        return new(parts[0] == "v" ? NavAgent.Vehicle : NavAgent.Human, x, y, slot);
    }

    // The block of 5 × 5 tiles (one resource of the game) the tile belongs to.
    public (int X, int Y) Block => (NavTile.Block(X), NavTile.Block(Y));
}
