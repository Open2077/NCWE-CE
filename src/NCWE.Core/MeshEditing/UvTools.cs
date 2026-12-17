// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;

namespace NCWE.Core.MeshEditing;

public enum UvAlign { Left, Right, Top, Bottom, CenterU, CenterV }

// The UV editor's tools, as Blender's (UV menu): projections, island tools, welds, alignment and
// relaxing. Each works on a corner array of a UvMap (map.Uv cloned) and changes it in place; the
// caller stores the result with map.ToOp. Corners are face * 3 + k; V grows downwards (row 0 of a
// texture at V = 0), as the game samples it.
public static class UvTools
{
    public static IEnumerable<int> Corners(IEnumerable<int> faces) { foreach (int f in faces) { yield return f * 3; yield return f * 3 + 1; yield return f * 3 + 2; } }

    // --- Orientation, size, place -----------------------------------------------------------------------

    // The faces' UVs turned the way the mesh's own run (seen from the faces' front, a texture
    // never shows mirrored): when their summed signed area says otherwise, they are mirrored in U.
    public static void FixOrientation(UvMap map, IReadOnlyCollection<int> faces, Vector2[] uv)
    {
        double sum = 0;
        foreach (int f in faces) sum += map.AreaUv(f, uv) * map.FaceWinding[f];
        if (sum * map.Orientation >= 0) return;
        var b = UvMap.Bounds(Corners(faces).Select(c => uv[c]));
        float mid = (b.Min.X + b.Max.X) / 2;
        foreach (int c in Corners(faces)) uv[c] = new(2 * mid - uv[c].X, uv[c].Y);
    }

    public static void ScaleToDensity(UvMap map, IReadOnlyCollection<int> faces, Vector2[] uv, float density)
    {
        float now = map.Density(faces, uv);
        if (now < 1e-9f || density <= 0) return;
        float s = density / now;
        var b = UvMap.Bounds(Corners(faces).Select(c => uv[c])); var pivot = (b.Min + b.Max) / 2;
        foreach (int c in Corners(faces)) uv[c] = pivot + (uv[c] - pivot) * s;
    }

    public static void MoveTo(UvMap map, IReadOnlyCollection<int> faces, Vector2[] uv, Vector2 min)
    {
        var b = UvMap.Bounds(Corners(faces).Select(c => uv[c]));
        foreach (int c in Corners(faces)) uv[c] += min - b.Min;
    }

    public static void Transform(IEnumerable<int> corners, Vector2[] uv, Matrix3x2 matrix) { foreach (int c in corners) uv[c] = Vector2.Transform(uv[c], matrix); }

    // Enlarge even tiny game UVs to the texture tile. Resolution does not change normalized UVs.
    public static void FitToTile(IEnumerable<int> corners, Vector2[] uv, bool preserveAspect = true, float margin = 0)
    {
        var selected = corners.Distinct().ToArray();
        if (selected.Length == 0) return;
        if (!float.IsFinite(margin) || margin < 0 || margin >= .5f) throw new ArgumentOutOfRangeException(nameof(margin));
        var bounds = UvMap.Bounds(selected.Select(c => uv[c]));
        var size = bounds.Max - bounds.Min;
        if (MathF.Max(size.X, size.Y) < 1e-10f) throw new InvalidOperationException("The UVs have no area. Project or unwrap them first.");
        var scale = preserveAspect ? new Vector2((1 - 2 * margin) / MathF.Max(size.X, size.Y))
            : new Vector2(size.X > 1e-10f ? (1 - 2 * margin) / size.X : 1, size.Y > 1e-10f ? (1 - 2 * margin) / size.Y : 1);
        var centre = (bounds.Min + bounds.Max) / 2;
        foreach (int c in selected) uv[c] = (uv[c] - centre) * scale + new Vector2(.5f);
    }

    public static Vector2 Center(IEnumerable<int> corners, Vector2[] uv)
    {
        var b = UvMap.Bounds(corners.Select(c => uv[c]));
        return (b.Min + b.Max) / 2;
    }

    // --- Projections ------------------------------------------------------------------------------------

