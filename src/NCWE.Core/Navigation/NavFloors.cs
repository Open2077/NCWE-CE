// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;

namespace NCWE.Core.Navigation;

// A rectangle of a tile, in cells of 0.1 m counted from the tile's west and south edges:
// [X0, X1) × [Y0, Y1).
public readonly record struct NavRect(int X0, int Y0, int X1, int Y1)
{
    public int Width => X1 - X0;
    public int Height => Y1 - Y0;
    public bool IsEmpty => X1 <= X0 || Y1 <= Y0;
    public bool Near(NavRect other, int gap) => X0 - gap <= other.X1 && other.X0 - gap <= X1 && Y0 - gap <= other.Y1 && other.Y0 - gap <= Y1;
    public NavRect Union(NavRect other) => new(Math.Min(X0, other.X0), Math.Min(Y0, other.Y0), Math.Max(X1, other.X1), Math.Max(Y1, other.Y1));

    // Rectangles that overlap or nearly touch become one, until none do: what is rebuilt is a set
    // of rectangles apart from each other.
    public static List<NavRect> Merge(IEnumerable<NavRect> rects, int gap = 6)
    {
        var list = rects.Where(r => !r.IsEmpty).ToList();
        for (bool merged = true; merged;)
        {
            merged = false;
            for (int i = 0; i < list.Count && !merged; i++)
                for (int j = i + 1; j < list.Count; j++)
                    if (list[i].Near(list[j], gap)) { list[i] = list[i].Union(list[j]); list.RemoveAt(j); merged = true; break; }
        }
        return list;
    }
}

// A walkable surface in a cell: its height in steps of 0.3 m, and its kind.
public record struct NavFloor(int Step, NavArea Area);

// Triangles in game space with, for each, the kind of ground it makes when it is walkable
// (collision gathered for a zone that rebuilds the mesh). Solids: runs of triangles that close a
// convex volume (a box, a capsule, a convex hull): what is inside is full, not a room to stand in.
public sealed record NavGeometry(Vector3[] Vertices, int[] Indices, NavArea[] Areas)
{
    public static readonly NavGeometry Empty = new([], [], []);
    public int TriangleCount => Indices.Length / 3;
    public (int First, int Count)[] Solids { get; init; } = [];
}

// The walkable surfaces of a rectangle of a tile, cell by cell (several where floors are one
// above the other). Heights are on the tile's own lattice: step s is at the tile's minimum
// height + (s − StepOffset) × 0.3 m, in single precision as the game computes it.
public sealed class NavFloorGrid
{
    public NavRect Rect { get; }
    public float TileWest { get; }
    public float TileSouth { get; }
    public float TileMinimumUp { get; }
    public int StepOffset { get; }
    private readonly List<NavFloor>?[] _cells;

    public NavFloorGrid(NavRect rect, float tileWest, float tileSouth, float tileMinimumUp, int stepOffset)
    {
        Rect = rect; TileWest = tileWest; TileSouth = tileSouth; TileMinimumUp = tileMinimumUp; StepOffset = stepOffset;
        _cells = new List<NavFloor>?[Math.Max(0, rect.Width) * Math.Max(0, rect.Height)];
    }

    public NavFloorGrid Like() => new(Rect, TileWest, TileSouth, TileMinimumUp, StepOffset);

    // Corner i (from the rectangle's west edge; a point between two corners has a fraction) and
    // the centre of cell i, in game coordinates.
    public float CornerX(float i) => TileWest + (Rect.X0 + i) * NavTile.CellSize;
    public float CornerY(float j) => TileSouth + (Rect.Y0 + j) * NavTile.CellSize;
    public float CentreX(int i) => TileWest + (Rect.X0 + i + .5f) * NavTile.CellSize;
    public float CentreY(int j) => TileSouth + (Rect.Y0 + j + .5f) * NavTile.CellSize;
    public float Up(int step) => TileMinimumUp + (step - StepOffset) * NavTile.CellHeight;
    public int Step(float up) => (int)MathF.Round((up - TileMinimumUp) / NavTile.CellHeight) + StepOffset;

    public IReadOnlyList<NavFloor> At(int i, int j) => _cells[j * Rect.Width + i] ?? (IReadOnlyList<NavFloor>)[];
    public bool Any => Array.Exists(_cells, c => c is { Count: > 0 });
    public int Count => _cells.Sum(c => c?.Count ?? 0);

    // A floor within a step of another is the same surface: the higher one stays.
    public void Add(int i, int j, int step, NavArea area)
    {
        if (i < 0 || j < 0 || i >= Rect.Width || j >= Rect.Height || step < 1) return;
        var cell = _cells[j * Rect.Width + i] ??= new(1);
        for (int k = 0; k < cell.Count; k++)
            if (Math.Abs(cell[k].Step - step) <= 1) { if (step > cell[k].Step) cell[k] = new(step, area); return; }
        cell.Add(new(step, area));
    }

    public void Remove(int i, int j, int lowStep, int highStep) => _cells[j * Rect.Width + i]?.RemoveAll(f => f.Step >= lowStep && f.Step <= highStep);

