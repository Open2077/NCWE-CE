// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;

namespace NCWE.Core.Animation;

// An animation on the game's rig: per rig node (all 72, the 71 joints and the armature), its local
// translation and rotation at each frame, in the rig's glTF space. This is what the studio shows,
// edits and cooks into .anims.
public sealed class RigAnimation
{
    public required CyberpunkRig Rig { get; init; }
    public required float Fps { get; init; }
    public required Vector3[][] Positions { get; init; }
    public required Quaternion[][] Rotations { get; init; }
    public int Frames => Positions[0].Length;
    public float Duration => Frames > 1 ? (Frames - 1) / Fps : 0;
    // What the conversion measured (shown in the studio).
    public float HipScale { get; init; } = 1;
    public float GroundOffset { get; init; }
    public string[] Notes { get; init; } = [];

    public static RigAnimation Rest(CyberpunkRig rig, float fps, int frames) => new()
    {
        Rig = rig, Fps = fps,
        Positions = [.. rig.Bones.Select(b => Enumerable.Repeat(b.Translation, frames).ToArray())],
        Rotations = [.. rig.Bones.Select(b => Enumerable.Repeat(b.Rotation, frames).ToArray())]
    };

    public RigAnimation Clone() => new()
    {
        Rig = Rig, Fps = Fps, HipScale = HipScale, GroundOffset = GroundOffset, Notes = Notes,
        Positions = [.. Positions.Select(p => (Vector3[])p.Clone())], Rotations = [.. Rotations.Select(r => (Quaternion[])r.Clone())]
    };

    // The pose at a time (between frames: linear translation, shortest-arc rotation).
    public void Sample(float time, Span<Vector3> positions, Span<Quaternion> rotations)
    {
        float f = Frames > 1 ? Math.Clamp(time * Fps, 0, Frames - 1) : 0;
        int a = (int)MathF.Floor(f), b = Math.Min(Frames - 1, a + 1); float t = f - a;
        for (int i = 0; i < Positions.Length; i++)
        {
            positions[i] = Vector3.Lerp(Positions[i][a], Positions[i][b], t);
            rotations[i] = AnimMath.Nlerp(Rotations[i][a], Rotations[i][b], t);
        }
    }

    // Each node's world pose at a frame.
    public Pose[] World(int frame)
    {
        var world = new Pose[Rig.Bones.Length];
        foreach (var b in Rig.Bones) world[b.Index] = (b.Parent >= 0 ? world[b.Parent] : Pose.Identity).Compose(new(Positions[b.Index][frame], Rotations[b.Index][frame]));
        return world;
    }

    // How far the last frame is from the first: a looping clip should be near 0.
    public (float Degrees, float Metres) LoopSeam()
    {
        float seam = 0;
        foreach (int i in Rig.Joints)
        {
            float dot = Math.Clamp(MathF.Abs(Quaternion.Dot(Rotations[i][0], Rotations[i][^1])), 0, 1);
            seam = MathF.Max(seam, 2 * MathF.Acos(dot) * 180 / MathF.PI);
        }
        return (seam, Vector3.Distance(Positions[Rig.Hips][0], Positions[Rig.Hips][^1]));
    }
}

public sealed record RetargetOptions
{
    // Turns the source about the vertical before comparing (degrees; 0: the facing is found from the hips).
    public float HeadingDegrees { get; init; }
    // Put the lowest foot of the clip on the ground.
    public bool Ground { get; init; } = true;
    // Use the source's hip travel (root motion in the hips) scaled to the game rig; false keeps the hips' rest place.
    public bool HipTravel { get; init; } = true;
}

