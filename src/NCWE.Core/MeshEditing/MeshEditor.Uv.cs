// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;

namespace NCWE.Core.MeshEditing;

// The UV editor's operations replayed (UvOps.cs).
public static partial class MeshEditor
{
    internal static ((long, long, long), (long, long, long)) SeamKey(Vector3 a, Vector3 b)
    {
        var x = Weld(a); var y = Weld(b);
        return x.CompareTo(y) <= 0 ? (x, y) : (y, x);
    }

    private static void UvSeams(EditableMesh mesh, UvSeamsOp op)
    {
        foreach (var edge in op.Edges.IsDefault ? [] : op.Edges)
        {
            var key = SeamKey(edge.A, edge.B);
            if (key.Item1 == key.Item2) continue;
            if (op.Clear) mesh.Seams.Remove(key); else mesh.Seams.Add(key);
        }
    }

    private static void UvPins(EditableMesh mesh, UvPinsOp op)
    {
        foreach (var p in op.Positions.IsDefault ? [] : op.Positions)
        {
            if (op.Clear) mesh.Pins.Remove(Weld(p)); else mesh.Pins.Add(Weld(p));
        }
    }

    // Arrays throughout (a whole 80,000-face mesh is one operation: dictionaries, a sorted set and a
    // list per vertex took 180 ms). Vertices are visited in ascending order and their corners in
    // corner order, so the copies made keep the same numbers as before.
    private static void UvCorners(EditableMesh mesh, UvCornersOp op)
    {
        if (op.Parts.IsDefault) return;
        foreach (var group in op.Parts.GroupBy(g => g.Part).OrderBy(g => g.Key))
        {
            if (group.Key < 0 || group.Key >= mesh.Parts.Count) continue;
            var part = mesh.Parts[group.Key];
            var uvs = Channel(part, op.Channel)!;
            int faces = part.TriangleCount, cornerCount = part.Indices.Count, vertexCount = part.VertexCount;
            // The UV given to each corner (face * 3 + corner); later entries win.
            var given = new Vector2[cornerCount];
            var has = new bool[cornerCount];
            int givenCount = 0;
            foreach (var entry in group)
            {
                if (entry.Faces.IsDefault || entry.Uvs.IsDefault || entry.Uvs.Length < entry.Faces.Length * 3) continue;
                for (int i = 0; i < entry.Faces.Length; i++)
                {
                    int f = entry.Faces[i];
                    if (f < 0 || f >= faces) continue;
                    for (int k = 0; k < 3; k++)
                    {
                        if (!has[f * 3 + k]) { has[f * 3 + k] = true; givenCount++; }
                        given[f * 3 + k] = entry.Uvs[i * 3 + k];
                    }
                }
            }
            if (givenCount == 0) continue;
            // The vertices concerned and, per vertex, its corners in corner order (offsets into one list).
            var touched = new bool[vertexCount];
            for (int c = 0; c < cornerCount; c++) if (has[c]) touched[part.Indices[c]] = true;
            var start = new int[vertexCount + 1];
            for (int c = 0; c < cornerCount; c++) { int v = part.Indices[c]; if (touched[v]) start[v + 1]++; }
            for (int v = 0; v < vertexCount; v++) start[v + 1] += start[v];
            var list = new int[start[vertexCount]];
            var at = (int[])start.Clone();
            for (int c = 0; c < cornerCount; c++) { int v = part.Indices[c]; if (touched[v]) list[at[v]++] = c; }
            var groupUv = new List<Vector2>(); var groupOf = new List<int>();
            for (int v = 0; v < vertexCount; v++)
            {
                if (!touched[v]) continue;
                var old = uvs[v];
                int from = start[v], to = start[v + 1];
                // The usual case: every corner ends with one UV (an island moved whole).
                var first = has[list[from]] ? given[list[from]] : old;
                bool single = true;
                for (int j = from + 1; j < to && single; j++) single = (has[list[j]] ? given[list[j]] : old) == first;
                if (single) { uvs[v] = first; continue; }
                // The corners by the UV they end with, in the order they first appear; the group that
                // keeps the old UV (corners left out) keeps the vertex itself.
                groupUv.Clear(); groupOf.Clear();
                int keep = -1;
                for (int j = from; j < to; j++)
                {
                    int c = list[j];
                    var uv = has[c] ? given[c] : old;
                    int g = groupUv.IndexOf(uv);
                    if (g < 0) { g = groupUv.Count; groupUv.Add(uv); }
                    groupOf.Add(g);
                    if (keep < 0 && !has[c] && uv == old) keep = g;
                }
                if (keep < 0) keep = 0;
                uvs[v] = groupUv[keep];
                for (int g = 0; g < groupUv.Count; g++)
                {
                    if (g == keep) continue;
                    int copy = part.AddCopy(v);
                    // AddCopy grows every list; the channel written may be Uv1, made above.
                    Channel(part, op.Channel)![copy] = groupUv[g];
                    for (int j = from; j < to; j++) if (groupOf[j - from] == g) part.Indices[list[j]] = copy;
                }
            }
        }
    }
}
