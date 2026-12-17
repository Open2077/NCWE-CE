// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using NCWE.Core.Puppets;

namespace NCWE.Core.Animation;

// An asset made into an animation on one of the game's rigs: its source (read by the caller:
// files and game animations need NCWE.Formats), carried onto the rig, then the asset's settings
// and key poses. The same function serves the studio's preview and the cooker, so what is seen
// is what is exported.
public static class AnimBuild
{
    public static RigAnimation Build(AnimAsset asset, AnimSource? source, AnimBody body, CancellationToken cancel = default)
    {
        var rig = CyberpunkRig.Load(body);
        var settings = asset.Settings.Validated();
        RigAnimation raw;
        if (asset.Kind == AnimSourceKind.Empty)
        {
            int frames = Math.Max(2, (int)MathF.Round(asset.EmptyDuration * settings.Fps) + 1);
            raw = RigAnimation.Rest(rig, settings.Fps, frames);
        }
        else
        {
            if (source is null) throw new InvalidOperationException("The animation's source is not loaded.");
            var clip = Clip(source, asset.SourceClip);
            if (AnimRetarget.IsGameRig(source.Skeleton)) raw = AnimRetarget.FromRig(source.Skeleton, clip, rig);
            else
            {
                var mapping = Mapping(asset, source.Skeleton);
                raw = AnimRetarget.Convert(source.Skeleton, clip, rig, mapping, new RetargetOptions { Ground = settings.Ground, HeadingDegrees = settings.HeadingDegrees, HipTravel = settings.HipTravel }, cancel);
            }
        }
        return AnimEdit.Apply(raw, settings, asset.Keys);
    }

    public static SourceClip Clip(AnimSource source, string name)
    {
        if (source.Clips.Length == 0) throw new InvalidDataException("The file holds no animation.");
        return source.Clips.FirstOrDefault(c => c.Name == name) ?? (name.Length == 0 ? source.Clips[0] : throw new InvalidDataException("The file has no clip named " + name + "."));
    }

    // The asset's own mapping where it set lines, the automatic one elsewhere ("" = not driven).
    public static Dictionary<string, string> Mapping(AnimAsset asset, SourceSkeleton skeleton)
    {
        var mapping = BoneMapping.Auto(skeleton);
        if (asset.Mapping is { } own)
            foreach (var (joint, bone) in own)
            {
                if (bone.Length == 0) mapping.Remove(joint);
                else if (skeleton.ByName.ContainsKey(bone)) mapping[joint] = bone;
            }
        return mapping;
    }

    // The animation as the Studio's character preview plays it (PuppetPose, by bone name).
    public static PuppetClip ToPuppetClip(RigAnimation a, string name)
    {
        var channels = new List<PuppetBoneAnimation>();
        float step = a.Frames > 1 ? 1 / a.Fps : 0;
        foreach (int j in a.Rig.Joints)
        {
            var bone = a.Rig.Bones[j];
            var t = new PuppetTrack<Vector3>(Enumerable.Range(0, a.Frames).Select(f => new PuppetKey<Vector3>(f * step, a.Positions[j][f])));
            var r = new PuppetTrack<Quaternion>(Enumerable.Range(0, a.Frames).Select(f => new PuppetKey<Quaternion>(f * step, a.Rotations[j][f])));
            channels.Add(new PuppetBoneAnimation(bone.Name, t, r));
        }
        return new PuppetClip(name, "", a.Rig.DepotPath, a.Duration, [.. channels]);
    }
}
