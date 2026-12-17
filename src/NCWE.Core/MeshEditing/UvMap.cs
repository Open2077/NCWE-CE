// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using System.Numerics;

namespace NCWE.Core.MeshEditing;

// Some faces of an edited mesh as the UV editor sees them: each face's three corners with their
// UV and position (mesh space), the UV vertices (corners at the same position with the same UV, in
// any part: they move together, as Blender's sticky selection), the position vertices (corners at
// the same welded position, whatever their UVs), the UV edges and the islands (faces joined by
// edges whose two ends are shared UV vertices). Built once per change of the mesh or the faces.
public sealed class UvMap
{
    public readonly record struct FaceRef(int Part, int Face);

    public FaceRef[] Faces { get; }
    // Per corner (face index * 3 + k).
    public Vector2[] Uv { get; }
    public Vector3[] Position { get; }
    public int[] UvVertex { get; }
    public int[] PositionVertex { get; }
    public int UvVertexCount { get; }
    public int PositionVertexCount { get; }
    // Per face.
    public int[] Island { get; }
    public int IslandCount { get; }
    public int Channel { get; }
    // Per face: the winding sign of its part (EditablePart.WindingSign). Orientation: the sign the
    // mesh's own UVs take against it (+1 or -1): a face's UV area times its winding has this sign
    // when the texture is not mirrored on it.
    public int[] FaceWinding { get; }
    public int Orientation { get; }
    // When the faces' UVs say nothing (all flat): what the game's meshes use (44 of 50 environment
    // meshes read on 2.31, probe --uv-survey; 5 mixed, 1 the other way).
    public const int DefaultOrientation = -1;
    // Corners of each UV vertex.
    public int[][] CornersOf { get; }
    // Seams and pins of the mesh (EditableMesh.Seams / Pins).
    public HashSet<((long, long, long), (long, long, long))> Seams { get; }
    public HashSet<(long, long, long)> Pins { get; }

    public int FaceCount => Faces.Length;
    public int CornerCount => Faces.Length * 3;

    public UvMap(EditableMesh mesh, IEnumerable<(int Part, int Face)>? faces = null, int channel = 0)
    {
        Channel = channel is 1 ? 1 : 0;
        Seams = mesh.Seams; Pins = mesh.Pins;
        var list = new List<FaceRef>();
        foreach (var (p, f) in faces ?? MeshSelection.AllFaces(mesh))
            if (p >= 0 && p < mesh.Parts.Count && f >= 0 && f < mesh.Parts[p].TriangleCount) list.Add(new(p, f));
        Faces = [.. list.Distinct()];
        int n = Faces.Length * 3;
        Uv = new Vector2[n]; Position = new Vector3[n]; UvVertex = new int[n]; PositionVertex = new int[n];
        var byUv = new Dictionary<((long, long, long), long, long), int>();
        var byPosition = new Dictionary<(long, long, long), int>();
        // A mesh vertex is the corner of several faces: its two numbers are looked up once.
        var known = new (int Position, int Uv)[mesh.Parts.Count][];
        for (int i = 0; i < Faces.Length; i++)
        {
            var part = mesh.Parts[Faces[i].Part];
            var uvs = Channel == 1 && part.Uv1 is { } uv1 ? uv1 : part.Uv0;
            var seen = known[Faces[i].Part] ??= NewKnown(part.VertexCount);
            for (int k = 0; k < 3; k++)
            {
                int c = i * 3 + k, v = part.Indices[Faces[i].Face * 3 + k];
                Uv[c] = uvs[v]; Position[c] = part.Positions[v];
                if (seen[v].Uv >= 0) { PositionVertex[c] = seen[v].Position; UvVertex[c] = seen[v].Uv; continue; }
                var weld = MeshEditor.Weld(Position[c]);
                if (!byPosition.TryGetValue(weld, out int pv)) byPosition[weld] = pv = byPosition.Count;
                PositionVertex[c] = pv;
                var key = (weld, (long)MathF.Round(Uv[c].X * 1e5f), (long)MathF.Round(Uv[c].Y * 1e5f));
                if (!byUv.TryGetValue(key, out int uvv)) byUv[key] = uvv = byUv.Count;
                UvVertex[c] = uvv;
                seen[v] = (pv, uvv);
            }
        }
        static (int, int)[] NewKnown(int count) { var a = new (int, int)[count]; Array.Fill(a, (-1, -1)); return a; }
        UvVertexCount = byUv.Count; PositionVertexCount = byPosition.Count;
        var winding = new Dictionary<int, int>();
        FaceWinding = new int[Faces.Length];
        double oriented = 0;
        for (int i = 0; i < Faces.Length; i++)
        {
            if (!winding.TryGetValue(Faces[i].Part, out int w)) winding[Faces[i].Part] = w = mesh.Parts[Faces[i].Part].WindingSign();
            FaceWinding[i] = w;
            oriented += AreaUv(i) * w;
        }
        Orientation = oriented > 1e-12 ? 1 : oriented < -1e-12 ? -1 : DefaultOrientation;
        var counts = new int[UvVertexCount];
        for (int c = 0; c < n; c++) counts[UvVertex[c]]++;
        CornersOf = new int[UvVertexCount][];
        for (int u = 0; u < UvVertexCount; u++) CornersOf[u] = new int[counts[u]];
        Array.Clear(counts);
        for (int c = 0; c < n; c++) { int u = UvVertex[c]; CornersOf[u][counts[u]++] = c; }
        // Islands: faces sharing a UV edge (both ends the same UV vertices).
        var parent = Enumerable.Range(0, Faces.Length).ToArray();
        int Find(int x) { while (parent[x] != x) x = parent[x] = parent[parent[x]]; return x; }
        var byEdge = new Dictionary<long, int>(n, MixedKeys.Instance);
        for (int i = 0; i < Faces.Length; i++)
            for (int k = 0; k < 3; k++)
            {
                var (lowest, highest) = EdgeKey(UvVertex[i * 3 + k], UvVertex[i * 3 + (k + 1) % 3]);
                if (lowest == highest) continue;
                long key = ((long)lowest << 32) | (uint)highest;
                if (byEdge.TryGetValue(key, out int other)) { int a = Find(i), b = Find(other); if (a != b) parent[a] = b; }
                else byEdge[key] = i;
            }
        Island = new int[Faces.Length];
        var ids = new Dictionary<int, int>();
        for (int i = 0; i < Faces.Length; i++) { int r = Find(i); if (!ids.TryGetValue(r, out int id)) ids[r] = id = ids.Count; Island[i] = id; }
        IslandCount = ids.Count;
    }

