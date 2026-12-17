// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;

namespace NCWE.Core.Navigation;

// A tile of one mesh and the zones that change it. Original: the game's tile (null where the
// game has none; the heights then say where a new tile's lattice starts).
public sealed record NavPatchInput(int X, int Y, NavAgentSettings Agent, NavTile? Original, float MinimumUp, float MaximumUp, IReadOnlyList<NavZone> Zones);

// Changes a tile inside its zones only. Each zone's bounds, on the grid of cells, give a
// rectangle; the game's triangles are kept as they are outside the rectangles (those that cross
// an edge are cut along it), and inside a rectangle the mesh is made again from its floors: the
// game's own surfaces put back on the grid, then what the zones do to them. The two meet along
// the rectangle's edges, where they share their vertices so that agents walk across.
public static class NavPatcher
{
    // Cells added around a zone's bounds: its slanted edges fall inside the rectangle.
    private const int Margin = 2;
    private const float OnLine = 2e-4f, NoArea = 1e-6f;
    // Where the game's mesh is coarse (open terrain: two triangles for a whole tile), it floats
    // above or sinks under the real ground by metres, more than an agent climbs. How far is
    // measured around each rebuilt rectangle (the game's floors against the ground found in the
    // collision); rebuilt ground that goes on past the rectangle is the same ground as the game's
    // mesh there when they are that far apart, and never further than this many steps (4.5 m).
    private const int MostSteps = 15;

    public static ushort FlagsOf(NavArea area) => area switch { NavArea.Crouchable => 2, NavArea.Drones => 4, _ => NavTile.DefaultFlags };

    public static NavRect RectOf(NavZone zone, int tileX, int tileY)
    {
        var (low, high) = zone.FlatBounds();
        float west = NavTile.Edge(tileX), south = NavTile.Edge(tileY);
        return new(
            Math.Clamp((int)MathF.Floor((low.X - west) / NavTile.CellSize) - Margin, 0, NavTile.Cells), Math.Clamp((int)MathF.Floor((low.Y - south) / NavTile.CellSize) - Margin, 0, NavTile.Cells),
            Math.Clamp((int)MathF.Ceiling((high.X - west) / NavTile.CellSize) + Margin, 0, NavTile.Cells), Math.Clamp((int)MathF.Ceiling((high.Y - south) / NavTile.CellSize) + Margin, 0, NavTile.Cells));
    }

