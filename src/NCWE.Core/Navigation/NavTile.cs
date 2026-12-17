// SPDX-License-Identifier: GPL-3.0-only
using System.Buffers.Binary;
using System.Numerics;

namespace NCWE.Core.Navigation;

// The game's navigation mesh is a Recast/Detour mesh cut in square tiles of 32.4 m, one mesh per
// kind of agent. A tile is stored as Detour stores it ("DNAV"), in the game's own variant
// (version 8): polygons are always triangles, polygon references are 64 bits wide, and a link
// between two places off the mesh carries a 64-bit identifier. Tile (x, y) starts at game
// coordinate (x × 32.4, y × 32.4). Detour's axes are (east, up, north); everything here is in
// game space (east, north, up).
public enum NavAgent : byte { Human = 0, Vehicle = 1 }

// What a polygon is, for the cost and the filters of a path (the game's navNavAreaID).
public enum NavArea : byte
{
    Unwalkable = 0, Terrain = 1, Crouchable = 2, Regular = 3, Road = 4, Pavement = 5,
    Door = 10, Ladder = 11, Jump = 12, Elevator = 14, Stairs = 15, Drones = 16, Exploration = 17,
}

// Ground: a triangle agents walk on. Link: a segment joining two places off the mesh (door,
// ladder, jump). Restricted: a ground triangle only the vehicle mesh has, around what vehicles
// must keep away from (the game's own addition to Detour).
public enum NavPolyKind : byte { Ground = 0, Link = 1, Restricted = 2 }

public record struct NavPoly(ushort A, ushort B, ushort C, ushort NeighbourA, ushort NeighbourB, ushort NeighbourC, ushort Flags, byte VertexCount, NavArea Area, NavPolyKind Kind)
{
    public readonly ushort Vertex(int corner) => corner switch { 0 => A, 1 => B, _ => C };
    // The polygon across the edge starting at this corner: 0 none, n the tile's polygon n − 1,
    // 0x8000 | side an edge on the tile's border (the neighbouring tile is joined at load time).
    public readonly ushort Neighbour(int corner) => corner switch { 0 => NeighbourA, 1 => NeighbourB, _ => NeighbourC };
}

// A link off the mesh. One way unless Flags has bit 0. Side 255: both ends are in the tile.
public record struct NavOffMeshLink(Vector3 Start, Vector3 End, float Radius, ushort Poly, byte Flags, byte Side, ulong Id);

// A node of the tile's bounding volume tree, in tenths of a metre from the tile's minimum
// (Detour's axes). Index ≥ 0: a leaf, the polygon; < 0: skip −Index nodes when the box is missed.
public record struct NavBvNode(ushort MinX, ushort MinUp, ushort MinY, ushort MaxX, ushort MaxUp, ushort MaxY, int Index);

// Where the game sampled the ground more finely (a navigation area asking for it), a polygon has
// its own small mesh of heights: extra vertices and triangles, as Detour's detail mesh.
public record struct NavDetail(uint VertexBase, uint TriangleBase, byte VertexCount, byte TriangleCount, ushort Rest);

public sealed class NavTile
{
    public const int Magic = 0x444E4156, Version = 8;
    // A tile's side, and its voxels: 0.1 m across, 0.3 m high (every height is a multiple of 0.3 m
    // above the tile's minimum).
    public const float Size = 32.4f, CellSize = 0.1f, CellHeight = 0.3f;
    public const int Cells = 324;
    // Tiles come by blocks of 5 × 5 (one resource, 162 m): the game places a tile from its block's corner.
    public const int PerBlock = 5;
    public const float BlockSize = 162f;
    public const ushort BorderEdge = 0x8000;
    // Sides of a tile as Detour numbers them on a border edge.
    public const int East = 0, North = 2, West = 4, South = 6;
    public const ushort DefaultFlags = 3;

    public int X, Y, Layer;
    public uint UserId;
    public float AgentHeight, AgentRadius, AgentClimb;
    public Vector3 Minimum, Maximum;
    public float BvQuantFactor = 1 / CellSize;
    // Links the game allocates when it loads the tile (they are stored empty).
    public int LinkCapacity;
    public Vector3[] Vertices = [];
    public NavPoly[] Polys = [];
    public int FirstLinkPoly;
    public NavBvNode[] Tree = [];
    public NavOffMeshLink[] Links = [];
    // Null: every ground polygon is its own detail triangle (what Detour writes without a detail mesh).
    public NavDetail[]? Details;
    public Vector3[] DetailVertices = [];
    public uint[] DetailTriangles = [];

