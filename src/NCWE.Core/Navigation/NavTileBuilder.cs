// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;

namespace NCWE.Core.Navigation;

// The two meshes the game keeps: one for people, one for what is as wide as a car.
public readonly record struct NavAgentSettings(NavAgent Agent, float Height, float Radius, float Climb)
{
    public static readonly NavAgentSettings Human = new(NavAgent.Human, 1.8f, 0.3f, 0.6f);
    public static readonly NavAgentSettings Vehicle = new(NavAgent.Vehicle, 2.2f, 1.5f, 0.5f);
    public static NavAgentSettings Of(NavAgent agent) => agent == NavAgent.Vehicle ? Vehicle : Human;
}

public readonly record struct NavTriangle(int A, int B, int C, NavArea Area, ushort Flags = NavTile.DefaultFlags, NavPolyKind Kind = NavPolyKind.Ground);

// A link off the mesh with what its polygon says (area: door, ladder, jump...).
public readonly record struct NavLinkSource(NavOffMeshLink Link, NavArea Area, ushort Flags);

// Makes a tile out of triangles the way Detour does (dtCreateNavMeshData) for the game's variant:
// who is across each edge, which edges lie on the tile's border, how many links to allocate, and
// the bounding volume tree.
public static class NavTileBuilder
{
    private const float OnBorder = 0.005f;

    // linkAllowance: links to allocate for the ends of links off the mesh that land in the tile
    // (the game counts those of its neighbours too); by default four for each of the tile's own.
    public static NavTile Build(int x, int y, NavAgentSettings agent, float minimumUp, float maximumUp,
        IReadOnlyList<Vector3> vertices, IReadOnlyList<NavTriangle> triangles, IReadOnlyList<NavLinkSource> links, int linkAllowance = -1)
    {
        if (vertices.Count + 2 * links.Count > ushort.MaxValue || triangles.Count + links.Count >= NavTile.BorderEdge)
            throw new InvalidOperationException($"Navigation tile ({x}; {y}) is too dense: {triangles.Count} triangles.");
        var tile = new NavTile
        {
            X = x, Y = y, AgentHeight = agent.Height, AgentRadius = agent.Radius, AgentClimb = agent.Climb,
            Minimum = new(NavTile.Edge(x), NavTile.Edge(y), minimumUp), Maximum = new(NavTile.FarEdge(x), NavTile.FarEdge(y), maximumUp),
            FirstLinkPoly = triangles.Count,
        };
        tile.Vertices = new Vector3[vertices.Count + 2 * links.Count];
        for (int i = 0; i < vertices.Count; i++) tile.Vertices[i] = vertices[i];

        // Who is across each edge: two triangles share an edge when they run along it in opposite
        // directions. Where two triangles run along an edge the same way (they overlap: the game's
        // own meshes have a few such places), nobody is across it: neighbours always know each other.
        var edges = new Dictionary<(int, int), int>(triangles.Count * 3);
        for (int i = 0; i < triangles.Count; i++)
        {
            var t = triangles[i];
            Own(t.A, t.B, i); Own(t.B, t.C, i); Own(t.C, t.A, i);
        }
        void Own(int from, int to, int triangle) { if (!edges.TryAdd((from, to), triangle)) edges[(from, to)] = -1; }
        tile.Polys = new NavPoly[triangles.Count + links.Count];
        int portals = 0;
        for (int i = 0; i < triangles.Count; i++)
        {
            var t = triangles[i];
            ushort a = Across(t.A, t.B), b = Across(t.B, t.C), c = Across(t.C, t.A);
            tile.Polys[i] = new((ushort)t.A, (ushort)t.B, (ushort)t.C, a, b, c, t.Flags, 3, t.Area, t.Kind);
        }
        ushort Across(int from, int to)
        {
            if (edges.TryGetValue((to, from), out int other)) return other >= 0 && edges[(from, to)] >= 0 ? (ushort)(other + 1) : (ushort)0;
            Vector3 p = vertices[from], q = vertices[to];
            int side;
            if (Near(p.X, tile.Minimum.X) && Near(q.X, tile.Minimum.X)) side = NavTile.West;
            else if (Near(p.Y, tile.Maximum.Y) && Near(q.Y, tile.Maximum.Y)) side = NavTile.North;
            else if (Near(p.X, tile.Maximum.X) && Near(q.X, tile.Maximum.X)) side = NavTile.East;
            else if (Near(p.Y, tile.Minimum.Y) && Near(q.Y, tile.Minimum.Y)) side = NavTile.South;
            else return 0;
            portals++;
            return (ushort)(NavTile.BorderEdge | side);
        }

        tile.Links = new NavOffMeshLink[links.Count];
        for (int i = 0; i < links.Count; i++)
        {
            int first = vertices.Count + 2 * i, poly = triangles.Count + i;
            tile.Vertices[first] = links[i].Link.Start; tile.Vertices[first + 1] = links[i].Link.End;
            tile.Polys[poly] = new((ushort)first, (ushort)(first + 1), 0, 0, 0, 0, links[i].Flags, 2, links[i].Area, NavPolyKind.Link);
            tile.Links[i] = links[i].Link with { Poly = (ushort)poly };
        }
        tile.LinkCapacity = 3 * triangles.Count + 2 * portals + Math.Max(linkAllowance, 4 * links.Count);
        tile.Tree = Tree(tile);
        return tile;
    }

