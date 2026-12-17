// SPDX-License-Identifier: GPL-3.0-only
using DotRecast.Core;
using DotRecast.Core.Numerics;
using DotRecast.Recast;
using NCWE.Core.Navigation;

namespace NCWE.Formats.Navigation;

// Recast (the generator the game's own navigation comes from) through its C# port, with the
// game's measures: voxels 0.1 m across and 0.3 m high, triangles only, no detail mesh.
public sealed class RecastMesher : INavMesher
{
    // The steepest ground an agent walks on. The game's value is not stored in its tiles.
    public float SlopeDegrees { get; init; } = 48;
    // Outline simplification, in cells (Recast's usual values).
    public float OutlineError { get; init; } = 1.3f;
    public int LongestEdge { get; init; } = 120;
    // The surface follows the ground's height to this much (metres), looked at every SampleDistance:
    // flat ground keeps its few large triangles, a hill or a pit gets vertices on it.
    public float HeightError { get; init; } = .45f;
    public float SampleDistance { get; init; } = 2.4f;

    // Cells of floor repeated around a rectangle: Recast then treats the rectangle's edges as it
    // treats a tile's (edges that follow them exactly, where the two sides can be joined).
    private const int Border = 6;
    private const float Cell = NavTile.CellSize, Step = NavTile.CellHeight;

    private static int HeightCells(NavAgentSettings agent) => (int)MathF.Ceiling(agent.Height / Step - .001f);
    private static int ClimbCells(NavAgentSettings agent) => (int)MathF.Floor(agent.Climb / Step + .001f);

    public NavPatchMesh Mesh(NavFloorGrid floors, NavAgentSettings agent)
    {
        var mesh = new NavPatchMesh([], []);
        int width = floors.Rect.Width + 2 * Border, height = floors.Rect.Height + 2 * Border, highest = 1;
        if (floors.Rect.IsEmpty) return mesh;
        for (int j = 0; j < floors.Rect.Height; j++)
            for (int i = 0; i < floors.Rect.Width; i++)
                foreach (var floor in floors.At(i, j)) highest = Math.Max(highest, floor.Step);
        var context = new RcContext();
        var field = new RcHeightfield(width, height, new RcVec3f(0, 0, 0), new RcVec3f(width * Cell, (highest + 2) * Step, height * Cell), Cell, Step, Border);
        int climb = ClimbCells(agent);
        for (int z = 0; z < height; z++)
        {
            int j = Math.Clamp(z - Border, 0, floors.Rect.Height - 1);
            for (int x = 0; x < width; x++)
                foreach (var floor in floors.At(Math.Clamp(x - Border, 0, floors.Rect.Width - 1), j))
                    RcRasterizations.AddSpan(field, x, z, floor.Step - 1, floor.Step, (int)floor.Area, climb);
        }
        var compact = RcCompacts.BuildCompactHeightfield(context, HeightCells(agent), climb, field);
        if (compact.spanCount == 0) return mesh;
        RcRegions.BuildDistanceField(context, compact);
        RcRegions.BuildRegions(context, compact, 2, 400);
        var contours = RcContours.BuildContours(context, compact, OutlineError, LongestEdge, RcBuildContoursFlags.RC_CONTOUR_TESS_WALL_EDGES);
        if (contours.conts.Count == 0) return mesh;
        var polygons = RcMeshs.BuildPolyMesh(context, contours, 3);
        if (polygons.npolys == 0) return mesh;
        // Recast's detail mesh gives each polygon the points its surface needs to follow the floors'
        // heights (the same along an edge for both its sides). The game's tiles hold no such detail:
        // its triangles are the mesh itself.
        var detail = RcMeshDetails.BuildPolyMeshDetail(context, polygons, compact, SampleDistance, HeightError);
        var known = new Dictionary<(int, int, int), int>();
        int Vertex(int index)
        {
            float i = (detail.verts[index * 3] - polygons.bmin.X) / Cell, j = (detail.verts[index * 3 + 2] - polygons.bmin.Z) / Cell;
            // Recast lifts its detail mesh by one step above the floors it was sampled from.
            int step = (int)MathF.Round((detail.verts[index * 3 + 1] - polygons.bmin.Y) / Step) - 1;
            if (MathF.Abs(i - MathF.Round(i)) < .002f) i = MathF.Round(i);
            if (MathF.Abs(j - MathF.Round(j)) < .002f) j = MathF.Round(j);
            var key = ((int)MathF.Round(i * 1000), (int)MathF.Round(j * 1000), step);
            if (!known.TryGetValue(key, out int vertex)) { known[key] = vertex = mesh.Vertices.Count; mesh.Vertices.Add((i, j, step)); }
            return vertex;
        }
        for (int p = 0; p < detail.nmeshes && p < polygons.npolys; p++)
        {
            if (polygons.areas[p] == RcRecast.RC_NULL_AREA) continue;
            int firstVertex = detail.meshes[p * 4], firstTriangle = detail.meshes[p * 4 + 2], triangles = detail.meshes[p * 4 + 3];
            for (int t = firstTriangle; t < firstTriangle + triangles; t++)
            {
                int a = Vertex(firstVertex + detail.tris[t * 4]), b = Vertex(firstVertex + detail.tris[t * 4 + 1]), c = Vertex(firstVertex + detail.tris[t * 4 + 2]);
                if (a != b && b != c && c != a) mesh.Triangles.Add((a, b, c, (NavArea)polygons.areas[p]));
            }
        }
        return mesh;
    }

