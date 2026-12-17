// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using NCWE.Core.Animation.Locomotion;
using NCWE.Core.Puppets;

namespace NCWE.Core.Animation;

// Puts a pose of the game rig on the Studio's character (PuppetPose over the combined body, head
// and deformation rigs): the 71 joints by name, every other bone at its rest under them. Also
// mixes several animations (a locomotion preview: the samples LocomotionMachine asks for).
public sealed class RigPoseBinder
{
    private readonly int[] _toPuppet;   // rig node → puppet bone (-1: none)
    public CyberpunkRig Rig { get; }
    public PuppetSkeleton Skeleton { get; }
    private readonly Vector3[] _p; private readonly Quaternion[] _q;

    public RigPoseBinder(PuppetSkeleton skeleton, CyberpunkRig rig)
    {
        Skeleton = skeleton; Rig = rig;
        _toPuppet = [.. rig.Bones.Select(b => skeleton.ByName.TryGetValue(b.Name, out int i) ? i : -1)];
        _p = new Vector3[rig.Bones.Length]; _q = new Quaternion[rig.Bones.Length];
    }

    // One animation at a time; Root kept at rest when rootMotion is false (the body stays on its spot).
    public void Apply(PuppetPose pose, RigAnimation animation, float time, bool rootMotion = false)
    {
        animation.Sample(time, _p, _q);
        Apply(pose, _p, _q, rootMotion);
    }

    // Buffers of the mix, kept: it runs every frame.
    private Vector3[]? _mixP, _sampleP, _accP;
    private Quaternion[]? _mixQ, _sampleQ, _accQ;

    // A weighted mix (weights summing to at most 1; the rest of the weight is the rest pose).
    public void Apply(PuppetPose pose, IReadOnlyList<(RigAnimation Animation, float Time, float Weight)> mix, bool rootMotion = false)
    {
        int n = Rig.Bones.Length;
        var p = _mixP ??= new Vector3[n]; var q = _mixQ ??= new Quaternion[n];
        float total = 0;
        for (int m = 0; m < mix.Count; m++) total += mix[m].Weight;
        for (int i = 0; i < n; i++) { p[i] = Rig.Bones[i].Translation; q[i] = Rig.Bones[i].Rotation; }
        if (total > 1e-6f)
        {
            var sp = _sampleP ??= new Vector3[n]; var sq = _sampleQ ??= new Quaternion[n];
            var accP = _accP ??= new Vector3[n]; var accQ = _accQ ??= new Quaternion[n];
            Array.Clear(accP); Array.Clear(accQ);
            for (int m = 0; m < mix.Count; m++)
            {
                var (animation, time, weight) = mix[m];
                animation.Sample(time, sp, sq);
                for (int i = 0; i < Rig.Bones.Length; i++)
                {
                    accP[i] += sp[i] * weight;
                    var r = sq[i];
                    if (accQ[i] != default && Quaternion.Dot(accQ[i], r) < 0) r = -r;
                    accQ[i] += r * weight;
                }
            }
            float rest = Math.Max(0, 1 - total), scale = 1 / Math.Max(1, total);
            for (int i = 0; i < Rig.Bones.Length; i++)
            {
                p[i] = accP[i] * scale + Rig.Bones[i].Translation * rest;
                var r = accQ[i] * scale;
                var restRotation = Rig.Bones[i].Rotation;
                if (Quaternion.Dot(r, restRotation) < 0) restRotation = -restRotation;
                r += restRotation * rest;
                q[i] = r.LengthSquared() > 1e-12f ? Quaternion.Normalize(r) : Rig.Bones[i].Rotation;
            }
        }
        Apply(pose, p, q, rootMotion);
    }

    public void Apply(PuppetPose pose, ReadOnlySpan<Vector3> positions, ReadOnlySpan<Quaternion> rotations, bool rootMotion = false)
    {
        var bones = Skeleton.Bones;
        for (int i = 0; i < bones.Length; i++) pose.Local[i] = bones[i].Rest;
        int root = Rig.RootBone;
        for (int r = 0; r < _toPuppet.Length; r++)
        {
            int i = _toPuppet[r];
            if (i < 0 || !Rig.IsJoint(r) && r != root) continue;
            if (!rootMotion && r == root) continue;
            pose.Local[i] = new BonePose(positions[r], Quaternion.Normalize(rotations[r]), bones[i].Rest.Scale);
        }
        for (int i = 0; i < bones.Length; i++)
        {
            int parent = bones[i].Parent;
            pose.World[i] = pose.Local[i].Matrix * (parent < 0 ? Matrix4x4.Identity : pose.World[parent]);
            pose.Skin[i] = Skeleton.InverseBind[i] * pose.World[i];
        }
    }

    // The puppet's world position of a rig joint (for the skeleton overlay).
    public Vector3? JointPosition(PuppetPose pose, int rigNode) => _toPuppet[rigNode] is >= 0 and var i ? pose.World[i].Translation : null;
    public int PuppetBone(int rigNode) => _toPuppet[rigNode];
}

// The mix a locomotion snapshot asks for, from the style's animations (clip id → animation).
public static class LocomotionPreview
{
    public static List<(RigAnimation Animation, float Time, float Weight)> Mix(LocomotionSnapshot snapshot, IReadOnlyDictionary<string, RigAnimation> clips)
    {
        var mix = new List<(RigAnimation, float, float)>();
        foreach (var s in snapshot.Samples)
            if (clips.TryGetValue(s.Clip, out var a)) mix.Add((a, (float)Math.Min(s.Time, a.Duration), (float)s.Weight));
        return mix;
    }
}