    // The front normal of a face (mesh space).
    public static Vector3 Normal(UvMap map, int f)
    {
        var n = Vector3.Cross(map.Position[f * 3 + 1] - map.Position[f * 3], map.Position[f * 3 + 2] - map.Position[f * 3]) * map.FaceWinding[f];
        return n.LengthSquared() > 1e-20f ? Vector3.Normalize(n) : Vector3.UnitY;
    }

    // Planar: along the faces' average normal, the texture upright (V down along the mesh's up, Y)
    // where the faces stand, one UV a metre times `density`.
    public static void Planar(UvMap map, IReadOnlyCollection<int> faces, Vector2[] uv, Vector3? along = null, float density = 1)
    {
        var n = along ?? faces.Aggregate(Vector3.Zero, (s, f) => s + Normal(map, f) * map.Area3D(f));
        if (n.LengthSquared() < 1e-12f) n = Vector3.UnitZ;
        n = Vector3.Normalize(n);
        var (u, v) = Axes(n);
        foreach (int c in Corners(faces)) uv[c] = new Vector2(Vector3.Dot(map.Position[c], u), Vector3.Dot(map.Position[c], v)) * density;
        FixOrientation(map, faces, uv);
    }

    // Two axes across a direction: U horizontal, V down the mesh's up (Y) where there is one.
    public static (Vector3 U, Vector3 V) Axes(Vector3 n)
    {
        var up = MathF.Abs(n.Y) < .95f ? Vector3.UnitY : Vector3.UnitZ;
        var u = Vector3.Normalize(Vector3.Cross(up, n));
        var v = Vector3.Normalize(Vector3.Cross(n, u));
        // V grows downwards: against the up direction.
        if (Vector3.Dot(v, up) > 0) v = -v;
        return (u, v);
    }

    // Cube: each face along the axis its normal is nearest, a cube of `size` metres one texture.
    public static void Cube(UvMap map, IReadOnlyCollection<int> faces, Vector2[] uv, float size = 1, Vector3 center = default)
    {
        float s = size > 1e-6f ? 1 / size : 1;
        var byAxis = new Dictionary<int, List<int>>();
        foreach (int f in faces)
        {
            var n = Normal(map, f);
            var a = Vector3.Abs(n);
            int axis = a.X >= a.Y && a.X >= a.Z ? (n.X >= 0 ? 0 : 1) : a.Y >= a.Z ? (n.Y >= 0 ? 2 : 3) : (n.Z >= 0 ? 4 : 5);
            if (!byAxis.TryGetValue(axis, out var list)) byAxis[axis] = list = [];
            list.Add(f);
        }
        foreach (var (axis, group) in byAxis)
        {
            var n = axis switch { 0 => Vector3.UnitX, 1 => -Vector3.UnitX, 2 => Vector3.UnitY, 3 => -Vector3.UnitY, 4 => Vector3.UnitZ, _ => -Vector3.UnitZ };
            var (u, v) = Axes(n);
            foreach (int c in Corners(group)) { var p = map.Position[c] - center; uv[c] = new Vector2(Vector3.Dot(p, u), Vector3.Dot(p, v)) * s; }
            FixOrientation(map, group, uv);
        }
    }

    // Cylinder around an axis through a centre: U around (arc length, or a turn = 1 with fit), V down
    // the axis (metres, or 0..1 over the faces' height with fit).
    public static void Cylinder(UvMap map, IReadOnlyCollection<int> faces, Vector2[] uv, Vector3 axis, Vector3 center, bool fit = false)
    {
        axis = axis.LengthSquared() > 1e-12f ? Vector3.Normalize(axis) : Vector3.UnitY;
        var (x, _) = Axes(axis); var y = Vector3.Cross(axis, x);
        float radius = 0, low = float.PositiveInfinity, high = float.NegativeInfinity;
        foreach (int c in Corners(faces))
        {
            var d = map.Position[c] - center; float h = Vector3.Dot(d, axis);
            radius = MathF.Max(radius, (d - axis * h).Length()); low = MathF.Min(low, h); high = MathF.Max(high, h);
        }
        if (radius < 1e-6f) radius = 1;
        float around = fit ? 1 / (2 * MathF.PI) : radius, height = fit && high > low ? 1 / (high - low) : 1;
        foreach (int f in faces)
        {
            for (int k = 0; k < 3; k++)
            {
                int c = f * 3 + k; var d = map.Position[c] - center; float h = Vector3.Dot(d, axis);
                float angle = MathF.Atan2(Vector3.Dot(d, y), Vector3.Dot(d, x));
                uv[c] = new Vector2(angle * around, -(h - (fit ? high : 0)) * height);
            }
            Wrap(uv, f, 2 * MathF.PI * around, 0);
        }
        FixOrientation(map, faces, uv);
    }

