// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NCWE.Core.Animation;
using NCWE.Formats.CustomMeshes;
using SharpGLTF.Schema2;
using WolvenKit.Common;
using WolvenKit.Common.Model.Arguments;
using WolvenKit.Common.Services;
using WolvenKit.Core.Interfaces;
using WolvenKit.Modkit.RED4;
using WolvenKit.Modkit.RED4.GeneralStructs;
using WolvenKit.Modkit.RED4.RigFile;
using WolvenKit.Modkit.RED4.Tools;
using WolvenKit.RED4.Archive.CR2W;
using WolvenKit.RED4.CR2W;
using WolvenKit.RED4.Types;
using Quaternion = System.Numerics.Quaternion;
using Vector3 = System.Numerics.Vector3;

namespace NCWE.Formats.Animation;

public sealed record CookedAnims(byte[] Bytes, string Rig, int Joints, float PositionError, float RotationError, float Duration);

// Animations on the game's rig made into a .anims (animAnimSet) by WolvenKit's own glTF animation
// importer, in this process: a glTF of the rig with one linear translation and rotation curve per
// joint and WolvenKit's animation extras, imported into an empty animation set of the rig, then
// read back and decoded to check that every curve survived. This is the pipeline of Open77's own locomotion exporter
// (validated in game) without its command line: WolvenKit's ImportAnims looks the rig up through
// an archive manager, so the importer's own PutAnimations is called with the rig read from the
// index.
public static class AnimsCooker
{
    // What a read-back may differ by: 2 mm, about 1 degree (a quaternion component). A broken
    // cook (a wrong joint, a lost curve) is off by centimetres and degrees; the stricter values of
    // the first exporter (0.02 mm) refused wide, fast motion (a dance's hips) for invisible error.
    public const float PositionTolerance = 2e-3f, RotationTolerance = 1e-2f;

    public static CookedAnims Cook(GameArchiveIndex index, RigAnimation animation, string animationName, CancellationToken ct = default)
    {
        var bytes = CookSet(index, [(animation, animationName)], out var errors, ct);
        var (position, rotation) = errors[0];
        return new CookedAnims(bytes, animation.Rig.Id, CyberpunkRig.JointCount, position, rotation, animation.Duration);
    }

    // Several animations of one rig in one .anims (one bank), each checked.
    public static byte[] CookSet(GameArchiveIndex index, IReadOnlyList<(RigAnimation Animation, string Name)> animations, CancellationToken ct = default)
        => CookSet(index, animations, out _, ct);

    public static byte[] CookSet(GameArchiveIndex index, IReadOnlyList<(RigAnimation Animation, string Name)> animations, out (float Position, float Rotation)[] errors, CancellationToken ct = default)
    {
        if (animations.Count is < 1 or > 256) throw new ArgumentException("A bank holds 1 to 256 animations.");
        var rig = animations[0].Animation.Rig;
        if (animations.Any(a => a.Animation.Rig.Body != rig.Body)) throw new ArgumentException("A bank's animations share one rig.");
        if (animations.Select(a => a.Name).Distinct(StringComparer.Ordinal).Count() != animations.Count) throw new ArgumentException("Two animations of the bank have the same name.");
        foreach (var (a, name) in animations)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Length > 128 || name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.')))
                throw new ArgumentException("An animation's game name holds 1 to 128 letters, digits, underscores, hyphens or dots: " + name);
            if (a.Frames < 2) throw new ArgumentException("An animation needs at least two frames: " + name);
        }
        ct.ThrowIfCancellationRequested();
        OodleBootstrap.LoadFromGame(index.GameDirectory);
        using var rigFile = index.ReadFile(rig.DepotPath) ?? throw new FileNotFoundException("The game rig is missing from the archives.", rig.DepotPath);
        var armature = RIG.ProcessRig(rigFile) ?? throw new InvalidDataException("The game rig could not be read: " + rig.DepotPath);
        var glb = WriteGlb(animations, nativeImport: true);
        var model = ModelRoot.ReadGLB(new MemoryStream(glb), new ReadSettings { Validation = SharpGLTF.Validation.ValidationMode.TryFix });