    public int GroundCount => FirstLinkPoly;
    public NavAgent Agent => AgentRadius > 1 ? NavAgent.Vehicle : NavAgent.Human;
    public static int Block(int tile) => (int)Math.Floor(tile / (double)PerBlock);
    // Where tile n starts and ends along an axis, in the game's own arithmetic (single precision).
    public static float Edge(int tile) { int block = Block(tile); return block * BlockSize + (tile - block * PerBlock) * Size; }
    public static float FarEdge(int tile) => Edge(tile) + Size;
    public static (int X, int Y) At(float x, float y) => ((int)MathF.Floor(x / Size), (int)MathF.Floor(y / Size));

    // Detour's stand-in detail triangle: the polygon's three corners, its three edges on the outline.
    private const uint PlainTriangle = 0 | 1 << 8 | 2 << 16 | 21 << 24;
    private const int HeaderSize = 100, PolySize = 20, LinkSize = 16, DetailSize = 12, NodeSize = 16, OffMeshSize = 40;

    public static bool IsTile(ReadOnlySpan<byte> data) => data.Length >= HeaderSize && BinaryPrimitives.ReadInt32LittleEndian(data) == Magic && BinaryPrimitives.ReadInt32LittleEndian(data[4..]) == Version;

    public static NavTile Read(ReadOnlySpan<byte> data)
    {
        if (!IsTile(data)) throw new InvalidDataException("Not a navigation tile of the game (DNAV version 8).");
        var reader = new Reader(data);
        reader.Skip(8);
        var tile = new NavTile { X = reader.Int(), Y = reader.Int(), Layer = reader.Int(), UserId = (uint)reader.Int() };
        int polys = reader.Int(), vertices = reader.Int();
        tile.LinkCapacity = reader.Int();
        int details = reader.Int(), detailVertices = reader.Int();
        int detailTriangles = reader.Int(), nodes = reader.Int(), links = reader.Int();
        tile.FirstLinkPoly = reader.Int();
        tile.AgentHeight = reader.Float(); tile.AgentRadius = reader.Float(); tile.AgentClimb = reader.Float();
        tile.Minimum = reader.Point(); tile.Maximum = reader.Point();
        tile.BvQuantFactor = reader.Float();
        long expected = HeaderSize + 12L * vertices + (long)PolySize * polys + (long)LinkSize * tile.LinkCapacity + (long)DetailSize * details
            + 12L * detailVertices + 4L * detailTriangles + (long)NodeSize * nodes + (long)OffMeshSize * links;
        if (polys < 0 || vertices < 0 || tile.LinkCapacity < 0 || details != polys - links || detailTriangles < details || expected != data.Length)
            throw new InvalidDataException($"Navigation tile ({tile.X}; {tile.Y}): unexpected layout ({data.Length} bytes for {expected}).");

        tile.Vertices = new Vector3[vertices];
        for (int i = 0; i < vertices; i++) tile.Vertices[i] = reader.Point();
        tile.Polys = new NavPoly[polys];
        for (int i = 0; i < polys; i++)
        {
            reader.Skip(4);
            ushort a = reader.Short(), b = reader.Short(), c = reader.Short(), na = reader.Short(), nb = reader.Short(), nc = reader.Short(), flags = reader.Short();
            byte count = reader.Byte(), areaAndKind = reader.Byte();
            tile.Polys[i] = new(a, b, c, na, nb, nc, flags, count, (NavArea)(areaAndKind & 63), (NavPolyKind)(areaAndKind >> 6));
        }
        reader.Skip(LinkSize * tile.LinkCapacity);
        var detail = new NavDetail[details];
        bool plain = detailVertices == 0 && detailTriangles == details;
        for (int i = 0; i < details; i++)
        {
            detail[i] = new((uint)reader.Int(), (uint)reader.Int(), reader.Byte(), reader.Byte(), reader.Short());
            plain &= detail[i] == new NavDetail(0, (uint)i, 0, 1, 0);
        }
        tile.DetailVertices = new Vector3[detailVertices];
        for (int i = 0; i < detailVertices; i++) tile.DetailVertices[i] = reader.Point();
        tile.DetailTriangles = new uint[detailTriangles];
        for (int i = 0; i < detailTriangles; i++) { tile.DetailTriangles[i] = (uint)reader.Int(); plain &= tile.DetailTriangles[i] == PlainTriangle; }
        if (plain) tile.DetailTriangles = []; else tile.Details = detail;
        tile.Tree = new NavBvNode[nodes];
        for (int i = 0; i < nodes; i++) tile.Tree[i] = new(reader.Short(), reader.Short(), reader.Short(), reader.Short(), reader.Short(), reader.Short(), reader.Int());
        tile.Links = new NavOffMeshLink[links];
        for (int i = 0; i < links; i++)
        {
            Vector3 start = reader.Point(), end = reader.Point();
            tile.Links[i] = new(start, end, reader.Float(), reader.Short(), reader.Byte(), reader.Byte(), reader.Long());
        }
        return tile;
    }