    // collision: the triangles found in a box of the world (for the zones that rebuild).
    // Null: the zones leave the tile as the game has it.
    public static NavTile? Patch(NavPatchInput input, INavMesher mesher, Func<Vector3, Vector3, NavGeometry> collision)
    {
        var rects = NavRect.Merge(input.Zones.Select(z => RectOf(z, input.X, input.Y)));
        if (rects.Count == 0) return null;
        var original = input.Original;
        float west = NavTile.Edge(input.X), south = NavTile.Edge(input.Y);
        float minimumUp = original?.Minimum.Z ?? input.MinimumUp, maximumUp = original?.Maximum.Z ?? input.MaximumUp;
        // Steps are counted from well below everything, so that they stay positive.
        float lowest = MathF.Min(minimumUp, input.Zones.Min(z => z.Bottom)) - 6;
        int offset = (int)MathF.Ceiling((minimumUp - lowest) / NavTile.CellHeight) + 8;

        var soup = new Soup(input.Agent.Climb);
        var bounds = rects.Select(r => (Rect: r, West: west + r.X0 * NavTile.CellSize, South: south + r.Y0 * NavTile.CellSize, East: west + r.X1 * NavTile.CellSize, North: south + r.Y1 * NavTile.CellSize)).ToArray();
        int ground = original?.GroundCount ?? 0;
        bool cut = false;
        var pieces = new List<List<Corner>>(); var next = new List<List<Corner>>();
        for (int i = 0; i < ground; i++)
        {
            var poly = original!.Polys[i];
            Corner a = new(original.Vertices[poly.A], poly.A), b = new(original.Vertices[poly.B], poly.B), c = new(original.Vertices[poly.C], poly.C);
            pieces.Clear(); pieces.Add([a, b, c]);
            bool whole = true;
            foreach (var r in bounds)
            {
                next.Clear();
                foreach (var piece in pieces)
                    if (Outside(piece, original.Vertices, r.West, r.South, r.East, r.North, next)) whole = false;
                (pieces, next) = (next, pieces);
            }
            if (whole) { soup.Add(a, b, c, poly.Area, poly.Flags, poly.Kind, whole: true); continue; }
            cut = true;
            foreach (var piece in pieces)
                for (int k = 1; k + 1 < piece.Count; k++) soup.Add(piece[0], piece[k], piece[k + 1], poly.Area, poly.Flags, poly.Kind);
        }

        bool made = false;
        foreach (var r in bounds)
        {
            var grid = new NavFloorGrid(r.Rect, west, south, minimumUp, offset);
            for (int i = 0; i < ground; i++)
            {
                var poly = original!.Polys[i];
                Vector3 a = original.Vertices[poly.A], b = original.Vertices[poly.B], c = original.Vertices[poly.C];
                if (MathF.Max(a.X, MathF.Max(b.X, c.X)) < r.West || MathF.Min(a.X, MathF.Min(b.X, c.X)) > r.East || MathF.Max(a.Y, MathF.Max(b.Y, c.Y)) < r.South || MathF.Min(a.Y, MathF.Min(b.Y, c.Y)) > r.North) continue;
                grid.Rasterize(a, b, c, poly.Area);
            }
            var here = input.Zones.Where(z => !RectOf(z, input.X, input.Y).IsEmpty && RectOf(z, input.X, input.Y).Near(r.Rect, 0)).ToArray();
            NavFloorGrid? generated = null;
            var rebuiltCells = new bool[r.Rect.Width * r.Rect.Height];
            const int ring = INavMesher.Ring;
            foreach (var zone in here)
            {
                switch (zone.Kind)
                {
                    case NavZoneKind.Rebuild:
                        if (generated is null)
                        {
                            var rebuilt = here.Where(z => z.Kind == NavZoneKind.Rebuild).ToArray();
                            float bottom = rebuilt.Min(z => z.Bottom), top = rebuilt.Max(z => z.Top), around = input.Agent.Radius + 1.5f;
                            var geometry = collision(new(r.West - around, r.South - around, bottom - input.Agent.Climb - 1), new(r.East + around, r.North + around, top + input.Agent.Height + 1));
                            generated = mesher.Generate(grid, geometry, input.Agent, bottom, top);
                        }
                        var found = generated;
                        int climb = (int)MathF.Floor(input.Agent.Climb / NavTile.CellHeight + .001f);
                        grid.ForEachIn(zone, (i, j, low, high) =>
                        {
                            // Collision does not say what a surface is: ground found where the game had
                            // some keeps the game's kind (road, pavement, stairs).
                            var before = grid.At(i, j).Where(f => f.Step >= low && f.Step <= high).ToArray();
                            grid.Remove(i, j, low, high);
                            rebuiltCells[j * r.Rect.Width + i] = true;
                            foreach (var floor in found.At(i + ring, j + ring))
                            {
                                if (floor.Step < low || floor.Step > high) continue;
                                var area = floor.Area;
                                if (area == NavArea.Regular)
                                    foreach (var old in before) if (Math.Abs(old.Step - floor.Step) <= climb) { area = old.Area; break; }
                                grid.Add(i, j, floor.Step, area);
                            }
                        });
                        break;
                    case NavZoneKind.Walkable:
                        // The box's floor, on the lattice: never under the surface it was put on.
                        int step = (int)MathF.Ceiling((zone.Bottom - minimumUp) / NavTile.CellHeight - .05f) + offset;
                        grid.ForEachIn(zone, (i, j, low, high) => { grid.Remove(i, j, low, high); grid.Add(i, j, step, zone.Area); });
                        break;
                    case NavZoneKind.Block:
                        grid.ForEachIn(zone, (i, j, low, high) => grid.Remove(i, j, low, high));
                        break;
                    default:
                        grid.ForEachIn(zone, (i, j, low, high) => grid.SetArea(i, j, low, high, zone.Area));
                        break;
                }
            }
            int climbSteps = (int)MathF.Floor(input.Agent.Climb / NavTile.CellHeight + .001f), sameSteps = climbSteps;
            if (generated is not null)
            {
                // How far the game's mesh is from the real ground here: over the cells along the
                // rectangle's outline (left as the game has them), nine in ten are within this.
                var apart = new List<int>();
                for (int j = 0; j < r.Rect.Height; j++)
                    for (int i = 0; i < r.Rect.Width; i++)
                    {
                        if (rebuiltCells[j * r.Rect.Width + i] || i >= 4 && j >= 4 && i < r.Rect.Width - 4 && j < r.Rect.Height - 4) continue;
                        foreach (var floor in grid.At(i, j))
                        {
                            int nearest = MostSteps + 1;
                            foreach (var real in generated.At(i + ring, j + ring)) nearest = Math.Min(nearest, Math.Abs(real.Step - floor.Step));
                            if (nearest <= MostSteps) apart.Add(nearest);
                        }
                    }
                apart.Sort();
                int usual = apart.Count == 0 ? 0 : apart[(int)((apart.Count - 1) * .9f)];
                if (usual > 1) sameSteps = Math.Min(MostSteps, usual + 2);
                // Around the rebuilt part, what is left of the game's floors in the rectangle is put at
                // the height the collision gives that ground: the two then meet on the level (the
                // step between the game's coarse mesh and the real ground is taken at the seam).
                for (int j = 0; j < r.Rect.Height; j++)
                    for (int i = 0; i < r.Rect.Width; i++)
                    {
                        if (rebuiltCells[j * r.Rect.Width + i]) continue;
                        foreach (var floor in generated.At(i + ring, j + ring)) grid.MoveNearest(i, j, floor.Step, sameSteps);
                    }
            }
            if (!grid.Any) continue;
            var mesh = mesher.Mesh(grid, input.Agent);
            var at = new Vector3[mesh.Vertices.Count]; var reach = new float[mesh.Vertices.Count];
            for (int v = 0; v < at.Length; v++)
            {
                var (i, j, s) = mesh.Vertices[v];
                at[v] = new(grid.CornerX(i), grid.CornerY(j), grid.Up(s));
                bool edge = i <= .001f || j <= .001f || i >= r.Rect.Width - .001f || j >= r.Rect.Height - .001f;
                // On the rectangle's edge a vertex joins the game's mesh within what the agent climbs;
                // further apart only where the collision says the ground goes on past the edge.
                reach[v] = !edge ? 0 : sameSteps > climbSteps && GoesOn(generated!, r.Rect, i, j, s, climbSteps + 1) ? sameSteps * NavTile.CellHeight + .01f : input.Agent.Climb + .01f;
            }
            foreach (var (a, b, c, area) in mesh.Triangles)
            {
                // The game's triangles turn clockwise seen from above.
                bool up = Vector3.Cross(at[b] - at[a], at[c] - at[a]).Z > 0;
                soup.AddMade(at[a], at[up ? c : b], at[up ? b : c], area, reach[a], reach[up ? c : b], reach[up ? b : c]);
                made = true;
            }
        }
        if (!cut && !made) return null;

        // Cutting leaves vertices in the middle of edges: where a cut triangle's neighbour was left
        // whole (or cut along other lines), and along the seam between what is kept and what is made.
        soup.JoinEdges(original?.Vertices ?? []);
        soup.JoinSeams(bounds.SelectMany(r => new[] { (0, r.West), (0, r.East), (1, r.South), (1, r.North) }).ToArray());
        var (vertices, triangles) = soup.Finish();
        if (vertices.Length > 0)
        {
            float low = vertices.Min(v => v.Z), high = vertices.Max(v => v.Z);
            if (low < minimumUp) minimumUp -= MathF.Ceiling((minimumUp - low) / NavTile.CellHeight) * NavTile.CellHeight;
            if (high > maximumUp) maximumUp += MathF.Ceiling((high - maximumUp) / NavTile.CellHeight) * NavTile.CellHeight;
        }
        var links = original is null ? [] : NavTileBuilder.Sources(original).Links;
        int allowance = original is null ? -1 : original.LinkCapacity - 3 * ground - 2 * original.Polys.Take(ground).Sum(p => (p.NeighbourA >> 15) + (p.NeighbourB >> 15) + (p.NeighbourC >> 15));
        return NavTileBuilder.Build(input.X, input.Y, input.Agent, minimumUp, maximumUp, vertices, triangles, links, allowance);
    }

