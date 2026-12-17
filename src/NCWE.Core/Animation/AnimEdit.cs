// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;

namespace NCWE.Core.Animation;

// What the studio does to an animation once it is on the game rig, in this order: trim, speed and
// frame rate, in place, loop seam, mirror, then the key poses on top. Each returns a new
// animation; the asset (AnimAsset) records the settings, so the source is never changed.
public static class AnimEdit
{
    // The part between two times (seconds; end ≤ 0: to the end).
    public static RigAnimation Trim(RigAnimation a, float start, float end)
    {
        float duration = a.Duration;
        start = Math.Clamp(start, 0, duration); end = end <= 0 ? duration : Math.Clamp(end, start, duration);
        if (start <= 0 && end >= duration) return a;
        return Resample(a, a.Fps, start, end, 1);
    }

    // Played faster (speed > 1) or slower, and / or at another frame rate.
    public static RigAnimation Retime(RigAnimation a, float speed, float fps)
    {
        if (MathF.Abs(speed - 1) < 1e-4f && MathF.Abs(fps - a.Fps) < 1e-4f) return a;
        if (!float.IsFinite(speed) || speed is < .05f or > 20) throw new ArgumentException("Speed must be 0.05 to 20.");
        if (!float.IsFinite(fps) || fps is < 1 or > 240) throw new ArgumentException("The frame rate must be 1 to 240.");
        return Resample(a, fps, 0, a.Duration, speed);
    }

    private static RigAnimation Resample(RigAnimation a, float fps, float start, float end, float speed)
    {
        float length = (end - start) / speed;
        int frames = Math.Max(2, (int)MathF.Round(length * fps) + 1);
        var result = RigAnimation.Rest(a.Rig, fps, frames);
        Span<Vector3> p = stackalloc Vector3[a.Rig.Bones.Length]; Span<Quaternion> q = stackalloc Quaternion[a.Rig.Bones.Length];
        for (int f = 0; f < frames; f++)
        {
            float time = start + (frames > 1 ? (float)f / (frames - 1) * length : 0) * speed;
            a.Sample(time, p, q);
            for (int i = 0; i < p.Length; i++) { result.Positions[i][f] = p[i]; result.Rotations[i][f] = q[i]; }
        }
        Continuity(result);
        return new RigAnimation { Rig = a.Rig, Fps = fps, Positions = result.Positions, Rotations = result.Rotations, HipScale = a.HipScale, GroundOffset = a.GroundOffset, Notes = a.Notes };
    }

    // Removes the hips' steady travel across the ground (the game moves the character itself)
    // and keeps the sway and the bob; the armature's root stays at rest.
    public static RigAnimation InPlace(RigAnimation a)
    {
        var r = a.Clone();
        int hips = r.Rig.Hips;
        var travel = r.Positions[hips][^1] - r.Positions[hips][0];
        // The hips' parent (Root) is the rig's ground frame: its Y is up, as the rig is exported.
        for (int f = 0; f < r.Frames; f++)
        {
            float t = r.Frames > 1 ? (float)f / (r.Frames - 1) : 0;
            r.Positions[hips][f] -= new Vector3(travel.X * t, 0, travel.Z * t);
        }
        int root = r.Rig.RootBone;
        for (int f = 0; f < r.Frames; f++) { r.Positions[root][f] = r.Rig.Bones[root].Translation; r.Rotations[root][f] = r.Rig.Bones[root].Rotation; }
        return r;
    }