        // The empty set of the rig the importer fills.
        var set = new animAnimSet
        {
            Rig = new CResourceReference<animRig>(rig.DepotPath),
            Tags = new redTagList { Tags = new CArray<CName> { "locomotion" } },
            Animations = new CArray<CHandle<animAnimSetEntry>>(),
            AnimationDataChunks = new CArray<animAnimDataChunk>()
        };
        var logger = new CookLogger();
        var hashes = new HashService(false); var hooks = new HookService();
        var tools = new ModTools(logger, null!, hashes, new Red4ParserService(hashes, logger, hooks), null!, hooks);
        var args = new GltfImportArgs { ImportFormat = GltfImportAsFormat.Anims, Keep = true };
        var put = typeof(ModTools).GetMethod("PutAnimations", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new MissingMethodException("This WolvenKit has no animation importer (ModTools.PutAnimations).");
        object[] call = [set, armature, model, "ncwe.anims.glb", rig.DepotPath, args];
        bool done;
        try { done = (bool)put.Invoke(tools, call)!; }
        catch (TargetInvocationException ex) when (ex.InnerException is not null) { throw new InvalidDataException("WolvenKit could not import the animation: " + ex.InnerException.Message, ex.InnerException); }
        set = (animAnimSet)call[0];
        if (!done || logger.Errors.Count > 0) throw new InvalidDataException("WolvenKit could not import the animation." + (logger.Errors.Count > 0 ? " " + string.Join(" ", logger.Errors) : ""));
        var bytes = CustomCr2w.Write(set);
        errors = Verify(bytes, rigFile, rig, animations);
        return bytes;
    }

    // The bytes decoded again by WolvenKit's exporter and compared, joint by joint and frame by frame.
    private static (float, float)[] Verify(byte[] bytes, CR2WFile rigFile, CyberpunkRig rig, IReadOnlyList<(RigAnimation Animation, string Name)> animations)
    {
        using var file = CustomCr2w.Read(bytes);
        if (file.RootChunk is not animAnimSet set) throw new InvalidDataException("The cooked file is not an animation set.");
        if (set.Rig.DepotPath.GetResolvedText() != rig.DepotPath) throw new InvalidDataException("The cooked set changed its rig.");
        if (set.Animations.Count != animations.Count) throw new InvalidDataException($"The cooked set holds {set.Animations.Count} animations, not {animations.Count}.");
        var result = new (float, float)[animations.Count];
        for (int k = 0; k < animations.Count; k++)
        {
            var (a, name) = animations[k];
            var entry = set.Animations.FirstOrDefault(e => e.Chunk?.Animation.Chunk?.Name.GetResolvedText() == name)?.Chunk
                ?? throw new InvalidDataException("The cooked set lost the animation " + name + ".");
            if (entry.Animation.Chunk!.AnimBuffer.Chunk is not animAnimationBufferCompressed buffer) throw new InvalidDataException("The cooked animation is not a compressed buffer.");
            if (buffer.NumJoints != CyberpunkRig.JointCount) throw new InvalidDataException($"The cooked animation has {buffer.NumJoints} joints, not {CyberpunkRig.JointCount}.");
            // Decode this one alone (the exporter takes the whole set).
            using var single = CustomCr2w.Read(bytes);
            var only = (animAnimSet)single.RootChunk;
            only.Animations = new CArray<CHandle<animAnimSetEntry>> { only.Animations.First(e => e.Chunk?.Animation.Chunk?.Name.GetResolvedText() == name) };
            var model = ModelRoot.CreateModel();
            var tools = new ModTools(new CookLogger(), null!, null!, null!, null!, null!);
            if (!tools.GetAnimation(single, rigFile, name + ".anims", ref model, true, false, false) || model.LogicalAnimations.Count != 1)
                throw new InvalidDataException("The cooked animation could not be decoded again: " + name);
            float position = 0, rotation = 0;
            var curves = new Dictionary<string, (IAnimationSampler<Vector3>? T, IAnimationSampler<Quaternion>? R)>(StringComparer.Ordinal);
            foreach (var c in model.LogicalAnimations[0].Channels)
            {
                var cur = curves.GetValueOrDefault(c.TargetNode.Name);
                if (c.TargetNodePath == PropertyPath.translation) cur.T = c.GetTranslationSampler();
                else if (c.TargetNodePath == PropertyPath.rotation) cur.R = c.GetRotationSampler();
                curves[c.TargetNode.Name] = cur;
            }
            var problems = new List<string>();
            foreach (int j in rig.Joints)
            {
                string bone = rig.Bones[j].Name;
                curves.TryGetValue(bone, out var curve);
                var tk = curve.T?.GetLinearKeys().ToArray(); var rk = curve.R?.GetLinearKeys().ToArray();
                for (int f = 0; f < a.Frames; f++)
                {
                    float time = f / a.Fps;
                    var p = tk is { Length: > 0 } ? Sample(tk, time, Vector3.Lerp) : rig.Bones[j].Translation;
                    var q = rk is { Length: > 0 } ? Sample(rk, time, (x, y, t) => AnimMath.Nlerp(x, y, t)) : rig.Bones[j].Rotation;
                    var expectedQ = Quaternion.Normalize(a.Rotations[j][f]);
                    q = Quaternion.Normalize(q); if (Quaternion.Dot(q, expectedQ) < 0) q = -q;
                    float dp = Vector3.Distance(p, a.Positions[j][f]) is var d && float.IsFinite(d) ? MaxComponent(p - a.Positions[j][f]) : float.PositiveInfinity;
                    float dq = MathF.Max(MathF.Max(MathF.Abs(q.X - expectedQ.X), MathF.Abs(q.Y - expectedQ.Y)), MathF.Max(MathF.Abs(q.Z - expectedQ.Z), MathF.Abs(q.W - expectedQ.W)));
                    position = MathF.Max(position, dp); rotation = MathF.Max(rotation, dq);
                    // Keys are read back at slightly rounded times: a joint that turns or moves fast
                    // from one frame to the next is allowed a share of that step on top.
                    var (stepP, stepQ) = Step(a, j, f);
                    if ((dp > PositionTolerance + MotionShare * stepP || dq > RotationTolerance + MotionShare * stepQ) && problems.Count < 4) problems.Add($"{bone} at frame {f}: {dp:G3} m, {dq:G3}");
                }
            }
            if (problems.Count > 0) throw new InvalidDataException($"The cooked animation {name} differs from the edited one (position {position:G3} m, rotation {rotation:G3}): " + string.Join("; ", problems));
            result[k] = (position, rotation);
        }
        return result;
    }