    // Whether the ground found in the collision goes on, at about a height, in the cells just past
    // the rectangle's edge next to a point of that edge (generated: the rectangle widened by a ring).
    private static bool GoesOn(NavFloorGrid generated, NavRect rect, float i, float j, int step, int within)
    {
        const int ring = INavMesher.Ring;
        int ci = (int)MathF.Floor(i), cj = (int)MathF.Floor(j);
        bool At(int x, int y)
        {
            if (x < -ring || y < -ring || x >= rect.Width + ring || y >= rect.Height + ring) return false;
            foreach (var floor in generated.At(x + ring, y + ring)) if (Math.Abs(floor.Step - step) <= within) return true;
            return false;
        }
        bool Beside(bool alongJ, int outside)
        {
            for (int d = -1; d <= 0; d++)
                if (alongJ ? At(outside, cj + d) : At(ci + d, outside)) return true;
            return false;
        }
        return i <= .001f && (Beside(true, -1) || Beside(true, -2)) || i >= rect.Width - .001f && (Beside(true, rect.Width) || Beside(true, rect.Width + 1))
            || j <= .001f && (Beside(false, -1) || Beside(false, -2)) || j >= rect.Height - .001f && (Beside(false, rect.Height) || Beside(false, rect.Height + 1));
    }