    // Sphere around a centre, its poles along an axis: U a turn, V pole to pole, both 0..1.
    public static void Sphere(UvMap map, IReadOnlyCollection<int> faces, Vector2[] uv, Vector3 axis, Vector3 center)
    {
        axis = axis.LengthSquared() > 1e-12f ? Vector3.Normalize(axis) : Vector3.UnitY;
        var (x, _) = Axes(axis); var y = Vector3.Cross(axis, x);
        foreach (int f in faces)
        {
            for (int k = 0; k < 3; k++)
            {
                int c = f * 3 + k; var d = map.Position[c] - center;
                float length = d.Length();
                float polar = length > 1e-9f ? MathF.Acos(Math.Clamp(Vector3.Dot(d, axis) / length, -1, 1)) : 0;
                float angle = MathF.Atan2(Vector3.Dot(d, y), Vector3.Dot(d, x));
                uv[c] = new Vector2(angle / (2 * MathF.PI) + .5f, polar / MathF.PI);
            }
            Wrap(uv, f, 1, 0);
        }
        FixOrientation(map, faces, uv);
    }

    // A face across the seam of a wrapped projection: its corners brought to the same side.
    private static void Wrap(Vector2[] uv, int f, float period, int axis)
    {
        float min = MathF.Min(uv[f * 3].X, MathF.Min(uv[f * 3 + 1].X, uv[f * 3 + 2].X)), max = MathF.Max(uv[f * 3].X, MathF.Max(uv[f * 3 + 1].X, uv[f * 3 + 2].X));
        if (max - min <= period / 2) return;
        for (int k = 0; k < 3; k++) if (uv[f * 3 + k].X < (min + max) / 2) uv[f * 3 + k].X += period;
    }

    // From a view: each corner where the camera sees it (a matrix from mesh space to clip space),
    // the screen's 0..1 (or, with bounds, the faces' own extent stretched to 0..1).
    public static void FromView(UvMap map, IReadOnlyCollection<int> faces, Vector2[] uv, Matrix4x4 meshToClip, bool bounds)
    {
        foreach (int c in Corners(faces))
        {
            var clip = Vector4.Transform(new Vector4(map.Position[c], 1), meshToClip);
            float w = MathF.Abs(clip.W) > 1e-9f ? clip.W : 1e-9f;
            uv[c] = new Vector2(clip.X / w * .5f + .5f, .5f - clip.Y / w * .5f);
        }
        if (bounds)
        {
            var b = UvMap.Bounds(Corners(faces).Select(c => uv[c])); var size = Vector2.Max(b.Max - b.Min, new Vector2(1e-9f));
            foreach (int c in Corners(faces)) uv[c] = (uv[c] - b.Min) / size;
        }
    }

    // Reset: each quad (two triangles sharing their longest edge) fills the texture square, each
    // lone triangle half of it.
    public static void Reset(UvMap map, IReadOnlyCollection<int> faces, Vector2[] uv)
    {
        var set = faces.ToHashSet();
        var longest = new Dictionary<int, int>();
        var byEdge = new Dictionary<(int, int), List<int>>();
        foreach (int f in faces)
        {
            int best = 0; float length = -1;
            for (int k = 0; k < 3; k++)
            {
                float l = Vector3.DistanceSquared(map.Position[f * 3 + k], map.Position[f * 3 + (k + 1) % 3]);
                if (l > length) { length = l; best = k; }
            }
            longest[f] = best;
            var key = UvMap.EdgeKey(map.PositionVertex[f * 3 + best], map.PositionVertex[f * 3 + (best + 1) % 3]);
            if (!byEdge.TryGetValue(key, out var list)) byEdge[key] = list = [];
            list.Add(f);
        }
        var done = new HashSet<int>();
        foreach (int f in faces)
        {
            if (done.Contains(f)) continue;
            int k = longest[f];
            int a = f * 3 + k, b = f * 3 + (k + 1) % 3, c = f * 3 + (k + 2) % 3;
            var key = UvMap.EdgeKey(map.PositionVertex[a], map.PositionVertex[b]);
            int pair = byEdge[key].FirstOrDefault(g => g != f && !done.Contains(g), -1);
            // c (0,0), a (1,0), the far corner (1,1), b (0,1).
            uv[c] = new(0, 0); uv[a] = new(1, 0); uv[b] = new(0, 1);
            done.Add(f);
            if (pair >= 0)
            {
                done.Add(pair);
                for (int j = 0; j < 3; j++)
                {
                    int corner = pair * 3 + j;
                    uv[corner] = map.PositionVertex[corner] == map.PositionVertex[a] ? new(1, 0) : map.PositionVertex[corner] == map.PositionVertex[b] ? new(0, 1) : new(1, 1);
                }
                FixOrientation(map, [f, pair], uv);
            }
            else FixOrientation(map, [f], uv);
        }
    }