    public static (int, int) EdgeKey(int a, int b) => a < b ? (a, b) : (b, a);

    public bool IsSeam(int cornerA, int cornerB) => Seams.Count > 0 && Seams.Contains(MeshEditor.SeamKey(Position[cornerA], Position[cornerB]));
    public bool IsPinned(int corner) => Pins.Count > 0 && Pins.Contains(MeshEditor.Weld(Position[corner]));

    // Twice the area of a face in 3D, and in UV (signed: negative when the UVs are mirrored).
    public float Area3D(int face) => Vector3.Cross(Position[face * 3 + 1] - Position[face * 3], Position[face * 3 + 2] - Position[face * 3]).Length();
    public float AreaUv(int face, Vector2[]? uv = null)
    {
        uv ??= Uv;
        var a = uv[face * 3]; var e1 = uv[face * 3 + 1] - a; var e2 = uv[face * 3 + 2] - a;
        return e1.X * e2.Y - e1.Y * e2.X;
    }

    // The faces of the UV edges: each edge (a pair of UV vertices) with the faces that have it.
    // An edge with one face is an island's border.
    public Dictionary<(int, int), List<(int Face, int K)>> Edges()
    {
        var edges = new Dictionary<(int, int), List<(int, int)>>();
        for (int i = 0; i < Faces.Length; i++)
            for (int k = 0; k < 3; k++)
            {
                var key = EdgeKey(UvVertex[i * 3 + k], UvVertex[i * 3 + (k + 1) % 3]);
                if (!edges.TryGetValue(key, out var list)) edges[key] = list = [];
                list.Add((i, k));
            }
        return edges;
    }

    // UV per square metre over some faces (the ratio of their UV and 3D areas); 0 when flat.
    public float Density(IEnumerable<int> faces, Vector2[]? uv = null)
    {
        double area3 = 0, areaUv = 0;
        foreach (int f in faces) { area3 += Area3D(f); areaUv += MathF.Abs(AreaUv(f, uv)); }
        return area3 > 1e-12 ? (float)Math.Sqrt(areaUv / area3) : 0;
    }