    // Blends the last seconds into the first frame so that the clip loops without a jump.
    public static RigAnimation LoopBlend(RigAnimation a, float seconds)
    {
        if (seconds <= 0 || a.Frames < 3) return a;
        var r = a.Clone();
        int span = Math.Clamp((int)MathF.Round(seconds * a.Fps), 1, r.Frames - 1);
        int hips = r.Rig.Hips;
        // The hips' height and sway blend to the first frame's; travel (X, Z) is left to InPlace.
        for (int k = 0; k <= span; k++)
        {
            int f = r.Frames - 1 - span + k;
            float w = Smooth(k / (float)span);
            for (int i = 0; i < r.Rig.Bones.Length; i++)
            {
                r.Rotations[i][f] = AnimMath.Nlerp(r.Rotations[i][f], r.Rotations[i][0], w);
                if (i != hips) r.Positions[i][f] = Vector3.Lerp(r.Positions[i][f], r.Positions[i][0], w);
                else r.Positions[i][f].Y = float.Lerp(r.Positions[i][f].Y, r.Positions[i][0].Y, w);
            }
        }
        Continuity(r);
        return r;
    }

    private static float Smooth(float t) { t = Math.Clamp(t, 0, 1); return t * t * (3 - 2 * t); }

    // Left becomes right: each joint takes its mirror joint's motion reflected across the body's
    // middle plane (the plane facing the hips' side direction).
    public static RigAnimation Mirror(RigAnimation a)
    {
        var rig = a.Rig;
        var rest = rig.Rest(Pose.Identity);
        var side = rest[rig.Names["RightUpLeg"]].Position - rest[rig.Names["LeftUpLeg"]].Position; side.Y = 0;
        side = side.LengthSquared() > 1e-12f ? Vector3.Normalize(side) : Vector3.UnitX;
        var reflect = Matrix4x4.CreateReflection(new Plane(side, 0));
        Quaternion Reflected(Quaternion q)
        {
            // M R M is a rotation again (two reflections).
            var m = reflect * Matrix4x4.CreateFromQuaternion(q) * reflect;
            return Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(m));
        }
        int Opposite(int bone)
        {
            string name = rig.Bones[bone].Name;
            string other = name.StartsWith("Left", StringComparison.Ordinal) ? "Right" + name[4..] : name.StartsWith("Right", StringComparison.Ordinal) ? "Left" + name[5..] : name;
            return rig.Names.TryGetValue(other, out int o) ? o : bone;
        }
        var result = RigAnimation.Rest(rig, a.Fps, a.Frames);
        for (int f = 0; f < a.Frames; f++)
        {
            var world = a.World(f);
            var mirrored = new Pose[rig.Bones.Length];
            foreach (var b in rig.Bones)
            {
                int o = Opposite(b.Index);
                // The opposite joint's change from its rest pose, reflected, applied to this joint's rest.
                var delta = world[o].Rotation * Quaternion.Inverse(rest[o].Rotation);
                var rotation = Quaternion.Normalize(Reflected(delta) * rest[b.Index].Rotation);
                var position = Vector3.Transform(world[o].Position, reflect);
                mirrored[b.Index] = new(position, rotation);
            }
            foreach (var b in rig.Bones)
            {
                var parent = b.Parent >= 0 ? mirrored[b.Parent] : Pose.Identity;
                var local = new Pose(parent.InversePoint(mirrored[b.Index].Position), Quaternion.Normalize(Quaternion.Inverse(parent.Rotation) * mirrored[b.Index].Rotation));
                // Only the hips move off their rest place; the others keep the rig's bone lengths.
                result.Positions[b.Index][f] = b.Index == rig.Hips ? local.Position : a.Positions[b.Index][f];
                result.Rotations[b.Index][f] = local.Rotation;
            }
        }
        Continuity(result);
        return new RigAnimation { Rig = rig, Fps = a.Fps, Positions = result.Positions, Rotations = result.Rotations, HipScale = a.HipScale, GroundOffset = a.GroundOffset, Notes = a.Notes };
    }

    // The key poses: per joint, rotations (degrees about the joint's own axes, X then Y then Z)
    // and for the hips a move (metres), set at times and blended between them (smoothly), applied on
    // top of the animation. A joint's key holds before its first and after its last.
    public static RigAnimation ApplyKeys(RigAnimation a, IReadOnlyList<AnimKey> keys)
    {
        if (keys.Count == 0) return a;
        var r = a.Clone();
        foreach (var group in keys.GroupBy(k => k.Bone))
        {
            if (!r.Rig.Names.TryGetValue(group.Key, out int bone)) continue;
            var sorted = group.OrderBy(k => k.Time).ToArray();
            for (int f = 0; f < r.Frames; f++)
            {
                float time = f / r.Fps;
                var (rotation, move) = Evaluate(sorted, time);
                r.Rotations[bone][f] = Quaternion.Normalize(r.Rotations[bone][f] * rotation);
                r.Positions[bone][f] += move;
            }
        }
        Continuity(r);
        return r;
    }

    public static (Quaternion Rotation, Vector3 Move) Evaluate(IReadOnlyList<AnimKey> sorted, float time)
    {
        if (sorted.Count == 0) return (Quaternion.Identity, Vector3.Zero);
        if (time <= sorted[0].Time) return (AnimMath.FromEuler(sorted[0].Rotation), sorted[0].Move);
        if (time >= sorted[^1].Time) return (AnimMath.FromEuler(sorted[^1].Rotation), sorted[^1].Move);
        int i = 0; while (i < sorted.Count - 2 && time >= sorted[i + 1].Time) i++;
        var k0 = sorted[i]; var k1 = sorted[i + 1];
        float t = k1.Time > k0.Time ? Smooth((time - k0.Time) / (k1.Time - k0.Time)) : 1;
        return (AnimMath.Nlerp(AnimMath.FromEuler(k0.Rotation), AnimMath.FromEuler(k1.Rotation), t), Vector3.Lerp(k0.Move, k1.Move, t));
    }

    // Neighbouring frames on the same side of the quaternion double cover (smooth curves, and the
    // cooker's hemisphere rule then holds).
    public static void Continuity(RigAnimation a)
    {
        foreach (var track in a.Rotations)
            for (int f = 1; f < track.Length; f++) if (Quaternion.Dot(track[f - 1], track[f]) < 0) track[f] = -track[f];
    }

    // Everything the asset asks, in order.
    public static RigAnimation Apply(RigAnimation a, AnimSettings s, IReadOnlyList<AnimKey> keys)
    {
        var r = Trim(a, s.TrimStart, s.TrimEnd);
        r = Retime(r, s.Speed, s.Fps);
        if (s.InPlace) r = InPlace(r);
        if (s.Loop) r = LoopBlend(r, s.LoopBlendSeconds);
        if (s.Mirror) r = Mirror(r);
        return ApplyKeys(r, keys);
    }
}

