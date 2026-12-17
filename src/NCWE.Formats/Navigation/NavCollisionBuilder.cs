// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using System.Numerics;
using NCWE.Core;
using NCWE.Core.Navigation;

namespace NCWE.Formats.Navigation;

// Gathers what an agent stands on or bumps into inside a box of the world, as triangles: the
// shapes of collision actors (boxes, spheres, capsules, cooked meshes) and the ground's heights.
// Shapes that only stop bullets, the player or movable things are left out; what stops vehicles
// only counts for the vehicles' mesh.
public sealed class NavCollisionBuilder(Vector3 minimum, Vector3 maximum, NavAgent agent, Func<ulong, ulong, CollisionMeshData?> cooked)
{
    private readonly List<Vector3> _vertices = [];
    private readonly List<int> _indices = [];
    private readonly List<NavArea> _areas = [];
    private readonly List<(int First, int Count)> _solids = [];

    public int TriangleCount => _areas.Count;
    public int MissingMeshes { get; private set; }

    public bool Counts(string preset) => preset switch
    {
        "" or "World Static" or "Simple Environment Collision" or "Complex Environment Collision" => true,
        "Vehicle Blocker" or "Block Player and Vehicles" => agent == NavAgent.Vehicle,
        _ => false
    };

    public bool Near(Vector3 low, Vector3 high) => low.X <= maximum.X && high.X >= minimum.X && low.Y <= maximum.Y && high.Y >= minimum.Y && low.Z <= maximum.Z && high.Z >= minimum.Z;

    public void Add(Vector3 a, Vector3 b, Vector3 c, NavArea area, bool always = false)
    {
        if (!always && !Near(Vector3.Min(a, Vector3.Min(b, c)), Vector3.Max(a, Vector3.Max(b, c)))) return;
        int at = _vertices.Count;
        _vertices.Add(a); _vertices.Add(b); _vertices.Add(c);
        _indices.Add(at); _indices.Add(at + 1); _indices.Add(at + 2);
        _areas.Add(area);
    }

    // An actor's shapes (disabled: the shapes the project switched off).
    public void Add(PlacementTransform actor, ImmutableArray<CollisionShape> shapes, ulong cookedSector, NavArea area, ImmutableArray<int> disabled = default)
    {
        var actorMatrix = actor.GameMatrix;
        for (int s = 0; s < shapes.Length; s++)
        {
            var shape = shapes[s];
            if (!Counts(shape.Preset) || !disabled.IsDefaultOrEmpty && disabled.Contains(s)) continue;
            var model = Matrix4x4.CreateFromQuaternion(shape.Rotation) * Matrix4x4.CreateTranslation(shape.Position) * actorMatrix;
            switch (shape.Kind)
            {
                case CollisionShapeKind.Box: Add(BoxVertices(shape.Size), BoxTriangles, model, area, solid: true); break;
                case CollisionShapeKind.Sphere or CollisionShapeKind.Capsule:
                    var (vertices, triangles) = Round(shape.Size.X, shape.Kind == CollisionShapeKind.Capsule ? shape.Size.Y : 0);
                    Add(vertices, triangles, model, area, solid: true);
                    break;
                default:
                    if (cooked(cookedSector, shape.MeshHash) is { } mesh) Add(mesh.Vertices, mesh.Indices, model, area, solid: mesh.Convex); else MissingMeshes++;
                    break;
            }
        }
    }

    // solid: a closed convex shape, kept whole (every triangle, even out of the box) so that its inside can be filled.
    private void Add(Vector3[] vertices, int[] triangles, Matrix4x4 model, NavArea area, bool solid)
    {
        var world = new Vector3[vertices.Length];
        var low = new Vector3(float.MaxValue); var high = new Vector3(float.MinValue);
        for (int i = 0; i < world.Length; i++) { world[i] = Vector3.Transform(vertices[i], model); low = Vector3.Min(low, world[i]); high = Vector3.Max(high, world[i]); }
        if (!Near(low, high)) return;
        int first = _areas.Count;
        for (int t = 0; t + 2 < triangles.Length; t += 3) Add(world[triangles[t]], world[triangles[t + 1]], world[triangles[t + 2]], area, always: solid);
        if (solid && _areas.Count > first) _solids.Add((first, _areas.Count - first));
    }