    // --- Cutting the game's triangles along a rectangle --------------------------------------------

    // A corner of a piece of one of the game's triangles: one of the tile's own vertices (Origin),
    // or a point a cut made. On: the game's edge (two of the tile's vertices) the point lies on,
    // when it does: its neighbour across that edge must pass through the point too.
    private readonly record struct Corner(Vector3 P, int Origin = -1, int OnA = -1, int OnB = -1)
    {
        public bool IsOn(int a, int b) => Origin == a || Origin == b || OnA == a && OnB == b;
    }

    // Adds to result the parts of a convex polygon that are outside the rectangle. True when the
    // rectangle took something from it (false: the polygon is added as it was).
    private static bool Outside(List<Corner> polygon, Vector3[] vertices, float west, float south, float east, float north, List<List<Corner>> result)
    {
        var inside = Half(Half(Half(Half(polygon, vertices, 0, west, false), vertices, 0, east, true), vertices, 1, south, false), vertices, 1, north, true);
        if (Area(inside) < NoArea) { result.Add(polygon); return false; }
        var rest = polygon;
        Keep(Half(rest, vertices, 0, west, true)); rest = Half(rest, vertices, 0, west, false);
        Keep(Half(rest, vertices, 0, east, false)); rest = Half(rest, vertices, 0, east, true);
        Keep(Half(rest, vertices, 1, south, true)); rest = Half(rest, vertices, 1, south, false);
        Keep(Half(rest, vertices, 1, north, false));
        return true;
        void Keep(List<Corner> part) { if (Area(part) >= NoArea) result.Add(part); }
    }

    // The part of a convex polygon on one side of a line x = value (axis 0) or y = value (axis 1).
    private static List<Corner> Half(List<Corner> polygon, Vector3[] vertices, int axis, float value, bool below)
    {
        var part = new List<Corner>(polygon.Count + 2);
        for (int i = 0; i < polygon.Count; i++)
        {
            Corner current = polygon[i], following = polygon[(i + 1) % polygon.Count];
            float c = (axis == 0 ? current.P.X : current.P.Y) - value, f = (axis == 0 ? following.P.X : following.P.Y) - value;
            int side = c < -OnLine ? -1 : c > OnLine ? 1 : 0, then = f < -OnLine ? -1 : f > OnLine ? 1 : 0;
            if (side == 0 || side < 0 == below) part.Add(current);
            if (side * then < 0) part.Add(Crossing(current, following, vertices, axis, value));
        }
        return part;
    }

