// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;

namespace NCWE.Core.MeshEditing;

public sealed record UnwrapOptions
{
    // The current UV islands' borders cut the surface too (a game mesh has no seams marked: its
    // islands are where its artists cut it).
    public bool CutAtIslands { get; init; } = true;
    // The islands packed into the texture square afterwards (else they keep the faces' texel density).
    public bool Pack { get; init; } = true;
    public float Margin { get; init; } = .005f;
    public bool Rotate { get; init; } = true;
}

// Unwrap, as Blender's (Conformal method): the faces are cut into charts at the seams (and, by
// default, at the current islands' borders), each chart is flattened by least squares conformal
// maps (Lévy et al. 2002): the angles of its triangles kept as well as can be, two of its vertices
// fixed: two pinned ones if it has them (it then stays where they are), else the two farthest
// apart. The charts are then turned the way the faces' UVs were (a texture never shows mirrored),
// sized to the faces' texel density, and packed.
public static class UvUnwrap
{
    // The charts of the map's faces: each a list of faces.
    public static List<List<int>> Charts(UvMap map, bool cutAtIslands)
    {
        var parent = Enumerable.Range(0, map.FaceCount).ToArray();
        int Find(int x) { while (parent[x] != x) x = parent[x] = parent[parent[x]]; return x; }
        foreach (var (a, b) in JoinedEdges(map, cutAtIslands))
        {
            int x = Find(a.Face), y = Find(b.Face);
            if (x != y) parent[x] = y;
        }
        var charts = new Dictionary<int, List<int>>();
        for (int f = 0; f < map.FaceCount; f++)
        {
            int r = Find(f);
            if (!charts.TryGetValue(r, out var list)) charts[r] = list = [];
            list.Add(f);
        }
        return [.. charts.Values];
    }

    // The pairs of face edges that join (the same welded edge, no seam, and with CutAtIslands the
    // same UV edge): each side as (face, k), the edge running from corner k to k + 1.
    private static IEnumerable<((int Face, int K) A, (int Face, int K) B)> JoinedEdges(UvMap map, bool cutAtIslands)
    {
        var byEdge = new Dictionary<(int, int), List<(int, int)>>();
        for (int f = 0; f < map.FaceCount; f++)
            for (int k = 0; k < 3; k++)
            {
                int c0 = f * 3 + k, c1 = f * 3 + (k + 1) % 3;
                var key = UvMap.EdgeKey(map.PositionVertex[c0], map.PositionVertex[c1]);
                if (key.Item1 == key.Item2 || map.IsSeam(c0, c1)) continue;
                if (!byEdge.TryGetValue(key, out var list)) byEdge[key] = list = [];
                list.Add((f, k));
            }
        foreach (var list in byEdge.Values)
            for (int i = 1; i < list.Count; i++)
            {
                var a = list[0]; var b = list[i];
                if (cutAtIslands)
                {
                    var ua = UvMap.EdgeKey(map.UvVertex[a.Item1 * 3 + a.Item2], map.UvVertex[a.Item1 * 3 + (a.Item2 + 1) % 3]);
                    var ub = UvMap.EdgeKey(map.UvVertex[b.Item1 * 3 + b.Item2], map.UvVertex[b.Item1 * 3 + (b.Item2 + 1) % 3]);
                    if (ua != ub) continue;
                }
                yield return (a, b);
            }
    }

    // New UVs for the map's faces (corner array), with the options.
    public static Vector2[] Unwrap(UvMap map, UnwrapOptions? options = null)
    {
        options ??= new UnwrapOptions();
        var uv = (Vector2[])map.Uv.Clone();
        // Chart vertices: corners joined across the edges that join their faces.
        var parent = Enumerable.Range(0, map.CornerCount).ToArray();
        int Find(int x) { while (parent[x] != x) x = parent[x] = parent[parent[x]]; return x; }
        void Union(int a, int b) { a = Find(a); b = Find(b); if (a != b) parent[a] = b; }
        foreach (var (a, b) in JoinedEdges(map, options.CutAtIslands))
        {
            int a0 = a.Face * 3 + a.K, a1 = a.Face * 3 + (a.K + 1) % 3;
            int b0 = b.Face * 3 + b.K, b1 = b.Face * 3 + (b.K + 1) % 3;
            if (map.PositionVertex[a0] == map.PositionVertex[b0]) { Union(a0, b0); Union(a1, b1); }
            else { Union(a0, b1); Union(a1, b0); }
        }
        var free = new List<List<int>>();
        foreach (var chart in Charts(map, options.CutAtIslands))
        {
            bool pinned = Flatten(map, chart, Find, uv);
            if (!pinned) free.Add(chart);
        }
        foreach (var chart in free)
        {
            UvTools.FixOrientation(map, chart, uv);
            // Sized to the faces' texel density as it was (one UV a metre where they had none).
            float before = map.Density(chart);
            UvTools.ScaleToDensity(map, chart, uv, before > 1e-6f ? before : 1);
        }
        if (options.Pack && free.Count > 0) UvPack.Pack(map, free, uv, options.Margin, options.Rotate);
        else foreach (var chart in free) UvTools.MoveTo(map, chart, uv, UvMap.Bounds(chart.SelectMany(f => new[] { map.Uv[f * 3], map.Uv[f * 3 + 1], map.Uv[f * 3 + 2] })).Min);
        return uv;
    }

