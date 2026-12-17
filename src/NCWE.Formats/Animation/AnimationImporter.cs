// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using NCWE.Core.Animation;

namespace NCWE.Formats.Animation;

// Reads skeletal animation from the files animators use: FBX (Mixamo, Maya, 3ds Max, Blender),
// glTF / GLB, Collada, BVH motion capture and a few others, through Assimp. The skeleton is the
// bones the file's meshes are skinned to and every node an animation moves, with their ancestors;
// its rest pose is the meshes' bind pose where there is one (the pose the animator rigged), else
// the nodes' own transforms. Clips are sampled at 60 frames per second (the studio retimes them).
public static partial class AnimationImporter
{
    public static readonly string[] Extensions = [".fbx", ".glb", ".gltf", ".dae", ".bvh", ".x", ".smd", ".b3d", ".ms3d", ".ogex", ".blend"];
    public const float SampleRate = 60;

    public static bool CanRead(string path) => Extensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    public static AnimSource Read(string path, CancellationToken cancel = default)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("The animation file is missing.", path);
        if (new FileInfo(path).Length > 1L << 30) throw new InvalidDataException("The file is over 1 GB.");
        using var context = new Assimp.AssimpContext();
        // Pivots kept: the FBX reader then makes the helper nodes ("Bone_$AssimpFbx$_PreRotation")
        // its animation channels name; without them most of a Mixamo clip's channels point nowhere.
        context.SetConfig(new Assimp.Configs.FBXPreservePivotsConfig(true));
        Assimp.Scene scene;
        try { scene = AssimpGuard.Run(() => context.ImportFile(path, Assimp.PostProcessSteps.None)); }
        catch (Assimp.AssimpException ex) { throw new InvalidDataException("The file could not be read: " + ex.Message, ex); }
        if (scene?.RootNode is null) throw new InvalidDataException("The file holds no scene.");
        cancel.ThrowIfCancellationRequested();
        return FromScene(scene, path);
    }

    private static Matrix4x4 M(Assimp.Matrix4x4 m) => new(m.A1, m.B1, m.C1, m.D1, m.A2, m.B2, m.C2, m.D2, m.A3, m.B3, m.C3, m.D3, m.A4, m.B4, m.C4, m.D4);

    internal static AnimSource FromScene(Assimp.Scene scene, string path)
    {
        var notes = new List<string>();
        // Every node, parent-first.
        var nodes = new List<Assimp.Node>();
        var parentOf = new Dictionary<Assimp.Node, Assimp.Node?>();
        void Walk(Assimp.Node n, Assimp.Node? parent) { nodes.Add(n); parentOf[n] = parent; foreach (var c in n.Children) Walk(c, n); }
        Walk(scene.RootNode, null);

        // The bones: skinned ones and animated ones, and their ancestors.
        var boneNames = new HashSet<string>(StringComparer.Ordinal);
        var bind = new Dictionary<string, Matrix4x4>(StringComparer.Ordinal);
        if (scene.HasMeshes)
            foreach (var mesh in scene.Meshes)
                foreach (var bone in mesh.Bones)
                {
                    boneNames.Add(bone.Name);
                    // The offset matrix takes the mesh into the bone's space at bind: its inverse is the bone's bind pose (mesh space).
                    if (!bind.ContainsKey(bone.Name) && Matrix4x4.Invert(M(bone.OffsetMatrix), out var world)) bind[bone.Name] = world;
                }
        if (scene.HasAnimations)
            foreach (var a in scene.Animations) foreach (var c in a.NodeAnimationChannels) boneNames.Add(c.NodeName);
        var keep = new HashSet<Assimp.Node>();
        foreach (var n in nodes)
            if (boneNames.Contains(n.Name)) for (Assimp.Node? p = n; p is not null && keep.Add(p); p = parentOf[p]) { }
        if (keep.Count == 0) throw new InvalidDataException("The file has no skeleton: no skinned bones and nothing animated.");
        // Bones nothing moves and nothing is skinned to (a head that keeps still, the feet of a clip
        // with no mesh) are still the skeleton's: everything under the scene's node that holds the
        // bones (an armature, or the hips themselves), but meshes.
        void Below(Assimp.Node n) { foreach (var c in n.Children) if (!c.HasMeshes) { keep.Add(c); Below(c); } }
        var tops = new HashSet<Assimp.Node>();
        foreach (var n in nodes.Where(n => boneNames.Contains(n.Name)))
        {
            var top = n;
            while (parentOf[top] is { } p && parentOf[p] is not null) top = p;
            if (parentOf[top] is not null && tops.Add(top)) Below(top);
        }

        // Assimp's FBX helper nodes ("Bone_$AssimpFbx$_Rotation") are folded into the bone they lead to.
        static bool Helper(Assimp.Node n) => n.Name.Contains("$AssimpFbx$", StringComparison.Ordinal);
        var kept = nodes.Where(n => keep.Contains(n) && !Helper(n)).ToList();
        var index = new Dictionary<Assimp.Node, int>();
        for (int i = 0; i < kept.Count; i++) index[kept[i]] = i;
        var nodeWorld = new Dictionary<Assimp.Node, Matrix4x4>();
        foreach (var n in nodes) nodeWorld[n] = parentOf[n] is { } p ? M(n.Transform) * nodeWorld[p] : M(n.Transform);
        Assimp.Node? KeptParent(Assimp.Node n) { for (var p = parentOf[n]; p is not null; p = parentOf[p]) if (index.ContainsKey(p)) return p; return null; }

        // Rest pose: world bind where the meshes give one (all skinned meshes are usually in the
        // same space; bones without a bind follow their parent), else the nodes' transforms.
        bool useBind = bind.Count > 0;
        var restWorld = new Matrix4x4[kept.Count];
        for (int i = 0; i < kept.Count; i++)
        {
            var n = kept[i];
            var parent = KeptParent(n);
            if (useBind && bind.TryGetValue(n.Name, out var b))
            {
                // The bind is in the mesh's space; the mesh's node places it in the scene.
                restWorld[i] = b * MeshSpace(scene, nodes, nodeWorld, n.Name);
            }
            else
            {
                // Keep the node's place relative to its kept parent.
                var local = parent is not null ? nodeWorld[n] * Inverse(nodeWorld[parent]) : nodeWorld[n];
                restWorld[i] = parent is not null ? local * restWorld[index[parent]] : local;
            }
        }
        var bones = new List<SourceBone>();
        for (int i = 0; i < kept.Count; i++)
        {
            var parent = KeptParent(kept[i]);
            int p = parent is null ? -1 : index[parent];
            var local = p >= 0 ? restWorld[i] * Inverse(restWorld[p]) : restWorld[i];
            bones.Add(new SourceBone(Unique(kept[i].Name, bones), p, local));
        }
        var skeleton = new SourceSkeleton(bones);
        if (useBind) notes.Add("Rest pose: the meshes' bind pose.");
        else notes.Add("Rest pose: the file's own node transforms (no skinned mesh).");

        var clips = new List<SourceClip>();
        bool gltf = Path.GetExtension(path).ToLowerInvariant() is ".gltf" or ".glb";
        if (scene.HasAnimations)
            for (int a = 0; a < scene.Animations.Count; a++)
            {
                var anim = scene.Animations[a];
                // Assimp's glTF reader keeps key times in milliseconds but reports a rate of keys per second.
                double tps = gltf ? 1000 : anim.TicksPerSecond > 0 ? anim.TicksPerSecond : 30;
                double duration = anim.DurationInTicks / tps;
                if (!double.IsFinite(duration) || duration <= 0) continue;
                int frames = Math.Clamp((int)Math.Ceiling(duration * SampleRate) + 1, 2, 360_001);
                var channels = anim.NodeAnimationChannels.Where(c => c.HasPositionKeys || c.HasRotationKeys || c.HasScalingKeys).ToList();
                // Channels on helper nodes are composed into the bone they lead to.
                var byNode = new Dictionary<string, Assimp.NodeAnimationChannel>(StringComparer.Ordinal);
                foreach (var c in channels) byNode[c.NodeName] = c;
                // A channel on a helper the reader did not make ("Bone_$AssimpFbx$_Rotation" with no
                // such node: its own checks disagree on some files) moves that part of the bone itself.
                var parts = new Dictionary<string, Dictionary<string, Assimp.NodeAnimationChannel>>(StringComparer.Ordinal);
                var names = new HashSet<string>(nodes.Select(n => n.Name), StringComparer.Ordinal);
                foreach (var c in channels)
                    if (!names.Contains(c.NodeName) && HelperChannel().Match(c.NodeName) is { Success: true } hm && names.Contains(hm.Groups[1].Value))
                    {
                        if (!parts.TryGetValue(hm.Groups[1].Value, out var p)) parts[hm.Groups[1].Value] = p = new(StringComparer.Ordinal);
                        p[hm.Groups[2].Value] = c;
                    }
                var tracks = new List<SourceTrack>();
                var used = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < kept.Count; i++)
                {
                    var n = kept[i];
                    // The helper chain above this bone, up to its kept parent.
                    var chain = new List<Assimp.Node> { n };
                    for (var h = parentOf[n]; h is not null && Helper(h); h = parentOf[h]) chain.Insert(0, h);
                    parts.TryGetValue(n.Name, out var own);
                    if (!chain.Any(c => byNode.ContainsKey(c.Name)) && own is null) continue;
                    foreach (var c in chain) used.Add(c.Name);
                    if (own is not null) foreach (var c in own.Values) used.Add(c.NodeName);
                    var translations = new Vector3[frames]; var rotations = new Quaternion[frames]; var scales = new Vector3[frames];
                    bool scaled = false;
                    for (int f = 0; f < frames; f++)
                    {
                        double ticks = (double)f / (frames - 1) * anim.DurationInTicks;
                        // The bone's transform in its kept parent at this time, through its helpers.
                        Matrix4x4.Decompose(Compose(chain, byNode, ticks, own), out var s, out var r, out var t);
                        translations[f] = t; rotations[f] = Quaternion.Normalize(r); scales[f] = s;
                        if (Vector3.Distance(s, Vector3.One) > 1e-4f) scaled = true;
                    }
                    for (int f = 1; f < frames; f++) if (Quaternion.Dot(rotations[f - 1], rotations[f]) < 0) rotations[f] = -rotations[f];
                    tracks.Add(new SourceTrack(i, translations, rotations, scaled ? scales : null));
                }
                // Channels no bone took (the file's names and its nodes disagree): said, they are lost.
                var lost = byNode.Keys.Where(k => !used.Contains(k)).ToList();
                if (lost.Count > 0) notes.Add($"{lost.Count} of {byNode.Count} animated nodes are not bones of the skeleton and are left out: {string.Join(", ", lost.Take(12))}{(lost.Count > 12 ? "…" : "")}");
                if (tracks.Count == 0) continue;
                string name = string.IsNullOrWhiteSpace(anim.Name) ? $"Take {a + 1}" : anim.Name;
                if (clips.Any(c => c.Name == name)) name += $" ({a + 1})";
                var clip = new SourceClip(name, SampleRate, frames, [.. tracks]);
                clips.Add(useBind ? Rebase(skeleton, clip, kept, KeptParent, nodeWorld) : clip);
            }
        if (clips.Count == 0) notes.Add("The file holds no animation: only its skeleton was read.");
        return new AnimSource(path, Path.GetExtension(path).TrimStart('.').ToUpperInvariant(), skeleton, [.. clips]) { Notes = [.. notes] };
    }

    // A node's local transform at a time from its channel (keys between: linear, shortest arc).
    private static Matrix4x4 Sample(Assimp.NodeAnimationChannel c, Matrix4x4 rest, double ticks)
    {
        Matrix4x4.Decompose(rest, out var scale, out var rotation, out var translation);
        if (c.HasPositionKeys) { var v = Key(c.PositionKeys, ticks); translation = v; }
        if (c.HasRotationKeys) rotation = KeyRotation(c.RotationKeys, ticks);
        if (c.HasScalingKeys) scale = Key(c.ScalingKeys, ticks);
        return Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromQuaternion(rotation) * Matrix4x4.CreateTranslation(translation);
    }

    // The bone's local transform through its helper chain (top helper first, the bone last);
    // own: the bone's parts animated by channels on helpers that do not exist.
    private static Matrix4x4 Compose(List<Assimp.Node> chain, Dictionary<string, Assimp.NodeAnimationChannel> byNode, double ticks, Dictionary<string, Assimp.NodeAnimationChannel>? own = null)
    {
        var local = Matrix4x4.Identity;
        // Row vectors: the deepest node's transform first, then each parent's.
        for (int k = chain.Count - 1; k >= 0; k--)
        {
            var c = chain[k];
            var m = byNode.TryGetValue(c.Name, out var ch) ? Sample(ch, M(c.Transform), ticks) : M(c.Transform);
            if (k == chain.Count - 1 && own is not null)
            {
                Matrix4x4.Decompose(m, out var scale, out var rotation, out var translation);
                if (own.TryGetValue("Translation", out var tc) && tc.HasPositionKeys) translation = Key(tc.PositionKeys, ticks);
                if (own.TryGetValue("Rotation", out var rc) && rc.HasRotationKeys) rotation = KeyRotation(rc.RotationKeys, ticks);
                if (own.TryGetValue("Scaling", out var sc) && sc.HasScalingKeys) scale = Key(sc.ScalingKeys, ticks);
                m = Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromQuaternion(rotation) * Matrix4x4.CreateTranslation(translation);
            }
            local *= m;
        }
        return local;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^(.*)_\$AssimpFbx\$_(Translation|Rotation|Scaling)$")] private static partial System.Text.RegularExpressions.Regex HelperChannel();

    private static Vector3 Key(List<Assimp.VectorKey> keys, double t)
    {
        if (keys.Count == 1 || t <= keys[0].Time) return V(keys[0].Value);
        if (t >= keys[^1].Time) return V(keys[^1].Value);
        int i = Search(keys.Count, k => keys[k].Time, t);
        var a = keys[i]; var b = keys[i + 1];
        float u = b.Time > a.Time ? (float)((t - a.Time) / (b.Time - a.Time)) : 0;
        return Vector3.Lerp(V(a.Value), V(b.Value), u);
    }

    private static Quaternion KeyRotation(List<Assimp.QuaternionKey> keys, double t)
    {
        static Quaternion Q(Assimp.Quaternion q) => Quaternion.Normalize(new Quaternion(q.X, q.Y, q.Z, q.W));
        if (keys.Count == 1 || t <= keys[0].Time) return Q(keys[0].Value);
        if (t >= keys[^1].Time) return Q(keys[^1].Value);
        int i = Search(keys.Count, k => keys[k].Time, t);
        var a = keys[i]; var b = keys[i + 1];
        float u = b.Time > a.Time ? (float)((t - a.Time) / (b.Time - a.Time)) : 0;
        return Quaternion.Normalize(Quaternion.Slerp(Q(a.Value), Q(b.Value), u));
    }

    private static int Search(int count, Func<int, double> time, double t)
    {
        int lo = 0, hi = count - 1;
        while (hi - lo > 1) { int mid = (lo + hi) / 2; if (time(mid) <= t) lo = mid; else hi = mid; }
        return lo;
    }

    private static Vector3 V(Assimp.Vector3D v) => new(v.X, v.Y, v.Z);

    private static Matrix4x4 Inverse(Matrix4x4 m) => Matrix4x4.Invert(m, out var i) ? i : Matrix4x4.Identity;

    // Where a skinned bone's bind (given in its mesh's space) lies in the scene: the world of the
    // first mesh node that uses the bone.
    private static Matrix4x4 MeshSpace(Assimp.Scene scene, List<Assimp.Node> nodes, Dictionary<Assimp.Node, Matrix4x4> world, string bone)
    {
        for (int m = 0; m < scene.MeshCount; m++)
        {
            if (!scene.Meshes[m].Bones.Any(b => b.Name == bone)) continue;
            var node = nodes.FirstOrDefault(n => n.MeshIndices.Contains(m));
            if (node is not null) return world[node];
        }
        return Matrix4x4.Identity;
    }

    // Bone names are unique in a skeleton: a repeated one gets a suffix.
    private static string Unique(string name, List<SourceBone> bones)
    {
        if (string.IsNullOrEmpty(name)) name = "bone";
        string n = name; int k = 2;
        while (bones.Any(b => b.Name == n)) n = $"{name} ({k++})";
        return n;
    }

    // With a bind rest pose the skeleton's rest locals are not the file's node transforms, which
    // the bones without a track would otherwise take. Every frame's file world is rebuilt (tracks
    // where they are, the file's node transforms elsewhere) and every bone gets a track holding its
    // local in the skeleton, so frame worlds are exactly the file's while the rest is the bind:
    // the retargeter then measures the motion from the pose the animator rigged.
    private static SourceClip Rebase(SourceSkeleton skeleton, SourceClip clip, List<Assimp.Node> kept, Func<Assimp.Node, Assimp.Node?> keptParent, Dictionary<Assimp.Node, Matrix4x4> nodeWorld)
    {
        var tracks = clip.Tracks.ToDictionary(t => t.Bone);
        var fileLocal = new Matrix4x4[kept.Count];
        for (int i = 0; i < kept.Count; i++)
        {
            var p = keptParent(kept[i]);
            fileLocal[i] = p is not null ? nodeWorld[kept[i]] * Inverse(nodeWorld[p]) : nodeWorld[kept[i]];
        }
        var translations = new Vector3[kept.Count][]; var rotations = new Quaternion[kept.Count][];
        for (int i = 0; i < kept.Count; i++) { translations[i] = new Vector3[clip.Frames]; rotations[i] = new Quaternion[clip.Frames]; }
        var world = new Matrix4x4[kept.Count];
        for (int f = 0; f < clip.Frames; f++)
        {
            for (int i = 0; i < kept.Count; i++)
            {
                var local = tracks.TryGetValue(i, out var t)
                    ? Matrix4x4.CreateScale(t.Scale?[f] ?? Vector3.One) * Matrix4x4.CreateFromQuaternion(t.Rotation![f]) * Matrix4x4.CreateTranslation(t.Translation![f])
                    : fileLocal[i];
                int p = skeleton.Bones[i].Parent;
                world[i] = p >= 0 ? local * world[p] : local;
            }
            for (int i = 0; i < kept.Count; i++)
            {
                int p = skeleton.Bones[i].Parent;
                Matrix4x4.Decompose(p >= 0 ? world[i] * Inverse(world[p]) : world[i], out _, out var r, out var tr);
                translations[i][f] = tr; rotations[i][f] = Quaternion.Normalize(r);
            }
        }
        var result = new List<SourceTrack>();
        for (int i = 0; i < kept.Count; i++)
        {
            for (int f = 1; f < clip.Frames; f++) if (Quaternion.Dot(rotations[i][f - 1], rotations[i][f]) < 0) rotations[i][f] = -rotations[i][f];
            result.Add(new SourceTrack(i, translations[i], rotations[i], null));
        }
        return clip with { Tracks = [.. result] };
    }
}
