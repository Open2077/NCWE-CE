// SPDX-License-Identifier: GPL-3.0-only
using System.Runtime.InteropServices;
using NCWE.Core;
using WolvenKit.RED4.Types;
using Vector3 = System.Numerics.Vector3;

namespace NCWE.Formats;

// Occluder-only meshes: the game's plane occluders (engine\meshes\editor\plane_occluder_*.mesh)
// and the occluders generated along roads (r_roadsplinenode_*_occN.mesh) have no render buffer.
// What they hide with is a visOccluderMeshResource among the mesh's parameters: positions and
// triangles in the game's axes. Read as a mesh they show in the Occlusion layer like the box
// occluders, which were the only ones drawn: a plane cutting a building could not be seen.
public sealed partial class GameArchiveIndex
{
    public sealed record OccluderGeometry(Vector3[] Positions, uint[] Indices, bool TwoSided, string DefaultType, int VertexBytes, int IndexBytes);

    // The occluder a mesh carries in its parameters (game axes), or null.
    internal static OccluderGeometry? ReadOccluderGeometry(CMesh mesh)
    {
        foreach (var handle in mesh.Parameters)
        {
            if (handle.Chunk is not { } parameter) continue;
            var type = parameter.GetType();
            // The parameter's class is read by its members (a handle named OccluderResource).
            if (type.GetProperty("OccluderResource")?.GetValue(parameter) is not { } resource
                || resource.GetType().GetProperty("Chunk")?.GetValue(resource) is not visOccluderMeshResource occluder) continue;
            byte[] vertexBytes = occluder.Vertices.Buffer.GetBytes(), indexBytes = occluder.Indices.Buffer.GetBytes();
            if (vertexBytes.Length < 36 || indexBytes.Length < 6) continue;
            var min = new Vector3((float)occluder.BoundingBox.Min.X, (float)occluder.BoundingBox.Min.Y, (float)occluder.BoundingBox.Min.Z);
            var max = new Vector3((float)occluder.BoundingBox.Max.X, (float)occluder.BoundingBox.Max.Y, (float)occluder.BoundingBox.Max.Z);
            // Positions are three floats each (some resources pad them to four): the layout whose
            // every vertex lies in the resource's own box.
            Vector3[]? positions = null;
            foreach (int stride in new[] { 12, 16 })
            {
                if (vertexBytes.Length % stride != 0) continue;
                var floats = MemoryMarshal.Cast<byte, float>(vertexBytes.AsSpan());
                var candidate = new Vector3[vertexBytes.Length / stride];
                bool inside = true; float slack = .01f + (max - min).Length() * .001f;
                for (int i = 0; i < candidate.Length && inside; i++)
                {
                    var p = new Vector3(floats[i * stride / 4], floats[i * stride / 4 + 1], floats[i * stride / 4 + 2]);
                    inside = float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z)
                        && p.X >= min.X - slack && p.Y >= min.Y - slack && p.Z >= min.Z - slack && p.X <= max.X + slack && p.Y <= max.Y + slack && p.Z <= max.Z + slack;
                    candidate[i] = p;
                }
                if (inside) { positions = candidate; break; }
            }
            if (positions is null) continue;
            // Triangles: 16-bit indices, or 32-bit ones where 16 do not fit.
            uint[]? indices = null;
            if (indexBytes.Length % 2 == 0)
            {
                var narrow = MemoryMarshal.Cast<byte, ushort>(indexBytes.AsSpan());
                if (narrow.Length % 3 == 0) { indices = new uint[narrow.Length]; for (int i = 0; i < narrow.Length; i++) indices[i] = narrow[i]; }
                if (indices is not null && indices.Any(i => i >= positions.Length)) indices = null;
            }
            if (indices is null && indexBytes.Length % 12 == 0)
            {
                indices = MemoryMarshal.Cast<byte, uint>(indexBytes.AsSpan()).ToArray();
                if (indices.Any(i => i >= positions.Length)) indices = null;
            }
            if (indices is not { Length: >= 3 }) continue;
            string defaultType = type.GetProperty("DefaultOccluderType")?.GetValue(parameter)?.ToString() ?? "";
            return new(positions, indices, occluder.TwoSided, defaultType, vertexBytes.Length, indexBytes.Length);
        }
        return null;
    }

    // The occluder as a mesh for the editor (its axes: y up), one part, both sides drawn.
    private static MeshAsset? OccluderAsMesh(CMesh mesh, string path, string sourceHash, string archive, double milliseconds)
    {
        if (ReadOccluderGeometry(mesh) is not { } geometry) return null;
        var view = geometry.Positions.Select(Coordinates.GameToView).ToArray();
        var normals = RecalculateNormals(view, geometry.Indices);
        var vertices = new MeshVertex[view.Length];
        for (int i = 0; i < view.Length; i++) vertices[i] = new(view[i], SafeNormal(normals[i]));
        var part = new MeshPart("occluder", 1, vertices, geometry.Indices);
        part.Validate();
        List<MeshPart> parts = [part];
        return new(path, sourceHash, parts.ToArray(), MeshBounds(parts), archive, milliseconds);
    }

    // The occluder a mesh carries in itself (walls, pillars and large furniture do: a few
    // triangles and a default type), or null. Remembered: asked for every node of a survey.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, OccluderGeometry?> _meshOccluders = new();
    public OccluderGeometry? MeshOccluderOf(ulong hash) => _meshOccluders.GetOrAdd(hash, h =>
    {
        try { return WithResource(h, file => file.RootChunk is CMesh mesh ? ReadOccluderGeometry(mesh) : null); }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or IOException or InvalidCastException or FileNotFoundException) { return null; }
    });

    // Diagnostics (probe): what an occluder mesh holds.
    public IEnumerable<string> DumpOccluderMesh(string path)
    {
        ulong hash = WolvenKit.Common.FNV1A.FNV1A64HashAlgorithm.HashString(path);
        var lines = new List<string>();
        try
        {
            WithResource<object>(hash, file =>
            {
                if (file.RootChunk is not CMesh mesh) { lines.Add("not a mesh"); return null; }
                lines.Add($"render buffer: {(mesh is { RenderResourceBlob.Chunk: rendRenderMeshBlob } ? "yes" : "none")}");
                if (ReadOccluderGeometry(mesh) is not { } g) { lines.Add("no occluder among its parameters (or an unknown layout)"); return null; }
                var min = g.Positions.Aggregate(Vector3.Min); var max = g.Positions.Aggregate(Vector3.Max);
                lines.Add(FormattableString.Invariant($"occluder: {g.Positions.Length} vertices ({g.VertexBytes} bytes), {g.Indices.Length / 3} triangles ({g.IndexBytes} bytes), two-sided {g.TwoSided}, default type {g.DefaultType}"));
                lines.Add(FormattableString.Invariant($"  game axes: x {min.X:0.###}..{max.X:0.###}  y {min.Y:0.###}..{max.Y:0.###}  z {min.Z:0.###}..{max.Z:0.###}"));
                foreach (var p in g.Positions.Take(8)) lines.Add(FormattableString.Invariant($"  ({p.X:0.###}, {p.Y:0.###}, {p.Z:0.###})"));
                return file;
            });
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or IOException or InvalidCastException) { lines.Add("unreadable: " + ex.Message); }
        return lines;
    }
}