    // Flattens one chart into uv; true when it held two pins (it then stays where they are).
    private static bool Flatten(UvMap map, List<int> chart, Func<int, int> find, Vector2[] uv)
    {
        // The chart's vertices.
        var index = new Dictionary<int, int>();
        var cornerVertex = new Dictionary<int, int>();
        var firstCorner = new List<int>();
        foreach (int f in chart)
            for (int k = 0; k < 3; k++)
            {
                int c = f * 3 + k, root = find(c);
                if (!index.TryGetValue(root, out int v)) { index[root] = v = index.Count; firstCorner.Add(c); }
                cornerVertex[c] = v;
            }
        int n = index.Count;
        var solved = new double[n * 2];
        var fixedAt = new Dictionary<int, Vector2>();
        // Pins: a chart vertex whose corner sits on a pinned position keeps its UV.
        for (int v = 0; v < n; v++) if (map.IsPinned(firstCorner[v])) fixedAt[v] = map.Uv[firstCorner[v]];
        bool pinned = fixedAt.Count >= 2;
        if (!pinned)
        {
            fixedAt.Clear();
            // The two vertices farthest apart along the chart's longest extent.
            Vector3 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
            for (int v = 0; v < n; v++) { min = Vector3.Min(min, map.Position[firstCorner[v]]); max = Vector3.Max(max, map.Position[firstCorner[v]]); }
            var extent = max - min;
            int axis = extent.X >= extent.Y && extent.X >= extent.Z ? 0 : extent.Y >= extent.Z ? 1 : 2;
            int lo = 0, hi = 0;
            for (int v = 1; v < n; v++)
            {
                float p = Axis(map.Position[firstCorner[v]], axis);
                if (p < Axis(map.Position[firstCorner[lo]], axis)) lo = v;
                if (p > Axis(map.Position[firstCorner[hi]], axis)) hi = v;
            }
            if (lo == hi) { hi = (lo + 1) % Math.Max(1, n); }
            float d = Vector3.Distance(map.Position[firstCorner[lo]], map.Position[firstCorner[hi]]);
            fixedAt[lo] = Vector2.Zero; fixedAt[hi] = new(d > 1e-6f ? d : 1, 0);
        }
        if (n >= 3 && fixedAt.Count >= 2 && chart.Count > 0) Lscm(map, chart, cornerVertex, n, fixedAt, solved);
        else for (int v = 0; v < n; v++) { solved[v * 2] = map.Uv[firstCorner[v]].X; solved[v * 2 + 1] = map.Uv[firstCorner[v]].Y; }
        foreach (var (c, v) in cornerVertex)
        {
            var value = new Vector2((float)solved[v * 2], (float)solved[v * 2 + 1]);
            uv[c] = float.IsFinite(value.X) && float.IsFinite(value.Y) ? value : map.Uv[c];
        }
        return pinned;
    }

    private static float Axis(Vector3 p, int axis) => axis == 0 ? p.X : axis == 1 ? p.Y : p.Z;