// Carries a source animation onto one of the game's rigs. Each mapped joint takes the world
// rotation its source bone has relative to the source's rest pose (delta-world retargeting), after
// a rest-pose correction that points the game joint where the source bone points at rest (a T-pose
// source onto the game's A-pose rig). Unmapped joints keep their rest pose. Only the hips move:
// every other joint keeps the game's bone lengths. The source is first turned upright (its up is
// the hips-to-head direction) and to face the rig's way (from the hips' sides), then its hip
// travel is scaled by the ratio of the hips' heights.
public static class AnimRetarget
{
    public static RigAnimation Convert(SourceSkeleton skeleton, SourceClip clip, CyberpunkRig rig, IReadOnlyDictionary<string, string> mapping, RetargetOptions? options = null, CancellationToken cancel = default)
    {
        options ??= new();
        clip.Validate(skeleton);
        var missing = BoneMapping.Missing(mapping, skeleton);
        if (missing.Length > 0) throw new InvalidDataException("The mapping has no source bone for: " + string.Join(", ", missing) + ".");
        // Game joint → source bone index.
        var map = new Dictionary<int, int>();
        foreach (var (joint, bone) in mapping)
            if (rig.Names.TryGetValue(joint, out int j) && rig.IsJoint(j) && skeleton.ByName.TryGetValue(bone, out int s)) map[j] = s;

        var restWorld = skeleton.RestWorld();
        var align = Alignment(skeleton, restWorld, rig, map, options.HeadingDegrees);
        Matrix4x4 Aligned(Matrix4x4 world) => world * align;
        var sourceRest = restWorld.Select(Aligned).ToArray();
        var sourceRestRotation = sourceRest.Select(AnimMath.Rotation).ToArray();
        var target = rig.Rest(Pose.Identity);

        // Rest-pose corrections: per joint, the turn that points the game joint's rest direction
        // (towards its primary child) along the source bone's rest direction. Joints without one
        // inherit their parent's.
        var corrections = Enumerable.Repeat(Quaternion.Identity, rig.Bones.Length).ToArray();
        foreach (var b in rig.Bones)
        {
            var correction = b.Parent >= 0 ? corrections[b.Parent] : Quaternion.Identity;
            if (map.TryGetValue(b.Index, out int s) && BoneMapping.PrimaryChild.TryGetValue(b.Name, out var childName)
                && rig.Names.TryGetValue(childName, out int child) && map.TryGetValue(child, out int sc))
            {
                var td = target[child].Position - target[b.Index].Position;
                var sd = AnimMath.Position(sourceRest[sc]) - AnimMath.Position(sourceRest[s]);
                if (td.LengthSquared() > 1e-12f && sd.LengthSquared() > 1e-12f) correction = AnimMath.Between(td, sd);
            }
            corrections[b.Index] = correction;
        }

        int hips = rig.Hips, sourceHips = map[hips];
        int leftFoot = rig.Names["LeftFoot"], rightFoot = rig.Names["RightFoot"];
        float targetHipHeight = target[hips].Position.Y - MathF.Min(target[leftFoot].Position.Y, target[rightFoot].Position.Y);
        float sourceHipHeight = AnimMath.Position(sourceRest[sourceHips]).Y - MathF.Min(AnimMath.Position(sourceRest[map[leftFoot]]).Y, AnimMath.Position(sourceRest[map[rightFoot]]).Y);
        float hipScale = sourceHipHeight > 1e-5f ? targetHipHeight / sourceHipHeight : 1;
        var notes = new List<string>();
        if (!float.IsFinite(hipScale) || hipScale is < .001f or > 1000f) throw new InvalidDataException("The source's legs could not be measured: check the mapping of the hips and feet.");
        if (hipScale is < .5f or > 2f) notes.Add($"The source's hips are {1 / hipScale:0.##} times the game's height: its travel is scaled to the game rig.");

        int frames = clip.Frames;
        var positions = rig.Bones.Select(_ => new Vector3[frames]).ToArray();
        var rotations = rig.Bones.Select(_ => new Quaternion[frames]).ToArray();
        int[] feet = [rig.Names["LeftHeel"], rig.Names["RightHeel"], rig.Names["LeftToeBase"], rig.Names["RightToeBase"]];
        float ground = float.PositiveInfinity;
        var restHip = AnimMath.Position(sourceRest[sourceHips]);
        for (int f = 0; f < frames; f++)
        {
            cancel.ThrowIfCancellationRequested();
            var world = skeleton.World(clip.Local(skeleton, f));
            var worlds = new Pose[rig.Bones.Length];
            foreach (var b in rig.Bones)
            {
                var parent = b.Parent >= 0 ? worlds[b.Parent] : Pose.Identity;
                var p = b.Translation; var q = b.Rotation;
                if (map.TryGetValue(b.Index, out int s))
                {
                    var now = Aligned(world[s]);
                    var delta = AnimMath.Rotation(now) * Quaternion.Inverse(sourceRestRotation[s]);
                    q = Quaternion.Normalize(Quaternion.Inverse(parent.Rotation) * delta * corrections[b.Index] * target[b.Index].Rotation);
                    if (b.Index == hips && options.HipTravel)
                    {
                        var displacement = AnimMath.Position(now) - restHip;
                        p = parent.InversePoint(target[hips].Position + displacement * hipScale);
                    }
                }
                if (f > 0 && Quaternion.Dot(rotations[b.Index][f - 1], q) < 0) q = -q;
                positions[b.Index][f] = p; rotations[b.Index][f] = q;
                worlds[b.Index] = parent.Compose(new(p, q));
            }
            ground = MathF.Min(ground, feet.Min(i => worlds[i].Position.Y));
        }
        // The heels and toes of the game rig rest a little above 0: lift or lower the clip so that
        // its lowest contact touches where the rig's rest contact is.
        float restGround = feet.Min(i => target[i].Position.Y);
        float offset = options.Ground && float.IsFinite(ground) ? ground - restGround : 0;
        if (offset != 0)
        {
            var parent = rig.Bones[hips].Parent >= 0 ? rig.Rest(Pose.Identity)[rig.Bones[hips].Parent] : Pose.Identity;
            var down = Vector3.Transform(new Vector3(0, -offset, 0), Quaternion.Inverse(parent.Rotation));
            for (int f = 0; f < frames; f++) positions[hips][f] += down;
        }
        if (map.Count < 30) notes.Add($"{map.Count} of the game's 71 joints are driven: the others keep their rest pose.");
        return new RigAnimation { Rig = rig, Fps = clip.Fps, Positions = positions, Rotations = rotations, HipScale = hipScale, GroundOffset = offset, Notes = [.. notes] };
    }