    // Smart UV project: the faces grouped by the direction they face (within an angle of the
    // largest face's normal not yet taken), each group projected along its direction and cut into
    // islands where its faces part, sized one UV a metre, packed.
    public static void Smart(UvMap map, IReadOnlyCollection<int> faces, Vector2[] uv, float angleDegrees = 66, float margin = .005f)
    {
        float cos = MathF.Cos(Math.Clamp(angleDegrees, 1, 89) * MathF.PI / 180);
        var left = faces.OrderByDescending(f => map.Area3D(f)).ToList();
        var islands = new List<List<int>>();
        while (left.Count > 0)
        {
            var direction = Normal(map, left[0]);
            // The group's direction: the area-weighted mean of the faces within the angle, twice.
            for (int pass = 0; pass < 2; pass++)
            {
                var sum = Vector3.Zero;
                foreach (int f in left) { var n = Normal(map, f); if (Vector3.Dot(n, direction) >= cos) sum += n * map.Area3D(f); }
                if (sum.LengthSquared() > 1e-20f) direction = Vector3.Normalize(sum);
            }
            var group = left.Where(f => Vector3.Dot(Normal(map, f), direction) >= cos).ToList();
            if (group.Count == 0) group = [left[0]];
            var taken = group.ToHashSet();
            left.RemoveAll(taken.Contains);
            var (u, v) = Axes(direction);
            foreach (int c in Corners(group)) uv[c] = new Vector2(Vector3.Dot(map.Position[c], u), Vector3.Dot(map.Position[c], v));
            foreach (var part in Connected(map, group)) { FixOrientation(map, part, uv); islands.Add(part); }
        }
        UvPack.Pack(map, islands, uv, margin, true);
    }

    // Faces of a set joined by shared welded edges.
    public static List<List<int>> Connected(UvMap map, IReadOnlyCollection<int> faces)
    {
        var parent = faces.ToDictionary(f => f, f => f);
        int Find(int x) { while (parent[x] != x) x = parent[x] = parent[parent[x]]; return x; }
        var byEdge = new Dictionary<(int, int), int>();
        foreach (int f in faces)
            for (int k = 0; k < 3; k++)
            {
                var key = UvMap.EdgeKey(map.PositionVertex[f * 3 + k], map.PositionVertex[f * 3 + (k + 1) % 3]);
                if (byEdge.TryGetValue(key, out int g)) { int a = Find(f), b = Find(g); if (a != b) parent[a] = b; }
                else byEdge[key] = f;
            }
        return [.. faces.GroupBy(Find).Select(g => g.ToList())];
    }

    // --- Islands ------------------------------------------------------------------------------------------

    // The islands (as face lists) that hold some faces.
    public static List<List<int>> Islands(UvMap map, IEnumerable<int> faces)
    {
        var ids = faces.Select(f => map.Island[f]).ToHashSet();
        var lists = new Dictionary<int, List<int>>();
        for (int f = 0; f < map.FaceCount; f++)
            if (ids.Contains(map.Island[f])) { if (!lists.TryGetValue(map.Island[f], out var l)) lists[map.Island[f]] = l = []; l.Add(f); }
        return [.. lists.Values];
    }

