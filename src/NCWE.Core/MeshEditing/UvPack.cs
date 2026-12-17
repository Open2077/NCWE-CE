// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;

namespace NCWE.Core.MeshEditing;

// Packs islands into the texture square (0..1), as Blender's Pack Islands: each island turned to
// its smallest bounding rectangle (Rotate), lying flat, then all of them scaled by one factor (their
// relative sizes kept) and placed in rows, the largest first, with a margin around each; the
// factor is the largest that fits.
public static class UvPack
{
    public static void Pack(UvMap map, IReadOnlyList<List<int>> islands, Vector2[] uv, float margin = .005f, bool rotate = true)
    {
        if (islands.Count == 0) return;
        margin = Math.Clamp(margin, 0, .2f);
        var boxes = new List<(List<int> Faces, Vector2 Size)>();
        foreach (var island in islands)
        {
            var corners = CornersOf(island).ToArray();
            if (rotate)
            {
                float angle = MinimumRectangleAngle(corners.Select(c => uv[c]).ToList());
                var centre = UvMap.Bounds(corners.Select(c => uv[c])); var pivot = (centre.Min + centre.Max) / 2;
                var turn = Matrix3x2.CreateRotation(-angle, pivot);
                foreach (int c in corners) uv[c] = Vector2.Transform(uv[c], turn);
                var b = UvMap.Bounds(corners.Select(c => uv[c]));
                // Lying flat: wider than tall.
                if (b.Max.Y - b.Min.Y > b.Max.X - b.Min.X)
                {
                    var quarter = Matrix3x2.CreateRotation(MathF.PI / 2, (b.Min + b.Max) / 2);
                    foreach (int c in corners) uv[c] = Vector2.Transform(uv[c], quarter);
                }
            }
            var bounds = UvMap.Bounds(corners.Select(c => uv[c]));
            foreach (int c in corners) uv[c] -= bounds.Min;
            boxes.Add((island, Vector2.Max(bounds.Max - bounds.Min, new Vector2(1e-6f))));
        }
        var order = Enumerable.Range(0, boxes.Count).OrderByDescending(i => boxes[i].Size.Y).ThenByDescending(i => boxes[i].Size.X).ToArray();
        // The largest scale whose rows fit in the square.
        float largest = boxes.Max(b => MathF.Max(b.Size.X, b.Size.Y));
        float lo = 0, hi = (1 - margin) / largest;
        Vector2[]? placed = null;
        for (int step = 0; step < 40; step++)
        {
            float s = step == 0 ? hi : (lo + hi) / 2;
            if (Place(boxes, order, s, margin) is { } at) { lo = s; placed = at; if (step == 0) break; }
            else hi = s;
        }
        if (placed is null) { lo = MathF.Max(lo, 1e-4f); placed = Place(boxes, order, lo, margin) ?? new Vector2[boxes.Count]; }
        for (int i = 0; i < boxes.Count; i++)
            foreach (int c in CornersOf(boxes[i].Faces)) uv[c] = uv[c] * lo + placed[i];
    }

    private static IEnumerable<int> CornersOf(IEnumerable<int> faces) { foreach (int f in faces) { yield return f * 3; yield return f * 3 + 1; yield return f * 3 + 2; } }

    // Rows from the top left: each box at its size times s, a margin around it.
    private static Vector2[]? Place(List<(List<int> Faces, Vector2 Size)> boxes, int[] order, float s, float margin)
    {
        var at = new Vector2[boxes.Count];
        float x = margin, y = margin, row = 0;
        foreach (int i in order)
        {
            var size = boxes[i].Size * s;
            if (x + size.X + margin > 1 + 1e-6f) { x = margin; y += row + margin; row = 0; }
            if (x + size.X + margin > 1 + 1e-6f || y + size.Y + margin > 1 + 1e-6f) return null;
            at[i] = new(x, y);
            x += size.X + margin; row = MathF.Max(row, size.Y);
        }
        return at;
    }

    // The angle of the smallest rectangle around points (rotating calipers on their convex hull).
    public static float MinimumRectangleAngle(List<Vector2> points)
    {
        var hull = ConvexHull(points);
        if (hull.Count < 3) return 0;
        float best = float.PositiveInfinity, angle = 0;
        for (int i = 0; i < hull.Count; i++)
        {
            var edge = hull[(i + 1) % hull.Count] - hull[i];
            if (edge.LengthSquared() < 1e-14f) continue;
            float a = MathF.Atan2(edge.Y, edge.X);
            var turn = Matrix3x2.CreateRotation(-a);
            Vector2 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
            foreach (var p in hull) { var q = Vector2.Transform(p, turn); min = Vector2.Min(min, q); max = Vector2.Max(max, q); }
            float area = (max.X - min.X) * (max.Y - min.Y);
            if (area < best - 1e-9f) { best = area; angle = a; }
        }
        return angle;
    }

    public static List<Vector2> ConvexHull(List<Vector2> points)
    {
        var p = points.Distinct().OrderBy(v => v.X).ThenBy(v => v.Y).ToList();
        if (p.Count < 3) return p;
        static float Cross(Vector2 o, Vector2 a, Vector2 b) => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);
        var hull = new List<Vector2>();
        foreach (var v in p) { while (hull.Count >= 2 && Cross(hull[^2], hull[^1], v) <= 0) hull.RemoveAt(hull.Count - 1); hull.Add(v); }
        int lower = hull.Count + 1;
        for (int i = p.Count - 2; i >= 0; i--) { while (hull.Count >= lower && Cross(hull[^2], hull[^1], p[i]) <= 0) hull.RemoveAt(hull.Count - 1); hull.Add(p[i]); }
        hull.RemoveAt(hull.Count - 1);
        return hull;
    }
}