    // A closed convex shape is full: in each cell whose centre it covers, one span from its
    // underside to its top (its faces alone would leave a room inside, with its bottom for a floor).
    // The span says nothing of the ground on top: the top face's own triangles do.
    private static void Fill(RcHeightfield field, float[] vertices, int[] indices, int first, int count, int width, int height, int climb)
    {
        float lowX = float.MaxValue, lowZ = float.MaxValue, highX = float.MinValue, highZ = float.MinValue;
        for (int t = first; t < first + count; t++)
            for (int k = 0; k < 3; k++)
            {
                int v = indices[t * 3 + k] * 3;
                lowX = MathF.Min(lowX, vertices[v]); highX = MathF.Max(highX, vertices[v]); lowZ = MathF.Min(lowZ, vertices[v + 2]); highZ = MathF.Max(highZ, vertices[v + 2]);
            }
        int x0 = Math.Max(0, (int)MathF.Floor(lowX / Cell)), x1 = Math.Min(width - 1, (int)MathF.Floor(highX / Cell)), z0 = Math.Max(0, (int)MathF.Floor(lowZ / Cell)), z1 = Math.Min(height - 1, (int)MathF.Floor(highZ / Cell));
        if (x1 < x0 || z1 < z0) return;
        int across = x1 - x0 + 1, deep = z1 - z0 + 1;
        var under = new float[across * deep]; var over = new float[across * deep];
        Array.Fill(under, float.MaxValue); Array.Fill(over, float.MinValue);
        for (int t = first; t < first + count; t++)
        {
            int a = indices[t * 3] * 3, b = indices[t * 3 + 1] * 3, c = indices[t * 3 + 2] * 3;
            float ax = vertices[a], ay = vertices[a + 1], az = vertices[a + 2], bx = vertices[b], by = vertices[b + 1], bz = vertices[b + 2], cx = vertices[c], cy = vertices[c + 1], cz = vertices[c + 2];
            float d = (bz - cz) * (ax - cx) + (cx - bx) * (az - cz);
            if (MathF.Abs(d) < 1e-9f) continue;
            int i0 = Math.Max(x0, (int)MathF.Floor(MathF.Min(ax, MathF.Min(bx, cx)) / Cell)), i1 = Math.Min(x1, (int)MathF.Floor(MathF.Max(ax, MathF.Max(bx, cx)) / Cell));
            int j0 = Math.Max(z0, (int)MathF.Floor(MathF.Min(az, MathF.Min(bz, cz)) / Cell)), j1 = Math.Min(z1, (int)MathF.Floor(MathF.Max(az, MathF.Max(bz, cz)) / Cell));
            for (int j = j0; j <= j1; j++)
                for (int i = i0; i <= i1; i++)
                {
                    float x = (i + .5f) * Cell, z = (j + .5f) * Cell;
                    float u = ((bz - cz) * (x - cx) + (cx - bx) * (z - cz)) / d, v = ((cz - az) * (x - cx) + (ax - cx) * (z - cz)) / d, w = 1 - u - v;
                    if (u < -1e-4f || v < -1e-4f || w < -1e-4f) continue;
                    float up = ay * u + by * v + cy * w;
                    int at = (j - z0) * across + i - x0;
                    under[at] = MathF.Min(under[at], up); over[at] = MathF.Max(over[at], up);
                }
        }
        for (int j = 0; j < deep; j++)
            for (int i = 0; i < across; i++)
            {
                int at = j * across + i;
                if (over[at] - under[at] < Step) continue;
                int low = Math.Max(0, (int)MathF.Floor(under[at] / Step)), high = Math.Min(RcRecast.RC_SPAN_MAX_HEIGHT, (int)MathF.Ceiling(over[at] / Step));
                if (high > low) RcRasterizations.AddSpan(field, x0 + i, z0 + j, low, high, RcRecast.RC_NULL_AREA, climb);
            }
    }