    public byte[] Write()
    {
        int ground = GroundCount, links = Links.Length;
        if (Polys.Length != ground + links) throw new InvalidOperationException("A navigation tile's links must be its last polygons.");
        if (Details is not null && Details.Length != ground) throw new InvalidOperationException("A navigation tile needs one detail mesh per ground polygon.");
        int detailTriangles = Details is null ? ground : DetailTriangles.Length, detailVertices = Details is null ? 0 : DetailVertices.Length;
        var data = new byte[HeaderSize + 12 * Vertices.Length + PolySize * Polys.Length + LinkSize * LinkCapacity + DetailSize * ground + 12 * detailVertices + 4 * detailTriangles + NodeSize * Tree.Length + OffMeshSize * links];
        var writer = new Writer(data);
        writer.Int(Magic); writer.Int(Version); writer.Int(X); writer.Int(Y); writer.Int(Layer); writer.Int((int)UserId);
        writer.Int(Polys.Length); writer.Int(Vertices.Length); writer.Int(LinkCapacity); writer.Int(ground); writer.Int(detailVertices); writer.Int(detailTriangles);
        writer.Int(Tree.Length); writer.Int(links); writer.Int(FirstLinkPoly);
        writer.Float(AgentHeight); writer.Float(AgentRadius); writer.Float(AgentClimb);
        writer.Point(Minimum); writer.Point(Maximum); writer.Float(BvQuantFactor);
        foreach (var v in Vertices) writer.Point(v);
        foreach (var p in Polys)
        {
            writer.Int(0);
            writer.Short(p.A); writer.Short(p.B); writer.Short(p.C); writer.Short(p.NeighbourA); writer.Short(p.NeighbourB); writer.Short(p.NeighbourC); writer.Short(p.Flags);
            writer.Byte(p.VertexCount); writer.Byte((byte)((byte)p.Area & 63 | (byte)p.Kind << 6));
        }
        writer.Skip(LinkSize * LinkCapacity);
        if (Details is null)
        {
            for (int i = 0; i < ground; i++) { writer.Int(0); writer.Int(i); writer.Byte(0); writer.Byte(1); writer.Skip(2); }
            for (int i = 0; i < ground; i++) writer.Int(unchecked((int)PlainTriangle));
        }
        else
        {
            foreach (var d in Details) { writer.Int((int)d.VertexBase); writer.Int((int)d.TriangleBase); writer.Byte(d.VertexCount); writer.Byte(d.TriangleCount); writer.Short(d.Rest); }
            foreach (var v in DetailVertices) writer.Point(v);
            foreach (uint t in DetailTriangles) writer.Int(unchecked((int)t));
        }
        foreach (var n in Tree) { writer.Short(n.MinX); writer.Short(n.MinUp); writer.Short(n.MinY); writer.Short(n.MaxX); writer.Short(n.MaxUp); writer.Short(n.MaxY); writer.Int(n.Index); }
        foreach (var l in Links) { writer.Point(l.Start); writer.Point(l.End); writer.Float(l.Radius); writer.Short(l.Poly); writer.Byte(l.Flags); writer.Byte(l.Side); writer.Long(l.Id); }
        return data;
    }

    // Detour stores (east, up, north).
    private ref struct Reader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _at;
        public void Skip(int bytes) => _at += bytes;
        public int Int() { int v = BinaryPrimitives.ReadInt32LittleEndian(_data[_at..]); _at += 4; return v; }
        public ushort Short() { ushort v = BinaryPrimitives.ReadUInt16LittleEndian(_data[_at..]); _at += 2; return v; }
        public ulong Long() { ulong v = BinaryPrimitives.ReadUInt64LittleEndian(_data[_at..]); _at += 8; return v; }
        public byte Byte() => _data[_at++];
        public float Float() { float v = BinaryPrimitives.ReadSingleLittleEndian(_data[_at..]); _at += 4; return v; }
        public Vector3 Point() { float x = Float(), up = Float(), y = Float(); return new(x, y, up); }
    }

    private ref struct Writer(Span<byte> data)
    {
        private readonly Span<byte> _data = data;
        private int _at;
        public void Skip(int bytes) => _at += bytes;
        public void Int(int v) { BinaryPrimitives.WriteInt32LittleEndian(_data[_at..], v); _at += 4; }
        public void Short(ushort v) { BinaryPrimitives.WriteUInt16LittleEndian(_data[_at..], v); _at += 2; }
        public void Long(ulong v) { BinaryPrimitives.WriteUInt64LittleEndian(_data[_at..], v); _at += 8; }
        public void Byte(byte v) => _data[_at++] = v;
        public void Float(float v) { BinaryPrimitives.WriteSingleLittleEndian(_data[_at..], v); _at += 4; }
        public void Point(Vector3 v) { Float(v.X); Float(v.Z); Float(v.Y); }
    }
}
