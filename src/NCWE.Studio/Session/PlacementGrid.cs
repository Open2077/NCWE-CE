// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using NCWE.Core;

namespace NCWE.Studio.Session;

// Horizontal spatial hash of published placements (view space, Y up). Used for
// placement under the cursor and walk-mode ground probes without scanning the city.
internal sealed class PlacementGrid
{
    private const float Cell = 32;
    private readonly record struct Entry(string Id, MeshAsset Mesh, Matrix4x4 Model, Bounds3 Bounds);
    private readonly Dictionary<(int, int), List<int>> _cells = [];
    private readonly List<Entry> _entries = [];
    public int Count => _entries.Count;

    public void Add(string id, MeshAsset mesh, Matrix4x4 model)
    {
        var bounds = TransformBounds(mesh.Bounds, model);
        if (!SpatialBounds.IsValid(bounds) || bounds.Size.X > 4000 || bounds.Size.Z > 4000) return;
        int index = _entries.Count; _entries.Add(new(id, mesh, model, bounds));
        for (int x = Key(bounds.Min.X); x <= Key(bounds.Max.X); x++)
        for (int z = Key(bounds.Min.Z); z <= Key(bounds.Max.Z); z++)
        {
            if (!_cells.TryGetValue((x, z), out var list)) _cells[(x, z)] = list = [];
            list.Add(index);
        }
    }

    private static int Key(float v) => (int)MathF.Floor(v / Cell);

    // Nearest hit distance along a normalized world-space ray.
    // ignorePrefix skips a family of ids (for example editor roads when snapping onto the ground).
    public float? Raycast(Ray3 ray, float maximum, string? ignore = null, string? ignorePrefix = null, bool frontOnly = false, ConstructionCut? cut = null)
        => RaycastHit(ray, maximum, ignore, ignorePrefix, null, frontOnly, cut)?.Distance;

    // Nearest hit and the placement it belongs to. cut: what the construction view leaves out is not hit.
    // frontOnly: rays from the cursor see what the view shows (the back of a one-sided part is not hit).
    public (float Distance, string Id)? RaycastHit(Ray3 ray, float maximum, string? ignore = null, string? ignorePrefix = null, IReadOnlySet<string>? ignoreIds = null, bool frontOnly = false, ConstructionCut? cut = null)
    {
        float best = maximum; bool found = false; string hitId = "";
        var visited = new HashSet<int>();
        foreach (var cell in Cells(ray, maximum))
        {
            if (!_cells.TryGetValue(cell, out var list)) continue;
            foreach (int index in list)
            {
                if (!visited.Add(index)) continue;
                var entry = _entries[index];
                if (entry.Id == ignore || (ignorePrefix is not null && entry.Id.StartsWith(ignorePrefix, StringComparison.Ordinal)) || ignoreIds?.Contains(entry.Id) == true || !RayBox(ray, entry.Bounds, best)) continue;
                var box = new InstanceBounds(entry.Bounds.Center, entry.Bounds.Size / 2); var stub = cut?.Stub(entry.Id, box);
                if (stub is null && cut?.Hides(box) == true) continue;
                var hit = cut is null ? ScenePicking.Intersect(ray, entry.Mesh, entry.Model, entry.Mesh.LodMasks[0], frontOnly)
                    : cut.Through(ray, Vector3.Zero, r => ScenePicking.Intersect(r, entry.Mesh, entry.Model, entry.Mesh.LodMasks[0], frontOnly && stub is null), stub);
                if (hit is { } distance && distance < best) { best = distance; found = true; hitId = entry.Id; }
            }
        }
        return found ? (best, hitId) : null;
    }

