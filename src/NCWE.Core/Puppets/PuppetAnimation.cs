// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;

namespace NCWE.Core.Puppets;

// Puppet resources use the viewport's Y-up basis, in metres. Only the placement of
// an instance crosses the game/view boundary. No dependency on NIF or an exporter.
public readonly record struct BonePose(Vector3 Translation, Quaternion Rotation, Vector3 Scale)
{
    public static BonePose Identity => new(Vector3.Zero, Quaternion.Identity, Vector3.One);
    public Matrix4x4 Matrix => Matrix4x4.CreateScale(Scale) * Matrix4x4.CreateFromQuaternion(Rotation) * Matrix4x4.CreateTranslation(Translation);
    public BonePose Validated()
    {
        if (!Finite(Translation) || !Finite(Scale) || !float.IsFinite(Rotation.LengthSquared()) || Rotation.LengthSquared() < 1e-12f)
            throw new InvalidDataException("The puppet contains an invalid bone transform.");
        return this with { Rotation = Quaternion.Normalize(Rotation) };
    }
    internal static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}

public sealed record PuppetBone(string Name, int Parent, BonePose Rest);

public sealed class PuppetSkeleton
{
    public PuppetBone[] Bones { get; }
    public IReadOnlyDictionary<string, int> ByName { get; }
    public Matrix4x4[] InverseBind { get; }
    public PuppetSkeleton(IEnumerable<PuppetBone> bones)
    {
        Bones = bones.Select(b => b with { Rest = b.Rest.Validated() }).ToArray();
        if (Bones.Length is < 1 or > 2048) throw new InvalidDataException("Invalid puppet bone count.");
        var names = new Dictionary<string, int>(StringComparer.Ordinal);
        var world = new Matrix4x4[Bones.Length];
        InverseBind = new Matrix4x4[Bones.Length];
        for (int i = 0; i < Bones.Length; i++)
        {
            var bone = Bones[i];
            if (string.IsNullOrWhiteSpace(bone.Name) || !names.TryAdd(bone.Name, i) || bone.Parent < -1 || bone.Parent >= i)
                throw new InvalidDataException("Puppet bones must be unique and ordered before their children.");
            world[i] = bone.Rest.Matrix * (bone.Parent < 0 ? Matrix4x4.Identity : world[bone.Parent]);
            if (!Matrix4x4.Invert(world[i], out InverseBind[i])) throw new InvalidDataException("Puppet bind pose is singular.");
        }
        ByName = names;
    }
}

public enum PuppetInterpolation { Linear, Step }
public readonly record struct PuppetKey<T>(float Time, T Value) where T : struct;

public sealed class PuppetTrack<T> where T : struct
{
    public PuppetKey<T>[] Keys { get; }
    public PuppetInterpolation Interpolation { get; }
    public PuppetTrack(IEnumerable<PuppetKey<T>> keys, PuppetInterpolation interpolation = PuppetInterpolation.Linear)
    {
        Keys = keys.OrderBy(k => k.Time).ToArray(); Interpolation = interpolation;
        if (Keys.Length == 0 || Keys.Any(k => !float.IsFinite(k.Time) || k.Time < 0)) throw new InvalidDataException("Invalid animation key times.");
        for (int i = 1; i < Keys.Length; i++) if (Keys[i].Time <= Keys[i - 1].Time) throw new InvalidDataException("Animation key times must be unique.");
        foreach (var key in Keys)
            if (key.Value is Vector3 v && !BonePose.Finite(v) || key.Value is Quaternion q && (!float.IsFinite(q.LengthSquared()) || q.LengthSquared() < 1e-12f))
                throw new InvalidDataException("Invalid animation key value.");
    }
    internal (T A, T B, float Amount) Segment(float time)
    {
        if (time <= Keys[0].Time) return (Keys[0].Value, Keys[0].Value, 0);
        if (time >= Keys[^1].Time) return (Keys[^1].Value, Keys[^1].Value, 0);
        int lo = 0, hi = Keys.Length - 1;
        while (hi - lo > 1) { int mid = (lo + hi) / 2; if (Keys[mid].Time <= time) lo = mid; else hi = mid; }
        return (Keys[lo].Value, Keys[hi].Value, Interpolation == PuppetInterpolation.Step ? 0 : (time - Keys[lo].Time) / (Keys[hi].Time - Keys[lo].Time));
    }
}

