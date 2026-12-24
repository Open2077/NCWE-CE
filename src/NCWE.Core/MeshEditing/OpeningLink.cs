// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;

namespace NCWE.Core.MeshEditing;

// The object an opening was cut for (a window, a door): the opening's box in that object's own mesh
// space. The box follows the object when it moves, turns or is resized, and goes when it is deleted
// (EditorDocument.Openings). A Studio without links ignores it and keeps the opening where it is.
public sealed record OpeningLink(string Piece, Vector3 Center, Quaternion Rotation, Vector3 HalfSize)
{
    // The link of a cut (in the wall's mesh space) to a piece, both where they stand.
    public static OpeningLink Of(string piece, PlacementTransform pieceAt, CutBoxOp cut, PlacementTransform wallAt)
    {
        var box = Map(cut.Center, cut.Rotation, cut.HalfSize, wallAt, pieceAt);
        return new(piece, box.Center, box.Rotation, box.HalfSize);
    }

    // The cut in the wall's mesh space, for a piece and a wall standing at these places.
    public CutBoxOp Cut(PlacementTransform pieceAt, PlacementTransform wallAt, bool jambs)
    {
        var box = Map(Center, Rotation, HalfSize, pieceAt, wallAt);
        return new(box.Center, box.Rotation, box.HalfSize, jambs) { Link = this };
    }

    // The same box to within `tolerance` metres (a box turned half round is the same box).
    public static bool Same(CutBoxOp a, CutBoxOp b, float tolerance)
    {
        if (Vector3.Distance(a.Center, b.Center) > tolerance) return false;
        for (int i = 0; i < 3; i++)
        {
            var unit = i == 0 ? Vector3.UnitX : i == 1 ? Vector3.UnitY : Vector3.UnitZ;
            var u = Vector3.Transform(unit * a.HalfSize, a.Rotation); var v = Vector3.Transform(unit * b.HalfSize, b.Rotation);
            if (Math.Min(Vector3.Distance(u, v), Vector3.Distance(u, -v)) > tolerance) return false;
        }
        return true;
    }

    // A box from one object's mesh space to another's. Places are taken relative to the target: far
    // from the world's origin a float holds a fraction of a millimetre only.
    private static (Vector3 Center, Quaternion Rotation, Vector3 HalfSize) Map(Vector3 center, Quaternion rotation, Vector3 half, PlacementTransform source, PlacementTransform target)
    {
        var there = (source with { Position = source.Position - target.Position }).ViewMatrix;
        if (!Matrix4x4.Invert((target with { Position = Vector3.Zero }).ViewMatrix, out var inverse)) throw new InvalidOperationException("The wall's transform cannot be inverted.");
        var map = there * inverse;
        var x = Vector3.TransformNormal(Vector3.Transform(Vector3.UnitX * half.X, rotation), map);
        var y = Vector3.TransformNormal(Vector3.Transform(Vector3.UnitY * half.Y, rotation), map);
        var z = Vector3.TransformNormal(Vector3.Transform(Vector3.UnitZ * half.Z, rotation), map);
        var size = new Vector3(x.Length(), y.Length(), z.Length());
        // An upright frame again: the depth first, the width across it (a turned, stretched wall shears the box).
        var n = Vector3.Normalize(z);
        var v = y - n * Vector3.Dot(y, n);
        v = v.LengthSquared() > 1e-12f ? Vector3.Normalize(v) : Vector3.Normalize(Vector3.Cross(n, x));
        var u = Vector3.Cross(v, n);
        var turn = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(new Matrix4x4(u.X, u.Y, u.Z, 0, v.X, v.Y, v.Z, 0, n.X, n.Y, n.Z, 0, 0, 0, 0, 1)));
        return (Vector3.Transform(center, map), turn, size);
    }
}
