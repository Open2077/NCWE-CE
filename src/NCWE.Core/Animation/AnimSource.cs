// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;

namespace NCWE.Core.Animation;

// An animation as a file brought it (FBX, glTF, Collada, BVH...): its own skeleton, in its own
// units and axes, and its clips sampled at a fixed rate. Nothing here knows the game's rigs: the
// retargeter (AnimRetarget) maps the bones and carries the motion onto man_base / woman_base.

// A bone and its rest transform in its parent (scale allowed: FBX armatures often carry 0.01).
public sealed record SourceBone(string Name, int Parent, Matrix4x4 Rest);

public sealed class SourceSkeleton
{
    public SourceBone[] Bones { get; }
    public IReadOnlyDictionary<string, int> ByName { get; }

    public SourceSkeleton(IEnumerable<SourceBone> bones)
    {
        Bones = [.. bones];
        if (Bones.Length is < 1 or > 4096) throw new InvalidDataException("A skeleton needs 1 to 4096 bones.");
        var names = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < Bones.Length; i++)
        {
            var b = Bones[i];
            if (b.Parent >= i || b.Parent < -1) throw new InvalidDataException("The skeleton is not in parent-first order.");
            if (!names.TryAdd(b.Name, i)) throw new InvalidDataException("Two bones are named " + b.Name + ".");
            if (!Finite(b.Rest)) throw new InvalidDataException("The rest pose of " + b.Name + " is not a number.");
        }
        ByName = names;
    }

    internal static bool Finite(Matrix4x4 m) =>
        float.IsFinite(m.M11 + m.M12 + m.M13 + m.M14 + m.M21 + m.M22 + m.M23 + m.M24 + m.M31 + m.M32 + m.M33 + m.M34 + m.M41 + m.M42 + m.M43 + m.M44);

    // Each bone's world transform (row vectors: world = local × parent's world).
    public Matrix4x4[] World(Func<int, Matrix4x4> local)
    {
        var world = new Matrix4x4[Bones.Length];
        for (int i = 0; i < Bones.Length; i++) world[i] = Bones[i].Parent >= 0 ? local(i) * world[Bones[i].Parent] : local(i);
        return world;
    }

    public Matrix4x4[] RestWorld() => World(i => Bones[i].Rest);

    public int Depth(int bone) { int d = 0; for (int b = Bones[bone].Parent; b >= 0; b = Bones[b].Parent) d++; return d; }
    public bool IsAncestor(int ancestor, int bone) { for (int b = Bones[bone].Parent; b >= 0; b = Bones[b].Parent) if (b == ancestor) return true; return false; }
}

// One bone's motion: a value per frame for what moves (null: the rest value stays).
public sealed record SourceTrack(int Bone, Vector3[]? Translation, Quaternion[]? Rotation, Vector3[]? Scale);

public sealed record SourceClip(string Name, float Fps, int Frames, SourceTrack[] Tracks)
{
    public float Duration => Frames > 1 ? (Frames - 1) / Fps : 0;

    public void Validate(SourceSkeleton skeleton)
    {
        if (!float.IsFinite(Fps) || Fps is < 1 or > 240) throw new InvalidDataException("A clip's rate must be 1 to 240 frames per second.");
        if (Frames is < 1 or > 360_001) throw new InvalidDataException("A clip needs 1 to 360,000 frames.");
        var seen = new HashSet<int>();
        foreach (var t in Tracks)
        {
            if (t.Bone < 0 || t.Bone >= skeleton.Bones.Length || !seen.Add(t.Bone)) throw new InvalidDataException("A clip has a track for an unknown or repeated bone.");
            if (t.Translation is { } p && (p.Length != Frames || p.Any(v => !float.IsFinite(v.X + v.Y + v.Z)))) throw new InvalidDataException("Bad translation keys on " + skeleton.Bones[t.Bone].Name + ".");
            if (t.Rotation is { } r && (r.Length != Frames || r.Any(q => !float.IsFinite(q.X + q.Y + q.Z + q.W) || q.LengthSquared() < 1e-12f))) throw new InvalidDataException("Bad rotation keys on " + skeleton.Bones[t.Bone].Name + ".");
            if (t.Scale is { } s && (s.Length != Frames || s.Any(v => !float.IsFinite(v.X + v.Y + v.Z)))) throw new InvalidDataException("Bad scale keys on " + skeleton.Bones[t.Bone].Name + ".");
        }
    }