    // The turn that stands the source up (its hips-to-head direction along +Y) and faces it the
    // rig's way (the hips' left-to-right side along the rig's), plus the user's heading.
    public static Matrix4x4 Alignment(SourceSkeleton skeleton, Matrix4x4[] restWorld, CyberpunkRig rig, IReadOnlyDictionary<int, int> map, float headingDegrees)
    {
        var target = rig.Rest(Pose.Identity);
        Vector3 P(string joint) => AnimMath.Position(restWorld[map[rig.Names[joint]]]);
        var up = P("Head") - P("Hips");
        if (up.LengthSquared() < 1e-12f) return Matrix4x4.Identity;
        // Snap to the nearest axis: a character standing in its file is upright along one of them.
        var axis = Snap(up);
        var stand = AnimMath.Between(axis, Vector3.UnitY);
        Vector3 Side(Func<string, Vector3> at) => at("RightUpLeg") - at("LeftUpLeg");
        var sourceSide = Vector3.Transform(Side(P), stand); sourceSide.Y = 0;
        var targetSide = Side(j => target[rig.Names[j]].Position); targetSide.Y = 0;
        float yaw = 0;
        if (sourceSide.LengthSquared() > 1e-12f && targetSide.LengthSquared() > 1e-12f)
        {
            sourceSide = Vector3.Normalize(sourceSide); targetSide = Vector3.Normalize(targetSide);
            // Turn about +Y taking the source's side onto the rig's.
            yaw = MathF.Atan2(Vector3.Cross(sourceSide, targetSide).Y, Vector3.Dot(sourceSide, targetSide));
        }
        var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw + headingDegrees * MathF.PI / 180);
        return Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(turn * stand));
    }

    // The source's skeleton as the retargeter sees it, to draw beside the result: stood up and
    // turned, scaled to the rig's size about its hips, which stand over the rig's rest hips moved
    // by offset (in place: without their travel over the ground). One array of bone positions per
    // source frame (null when the mapping is short).
    public static Vector3[][]? SourcePoses(SourceSkeleton skeleton, SourceClip clip, CyberpunkRig rig, IReadOnlyDictionary<string, string> mapping, float headingDegrees, float hipScale, Vector3 offset, bool inPlace = false, CancellationToken cancel = default)
    {
        if (BoneMapping.Missing(mapping, skeleton).Length > 0) return null;
        var map = new Dictionary<int, int>();
        foreach (var (joint, bone) in mapping)
            if (rig.Names.TryGetValue(joint, out int j) && rig.IsJoint(j) && skeleton.ByName.TryGetValue(bone, out int s)) map[j] = s;
        var restWorld = skeleton.RestWorld();
        var align = Alignment(skeleton, restWorld, rig, map, headingDegrees);
        int hips = map[rig.Hips];
        var restHip = AnimMath.Position(restWorld[hips] * align);
        var anchor = rig.Rest(Pose.Identity)[rig.Hips].Position + offset;
        var frames = new Vector3[clip.Frames][];
        for (int f = 0; f < clip.Frames; f++)
        {
            cancel.ThrowIfCancellationRequested();
            var world = skeleton.World(clip.Local(skeleton, f));
            var points = frames[f] = new Vector3[world.Length];
            // In place: the hips' travel over the ground goes, as it does from the animation.
            var travel = AnimMath.Position(world[hips] * align) - restHip;
            var drop = inPlace ? new Vector3(travel.X, 0, travel.Z) : Vector3.Zero;
            for (int i = 0; i < world.Length; i++) points[i] = anchor + (AnimMath.Position(world[i] * align) - restHip - drop) * hipScale;
        }
        return frames;
    }

    private static Vector3 Snap(Vector3 v)
    {
        var a = Vector3.Abs(v);
        if (a.X >= a.Y && a.X >= a.Z) return new(MathF.Sign(v.X), 0, 0);
        if (a.Y >= a.Z) return new(0, MathF.Sign(v.Y), 0);
        return new(0, 0, MathF.Sign(v.Z));
    }

    // An animation made on the game rig itself (an exported game animation, or a glTF authored on
    // man_base / woman_base): copied joint by joint; onto the other body, each joint's change from
    // its rest pose is carried over and translations follow the bone lengths.
    public static RigAnimation FromRig(SourceSkeleton skeleton, SourceClip clip, CyberpunkRig rig)
    {
        clip.Validate(skeleton);
        int frames = clip.Frames;
        var positions = rig.Bones.Select(b => Enumerable.Repeat(b.Translation, frames).ToArray()).ToArray();
        var rotations = rig.Bones.Select(b => Enumerable.Repeat(b.Rotation, frames).ToArray()).ToArray();
        var tracks = clip.Tracks.ToDictionary(t => t.Bone);
        foreach (var b in rig.Bones)
        {
            if (!skeleton.ByName.TryGetValue(b.Name, out int s) || !tracks.TryGetValue(s, out var track)) continue;
            Matrix4x4.Decompose(skeleton.Bones[s].Rest, out _, out var bindRotation, out var bindTranslation);
            float scale = bindTranslation.Length() > 1e-6f ? b.Translation.Length() / bindTranslation.Length() : 1;
            for (int f = 0; f < frames; f++)
            {
                if (track.Translation is { } p) positions[b.Index][f] = b.Translation + (p[f] - bindTranslation) * scale;
                if (track.Rotation is { } r) rotations[b.Index][f] = Quaternion.Normalize(b.Rotation * Quaternion.Inverse(bindRotation) * r[f]);
            }
        }
        return new RigAnimation { Rig = rig, Fps = clip.Fps, Positions = positions, Rotations = rotations };
    }

    // Whether a skeleton is the game's rig (60 of its 71 joints by name).
    public static bool IsGameRig(SourceSkeleton skeleton)
    {
        var rig = CyberpunkRig.Load(AnimBody.Male);
        return rig.Joints.Count(j => skeleton.ByName.ContainsKey(rig.Bones[j].Name)) >= 60;
    }
}