    private static float MaxComponent(Vector3 v) => MathF.Max(MathF.Abs(v.X), MathF.Max(MathF.Abs(v.Y), MathF.Abs(v.Z)));

    // Of a frame's change from its neighbours, the part a read-back may differ by.
    private const float MotionShare = .002f;

    // The largest change of a joint from frame f to its neighbours (position in metres, rotation per component).
    private static (float Position, float Rotation) Step(RigAnimation a, int joint, int f)
    {
        float p = 0, q = 0;
        var here = Quaternion.Normalize(a.Rotations[joint][f]);
        foreach (int n in (ReadOnlySpan<int>)[f - 1, f + 1])
        {
            if (n < 0 || n >= a.Frames) continue;
            p = MathF.Max(p, MaxComponent(a.Positions[joint][n] - a.Positions[joint][f]));
            var other = Quaternion.Normalize(a.Rotations[joint][n]);
            if (Quaternion.Dot(other, here) < 0) other = -other;
            var d = other - here;
            q = MathF.Max(q, MathF.Max(MathF.Max(MathF.Abs(d.X), MathF.Abs(d.Y)), MathF.Max(MathF.Abs(d.Z), MathF.Abs(d.W))));
        }
        return (p, q);
    }

    private static T Sample<T>((float Key, T Value)[] keys, float time, Func<T, T, float, T> lerp)
    {
        if (time <= keys[0].Key) return keys[0].Value;
        if (time >= keys[^1].Key) return keys[^1].Value;
        int lo = 0, hi = keys.Length - 1;
        while (hi - lo > 1) { int mid = (lo + hi) / 2; if (keys[mid].Key <= time) lo = mid; else hi = mid; }
        float span = keys[hi].Key - keys[lo].Key;
        return lerp(keys[lo].Value, keys[hi].Value, span > 0 ? (time - keys[lo].Key) / span : 0);
    }

    // --- The glTF the importer reads ------------------------------------------------------------------

