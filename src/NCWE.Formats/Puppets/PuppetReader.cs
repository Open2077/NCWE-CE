// SPDX-License-Identifier: GPL-3.0-only
using NCWE.Core;
using NCWE.Core.Puppets;
using SharpGLTF.Schema2;
using WolvenKit.Common;
using WolvenKit.Core.Interfaces;
using WolvenKit.Modkit.RED4;
using WolvenKit.Modkit.RED4.GeneralStructs;
using WolvenKit.Modkit.RED4.RigFile;
using WolvenKit.Modkit.RED4.Tools;
using WolvenKit.RED4.Types;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;
using Quaternion = System.Numerics.Quaternion;

namespace NCWE.Formats.Puppets;

public sealed record PuppetMeshSource(string Path, Vector4 Color)
{
    public ulong ChunkMask { get; init; } = ulong.MaxValue;
}
public sealed record PuppetModelSource(string Name, string[] Rigs, PuppetMeshSource[] Meshes);

// Owns no game/global renderer state. Call on a worker thread; returned resources
// are owned managed data and can outlive the CR2W files. No game assets are shipped.
public sealed class PuppetReader(GameArchiveIndex index)
{
    public PuppetModel ReadModel(PuppetModelSource source, CancellationToken cancellation = default)
    {
        var rigs = new List<RawArmature>();
        foreach (var path in source.Rigs)
        {
            cancellation.ThrowIfCancellationRequested();
            using var file = index.ReadFile(path) ?? throw new FileNotFoundException("Puppet rig is missing: " + path);
            rigs.Add(RIG.ProcessRig(file) ?? throw new InvalidDataException("Invalid puppet rig: " + path));
        }
        if (rigs.Count == 0) throw new InvalidDataException("The puppet needs a rig.");
        var combined = RIG.CombineRigs(rigs);
        ArgumentNullException.ThrowIfNull(combined.Names); ArgumentNullException.ThrowIfNull(combined.Parent);
        var model = ModelRoot.CreateModel();
        var nodes = RIG.ExportNodes(ref model, combined);
        var skeleton = new PuppetSkeleton(Enumerable.Range(0, combined.BoneCount).Select(i =>
        {
            var pose = nodes[i].LocalTransform;
            return new PuppetBone(combined.Names[i], combined.Parent[i], new(pose.Translation, pose.Rotation, pose.Scale));
        }));
        var parts = new List<PuppetMeshPart>();
        Span<float> w = stackalloc float[8]; Span<float> j = stackalloc float[8];
        foreach (var sourceMesh in source.Meshes)
        {
            cancellation.ThrowIfCancellationRequested();
            using var file = index.ReadFile(sourceMesh.Path) ?? throw new FileNotFoundException("Puppet mesh is missing: " + sourceMesh.Path);
            if (file.RootChunk is not CMesh { RenderResourceBlob.Chunk: rendRenderMeshBlob blob } mesh) throw new InvalidDataException("Puppet resource is not a renderable mesh.");
            using var buffer = new MemoryStream(blob.RenderBuffer.Buffer.GetBytes());
            var raw = MeshTools.ContainRawMesh(buffer, MeshTools.GetMeshesinfo(blob, mesh), true, sourceMesh.ChunkMask);
            MeshTools.UpdateSkinningParamCloth(ref raw, file);
            MeshTools.UpdateMeshJoints(ref raw, combined, MeshTools.GetOrphanRig(mesh), sourceMesh.Path);
            foreach (var part in raw)
            {
                if (part.positions is not { Length: > 0 } || part.indices is not { Length: > 0 }) continue;
                if (part.weightCount is < 1 or > 8) throw new NotSupportedException("Puppet meshes need one to eight skin weights per vertex.");
                if (part.normals?.Length != part.positions.Length || part.weights is null || part.boneindices is null)
                    throw new InvalidDataException("Puppet mesh is missing normals or skin data.");
                var vertices = new MeshVertex[part.positions.Length];
                var weights = new PuppetWeights[vertices.Length];
                for (int v = 0; v < vertices.Length; v++)
                {
                    vertices[v] = new(part.positions[v], part.normals[v]);
                    w.Clear(); j.Clear();
                    float total = 0;
                    for (int k = 0; k < part.weightCount; k++)
                    {
                        w[k] = part.weights[v, k]; j[k] = part.boneindices[v, k]; total += w[k];
                        if (!float.IsFinite(w[k]) || w[k] < 0 || j[k] >= skeleton.Bones.Length) throw new InvalidDataException("Invalid puppet skin weight.");
                    }
                    if (total < 1e-6f) throw new InvalidDataException("Puppet vertex has no skin influence.");
                    weights[v] = new(new(j[0], j[1], j[2], j[3]), new Vector4(w[0], w[1], w[2], w[3]) / total,
                        new(j[4], j[5], j[6], j[7]), new Vector4(w[4], w[5], w[6], w[7]) / total);
                }
                var geometry = new MeshPart(part.name ?? sourceMesh.Path, part.lod, vertices, part.indices) { OneSided = false };
                geometry.Validate(); parts.Add(new(geometry, weights, sourceMesh.Color));
            }
        }
        if (parts.Count == 0) throw new InvalidDataException("Puppet has no visible geometry.");
        return new(source.Name, source.Rigs[0], skeleton, parts.ToArray(), [.. source.Rigs, .. source.Meshes.Select(m => m.Path)]);
    }