    // Whether anything stands on a ray within a distance: the lightest meshes first (a wall before a
    // whole facade), and the first hit answers. Safe off the UI thread: a published grid does not change.
    public bool Blocked(Ray3 ray, float maximum, string? ignorePrefix = null, ConstructionCut? cut = null)
    {
        var near = new List<(int Triangles, Entry Entry)>(); var visited = new HashSet<int>();
        foreach (var cell in Cells(ray, maximum))
        {
            if (!_cells.TryGetValue(cell, out var list)) continue;
            foreach (int index in list)
            {
                if (!visited.Add(index)) continue;
                var entry = _entries[index];
                if (!RayBox(ray, entry.Bounds, maximum) || ignorePrefix is not null && entry.Id.StartsWith(ignorePrefix, StringComparison.Ordinal)) continue;
                near.Add((entry.Mesh.Parts.Sum(p => p.Indices.Length), entry));
            }
        }
        foreach (var (_, entry) in near.OrderBy(n => n.Triangles))
        {
            var box = new InstanceBounds(entry.Bounds.Center, entry.Bounds.Size / 2); var stub = cut?.Stub(entry.Id, box);
            if (stub is null && cut?.Hides(box) == true) continue;
            var hit = cut is null ? ScenePicking.Intersect(ray, entry.Mesh, entry.Model, entry.Mesh.LodMasks[0])
                : cut.Through(ray, Vector3.Zero, r => ScenePicking.Intersect(r, entry.Mesh, entry.Model, entry.Mesh.LodMasks[0]), stub);
            if (hit < maximum) return true;
        }
        return false;
    }

    // The walls whose middle is within a horizontal distance of a point (ConstructionCut).
    public ConstructionCut.Wall[] Walls(Vector3 around, float radius)
    {
        var walls = new List<ConstructionCut.Wall>(); var visited = new HashSet<int>();
        for (int x = Key(around.X - radius); x <= Key(around.X + radius); x++)
        for (int z = Key(around.Z - radius); z <= Key(around.Z + radius); z++)
        {
            if (!_cells.TryGetValue((x, z), out var list)) continue;
            foreach (int index in list)
                if (visited.Add(index) && _entries[index] is var entry && ConstructionCut.AsWall(entry.Id, entry.Mesh.Bounds, entry.Model) is { } wall
                    && new Vector2(wall.Center.X - around.X, wall.Center.Z - around.Z).Length() <= radius) walls.Add(wall);
        }
        return [.. walls];
    }

    // Height of the first surface below a view-space point, if any.
    public float? Ground(Vector3 point, float above = 2, float depth = 600, string? ignorePrefix = null)
    {
        var origin = point + new Vector3(0, above, 0);
        var hit = Raycast(new(origin, -Vector3.UnitY), depth + above, null, ignorePrefix);
        return hit is { } d ? origin.Y - d : null;
    }

    private static IEnumerable<(int, int)> Cells(Ray3 ray, float maximum)
    {
        // 2D DDA over the XZ grid.
        int x = Key(ray.Origin.X), z = Key(ray.Origin.Z);
        var d = new Vector2(ray.Direction.X, ray.Direction.Z);
        float length = d.Length();
        yield return (x, z);
        if (length < 1e-6f) yield break;
        int stepX = d.X > 0 ? 1 : -1, stepZ = d.Y > 0 ? 1 : -1;
        float nextX = ((x + (stepX > 0 ? 1 : 0)) * Cell - ray.Origin.X) / (d.X == 0 ? 1e-9f : d.X);
        float nextZ = ((z + (stepZ > 0 ? 1 : 0)) * Cell - ray.Origin.Z) / (d.Y == 0 ? 1e-9f : d.Y);
        float deltaX = MathF.Abs(Cell / (d.X == 0 ? 1e-9f : d.X)), deltaZ = MathF.Abs(Cell / (d.Y == 0 ? 1e-9f : d.Y));
        for (int i = 0; i < 4096; i++)
        {
            float t = Math.Min(nextX, nextZ);
            if (t > maximum) yield break;
            if (nextX < nextZ) { x += stepX; nextX += deltaX; } else { z += stepZ; nextZ += deltaZ; }
            yield return (x, z);
        }
    }

    private static bool RayBox(Ray3 ray, Bounds3 box, float maximum)
    {
        float near = 0, far = maximum;
        for (int axis = 0; axis < 3; axis++)
        {
            float origin = ray.Origin[axis], direction = ray.Direction[axis];
            if (MathF.Abs(direction) < 1e-9f) { if (origin < box.Min[axis] || origin > box.Max[axis]) return false; continue; }
            float a = (box.Min[axis] - origin) / direction, b = (box.Max[axis] - origin) / direction;
            if (a > b) (a, b) = (b, a);
            near = Math.Max(near, a); far = Math.Min(far, b);
            if (near > far) return false;
        }
        return true;
    }

    private static Bounds3 TransformBounds(Bounds3 local, Matrix4x4 model)
    {
        var b = InstanceBounds.From(local, model);
        return new(b.Center - b.Extents, b.Center + b.Extents);
    }
}