    // Where an edge crosses a line. On one of the game's edges, the point is worked out from that
    // edge's own two vertices, whatever piece of it is being cut: two triangles that share the
    // edge get the very same point.
    private static Corner Crossing(Corner from, Corner to, Vector3[] vertices, int axis, float value)
    {
        int onA = -1, onB = -1;
        if (from.Origin >= 0 && to.Origin >= 0) (onA, onB) = (Math.Min(from.Origin, to.Origin), Math.Max(from.Origin, to.Origin));
        else if (from.OnA >= 0 && to.IsOn(from.OnA, from.OnB)) (onA, onB) = (from.OnA, from.OnB);
        else if (to.OnA >= 0 && from.IsOn(to.OnA, to.OnB)) (onA, onB) = (to.OnA, to.OnB);
        Vector3 a = onA >= 0 ? vertices[onA] : from.P, b = onA >= 0 ? vertices[onB] : to.P;
        if (a.X > b.X || a.X == b.X && (a.Y > b.Y || a.Y == b.Y && a.Z > b.Z)) (a, b) = (b, a);
        float start = axis == 0 ? a.X : a.Y, end = axis == 0 ? b.X : b.Y;
        var p = a + (b - a) * ((value - start) / (end - start));
        if (axis == 0) p.X = value; else p.Y = value;
        return new(p, -1, onA, onB);
    }

    // Twice the flat area of a polygon.
    private static float Area(List<Corner> polygon)
    {
        float area = 0;
        for (int i = 1; i + 1 < polygon.Count; i++)
            area += MathF.Abs((polygon[i].P.X - polygon[0].P.X) * (polygon[i + 1].P.Y - polygon[0].P.Y) - (polygon[i + 1].P.X - polygon[0].P.X) * (polygon[i].P.Y - polygon[0].P.Y));
        return area;
    }

    // --- The triangles of the tile being made ------------------------------------------------------

    private sealed class Soup(float climb)
    {
        private readonly List<Vector3> _vertices = [];
        // Where a vertex comes from: one of the game's vertices, or a point on one of its edges.
        private readonly List<(int Origin, int OnA, int OnB)> _from = [];
        private readonly List<NavTriangle> _triangles = [];
        // Which side of a seam uses a vertex or is a triangle: what is kept of the game's mesh (1),
        // what is made (2). A triangle of the game left exactly as it was has 4 as well.
        private readonly List<byte> _sides = [], _made = [];
        // How far apart in height a vertex on a seam still joins the other side (0: not on a seam).
        private readonly List<float> _reach = [];
        private const byte Kept = 1, Made = 2, Whole = 4;
        private readonly Dictionary<(int, int), List<int>> _places = [];
        // On a seam the made side is the ground found in the collision, the kept side the game's
        // mesh, which may float metres off it where it is coarse. Where the two join, the height is
        // the made side's, so that rebuilt ground is on the ground up to its edge (measured in the
        // game on an export made the other way round: the mesh rose 3 m over the first metres of a
        // zone). A point a cut put on the seam, not one of the game's own vertices, goes there.
        private readonly Dictionary<int, float> _settled = [];

        // reach: a vertex on a rectangle's edge takes the nearest vertex already at that place when
        // their heights are within it (the kept side of the seam is added first); 0: the same point only.
        private int Vertex(Vector3 p, float reach, byte side, int origin = -1, int onA = -1, int onB = -1)
        {
            var key = ((int)MathF.Round(p.X * 1000), (int)MathF.Round(p.Y * 1000));
            if (!_places.TryGetValue(key, out var there)) _places[key] = there = new(1);
            int nearest = -1; float gap = reach > 0 ? reach : 1e-4f;
            foreach (int index in there)
                if (MathF.Abs(_vertices[index].Z - p.Z) <= gap) { nearest = index; gap = MathF.Abs(_vertices[index].Z - p.Z); }
            if (nearest >= 0)
            {
                if (_from[nearest].Origin < 0 && _from[nearest].OnA < 0 && (origin >= 0 || onA >= 0)) _from[nearest] = (origin, onA, onB);
                if (side == Made && reach > 0 && (_sides[nearest] & Made) == 0 && _from[nearest].Origin < 0) _settled[nearest] = p.Z;
                _sides[nearest] |= side; _reach[nearest] = MathF.Max(_reach[nearest], reach);
                return nearest;
            }
            _vertices.Add(p); _from.Add((origin, onA, onB)); _sides.Add(side); _reach.Add(reach); there.Add(_vertices.Count - 1);
            return _vertices.Count - 1;
        }