    // Average islands scale: every island at the same texel density (their overall one).
    public static void AverageScale(UvMap map, IReadOnlyList<List<int>> islands, Vector2[] uv)
    {
        float density = map.Density(islands.SelectMany(i => i), uv);
        foreach (var island in islands) ScaleToDensity(map, island, uv, density);
    }

    // Texel density: islands scaled to `pixelsPerMetre` on a texture of `textureSize` pixels.
    public static void SetDensity(UvMap map, IReadOnlyList<List<int>> islands, Vector2[] uv, float pixelsPerMetre, int textureSize)
    {
        if (pixelsPerMetre <= 0 || textureSize <= 0) return;
        foreach (var island in islands) ScaleToDensity(map, island, uv, pixelsPerMetre / textureSize);
    }

    public static float PixelsPerMetre(UvMap map, IEnumerable<int> faces, Vector2[] uv, int textureSize) => map.Density(faces, uv) * textureSize;

    // --- Vertices -------------------------------------------------------------------------------------------

    public static void Align(IReadOnlyCollection<int> corners, Vector2[] uv, UvAlign mode)
    {
        if (corners.Count == 0) return;
        var b = UvMap.Bounds(corners.Select(c => uv[c]));
        float value = mode switch
        {
            UvAlign.Left => b.Min.X, UvAlign.Right => b.Max.X, UvAlign.Top => b.Min.Y, UvAlign.Bottom => b.Max.Y,
            UvAlign.CenterU => corners.Average(c => uv[c].X), _ => corners.Average(c => uv[c].Y)
        };
        bool u = mode is UvAlign.Left or UvAlign.Right or UvAlign.CenterU;
        foreach (int c in corners) uv[c] = u ? new(value, uv[c].Y) : new(uv[c].X, value);
    }

    // Weld: every corner to their average.
    public static void Weld(IReadOnlyCollection<int> corners, Vector2[] uv)
    {
        if (corners.Count == 0) return;
        var mean = corners.Aggregate(Vector2.Zero, (s, c) => s + uv[c]) / corners.Count;
        foreach (int c in corners) uv[c] = mean;
    }

    // Merge by distance: UV points closer than `distance` joined at their average.
    public static int MergeByDistance(IReadOnlyCollection<int> corners, Vector2[] uv, float distance)
    {
        var list = corners.OrderBy(c => uv[c].X).ToList();
        var parent = list.ToDictionary(c => c, c => c);
        int Find(int x) { while (parent[x] != x) x = parent[x] = parent[parent[x]]; return x; }
        float d2 = distance * distance;
        for (int i = 0; i < list.Count; i++)
            for (int j = i + 1; j < list.Count && uv[list[j]].X - uv[list[i]].X <= distance; j++)
                if (Vector2.DistanceSquared(uv[list[i]], uv[list[j]]) <= d2) { int a = Find(list[i]), b = Find(list[j]); if (a != b) parent[a] = b; }
        int merged = 0;
        foreach (var group in list.GroupBy(Find))
        {
            var members = group.ToList();
            var mean = members.Aggregate(Vector2.Zero, (s, c) => s + uv[c]) / members.Count;
            if (members.Any(c => uv[c] != mean)) merged++;
            foreach (int c in members) uv[c] = mean;
        }
        return merged;
    }

    // Stitch: the selected corners joined to the corners of other islands at the same position.
    // With `snap`, the other islands are first moved and turned onto the first one along the
    // shared vertices (the borders then meet without bending them); the shared corners end at
    // their average either way.
    public static int Stitch(UvMap map, IReadOnlyCollection<int> corners, Vector2[] uv, bool snap = true)
    {
        var selected = corners.ToHashSet();
        if (selected.Count == 0) return 0;
        // The island of the first selected corner stays; the others come to it.
        int anchor = map.Island[selected.Min() / 3];
        var shared = new Dictionary<int, List<int>>();   // position vertex -> selected corners there
        foreach (int c in selected) { if (!shared.TryGetValue(map.PositionVertex[c], out var l)) shared[map.PositionVertex[c]] = l = []; l.Add(c); }
        if (snap)
        {
            var others = selected.Select(c => map.Island[c / 3]).Where(i => i != anchor).Distinct().ToList();
            foreach (int island in others)
            {
                var pairs = new List<(Vector2 From, Vector2 To)>();
                foreach (var list in shared.Values)
                {
                    var from = list.Where(c => map.Island[c / 3] == island).ToList();
                    var to = list.Where(c => map.Island[c / 3] == anchor).ToList();
                    if (from.Count > 0 && to.Count > 0) pairs.Add((uv[from[0]], uv[to[0]]));
                }
                if (pairs.Count == 0) continue;
                var fit = Rigid(pairs);
                Transform(Corners(map.FacesOfIsland(island)), uv, fit);
            }
        }
        int joined = 0;
        foreach (var list in shared.Values)
        {
            if (list.Select(c => map.Island[c / 3]).Distinct().Count() < 2 && list.Select(c => map.UvVertex[c]).Distinct().Count() < 2) continue;
            Weld(list, uv); joined++;
        }
        return joined;
    }

