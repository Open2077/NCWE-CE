// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using NCWE.Core;

// The outline of a volume that carries a mesh (VolumeSolid): its own shape, never the box around it.
static class VolumeSolidTests
{
    // An upright prism over an outline, its base cut into the given triangles; the top's height by point.
    static (Vector3[] Points, int[] Indices) Prism(Vector2[] outline, int[] cut, Func<Vector2, float> top)
    {
        int n = outline.Length;
        var points = outline.Select(p => new Vector3(p, 0)).Concat(outline.Select(p => new Vector3(p, top(p)))).ToArray();
        var indices = new List<int>(cut.Chunk(3).SelectMany(t => new[] { t[0], t[2], t[1], t[0] + n, t[1] + n, t[2] + n }));
        for (int i = 0; i < n; i++)
        {
            int j = (i + 1) % n;
            indices.AddRange([i, j, j + n, i, j + n, i + n]);
        }
        return (points, [.. indices]);
    }

    public static void Run(Action<bool, string> check)
    {
        Vector2[] square = [new(0, 0), new(4, 0), new(4, 3), new(0, 3)];
        int[] squareCut = [0, 1, 2, 0, 2, 3];
        var (points, indices) = Prism(square, squareCut, _ => 2.5f);
        var box = VolumeSolid.Of(points, indices)!;
        check(box.Edges.Length == 12 && box.Triangles.Length == 36, "Volume shape: a box shows its 12 edges, not the diagonals of its faces");

        // An L, whose box would be 6 x 6.
        Vector2[] bend = [new(0, 0), new(6, 0), new(6, 2), new(2, 2), new(2, 6), new(0, 6)];
        var (lPoints, lIndices) = Prism(bend, [0, 1, 2, 0, 2, 3, 0, 3, 4, 0, 4, 5], _ => 3);
        var l = VolumeSolid.Of(lPoints, lIndices)!;
        check(l.Edges.Length == 18, "Volume shape: an L shows six corners, below, above and upright");
        check(l.Edges.Any(e => new Vector2(l.Points[e.A].X, l.Points[e.A].Y) == new Vector2(2, 2) && new Vector2(l.Points[e.B].X, l.Points[e.B].Y) == new Vector2(2, 2)), "Volume shape: the L keeps its inner corner");
        check(!l.Points.Any(p => p.X > 5 && p.Y > 5), "Volume shape: nothing in the corner the L leaves out");
        check(l.Hit(new(4.5f, 4.5f, 10), -Vector3.UnitZ) is null && l.Hit(new(1, 5, 10), -Vector3.UnitZ) is 7f, "Volume shape: a click in the corner the L leaves out misses it");
        check(l.Hit(new(1, 1, 1), Vector3.UnitZ) is 2f && l.Hit(new(1, 1, 10), Vector3.UnitZ) is null, "Volume shape: from inside the far face is hit, and nothing behind the ray");

        // A sloping top: 2 m at one end, 4 at the other.
        var (slopePoints, slopeIndices) = Prism(square, squareCut, p => 2 + p.X / 2);
        var slope = VolumeSolid.Of(slopePoints, slopeIndices)!;
        check(slope.Edges.Length == 12 && slope.Points.Count(p => p.Z == 4) == 2 && slope.Points.Count(p => p.Z == 2) == 2, "Volume shape: a sloping top stays sloping");
        check(slope.Hit(new(2, 1, 10), -Vector3.UnitZ) is { } down && MathF.Abs(down - 7) < 1e-4f, "Volume shape: the sloping top is hit at its own height");

        // The same L turned out of the axes: as many edges, no axis-aligned box.
        var turn = Matrix4x4.CreateFromYawPitchRoll(.3f, .4f, .5f);
        var turned = VolumeSolid.Of([.. lPoints.Select(p => Vector3.Transform(p, turn))], lIndices)!;
        check(turned.Edges.Length == 18 && turned.Edges.Zip(l.Edges).All(p => MathF.Abs(Vector3.Distance(turned.Points[p.First.A], turned.Points[p.First.B]) - Vector3.Distance(l.Points[p.Second.A], l.Points[p.Second.B])) < 1e-4f), "Volume shape: a tilted one keeps its edges and their lengths");

        // Corners repeated for each triangle, as some meshes have them, and triangles that wind either way.
        var loose = VolumeSolid.Of([.. lIndices.Select(i => lPoints[i])], [.. Enumerable.Range(0, lIndices.Length)])!;
        check(loose.Points.Length == 12 && loose.Edges.Length == 18, "Volume shape: corners repeated for each face are one");
        int[] flipped = [.. lIndices.Chunk(3).SelectMany((t, i) => i % 2 == 0 ? t : [t[0], t[2], t[1]])];
        check(VolumeSolid.Of(lPoints, flipped)!.Edges.Length == 18, "Volume shape: which way a triangle winds does not add lines");
        check(VolumeSolid.Of([new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)], [0, 1, 2])!.Edges.Length == 3, "Volume shape: an open surface shows its rim");

        check(VolumeSolid.Of(points, []) is null && VolumeSolid.Of([], [0, 1, 2]) is null && VolumeSolid.Of(points, [0, 0, 1, 0, 1, 99]) is null, "Volume shape: no triangles, or broken ones, make none");
    }
}