    // How much a face is stretched: area (its UV area against the islands' average, as a ratio
    // folded around 1) and angle (the largest difference of its angles in UV and in 3D, radians).
    public (float Area, float Angle) Stretch(int face, float density, Vector2[]? uv = null)
    {
        uv ??= Uv;
        float a3 = Area3D(face), au = MathF.Abs(AreaUv(face, uv));
        float ratio = a3 > 1e-12f && density > 0 ? au / (a3 * density * density) : 1;
        float area = ratio > 0 ? MathF.Min(1, MathF.Abs(MathF.Log(ratio)) / MathF.Log(4)) : 1;
        float angle = 0;
        for (int k = 0; k < 3; k++)
        {
            int c = face * 3 + k, n = face * 3 + (k + 1) % 3, p = face * 3 + (k + 2) % 3;
            float a3d = Angle(Position[n] - Position[c], Position[p] - Position[c]);
            float auv = Angle2(uv[n] - uv[c], uv[p] - uv[c]);
            angle = MathF.Max(angle, MathF.Abs(a3d - auv));
        }
        return (area, MathF.Min(1, angle / (MathF.PI / 2)));
    }

    private static float Angle(Vector3 a, Vector3 b)
    {
        float la = a.Length(), lb = b.Length();
        return la < 1e-12f || lb < 1e-12f ? 0 : MathF.Acos(Math.Clamp(Vector3.Dot(a, b) / (la * lb), -1, 1));
    }

    private static float Angle2(Vector2 a, Vector2 b)
    {
        float la = a.Length(), lb = b.Length();
        return la < 1e-12f || lb < 1e-12f ? 0 : MathF.Acos(Math.Clamp(Vector2.Dot(a, b) / (la * lb), -1, 1));
    }

    // The operation that gives the faces these corner UVs (only the faces listed, or all of them;
    // faces whose UVs did not change are left out).
    public UvCornersOp? ToOp(Vector2[] uv, string label, IEnumerable<int>? faces = null)
    {
        var chosen = faces is null ? Enumerable.Range(0, Faces.Length) : faces.Distinct().Order();
        var byPart = new SortedDictionary<int, (List<int> Faces, List<Vector2> Uvs)>();
        foreach (int i in chosen)
        {
            if (uv[i * 3] == Uv[i * 3] && uv[i * 3 + 1] == Uv[i * 3 + 1] && uv[i * 3 + 2] == Uv[i * 3 + 2]) continue;
            if (!byPart.TryGetValue(Faces[i].Part, out var entry)) byPart[Faces[i].Part] = entry = ([], []);
            entry.Faces.Add(Faces[i].Face); entry.Uvs.Add(uv[i * 3]); entry.Uvs.Add(uv[i * 3 + 1]); entry.Uvs.Add(uv[i * 3 + 2]);
        }
        if (byPart.Count == 0) return null;
        return new UvCornersOp([.. byPart.Select(e => new UvFaceCorners(e.Key, [.. e.Value.Faces], [.. e.Value.Uvs]))], Channel, label);
    }

    // The faces of the corners, distinct.
    public static IEnumerable<int> FacesOfCorners(IEnumerable<int> corners) => corners.Select(c => c / 3).Distinct();

    // Every corner of the UV vertices of some corners (what moves together with them).
    public HashSet<int> Sticky(IEnumerable<int> corners)
    {
        var all = new HashSet<int>();
        foreach (int c in corners) foreach (int s in CornersOf[UvVertex[c]]) all.Add(s);
        return all;
    }

    // The faces of the islands of some faces.
    public HashSet<int> IslandFaces(IEnumerable<int> faces)
    {
        var islands = faces.Select(f => Island[f]).ToHashSet();
        var all = new HashSet<int>();
        for (int f = 0; f < Faces.Length; f++) if (islands.Contains(Island[f])) all.Add(f);
        return all;
    }

    public IEnumerable<int> FacesOfIsland(int island) { for (int f = 0; f < Faces.Length; f++) if (Island[f] == island) yield return f; }

    public static (Vector2 Min, Vector2 Max) Bounds(IEnumerable<Vector2> points)
    {
        Vector2 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
        foreach (var p in points) { min = Vector2.Min(min, p); max = Vector2.Max(max, p); }
        return float.IsFinite(min.X) ? (min, max) : (Vector2.Zero, Vector2.Zero);
    }

    // Selections of the UV editor kept as corners, written back as faces of the mesh.
    public ImmutableArray<PartIndices> MeshFaces(IEnumerable<int> faces) => MeshSelection.Group(faces.Select(f => (Faces[f].Part, Faces[f].Face)));
}