    // The rotation and translation that bring points onto others best (least squares).
    public static Matrix3x2 Rigid(IReadOnlyList<(Vector2 From, Vector2 To)> pairs)
    {
        var a = pairs.Aggregate(Vector2.Zero, (s, p) => s + p.From) / pairs.Count;
        var b = pairs.Aggregate(Vector2.Zero, (s, p) => s + p.To) / pairs.Count;
        double sxx = 0, sxy = 0;
        foreach (var (from, to) in pairs)
        {
            var p = from - a; var q = to - b;
            sxx += p.X * q.X + p.Y * q.Y; sxy += p.X * q.Y - p.Y * q.X;
        }
        float angle = pairs.Count > 1 && (Math.Abs(sxx) + Math.Abs(sxy)) > 1e-12 ? (float)Math.Atan2(sxy, sxx) : 0;
        return Matrix3x2.CreateTranslation(-a) * Matrix3x2.CreateRotation(angle) * Matrix3x2.CreateTranslation(b);
    }

    // Minimize stretch: the UV vertices of the corners moved, a few steps at a time, so that each
    // UV edge has the length of its edge in 3D at the island's density; pinned ones stay.
    public static void Relax(UvMap map, IReadOnlyCollection<int> corners, Vector2[] uv, int iterations = 30)
    {
        var moving = map.Sticky(corners);
        var faces = UvMap.FacesOfCorners(moving).ToList();
        if (faces.Count == 0) return;
        var density = new Dictionary<int, float>();
        foreach (var island in faces.GroupBy(f => map.Island[f])) density[island.Key] = map.Density(island, uv);
        // The UV vertices: one point each, written back to every corner.
        var point = new Dictionary<int, Vector2>();
        foreach (int c in Corners(faces)) point[map.UvVertex[c]] = uv[c];
        var fixedPoints = new HashSet<int>();
        foreach (int c in Corners(faces)) if (!moving.Contains(c) || map.IsPinned(c)) fixedPoints.Add(map.UvVertex[c]);
        var edges = new List<(int A, int B, float Length)>();
        var seen = new HashSet<(int, int)>();
        foreach (int f in faces)
            for (int k = 0; k < 3; k++)
            {
                int c0 = f * 3 + k, c1 = f * 3 + (k + 1) % 3;
                var key = UvMap.EdgeKey(map.UvVertex[c0], map.UvVertex[c1]);
                if (key.Item1 == key.Item2 || !seen.Add(key)) continue;
                edges.Add((map.UvVertex[c0], map.UvVertex[c1], Vector3.Distance(map.Position[c0], map.Position[c1]) * density[map.Island[f]]));
            }
        for (int it = 0; it < Math.Clamp(iterations, 1, 500); it++)
        {
            var push = new Dictionary<int, (Vector2 Sum, int Count)>();
            foreach (var (a, b, length) in edges)
            {
                var d = point[b] - point[a]; float l = d.Length();
                if (l < 1e-12f) continue;
                var correction = d * ((l - length) / l * .5f);
                Add(a, correction); Add(b, -correction);
            }
            foreach (var (v, (sum, count)) in push) if (!fixedPoints.Contains(v)) point[v] += sum / count * .5f;
            void Add(int v, Vector2 value) { push.TryGetValue(v, out var x); push[v] = (x.Sum + value, x.Count + 1); }
        }
        foreach (int c in Corners(faces)) if (moving.Contains(c)) uv[c] = point[map.UvVertex[c]];
    }