    // A bone's local transform at a frame: its track where it has one, else its rest.
    public Func<int, Matrix4x4> Local(SourceSkeleton skeleton, int frame)
    {
        var tracks = new SourceTrack?[skeleton.Bones.Length];
        foreach (var t in Tracks) tracks[t.Bone] = t;
        frame = Math.Clamp(frame, 0, Frames - 1);
        return i =>
        {
            if (tracks[i] is not { } t) return skeleton.Bones[i].Rest;
            Matrix4x4.Decompose(skeleton.Bones[i].Rest, out var scale, out var rotation, out var translation);
            if (t.Translation is { } p) translation = p[frame];
            if (t.Rotation is { } r) rotation = Quaternion.Normalize(r[frame]);
            if (t.Scale is { } s) scale = s[frame];
            return Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromQuaternion(rotation) * Matrix4x4.CreateTranslation(translation);
        };
    }
}

// What an import brought: the skeleton, its clips, the file and what the importer noticed.
public sealed record AnimSource(string File, string Format, SourceSkeleton Skeleton, SourceClip[] Clips)
{
    public string[] Notes { get; init; } = [];
}

public static class AnimMath
{
    // The rotation of a transform, its scale divided out.
    public static Quaternion Rotation(Matrix4x4 m)
    {
        var x = new Vector3(m.M11, m.M12, m.M13); var y = new Vector3(m.M21, m.M22, m.M23); var z = new Vector3(m.M31, m.M32, m.M33);
        float sx = x.Length(), sy = y.Length(), sz = z.Length();
        if (sx < 1e-12f || sy < 1e-12f || sz < 1e-12f) return Quaternion.Identity;
        x /= sx; y /= sy; z /= sz;
        // A mirrored transform (negative scale): flip one axis to keep a rotation.
        if (Vector3.Dot(Vector3.Cross(x, y), z) < 0) z = -z;
        var r = new Matrix4x4(x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0, 0, 0, 0, 1);
        return Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(r));
    }

    public static Vector3 Position(Matrix4x4 m) => new(m.M41, m.M42, m.M43);

    public static Quaternion Between(Vector3 from, Vector3 to)
    {
        from = Vector3.Normalize(from); to = Vector3.Normalize(to);
        float dot = Math.Clamp(Vector3.Dot(from, to), -1, 1);
        if (dot > .9999999f) return Quaternion.Identity;
        if (dot < -.9999999f)
        {
            var axis = Vector3.Cross(from, MathF.Abs(from.X) < .8f ? Vector3.UnitX : Vector3.UnitY);
            return Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), MathF.PI);
        }
        return Quaternion.Normalize(new Quaternion(Vector3.Cross(from, to), 1 + dot));
    }

    // Degrees about X, then Y, then Z (in the bone's own axes) as a rotation, and back.
    public static Quaternion FromEuler(Vector3 degrees)
    {
        var r = degrees * (MathF.PI / 180);
        return Quaternion.Normalize(Quaternion.CreateFromAxisAngle(Vector3.UnitZ, r.Z) * Quaternion.CreateFromAxisAngle(Vector3.UnitY, r.Y) * Quaternion.CreateFromAxisAngle(Vector3.UnitX, r.X));
    }

    public static Vector3 ToEuler(Quaternion q)
    {
        q = Quaternion.Normalize(q);
        // The inverse of FromEuler: q = Rz · Ry · Rx.
        float sinY = 2 * (q.W * q.Y - q.Z * q.X);
        float y = MathF.Abs(sinY) >= 1 ? MathF.CopySign(MathF.PI / 2, sinY) : MathF.Asin(sinY);
        float x = MathF.Atan2(2 * (q.W * q.X + q.Y * q.Z), 1 - 2 * (q.X * q.X + q.Y * q.Y));
        float z = MathF.Atan2(2 * (q.W * q.Z + q.X * q.Y), 1 - 2 * (q.Y * q.Y + q.Z * q.Z));
        return new Vector3(x, y, z) * (180 / MathF.PI);
    }

    public static Quaternion Nlerp(Quaternion a, Quaternion b, float t)
    {
        if (Quaternion.Dot(a, b) < 0) b = -b;
        return Quaternion.Normalize(Quaternion.Lerp(a, b, t));
    }
}
