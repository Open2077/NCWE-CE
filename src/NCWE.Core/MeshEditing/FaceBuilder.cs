// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using System.Numerics;

namespace NCWE.Core.MeshEditing;

// Selections have no click order. Project onto their plane and triangulate the boundary;
// storing triangles makes preview, saved projects and export use the same geometry.
public static class FaceBuilder
{
    public static AddTrianglesOp FromSelection(EditableMesh mesh, ImmutableArray<PartIndices> selected, int targetPart = -1)
    {
        var vertices = MeshSelection.Flatten(selected).Where(v => v.Part >= 0 && v.Part < mesh.Parts.Count
            && v.Index >= 0 && v.Index < mesh.Parts[v.Part].VertexCount).ToArray();
        var points = vertices.Select(v => mesh.Parts[v.Part].Positions[v.Index]).DistinctBy(p =>
            ((long)MathF.Round(p.X * 100000), (long)MathF.Round(p.Y * 100000), (long)MathF.Round(p.Z * 100000))).ToArray();
        if (points.Length is < 3 or > 256) throw new InvalidOperationException("Select 3 to 256 distinct vertices to create a face.");
        if (targetPart < 0) targetPart = vertices[0].Part;
        if (targetPart >= mesh.Parts.Count) throw new InvalidOperationException("Choose a material part for the new face.");
        Vector3 centre = points.Aggregate(Vector3.Zero, (a, b) => a + b) / points.Length, normal = Vector3.Zero;
        for (int i = 1; i < points.Length - 1; i++)
            for (int j = i + 1; j < points.Length; j++)
            {
                var cross = Vector3.Cross(points[i] - points[0], points[j] - points[0]);
                if (cross.LengthSquared() > normal.LengthSquared()) normal = cross;
            }
        if (normal.LengthSquared() < 1e-12f) throw new InvalidOperationException("The selected vertices form a line, not a face.");
        normal = Vector3.Normalize(normal);
        var facing = vertices.Aggregate(Vector3.Zero, (n, v) => n + mesh.Parts[v.Part].Normals[v.Index]);
        if (Vector3.Dot(normal, facing) < 0) normal = -normal;
        float radius = points.Max(p => Vector3.Distance(p, centre));
        if (points.Any(p => MathF.Abs(Vector3.Dot(p - centre, normal)) > MathF.Max(.001f, radius * .001f)))
            throw new InvalidOperationException("The selected vertices are not on one plane. Create smaller faces.");
        var u = Vector3.Normalize(points.OrderByDescending(p => Vector3.DistanceSquared(p, centre)).First() - centre);
        var vAxis = Vector3.Normalize(Vector3.Cross(normal, u));
        var projected = points.Select(p => new Vector2(Vector3.Dot(p - centre, u), Vector3.Dot(p - centre, vAxis))).ToArray();
        var order = Enumerable.Range(0, points.Length).OrderBy(i => MathF.Atan2(projected[i].Y, projected[i].X)).ThenBy(i => projected[i].LengthSquared()).ToList();
        float epsilon = MathF.Max(1e-10f, radius * radius * 1e-7f);
        static float Cross(Vector2 a, Vector2 b, Vector2 c) => (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
        var triangles = ImmutableArray.CreateBuilder<Vector3>();
        while (order.Count > 3)
        {
            bool cut = false;
            for (int k = 0; k < order.Count; k++)
            {
                int a = order[(k + order.Count - 1) % order.Count], b = order[k], c = order[(k + 1) % order.Count];
                if (Cross(projected[a], projected[b], projected[c]) <= epsilon) continue;
                if (order.Any(i => i != a && i != b && i != c && Cross(projected[a], projected[b], projected[i]) >= -epsilon
                    && Cross(projected[b], projected[c], projected[i]) >= -epsilon && Cross(projected[c], projected[a], projected[i]) >= -epsilon)) continue;
                triangles.Add(points[a]); triangles.Add(points[b]); triangles.Add(points[c]); order.RemoveAt(k); cut = true; break;
            }
            if (!cut) throw new InvalidOperationException("These vertices do not form a simple face. Select its boundary vertices.");
        }
        if (Cross(projected[order[0]], projected[order[1]], projected[order[2]]) <= epsilon)
            throw new InvalidOperationException("These vertices do not form a face with an area.");
        triangles.AddRange(order.Select(i => points[i]));
        return new(targetPart, triangles.ToImmutable(), normal);
    }
}