    public static void Mirror(IEnumerable<int> corners, Vector2[] uv, bool u, Vector2 pivot)
    {
        foreach (int c in corners) uv[c] = u ? new(2 * pivot.X - uv[c].X, uv[c].Y) : new(uv[c].X, 2 * pivot.Y - uv[c].Y);
    }

    public static void Rotate(IEnumerable<int> corners, Vector2[] uv, float degrees, Vector2 pivot) => Transform(corners, uv, Matrix3x2.CreateRotation(degrees * MathF.PI / 180, pivot));

    // Snap to pixels: each corner to the nearest pixel corner of a texture of `size` pixels.
    public static void SnapToPixels(IEnumerable<int> corners, Vector2[] uv, int size, bool centers = false)
    {
        if (size <= 0) return;
        float s = size, half = centers ? .5f : 0;
        foreach (int c in corners) uv[c] = new((MathF.Round(uv[c].X * s - half) + half) / s, (MathF.Round(uv[c].Y * s - half) + half) / s);
    }

    // --- Selections -------------------------------------------------------------------------------------------

    // Faces whose UVs run against the mesh's orientation (the texture shows mirrored on them).
    public static List<int> Flipped(UvMap map, Vector2[]? uv = null)
    {
        var list = new List<int>();
        for (int f = 0; f < map.FaceCount; f++) if (map.AreaUv(f, uv) * map.FaceWinding[f] * map.Orientation < 0) list.Add(f);
        return list;
    }

    // Faces whose UV triangles overlap another's (sharing more than an edge or a corner).
    // A grid sized to the faces (about two per cell on average), each pair tested once: in the cell
    // holding the lower corner of where their boxes meet. A face found overlapping is not tested again
    // against faces also found (tiled meshes stack thousands of faces on one spot).
    public static List<int> Overlapping(UvMap map, Vector2[]? uv = null)
    {
        uv ??= map.Uv;
        int faces = map.FaceCount;
        if (faces < 2) return [];
        var b = UvMap.Bounds(uv);
        var size = Vector2.Max(b.Max - b.Min, new Vector2(1e-6f));
        int grid = Math.Clamp((int)MathF.Sqrt(faces / 2f), 8, 1024);
        var min = new Vector2[faces]; var max = new Vector2[faces];
        int Cell(float value, float origin, float extent) => Math.Clamp((int)((value - origin) / extent * grid), 0, grid - 1);
        var start = new int[grid * grid + 1];
        for (int f = 0; f < faces; f++)
        {
            min[f] = Vector2.Min(uv[f * 3], Vector2.Min(uv[f * 3 + 1], uv[f * 3 + 2]));
            max[f] = Vector2.Max(uv[f * 3], Vector2.Max(uv[f * 3 + 1], uv[f * 3 + 2]));
            for (int y = Cell(min[f].Y, b.Min.Y, size.Y); y <= Cell(max[f].Y, b.Min.Y, size.Y); y++)
                for (int x = Cell(min[f].X, b.Min.X, size.X); x <= Cell(max[f].X, b.Min.X, size.X); x++) start[y * grid + x + 1]++;
        }
        for (int i = 0; i < grid * grid; i++) start[i + 1] += start[i];
        var list = new int[start[grid * grid]];
        var at = (int[])start.Clone();
        for (int f = 0; f < faces; f++)
            for (int y = Cell(min[f].Y, b.Min.Y, size.Y); y <= Cell(max[f].Y, b.Min.Y, size.Y); y++)
                for (int x = Cell(min[f].X, b.Min.X, size.X); x <= Cell(max[f].X, b.Min.X, size.X); x++) list[at[y * grid + x]++] = f;
        var found = new bool[faces];
        for (int cell = 0; cell < grid * grid; cell++)
        {
            int cx = cell % grid, cy = cell / grid;
            for (int i = start[cell]; i < start[cell + 1]; i++)
                for (int j = i + 1; j < start[cell + 1]; j++)
                {
                    int f = list[i], g = list[j];
                    if (found[f] && found[g]) continue;
                    // The boxes must meet, and this pair belongs to the cell of their meeting's lower corner.
                    var lo = Vector2.Max(min[f], min[g]); var hi = Vector2.Min(max[f], max[g]);
                    if (lo.X > hi.X || lo.Y > hi.Y) continue;
                    if (Cell(lo.X, b.Min.X, size.X) != cx || Cell(lo.Y, b.Min.Y, size.Y) != cy) continue;
                    if (Overlap(uv, f, g)) { found[f] = true; found[g] = true; }
                }
        }
        var result = new List<int>();
        for (int f = 0; f < faces; f++) if (found[f]) result.Add(f);
        return result;
    }