    // Least squares conformal maps: per triangle two equations (the real and imaginary parts of
    // sum_j W_j (u_j + i v_j) = 0, W_j from its shape in its own plane, over sqrt of its area),
    // fixed vertices moved to the right-hand side, solved by conjugate gradients on the normal
    // equations (CGLS), the columns scaled to their norm.
    private static void Lscm(UvMap map, List<int> chart, Dictionary<int, int> cornerVertex, int n, Dictionary<int, Vector2> fixedAt, double[] solved)
    {
        // Unknown columns: two per free vertex.
        var column = new int[n];
        int unknowns = 0;
        for (int v = 0; v < n; v++) column[v] = fixedAt.ContainsKey(v) ? -1 : unknowns++;
        var rows = new List<(int[] Cols, double[] Values, double Rhs)>(chart.Count * 2);
        foreach (int f in chart)
        {
            var p0 = map.Position[f * 3]; var p1 = map.Position[f * 3 + 1]; var p2 = map.Position[f * 3 + 2];
            var e1 = p1 - p0; var e2 = p2 - p0;
            double l1 = e1.Length();
            var cross = Vector3.Cross(e1, e2);
            double area2 = cross.Length();
            if (l1 < 1e-9 || area2 < 1e-12) continue;
            var x1 = Vector3.Normalize(e1);
            // The triangle in its own plane: z0 = 0, z1 = (l1, 0), z2 = (e2·x1, |e1×e2| / l1).
            double ax = 0, ay = 0, bx = l1, by = 0, cx = Vector3.Dot(e2, x1), cy = area2 / l1;
            double s = 1 / Math.Sqrt(area2);
            // W_0 = z2 - z1, W_1 = z0 - z2, W_2 = z1 - z0.
            var w = new (double Re, double Im)[] { ((cx - bx) * s, (cy - by) * s), ((ax - cx) * s, (ay - cy) * s), ((bx - ax) * s, (by - ay) * s) };
            int[] v = [cornerVertex[f * 3], cornerVertex[f * 3 + 1], cornerVertex[f * 3 + 2]];
            // Real: sum (Re u - Im v); imaginary: sum (Im u + Re v).
            for (int part = 0; part < 2; part++)
            {
                var cols = new List<int>(6); var values = new List<double>(6); double rhs = 0;
                for (int j = 0; j < 3; j++)
                {
                    double cu = part == 0 ? w[j].Re : w[j].Im, cv = part == 0 ? -w[j].Im : w[j].Re;
                    if (column[v[j]] < 0)
                    {
                        var at = fixedAt[v[j]];
                        rhs -= cu * at.X + cv * at.Y;
                    }
                    else { cols.Add(column[v[j]] * 2); values.Add(cu); cols.Add(column[v[j]] * 2 + 1); values.Add(cv); }
                }
                if (cols.Count > 0) rows.Add((cols.ToArray(), values.ToArray(), rhs));
            }
        }
        int m = unknowns * 2;
        var x = new double[m];
        if (m > 0 && rows.Count > 0)
        {
            // Column norms (Jacobi scaling of the normal equations).
            var norm = new double[m];
            foreach (var row in rows) for (int i = 0; i < row.Cols.Length; i++) norm[row.Cols[i]] += row.Values[i] * row.Values[i];
            var scale = new double[m];
            for (int i = 0; i < m; i++) scale[i] = norm[i] > 1e-30 ? 1 / Math.Sqrt(norm[i]) : 0;
            // CGLS on A·D, y = D⁻¹x.
            var y = new double[m];
            var r = new double[rows.Count];
            for (int i = 0; i < rows.Count; i++) r[i] = rows[i].Rhs;
            var sv = new double[m];
            void ATimes(double[] residual, double[] result)
            {
                Array.Clear(result);
                for (int i = 0; i < rows.Count; i++)
                {
                    var row = rows[i]; double value = residual[i];
                    for (int j = 0; j < row.Cols.Length; j++) result[row.Cols[j]] += row.Values[j] * value;
                }
                for (int j = 0; j < m; j++) result[j] *= scale[j];
            }
            ATimes(r, sv);
            var p = (double[])sv.Clone();
            var q = new double[rows.Count];
            double gamma = Dot(sv, sv), start = Math.Sqrt(gamma);
            int limit = Math.Max(200, Math.Min(20000, m * 2));
            for (int it = 0; it < limit && gamma > 1e-30; it++)
            {
                for (int i = 0; i < rows.Count; i++)
                {
                    var row = rows[i]; double value = 0;
                    for (int j = 0; j < row.Cols.Length; j++) value += row.Values[j] * scale[row.Cols[j]] * p[row.Cols[j]];
                    q[i] = value;
                }
                double qq = Dot(q, q);
                if (qq < 1e-300) break;
                double alpha = gamma / qq;
                for (int j = 0; j < m; j++) y[j] += alpha * p[j];
                for (int i = 0; i < rows.Count; i++) r[i] -= alpha * q[i];
                ATimes(r, sv);
                double next = Dot(sv, sv);
                if (Math.Sqrt(next) <= 1e-10 * Math.Max(1, start)) break;
                double beta = next / gamma;
                for (int j = 0; j < m; j++) p[j] = sv[j] + beta * p[j];
                gamma = next;
            }
            for (int j = 0; j < m; j++) x[j] = y[j] * scale[j];
        }
        for (int v = 0; v < n; v++)
        {
            if (column[v] < 0) { solved[v * 2] = fixedAt[v].X; solved[v * 2 + 1] = fixedAt[v].Y; }
            else { solved[v * 2] = x[column[v] * 2]; solved[v * 2 + 1] = x[column[v] * 2 + 1]; }
        }
    }

    private static double Dot(double[] a, double[] b) { double s = 0; for (int i = 0; i < a.Length; i++) s += a[i] * b[i]; return s; }
}