// One key pose of a joint: at Time (seconds, on the edited clip), Rotation (degrees about the
// joint's X, Y, Z) and, for the hips, Move (metres in the rig's ground frame).
public sealed record AnimKey(string Bone, float Time, Vector3 Rotation, Vector3 Move = default);

public sealed record AnimSettings
{
    public float Fps { get; init; } = 30;
    public float TrimStart { get; init; }
    public float TrimEnd { get; init; }
    public float Speed { get; init; } = 1;
    public bool Loop { get; init; } = true;
    public float LoopBlendSeconds { get; init; }
    public bool InPlace { get; init; }
    public bool Mirror { get; init; }
    public bool Ground { get; init; } = true;
    public bool HipTravel { get; init; } = true;
    public float HeadingDegrees { get; init; }

    public AnimSettings Validated()
    {
        if (!float.IsFinite(Fps) || Fps is < 1 or > 240) throw new InvalidDataException("The frame rate must be 1 to 240.");
        if (!float.IsFinite(Speed) || Speed is < .05f or > 20) throw new InvalidDataException("The speed must be 0.05 to 20.");
        if (!float.IsFinite(TrimStart + TrimEnd + LoopBlendSeconds + HeadingDegrees) || TrimStart < 0 || TrimEnd < 0 || LoopBlendSeconds < 0 || LoopBlendSeconds > 10)
            throw new InvalidDataException("Trim, loop blend or heading is not a number in range.");
        return this;
    }
}