    // Two UV triangles overlap with some area (a shared edge or corner does not count).
    private static bool Overlap(Vector2[] uv, int f, int g)
    {
        // Read in place (no arrays: tiled meshes test hundreds of thousands of pairs).
        ReadOnlySpan<Vector2> a = uv.AsSpan(f * 3, 3), b = uv.AsSpan(g * 3, 3);
        float ea = Math.Abs(Cross(a[1] - a[0], a[2] - a[0])), eb = Math.Abs(Cross(b[1] - b[0], b[2] - b[0]));
        if (ea < 1e-12f || eb < 1e-12f) return false;
        float eps = 1e-5f * MathF.Sqrt(MathF.Min(ea, eb));
        // Separating axis test on the six edge normals, shrunk by eps.
        for (int side = 0; side < 2; side++)
        {
            var tri = side == 0 ? a : b;
            for (int k = 0; k < 3; k++)
            {
                var e = tri[(k + 1) % 3] - tri[k]; var n = new Vector2(-e.Y, e.X);
                float a0 = float.PositiveInfinity, a1 = float.NegativeInfinity, b0 = float.PositiveInfinity, b1 = float.NegativeInfinity;
                foreach (var p in a) { float d = Vector2.Dot(p, n); a0 = MathF.Min(a0, d); a1 = MathF.Max(a1, d); }
                foreach (var p in b) { float d = Vector2.Dot(p, n); b0 = MathF.Min(b0, d); b1 = MathF.Max(b1, d); }
                if (a1 <= b0 + eps * n.Length() || b1 <= a0 + eps * n.Length()) return false;
            }
        }
        return true;
    }

    private static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;

    // --- Seams ------------------------------------------------------------------------------------------------

    // The islands' borders, as seams (Seams from islands). A border of UV space that is not one of
    // the surface (an open edge of the mesh) needs no seam.
    public static List<UvSeam> SeamsFromIslands(UvMap map)
    {
        var faces3d = new Dictionary<(int, int), int>();
        for (int f = 0; f < map.FaceCount; f++)
            for (int k = 0; k < 3; k++)
            {
                var key = UvMap.EdgeKey(map.PositionVertex[f * 3 + k], map.PositionVertex[f * 3 + (k + 1) % 3]);
                faces3d[key] = faces3d.GetValueOrDefault(key) + 1;
            }
        var seams = new List<UvSeam>(); var seen = new HashSet<((long, long, long), (long, long, long))>();
        foreach (var (_, faces) in map.Edges())
        {
            if (faces.Count != 1) continue;
            var (f, k) = faces[0];
            if (faces3d[UvMap.EdgeKey(map.PositionVertex[f * 3 + k], map.PositionVertex[f * 3 + (k + 1) % 3])] < 2) continue;
            var a = map.Position[f * 3 + k]; var b = map.Position[f * 3 + (k + 1) % 3];
            if (seen.Add(MeshEditor.SeamKey(a, b))) seams.Add(new(a, b));
        }
        return seams;
    }

    // The edges between corners of the same face that are both selected.
    public static List<UvSeam> SelectedEdges(UvMap map, IReadOnlySet<int> corners)
    {
        var edges = new List<UvSeam>(); var seen = new HashSet<((long, long, long), (long, long, long))>();
        for (int f = 0; f < map.FaceCount; f++)
            for (int k = 0; k < 3; k++)
            {
                int a = f * 3 + k, b = f * 3 + (k + 1) % 3;
                if (!corners.Contains(a) || !corners.Contains(b)) continue;
                if (seen.Add(MeshEditor.SeamKey(map.Position[a], map.Position[b]))) edges.Add(new(map.Position[a], map.Position[b]));
            }
        return edges;
    }
}