    public PuppetClip ReadClip(string resource, string animation, bool rootMotion = true, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        using var file = index.ReadFile(resource) ?? throw new FileNotFoundException("Animation bank is missing: " + resource);
        if (file.RootChunk is not animAnimSet set) throw new InvalidDataException("Resource is not an animation bank.");
        var entry = set.Animations.FirstOrDefault(a => a.Chunk?.Animation.Chunk?.Name.ToString() == animation)
            ?? throw new InvalidDataException($"Animation '{animation}' is absent from {resource}.");
        string rigPath = set.Rig.DepotPath.GetResolvedText() ?? throw new InvalidDataException("Animation bank has no resolved rig path.");
        using var rig = index.ReadFile(rigPath) ?? throw new FileNotFoundException("Animation rig is missing: " + rigPath);
        // Decode only the requested clip. WK handles both native compression formats,
        // additive-to-bind conversion, constants and motion extraction consistently.
        set.Animations = new CArray<CHandle<animAnimSetEntry>> { entry };
        var log = new PuppetLog();
        var tools = new ModTools(log, null!, null!, null!, null!, null!);
        var model = ModelRoot.CreateModel();
        if (!tools.GetAnimation(file, rig, resource, ref model, true, true, rootMotion) || model.LogicalAnimations.Count != 1)
            throw new InvalidDataException("The native animation could not be decoded.");
        cancellation.ThrowIfCancellationRequested();
        var anim = model.LogicalAnimations[0];
        string rootName = model.LogicalSkins[0].GetJoint(0).Joint.Name;
        var channels = new Dictionary<string, PuppetBoneAnimation>(StringComparer.Ordinal);
        foreach (var c in anim.Channels)
        {
            var name = c.TargetNode.Name;
            var bone = channels.GetValueOrDefault(name) ?? new PuppetBoneAnimation(name);
            // WK 9.0.1 exports spline motion-extraction key times as normalized
            // ushort fractions. Other motion formats and body curves use seconds.
            float timeScale = rootMotion && name == rootName && entry.Chunk!.Animation.Chunk!.MotionExtraction?.Chunk is animSplineCompressedMotionExtraction spline
                ? (float)spline.Duration : 1;
            if (c.TargetNodePath == PropertyPath.translation)
                bone = bone with { Translation = Track(c.GetTranslationSampler(), timeScale) };
            else if (c.TargetNodePath == PropertyPath.rotation)
                bone = bone with { Rotation = Track(c.GetRotationSampler(), timeScale) };
            else if (c.TargetNodePath == PropertyPath.scale)
                bone = bone with { Scale = Track(c.GetScaleSampler()) };
            channels[name] = bone;
        }
        return new(animation, resource, rigPath, entry.Chunk!.Animation.Chunk!.Duration, channels.Values.ToArray())
        {
            HasRootMotion = rootMotion && entry.Chunk.Animation.Chunk.MotionExtraction?.Chunk is not null,
            Diagnostics = log.Messages.ToArray()
        };
    }

    private static PuppetTrack<T> Track<T>(IAnimationSampler<T> sampler, float timeScale = 1) where T : struct
        => new(sampler.GetLinearKeys().Select(k => new PuppetKey<T>(k.Key * timeScale, k.Value)),
            sampler.InterpolationMode == AnimationInterpolationMode.STEP ? PuppetInterpolation.Step : PuppetInterpolation.Linear);

    private sealed class PuppetLog : ILoggerService
    {
        public List<string> Messages { get; } = [];
        public LoggerVerbosity LoggerVerbosity { get; private set; }
        public void SetLoggerVerbosity(LoggerVerbosity verbosity) => LoggerVerbosity = verbosity;
        public void Info(string text) { }
        public void Success(string text) { }
        public void Debug(string text) { }
        public void Warning(string text) => Messages.Add(text);
        public void Error(string text) => Messages.Add(text);
        public void Error(Exception exception) => Messages.Add(exception.Message);
    }
}