        // A triangle of the game, or a piece of one.
        public void Add(Corner a, Corner b, Corner c, NavArea area, ushort flags, NavPolyKind kind, bool whole = false)
        {
            int ia = Vertex(a.P, 0, Kept, a.Origin, a.OnA, a.OnB), ib = Vertex(b.P, 0, Kept, b.Origin, b.OnA, b.OnB), ic = Vertex(c.P, 0, Kept, c.Origin, c.OnA, c.OnB);
            if (ia == ib || ib == ic || ic == ia) return;
            _triangles.Add(new(ia, ib, ic, area, flags, kind)); _made.Add(whole ? (byte)(Kept | Whole) : Kept);
        }

        // A triangle made inside a rectangle (reach: for its corners on the rectangle's outline, how
        // far apart in height they still join the game's mesh; 0 for the others).
        public void AddMade(Vector3 a, Vector3 b, Vector3 c, NavArea area, float reachA, float reachB, float reachC)
        {
            int ia = Vertex(a, reachA, Made), ib = Vertex(b, reachB, Made), ic = Vertex(c, reachC, Made);
            if (ia == ib || ib == ic || ic == ia) return;
            _triangles.Add(new(ia, ib, ic, area, FlagsOf(area), NavPolyKind.Ground)); _made.Add(Made);
        }

        private void Split(int t, int corner, int v)
        {
            var triangle = _triangles[t];
            int p = corner == 0 ? triangle.A : corner == 1 ? triangle.B : triangle.C, q = corner == 0 ? triangle.B : corner == 1 ? triangle.C : triangle.A, r = corner == 0 ? triangle.C : corner == 1 ? triangle.A : triangle.B;
            byte side = (byte)(_made[t] & (Kept | Made));
            _triangles[t] = new(p, v, r, triangle.Area, triangle.Flags, triangle.Kind); _made[t] = side;
            _triangles.Add(new(v, q, r, triangle.Area, triangle.Flags, triangle.Kind)); _made.Add(side);
            _sides[v] |= side;
        }

        // A point a cut put on one of the game's edges splits every triangle that still runs along
        // that edge past it (the neighbour left whole, or cut along other lines): found by the
        // edge's two vertices, not by measuring, so that a thin triangle nearby is never taken for it.
        public void JoinEdges(Vector3[] vertices)
        {
            for (int v = 0; v < _vertices.Count; v++)
            {
                var (_, onA, onB) = _from[v];
                if (onA < 0) continue;
                Vector3 start = vertices[onA], along = vertices[onB] - start;
                float length = along.LengthSquared();
                if (length < 1e-12f) continue;
                float place = Vector3.Dot(_vertices[v] - start, along) / length;
                for (int t = 0; t < _triangles.Count; t++)
                {
                    var triangle = _triangles[t];
                    if (triangle.A == v || triangle.B == v || triangle.C == v) continue;
                    for (int corner = 0; corner < 3; corner++)
                    {
                        int p = corner == 0 ? triangle.A : corner == 1 ? triangle.B : triangle.C, q = corner == 0 ? triangle.B : corner == 1 ? triangle.C : triangle.A;
                        if (!OnEdge(p, onA, onB) || !OnEdge(q, onA, onB)) continue;
                        float from = Vector3.Dot(_vertices[p] - start, along) / length, to = Vector3.Dot(_vertices[q] - start, along) / length;
                        if (place <= MathF.Min(from, to) || place >= MathF.Max(from, to)) continue;
                        Split(t, corner, v);
                        break;
                    }
                }
            }
        }

        private bool OnEdge(int vertex, int a, int b) => _from[vertex].Origin == a || _from[vertex].Origin == b || _from[vertex].OnA == a && _from[vertex].OnB == b;