    // The floor nearest to a height within a number of steps, moved to that height (it keeps its kind).
    public void MoveNearest(int i, int j, int step, int within)
    {
        if (_cells[j * Rect.Width + i] is not { } cell) return;
        int nearest = -1, gap = within + 1;
        for (int k = 0; k < cell.Count; k++)
            if (Math.Abs(cell[k].Step - step) < gap) { nearest = k; gap = Math.Abs(cell[k].Step - step); }
        if (nearest >= 0 && gap > 0 && !cell.Exists(f => f.Step == step)) cell[nearest] = cell[nearest] with { Step = step };
    }

    public void SetArea(int i, int j, int lowStep, int highStep, NavArea area)
    {
        if (_cells[j * Rect.Width + i] is not { } cell) return;
        for (int k = 0; k < cell.Count; k++)
            if (cell[k].Step >= lowStep && cell[k].Step <= highStep) cell[k] = cell[k] with { Area = area };
    }

    // The cells whose centre a triangle covers get a floor at the triangle's height there.
    public void Rasterize(Vector3 a, Vector3 b, Vector3 c, NavArea area)
    {
        float minX = MathF.Min(a.X, MathF.Min(b.X, c.X)), maxX = MathF.Max(a.X, MathF.Max(b.X, c.X)), minY = MathF.Min(a.Y, MathF.Min(b.Y, c.Y)), maxY = MathF.Max(a.Y, MathF.Max(b.Y, c.Y));
        int i0 = Math.Max(0, (int)MathF.Floor((minX - CornerX(0)) / NavTile.CellSize) - 1), i1 = Math.Min(Rect.Width - 1, (int)MathF.Ceiling((maxX - CornerX(0)) / NavTile.CellSize));
        int j0 = Math.Max(0, (int)MathF.Floor((minY - CornerY(0)) / NavTile.CellSize) - 1), j1 = Math.Min(Rect.Height - 1, (int)MathF.Ceiling((maxY - CornerY(0)) / NavTile.CellSize));
        float d = (b.Y - c.Y) * (a.X - c.X) + (c.X - b.X) * (a.Y - c.Y);
        if (MathF.Abs(d) < 1e-9f) return;
        for (int j = j0; j <= j1; j++)
        {
            float y = CentreY(j);
            for (int i = i0; i <= i1; i++)
            {
                float x = CentreX(i);
                float u = ((b.Y - c.Y) * (x - c.X) + (c.X - b.X) * (y - c.Y)) / d, v = ((c.Y - a.Y) * (x - c.X) + (a.X - c.X) * (y - c.Y)) / d, w = 1 - u - v;
                if (u < -1e-4f || v < -1e-4f || w < -1e-4f) continue;
                Add(i, j, Step(a.Z * u + b.Z * v + c.Z * w), area);
            }
        }
    }

    // Each cell whose centre is in the zone's footprint, with the steps its box spans.
    public void ForEachIn(NavZone zone, Action<int, int, int, int> cell)
    {
        var (low, high) = zone.FlatBounds();
        int i0 = Math.Max(0, (int)MathF.Floor((low.X - CornerX(0)) / NavTile.CellSize) - 1), i1 = Math.Min(Rect.Width - 1, (int)MathF.Ceiling((high.X - CornerX(0)) / NavTile.CellSize));
        int j0 = Math.Max(0, (int)MathF.Floor((low.Y - CornerY(0)) / NavTile.CellSize) - 1), j1 = Math.Min(Rect.Height - 1, (int)MathF.Ceiling((high.Y - CornerY(0)) / NavTile.CellSize));
        // A floor counts as in the box when its height is, to half a step.
        int lowStep = (int)MathF.Ceiling((zone.Bottom - TileMinimumUp) / NavTile.CellHeight - .5f) + StepOffset, highStep = (int)MathF.Floor((zone.Top - TileMinimumUp) / NavTile.CellHeight + .5f) + StepOffset;
        for (int j = j0; j <= j1; j++)
            for (int i = i0; i <= i1; i++)
                if (zone.ContainsFlat(CentreX(i), CentreY(j))) cell(i, j, lowStep, highStep);
    }
}

// Triangles over a grid of floors: corners in cells from the rectangle's corner (whole numbers at
// cell corners, where the outline's are; fractions for the points added along an edge to follow
// the ground's height) and height steps.
public sealed record NavPatchMesh(List<(float I, float J, int Step)> Vertices, List<(int A, int B, int C, NavArea Area)> Triangles);

// What turns voxels into a mesh (Recast, in NCWE.Formats).
public interface INavMesher
{
    // The floors of a rectangle as triangles whose outline follows the floors', exactly along the
    // rectangle's edges, and whose surface follows their heights (a hill gets vertices on it).
    NavPatchMesh Mesh(NavFloorGrid floors, NavAgentSettings agent);

    // The walkable surfaces the collision leaves an agent of this size (clear of walls by its
    // radius, with its height free above), between two heights: over the grid's rectangle widened
    // by Ring cells on every side (what the ground does just past the rectangle's edge tells
    // whether it goes on there).
    NavFloorGrid Generate(NavFloorGrid like, NavGeometry geometry, NavAgentSettings agent, float bottom, float top);

    public const int Ring = 2;
}