    // The ground as its heights say, every half metre (null: no ground there, or a hole cut in it).
    public void AddGround(Func<Vector2, float?> height, float step = .5f)
    {
        int x0 = (int)MathF.Floor(minimum.X / step), x1 = (int)MathF.Ceiling(maximum.X / step), y0 = (int)MathF.Floor(minimum.Y / step), y1 = (int)MathF.Ceiling(maximum.Y / step);
        int width = x1 - x0 + 1, depth = y1 - y0 + 1;
        if (width < 2 || depth < 2 || (long)width * depth > 4_000_000) return;
        var heights = new float?[width * depth];
        for (int j = 0; j < depth; j++)
            for (int i = 0; i < width; i++) heights[j * width + i] = height(new((x0 + i) * step, (y0 + j) * step));
        for (int j = 0; j + 1 < depth; j++)
            for (int i = 0; i + 1 < width; i++)
            {
                if (heights[j * width + i] is not { } a || heights[j * width + i + 1] is not { } b || heights[(j + 1) * width + i] is not { } c || heights[(j + 1) * width + i + 1] is not { } d) continue;
                float x = (x0 + i) * step, y = (y0 + j) * step;
                Vector3 pa = new(x, y, a), pb = new(x + step, y, b), pc = new(x, y + step, c), pd = new(x + step, y + step, d);
                Add(pa, pb, pd, NavArea.Terrain); Add(pa, pd, pc, NavArea.Terrain);
            }
    }

    public NavGeometry Build() => new([.. _vertices], [.. _indices], [.. _areas]) { Solids = [.. _solids] };

    private static readonly int[] BoxTriangles = [0, 1, 3, 0, 3, 2, 4, 6, 7, 4, 7, 5, 0, 4, 5, 0, 5, 1, 2, 3, 7, 2, 7, 6, 0, 2, 6, 0, 6, 4, 1, 5, 7, 1, 7, 3];

    private static Vector3[] BoxVertices(Vector3 half)
    {
        var v = new Vector3[8];
        for (int i = 0; i < 8; i++) v[i] = new((i & 1) == 0 ? -half.X : half.X, (i & 2) == 0 ? -half.Y : half.Y, (i & 4) == 0 ? -half.Z : half.Z);
        return v;
    }

    // A capsule along X (half length between its cap centres, 0 for a sphere).
    private static (Vector3[] Vertices, int[] Triangles) Round(float radius, float half)
    {
        const int around = 10, rings = 3;
        var slices = new List<(float X, float Radius)>();
        for (int i = 0; i <= rings; i++) { float a = -MathF.PI / 2 + i * MathF.PI / 2 / rings; slices.Add((-half + radius * MathF.Sin(a), radius * MathF.Cos(a))); }
        for (int i = 0; i <= rings; i++) { float a = i * MathF.PI / 2 / rings; slices.Add((half + radius * MathF.Sin(a), radius * MathF.Cos(a))); }
        var vertices = new List<Vector3>(); var triangles = new List<int>();
        foreach (var (x, r) in slices)
            for (int k = 0; k < around; k++) { float a = k * MathF.Tau / around; vertices.Add(new(x, r * MathF.Cos(a), r * MathF.Sin(a))); }
        for (int ring = 0; ring + 1 < slices.Count; ring++)
            for (int k = 0; k < around; k++)
            {
                int a = ring * around + k, b = ring * around + (k + 1) % around, c = (ring + 1) * around + k, d = (ring + 1) * around + (k + 1) % around;
                triangles.AddRange([a, b, d, a, d, c]);
            }
        return ([.. vertices], [.. triangles]);
    }
}