    // The rig's glTF (nodes and skin, no mesh), one animation per entry: a linear translation and
    // rotation curve per joint at the frames' times, and WolvenKit's animation extras (a plain
    // animation, no root motion, no events, compressed not SIMD). nativeImport: every rotation key
    // on the W ≤ 0 side, as WolvenKit (8.19 and 9.0.1) turns a W of exactly +1 into identity.
    public static byte[] WriteGlb(IReadOnlyList<(RigAnimation Animation, string Name)> animations, bool nativeImport)
    {
        var rig = animations[0].Animation.Rig;
        var doc = (JsonObject)rig.Document.DeepClone();
        foreach (var n in doc["nodes"]!.AsArray()) n!.AsObject().Remove("mesh");
        foreach (var skin in doc["skins"]!.AsArray()) skin!.AsObject().Remove("inverseBindMatrices");
        doc.Remove("meshes"); doc.Remove("materials"); doc.Remove("textures"); doc.Remove("images"); doc.Remove("samplers");
        doc["extras"] = new JsonObject { ["ncweTargetRig"] = rig.Id };
        var animationsJson = new JsonArray(); var accessors = new JsonArray(); var views = new JsonArray();
        using var binary = new MemoryStream();
        int Floats(IEnumerable<float> values, int width, bool bounds = false)
        {
            var v = values.ToArray();
            if (v.Length == 0 || v.Length % width != 0 || v.Any(x => !float.IsFinite(x))) throw new InvalidDataException("An animation value is not a number.");
            int offset = (int)binary.Length;
            using (var w = new BinaryWriter(binary, Encoding.UTF8, true)) foreach (var f in v) w.Write(f);
            views.Add(new JsonObject { ["buffer"] = 0, ["byteOffset"] = offset, ["byteLength"] = v.Length * 4 });
            var a = new JsonObject { ["bufferView"] = views.Count - 1, ["componentType"] = 5126, ["count"] = v.Length / width, ["type"] = width switch { 1 => "SCALAR", 3 => "VEC3", _ => "VEC4" } };
            if (bounds || width == 1)
            {
                a["min"] = new JsonArray([.. Enumerable.Range(0, width).Select(c => (JsonNode?)JsonValue.Create(Enumerable.Range(0, v.Length / width).Min(i => v[i * width + c])))]);
                a["max"] = new JsonArray([.. Enumerable.Range(0, width).Select(c => (JsonNode?)JsonValue.Create(Enumerable.Range(0, v.Length / width).Max(i => v[i * width + c])))]);
            }
            accessors.Add(a); return accessors.Count - 1;
        }
        foreach (var (a, name) in animations)
        {
            int frames = a.Frames;
            int times = Floats(Enumerable.Range(0, frames).Select(f => f / a.Fps), 1);
            var samplers = new JsonArray(); var channels = new JsonArray();
            foreach (int joint in rig.Joints)
            {
                var rotations = a.Rotations[joint].Select(q => { q = Quaternion.Normalize(q); return nativeImport && q.W > 0 ? -q : q; });
                foreach (var (path, width, values) in new[] { ("translation", 3, a.Positions[joint].SelectMany(p => new[] { p.X, p.Y, p.Z })), ("rotation", 4, rotations.SelectMany(q => new[] { q.X, q.Y, q.Z, q.W })) })
                {
                    channels.Add(new JsonObject { ["sampler"] = samplers.Count, ["target"] = new JsonObject { ["node"] = joint, ["path"] = path } });
                    samplers.Add(new JsonObject { ["input"] = times, ["output"] = Floats(values, width), ["interpolation"] = "LINEAR" });
                }
            }
            var anim = new JsonObject { ["name"] = name, ["channels"] = channels, ["samplers"] = samplers };
            anim["extras"] = JsonNode.Parse("""
                {"schema":{"type":"wkit.cp2077.gltf.anims","version":5},"animationType":"Normal","rootMotionType":"Unknown",
                "frameClamping":false,"frameClampingStartFrame":-1,"frameClampingEndFrame":-1,"numExtraJoints":0,"numExtraTracks":0,
                "constTrackKeys":[],"trackKeys":[],"fallbackFrameIndices":[],"animEvents":[],
                "optimizationHints":{"preferSIMD":false,"maxRotationCompression":0,"simdQuantizationBits":0}}
                """);
            animationsJson.Add(anim);
        }
        doc["animations"] = animationsJson; doc["accessors"] = accessors; doc["bufferViews"] = views;
        doc["buffers"] = new JsonArray(new JsonObject { ["byteLength"] = (int)binary.Length });
        var json = Encoding.UTF8.GetBytes(doc.ToJsonString());
        int jp = (json.Length + 3) & ~3, bp = ((int)binary.Length + 3) & ~3;
        using var output = new MemoryStream(); using var bw = new BinaryWriter(output);
        bw.Write(0x46546C67u); bw.Write(2); bw.Write(28 + jp + bp); bw.Write(jp); bw.Write(0x4E4F534Au); bw.Write(json);
        for (int i = json.Length; i < jp; i++) bw.Write((byte)32);
        bw.Write(bp); bw.Write(0x004E4942u); bw.Write(binary.ToArray()); for (int i = (int)binary.Length; i < bp; i++) bw.Write((byte)0);
        bw.Flush();
        return output.ToArray();
    }

    private sealed class CookLogger : ILoggerService
    {
        public List<string> Errors { get; } = [];
        public LoggerVerbosity LoggerVerbosity { get; private set; }
        public void SetLoggerVerbosity(LoggerVerbosity verbosity) => LoggerVerbosity = verbosity;
        public void Info(string s) { }
        public void Warning(string s) { }
        public void Error(string s) => Errors.Add(s);
        public void Error(Exception exception) => Errors.Add(exception.Message);
        public void Success(string s) { }
        public void Debug(string s) { }
    }
}