        // Along a seam (the line of a rectangle's side), an edge with a vertex of the other side on
        // it, within what the agent climbs, is split there: both sides then run through the same
        // vertices and are neighbours. (A side is not split at its own vertices: where the game's
        // triangles overlap a little, that would tie them in a knot.)
        public void JoinSeams((int Axis, float Value)[] lines)
        {
            const float near = 1e-3f;
            // Joined to a made vertex at the same place: its height (the edges are joined by now,
            // which goes by where the points were on the game's edges).
            foreach (var (v, height) in _settled) _vertices[v] = _vertices[v] with { Z = height };
            _settled.Clear();
            foreach (var (axis, value) in lines)
            {
                var on = new List<int>();
                for (int v = 0; v < _vertices.Count; v++)
                    if (MathF.Abs((axis == 0 ? _vertices[v].X : _vertices[v].Y) - value) <= OnLine) on.Add(v);
                if (on.Count < 3) continue;
                var set = new HashSet<int>(on);
                // The edges of the other side that pass under or over a vertex, with the height
                // they have there.
                List<(int Triangle, int Corner, float Apart, float Height)> Passing(int v)
                {
                    var point = _vertices[v];
                    float place = axis == 0 ? point.Y : point.X;
                    byte uses = _sides[v];
                    var passing = new List<(int Triangle, int Corner, float Apart, float Height)>();
                    for (int t = 0; t < _triangles.Count; t++)
                    {
                        var triangle = _triangles[t];
                        if ((uses & ~_made[t] & (Kept | Made)) == 0 || triangle.A == v || triangle.B == v || triangle.C == v) continue;
                        for (int corner = 0; corner < 3; corner++)
                        {
                            int p = corner == 0 ? triangle.A : corner == 1 ? triangle.B : triangle.C, q = corner == 0 ? triangle.B : corner == 1 ? triangle.C : triangle.A;
                            if (!set.Contains(p) || !set.Contains(q)) continue;
                            Vector3 from = _vertices[p], to = _vertices[q];
                            float start = axis == 0 ? from.Y : from.X, length = (axis == 0 ? to.Y : to.X) - start;
                            if (MathF.Abs(length) <= 2 * near) continue;
                            float k = (place - start) / length;
                            if (k * MathF.Abs(length) <= near || (1 - k) * MathF.Abs(length) <= near) continue;
                            float height = from.Z + (to.Z - from.Z) * k, apart = MathF.Abs(point.Z - height);
                            if (apart <= MathF.Max(climb + .01f, MathF.Max(_reach[v], MathF.Min(_reach[p], _reach[q])))) passing.Add((t, corner, apart, height));
                            break;
                        }
                    }
                    return passing;
                }
                // A cut point of the kept side that sits on a made edge goes to that edge's height
                // (the nearest in height is the ground it belongs to: a walkway above it is not).
                foreach (int v in on)
                {
                    if ((_sides[v] & Made) != 0 || _from[v].Origin >= 0) continue;
                    var passing = Passing(v);
                    if (passing.Count == 0) continue;
                    var nearest = passing.MinBy(e => e.Apart);
                    _vertices[v] = _vertices[v] with { Z = nearest.Height };
                }
                foreach (int v in on)
                {
                    var passing = Passing(v);
                    if (passing.Count == 0) continue;
                    float nearest = passing.Min(e => e.Apart);
                    foreach (var (t, corner, apart, _) in passing)
                        if (apart <= MathF.Max(nearest + .05f, climb + .01f)) Split(t, corner, v);
                }
            }
        }

        // The vertices in use and the triangles that have a surface, none twice. The game's own
        // triangles stay as they are (a few are flat or turned over); a piece or a made triangle
        // must have a surface and turn clockwise seen from above, like the rest.
        public (Vector3[] Vertices, NavTriangle[] Triangles) Finish()
        {
            var map = new Dictionary<int, int>(); var vertices = new List<Vector3>(); var triangles = new List<NavTriangle>(_triangles.Count);
            var seen = new HashSet<(int, int, int)>();
            int Map(int v) { if (!map.TryGetValue(v, out int index)) { map[v] = index = vertices.Count; vertices.Add(_vertices[v]); } return index; }
            for (int i = 0; i < _triangles.Count; i++)
            {
                var t = _triangles[i];
                if (t.A == t.B || t.B == t.C || t.C == t.A) continue;
                Vector3 a = _vertices[t.A], b = _vertices[t.B], c = _vertices[t.C];
                if ((_made[i] & Whole) == 0 && (b.X - a.X) * (c.Y - a.Y) - (c.X - a.X) * (b.Y - a.Y) > -NoArea) continue;
                int low = Math.Min(t.A, Math.Min(t.B, t.C)), high = Math.Max(t.A, Math.Max(t.B, t.C));
                if (!seen.Add((low, t.A + t.B + t.C - low - high, high))) continue;
                triangles.Add(t with { A = Map(t.A), B = Map(t.B), C = Map(t.C) });
            }
            return ([.. vertices], [.. triangles]);
        }
    }
}