    private static bool Near(float a, float b) => MathF.Abs(a - b) < OnBorder;

    private struct Item { public int Poly; public ushort MinX, MinUp, MinY, MaxX, MaxUp, MaxY; }

    // Detour's tree over the ground polygons: boxes in cells from the tile's minimum, split in two
    // halves along the longest axis. Twice as many nodes as polygons are stored, the last unused.
    private static NavBvNode[] Tree(NavTile tile)
    {
        int count = tile.GroundCount;
        var items = new Item[count];
        float q = tile.BvQuantFactor;
        for (int i = 0; i < count; i++)
        {
            var p = tile.Polys[i];
            Vector3 a = tile.Vertices[p.A] - tile.Minimum, b = tile.Vertices[p.B] - tile.Minimum, c = tile.Vertices[p.C] - tile.Minimum;
            Vector3 low = Vector3.Min(a, Vector3.Min(b, c)), high = Vector3.Max(a, Vector3.Max(b, c));
            // Heights are counted in steps of 0.3 m and brought to cells of 0.1 m in single precision, as
            // Detour does: the top of a box is often one cell above the step it stands for. The game's
            // vertices are on the lattice (whole cells and steps); one that is not (a triangle cut
            // along a line, a point on a slope) widens its box to the next cell.
            float lowStep = Low(low.Z / NavTile.CellHeight), highStep = High(high.Z / NavTile.CellHeight);
            items[i] = new Item
            {
                Poly = i,
                MinX = Cell(Low(low.X * q)), MinY = Cell(Low(low.Y * q)), MinUp = Cell(MathF.Floor(lowStep * NavTile.CellHeight / NavTile.CellSize)),
                MaxX = Cell(High(high.X * q)), MaxY = Cell(High(high.Y * q)), MaxUp = Cell(MathF.Ceiling(highStep * NavTile.CellHeight / NavTile.CellSize)),
            };
        }
        var nodes = new NavBvNode[count * 2];
        int next = 0;
        if (count > 0) Subdivide(items, 0, count, nodes, ref next);
        return nodes;
    }

    private static ushort Cell(float value) => (ushort)Math.Clamp((int)value, 0, ushort.MaxValue);
    private static float Low(float value) { float whole = MathF.Round(value); return MathF.Abs(value - whole) < .02f ? whole : MathF.Floor(value); }
    private static float High(float value) { float whole = MathF.Round(value); return MathF.Abs(value - whole) < .02f ? whole : MathF.Ceiling(value); }

    private static void Subdivide(Item[] items, int from, int to, NavBvNode[] nodes, ref int next)
    {
        int at = next++, count = to - from;
        if (count == 1)
        {
            var item = items[from];
            nodes[at] = new(item.MinX, item.MinUp, item.MinY, item.MaxX, item.MaxUp, item.MaxY, item.Poly);
            return;
        }
        ushort minX = ushort.MaxValue, minUp = ushort.MaxValue, minY = ushort.MaxValue, maxX = 0, maxUp = 0, maxY = 0;
        for (int i = from; i < to; i++)
        {
            ref var item = ref items[i];
            minX = Math.Min(minX, item.MinX); minUp = Math.Min(minUp, item.MinUp); minY = Math.Min(minY, item.MinY);
            maxX = Math.Max(maxX, item.MaxX); maxUp = Math.Max(maxUp, item.MaxUp); maxY = Math.Max(maxY, item.MaxY);
        }
        // Detour's axes are (east, up, north); a tie keeps the first of them.
        int east = maxX - minX, up = maxUp - minUp, north = maxY - minY;
        int axis = 0, longest = east;
        if (up > longest) { axis = 1; longest = up; }
        if (north > longest) axis = 2;
        var span = items.AsSpan(from, count);
        if (axis == 0) span.Sort(static (a, b) => a.MinX != b.MinX ? a.MinX.CompareTo(b.MinX) : a.Poly.CompareTo(b.Poly));
        else if (axis == 1) span.Sort(static (a, b) => a.MinUp != b.MinUp ? a.MinUp.CompareTo(b.MinUp) : a.Poly.CompareTo(b.Poly));
        else span.Sort(static (a, b) => a.MinY != b.MinY ? a.MinY.CompareTo(b.MinY) : a.Poly.CompareTo(b.Poly));
        int split = from + count / 2;
        Subdivide(items, from, split, nodes, ref next);
        Subdivide(items, split, to, nodes, ref next);
        nodes[at] = new(minX, minUp, minY, maxX, maxUp, maxY, -(next - at));
    }

    // The triangles and links of a tile, as Build takes them.
    public static (NavTriangle[] Triangles, NavLinkSource[] Links) Sources(NavTile tile)
    {
        var triangles = new NavTriangle[tile.GroundCount];
        for (int i = 0; i < triangles.Length; i++)
        {
            var p = tile.Polys[i];
            triangles[i] = new(p.A, p.B, p.C, p.Area, p.Flags, p.Kind);
        }
        var links = new NavLinkSource[tile.Links.Length];
        for (int i = 0; i < links.Length; i++)
        {
            var p = tile.Polys[tile.FirstLinkPoly + i];
            links[i] = new(tile.Links[i], p.Area, p.Flags);
        }
        return (triangles, links);
    }
}