public sealed record PuppetBoneAnimation(string Bone, PuppetTrack<Vector3>? Translation = null, PuppetTrack<Quaternion>? Rotation = null, PuppetTrack<Vector3>? Scale = null);
public sealed record PuppetClip(string Name, string Resource, string Rig, float Duration, PuppetBoneAnimation[] Channels)
{
    public bool HasRootMotion { get; init; }
    public string[] Diagnostics { get; init; } = [];
}

// One independently controlled instance can share its immutable model and clips
// with other tools. The matrices/pose arrays are allocated once, never per frame.
public sealed class PuppetPose(PuppetSkeleton skeleton)
{
    public PuppetSkeleton Skeleton { get; } = skeleton;
    public BonePose[] Local { get; } = new BonePose[skeleton.Bones.Length];
    public Matrix4x4[] World { get; } = new Matrix4x4[skeleton.Bones.Length];
    public Matrix4x4[] Skin { get; } = new Matrix4x4[skeleton.Bones.Length];
    private PuppetClip? _bound;
    private (int Index, PuppetBoneAnimation Channel)[] _channels = [];

    public void Sample(PuppetClip? clip, float time, bool rootMotion = true)
    {
        if (!float.IsFinite(time)) throw new ArgumentOutOfRangeException(nameof(time));
        if (!ReferenceEquals(_bound, clip))
        {
            var channels = clip?.Channels.Where(c => Skeleton.ByName.ContainsKey(c.Bone)).Select(c => (Skeleton.ByName[c.Bone], c)).ToArray() ?? [];
            if (clip is not null && (!float.IsFinite(clip.Duration) || clip.Duration < 0 || channels.Length == 0))
                throw new InvalidDataException("Animation is incompatible with the puppet skeleton.");
            _channels = channels; _bound = clip;
        }
        for (int i = 0; i < Local.Length; i++) Local[i] = Skeleton.Bones[i].Rest;
        time = Math.Clamp(time, 0, clip?.Duration ?? 0);
        foreach (var (i, c) in _channels)
        {
            if (!rootMotion && Skeleton.Bones[i].Parent < 0) continue;
            var rest = Local[i];
            Local[i] = new(c.Translation is { } t ? SampleVector(t, time) : rest.Translation,
                c.Rotation is { } r ? SampleRotation(r, time) : rest.Rotation,
                c.Scale is { } s ? SampleVector(s, time) : rest.Scale);
        }
        for (int i = 0; i < Local.Length; i++)
        {
            int parent = Skeleton.Bones[i].Parent;
            World[i] = Local[i].Matrix * (parent < 0 ? Matrix4x4.Identity : World[parent]);
            Skin[i] = Skeleton.InverseBind[i] * World[i];
        }
    }
    private static Vector3 SampleVector(PuppetTrack<Vector3> track, float time)
    { var (a, b, t) = track.Segment(time); return Vector3.Lerp(a, b, t); }
    private static Quaternion SampleRotation(PuppetTrack<Quaternion> track, float time)
    { var (a, b, t) = track.Segment(time); return Quaternion.Normalize(Quaternion.Slerp(Quaternion.Normalize(a), Quaternion.Normalize(b), t)); }
}

public sealed class PuppetPlayback
{
    public bool Playing { get; set; } = true;
    public bool Loop { get; set; } = true;
    public double Time { get; private set; }
    private double _speed = 1;
    public double Speed { get => _speed; set => _speed = double.IsFinite(value) && value is >= .05 and <= 4 ? value : throw new ArgumentOutOfRangeException(nameof(value)); }
    public void Seek(double time, double duration)
    {
        if (!double.IsFinite(time) || !double.IsFinite(duration) || duration < 0) throw new ArgumentOutOfRangeException(nameof(time));
        Time = Math.Clamp(time, 0, duration);
    }
    public void Advance(double elapsed, double duration)
    {
        if (!double.IsFinite(elapsed) || elapsed < 0 || !double.IsFinite(duration) || duration < 0) throw new ArgumentOutOfRangeException(nameof(elapsed));
        if (!Playing || duration == 0) return;
        Time += elapsed * Speed;
        if (Time < duration) return;
        if (Loop) Time %= duration; else { Time = duration; Playing = false; }
    }
}
