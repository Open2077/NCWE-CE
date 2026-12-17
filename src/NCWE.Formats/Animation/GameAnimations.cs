// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using NCWE.Core.Animation;
using SharpGLTF.Schema2;
using WolvenKit.Modkit.RED4;
using WolvenKit.RED4.Types;
using Vector3 = System.Numerics.Vector3;
using Quaternion = System.Numerics.Quaternion;

namespace NCWE.Formats.Animation;

// The game's own animations as studio sources: the banks (.anims), the animations in a bank, and
// one animation decoded with the skeleton of its rig (WolvenKit exports both), so that a game
// animation can be edited, retimed, mirrored or carried onto the other body like any file.
public static class GameAnimations
{
    public sealed record Entry(string Name, float Duration, string Rig);

    public static IReadOnlyList<string> Banks(GameArchiveIndex index, string? filter = null)
    {
        var all = index.PathsWithExtension(".anims");
        if (!string.IsNullOrWhiteSpace(filter))
        {
            var words = filter.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            all = all.Where(p => words.All(w => p.Contains(w, StringComparison.OrdinalIgnoreCase)));
        }
        return [.. all.Order(StringComparer.OrdinalIgnoreCase)];
    }

    public static IReadOnlyList<Entry> Animations(GameArchiveIndex index, string bank)
    {
        using var file = index.ReadFile(bank) ?? throw new FileNotFoundException("The animation bank is missing: " + bank);
        if (file.RootChunk is not animAnimSet set) throw new InvalidDataException("The resource is not an animation bank.");
        string rig = set.Rig.DepotPath.GetResolvedText() ?? "";
        return [.. set.Animations.Select(a => a.Chunk?.Animation.Chunk).Where(a => a is not null)
            .Select(a => new Entry(a!.Name.ToString() ?? "", a.Duration, rig)).Where(e => e.Name.Length > 0).OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)];
    }

    // One animation and its rig's skeleton (local transforms in the rig's glTF space, as the
    // studio's rigs are), sampled at the animation studio's rate. Root motion stays out: Open77
    // moves the body itself.
    public static AnimSource Read(GameArchiveIndex index, string bank, string animation, CancellationToken cancel = default)
    {
        using var file = index.ReadFile(bank) ?? throw new FileNotFoundException("The animation bank is missing: " + bank);
        if (file.RootChunk is not animAnimSet set) throw new InvalidDataException("The resource is not an animation bank.");
        var entry = set.Animations.FirstOrDefault(a => a.Chunk?.Animation.Chunk?.Name.ToString() == animation)
            ?? throw new InvalidDataException($"There is no animation '{animation}' in {bank}.");
        string rigPath = set.Rig.DepotPath.GetResolvedText() ?? throw new InvalidDataException("The bank names no rig.");
        using var rig = index.ReadFile(rigPath) ?? throw new FileNotFoundException("The animation's rig is missing: " + rigPath);
        set.Animations = new CArray<CHandle<animAnimSetEntry>> { entry };
        var tools = new ModTools(new SilentLog(), null!, null!, null!, null!, null!);
        var model = ModelRoot.CreateModel();
        if (!tools.GetAnimation(file, rig, bank, ref model, true, true, false) || model.LogicalAnimations.Count != 1 || model.LogicalSkins.Count == 0)
            throw new InvalidDataException("The game animation could not be decoded.");
        cancel.ThrowIfCancellationRequested();
        // The skeleton: the skin's joints, parent-first, with their nodes' local transforms.
        var skin = model.LogicalSkins[0];
        var joints = Enumerable.Range(0, skin.JointsCount).Select(i => skin.GetJoint(i).Joint).ToList();
        var order = new List<Node>();
        var seen = new HashSet<Node>();
        void Add(Node n) { if (!joints.Contains(n) || seen.Contains(n)) return; if (n.VisualParent is { } p && joints.Contains(p)) Add(p); if (seen.Add(n)) order.Add(n); }
        foreach (var j in joints) Add(j);
        var index2 = order.Select((n, i) => (n, i)).ToDictionary(x => x.n, x => x.i);
        var bones = order.Select(n => new SourceBone(n.Name, n.VisualParent is { } p && index2.TryGetValue(p, out int pi) ? pi : -1, n.LocalMatrix)).ToList();
        var skeleton = new SourceSkeleton(bones);
        var anim = model.LogicalAnimations[0];
        float duration = Math.Max(entry.Chunk!.Animation.Chunk!.Duration, 1e-3f);
        int frames = Math.Clamp((int)MathF.Ceiling(duration * AnimationImporter.SampleRate) + 1, 2, 360_001);
        var tracks = new List<SourceTrack>();
        var byNode = anim.Channels.GroupBy(c => c.TargetNode).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var (node, channels) in byNode)
        {
            if (!index2.TryGetValue(node, out int b)) continue;
            Vector3[]? t = null; Quaternion[]? r = null; Vector3[]? s = null;
            foreach (var c in channels)
            {
                if (c.TargetNodePath == PropertyPath.translation) t = Sample(c.GetTranslationSampler().GetLinearKeys().ToArray(), frames, duration, Vector3.Lerp);
                else if (c.TargetNodePath == PropertyPath.rotation) r = Sample(c.GetRotationSampler().GetLinearKeys().ToArray(), frames, duration, (a, z, u) => AnimMath.Nlerp(a, z, u));
                else if (c.TargetNodePath == PropertyPath.scale) s = Sample(c.GetScaleSampler().GetLinearKeys().ToArray(), frames, duration, Vector3.Lerp);
            }
            if (r is not null) for (int f = 0; f < frames; f++) r[f] = Quaternion.Normalize(r[f]);
            if (t is not null || r is not null || s is not null) tracks.Add(new SourceTrack(b, t, r, s));
        }
        var clip = new SourceClip(animation, AnimationImporter.SampleRate, frames, [.. tracks]);
        return new AnimSource(bank, "Cyberpunk 2077", skeleton, [clip]) { Notes = [$"Game animation on {Path.GetFileNameWithoutExtension(rigPath)}."] };
    }

    private static T[] Sample<T>((float Time, T Value)[] keys, int frames, float duration, Func<T, T, float, T> lerp)
    {
        var result = new T[frames];
        if (keys.Length == 0) return result;
        int k = 0;
        for (int f = 0; f < frames; f++)
        {
            float time = (float)f / (frames - 1) * duration;
            while (k < keys.Length - 2 && time >= keys[k + 1].Time) k++;
            if (keys.Length == 1 || time <= keys[0].Time) result[f] = keys[0].Value;
            else if (time >= keys[^1].Time) result[f] = keys[^1].Value;
            else
            {
                var a = keys[k]; var b = keys[k + 1];
                float u = b.Time > a.Time ? (time - a.Time) / (b.Time - a.Time) : 0;
                result[f] = lerp(a.Value, b.Value, u);
            }
        }
        return result;
    }

    private sealed class SilentLog : WolvenKit.Core.Interfaces.ILoggerService
    {
        public WolvenKit.Common.LoggerVerbosity LoggerVerbosity => WolvenKit.Common.LoggerVerbosity.Minimal;
        public void SetLoggerVerbosity(WolvenKit.Common.LoggerVerbosity verbosity) { }
        public void Info(string s) { }
        public void Warning(string s) { }
        public void Error(string msg) { }
        public void Error(Exception exception) { }
        public void Success(string msg) { }
        public void Debug(string msg) { }
    }
}