    public NavFloorGrid Generate(NavFloorGrid like, NavGeometry geometry, NavAgentSettings agent, float bottom, float top)
    {
        const int ring = INavMesher.Ring;
        var result = new NavFloorGrid(new(like.Rect.X0 - ring, like.Rect.Y0 - ring, like.Rect.X1 + ring, like.Rect.Y1 + ring), like.TileWest, like.TileSouth, like.TileMinimumUp, like.StepOffset);
        int triangles = geometry.TriangleCount;
        if (triangles == 0 || like.Rect.IsEmpty) return result;
        int radius = (int)MathF.Ceiling(agent.Radius / Cell - .001f), border = radius + 3;
        int width = like.Rect.Width + 2 * border, height = like.Rect.Height + 2 * border;
        float west = like.CornerX(0) - border * Cell, south = like.CornerY(0) - border * Cell, low = like.Up(0);
        // Recast's axes: east, up, north.
        var vertices = new float[geometry.Vertices.Length * 3];
        for (int v = 0; v < geometry.Vertices.Length; v++)
        {
            var p = geometry.Vertices[v];
            vertices[v * 3] = p.X - west; vertices[v * 3 + 1] = p.Z - low; vertices[v * 3 + 2] = p.Y - south;
        }
        // Both sides of a surface are ground (collision meshes do not all face the same way): each
        // triangle is turned to face up, and is walkable when it is flat enough.
        var indices = (int[])geometry.Indices.Clone(); var areas = new int[triangles];
        float flat = MathF.Cos(SlopeDegrees * MathF.PI / 180);
        for (int t = 0; t < triangles; t++)
        {
            int a = indices[t * 3] * 3, b = indices[t * 3 + 1] * 3, c = indices[t * 3 + 2] * 3;
            float ux = vertices[b] - vertices[a], uy = vertices[b + 1] - vertices[a + 1], uz = vertices[b + 2] - vertices[a + 2];
            float vx = vertices[c] - vertices[a], vy = vertices[c + 1] - vertices[a + 1], vz = vertices[c + 2] - vertices[a + 2];
            float nx = uy * vz - uz * vy, ny = uz * vx - ux * vz, nz = ux * vy - uy * vx, length = MathF.Sqrt(nx * nx + ny * ny + nz * nz);
            if (length < 1e-9f) continue;
            if (ny < 0) { (indices[t * 3 + 1], indices[t * 3 + 2]) = (indices[t * 3 + 2], indices[t * 3 + 1]); ny = -ny; }
            if (ny / length >= flat) areas[t] = (int)geometry.Areas[t];
        }
        var context = new RcContext();
        float ceiling = MathF.Max(top, bottom) + agent.Height + 3 - low;
        var field = new RcHeightfield(width, height, new RcVec3f(0, 0, 0), new RcVec3f(width * Cell, ceiling, height * Cell), Cell, Step, 0);
        int climb = ClimbCells(agent), clear = HeightCells(agent);
        RcRasterizations.RasterizeTriangles(context, vertices, indices, areas, triangles, field, climb);
        foreach (var (first, count) in geometry.Solids) Fill(field, vertices, indices, first, count, width, height, climb);
        RcFilters.FilterLowHangingWalkableObstacles(context, climb, field);
        RcFilters.FilterLedgeSpans(context, clear, climb, field);
        RcFilters.FilterWalkableLowHeightSpans(context, clear, field);
        var compact = RcCompacts.BuildCompactHeightfield(context, clear, climb, field);
        if (compact.spanCount == 0) return result;
        RcAreas.ErodeWalkableArea(context, radius, compact);
        for (int j = -ring; j < like.Rect.Height + ring; j++)
            for (int i = -ring; i < like.Rect.Width + ring; i++)
            {
                var cell = compact.cells[i + border + (j + border) * width];
                for (int s = cell.index; s < cell.index + cell.count; s++)
                    if (compact.areas[s] != RcRecast.RC_NULL_AREA) result.Add(i + ring, j + ring, compact.spans[s].y, (NavArea)compact.areas[s]);
            }
        return result;
    }
}
