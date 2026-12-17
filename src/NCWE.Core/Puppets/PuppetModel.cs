// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using System.Runtime.InteropServices;

namespace NCWE.Core.Puppets;

// Eight weights match the game's supported skinned meshes. Joints are floats in
// the vertex stream to keep a portable, precisely representable D3D11 layout.
[StructLayout(LayoutKind.Sequential)]
public readonly record struct PuppetWeights(Vector4 Joints0, Vector4 Weights0, Vector4 Joints1, Vector4 Weights1);
public sealed record PuppetMeshPart(MeshPart Geometry, PuppetWeights[] Weights, Vector4 Color);
public sealed record PuppetModel(string Name, string Rig, PuppetSkeleton Skeleton, PuppetMeshPart[] Parts, string[] Resources)
{
    public long CpuBytes => Parts.Sum(p => p.Geometry.CpuBytes + p.Weights.LongLength * 64);
    public int TriangleCount => Parts.Sum(p => p.Geometry.Indices.Length / 3);
}

// CPU reference for framing and future picking. Rendering uses the same eight
// influences on the GPU; this is intentionally evaluated only on demand.
public static class PuppetDeformation
{
    public static Vector3 Position(Vector3 position, PuppetWeights weights, ReadOnlySpan<Matrix4x4> skin)
    {
        var sum = Vector3.Zero;
        for (int k = 0; k < 4; k++)
        {
            if (weights.Weights0[k] > 0) sum += Vector3.Transform(position, skin[(int)weights.Joints0[k]]) * weights.Weights0[k];
            if (weights.Weights1[k] > 0) sum += Vector3.Transform(position, skin[(int)weights.Joints1[k]]) * weights.Weights1[k];
        }
        return sum;
    }
    public static Bounds3 Bounds(PuppetModel model, PuppetPose pose, Matrix4x4 placement)
    {
        if (!ReferenceEquals(model.Skeleton, pose.Skeleton)) throw new ArgumentException("Pose belongs to another puppet.");
        var min = new Vector3(float.PositiveInfinity); var max = new Vector3(float.NegativeInfinity);
        foreach (var part in model.Parts)
            for (int i = 0; i < part.Geometry.Vertices.Length; i++)
            {
                var p = Vector3.Transform(Position(part.Geometry.Vertices[i].Position, part.Weights[i], pose.Skin), placement);
                min = Vector3.Min(min, p); max = Vector3.Max(max, p);
            }
        if (!BonePose.Finite(min) || !BonePose.Finite(max)) throw new InvalidDataException("Puppet has invalid deformed bounds.");
        return new(min, max);
    }
}
