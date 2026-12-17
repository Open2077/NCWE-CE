// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;

namespace NCWE.Core.Fx;

// Where an effect of the user's VFX library lives in the game's depot once exported:
// ncwe\vfx\<id>\<id>.effect, playing ncwe\vfx\<id>\<id>.particle.
public static class VfxPaths
{
    public const string Root = @"ncwe\vfx";
    public static string Effect(string id) => $@"{Root}\{id}\{id}.effect";
    public static string Particle(string id) => $@"{Root}\{id}\{id}.particle";

    // The library id in one of those paths, or null for any other path.
    public static string? IdOf(string? path)
    {
        if (path is null || !path.StartsWith(Root + @"\", StringComparison.OrdinalIgnoreCase)) return null;
        var parts = path[(Root.Length + 1)..].ToLowerInvariant().Split('\\');
        return parts.Length == 2 && CustomMeshPaths.IsValidId(parts[0]) && (parts[1] == parts[0] + ".effect" || parts[1] == parts[0] + ".particle") ? parts[0] : null;
    }
    public static bool IsCustom(string? path) => IdOf(path) is not null;

    // Pictures of the user's effects (imported images, shared by every effect of the library).
    public static string Texture(string name) => $@"{Root}\textures\{name}.xbm";
    public static string? TextureName(string? path)
    {
        const string folder = Root + @"\textures\";
        if (path is null || !path.StartsWith(folder, StringComparison.OrdinalIgnoreCase) || !path.EndsWith(".xbm", StringComparison.OrdinalIgnoreCase)) return null;
        string name = path[folder.Length..^4].ToLowerInvariant();
        return CustomMeshPaths.IsValidId(name) ? name : null;
    }
}

// An authored effect as the editor plays it and the export writes it, and a game effect as a
// starting point for one.
public static class VfxCompiler
{
    // editor: the workspace's own view (solo plays only the emitters set solo); the export plays all enabled ones.
    public static FxSystem ToSystem(VfxAsset asset, bool editor = false)
    {
        bool solo = editor && asset.Emitters.Any(e => e.Solo && e.Enabled);
        var emitters = new List<FxEmitter>();
        for (int i = 0; i < asset.Emitters.Count; i++)
        {
            var e = asset.Emitters[i];
            if (!e.Enabled || solo && !e.Solo) continue;
            emitters.Add(ToEmitter(e, (uint)(i * 7919 + 17)));
        }
        return new FxSystem { Path = VfxPaths.Particle(IdOr(asset)), Emitters = emitters.ToArray(), Prewarm = asset.Prewarm, AutoHideDistance = asset.AutoHideDistance, Bounds = Bounds(asset) };
    }

    public static FxEffect ToEffect(VfxAsset asset)
    {
        float loopEnd = asset.LoopEnd > asset.LoopStart ? asset.LoopEnd : asset.Length;
        return new FxEffect
        {
            Path = VfxPaths.Effect(IdOr(asset)), Length = asset.Length, Loop = asset.Loop ? (asset.LoopStart, loopEnd) : null,
            Particles = [new FxEffectParticles { System = VfxPaths.Particle(IdOr(asset)), Begin = 0, Duration = 0 }],
            Sounds = asset.Sounds.Where(s => s.Event.Length > 0).Select(s => new FxEffectSound { Event = s.Event, Begin = s.Begin }).ToArray(),
            Lights = asset.Lights.Where(l => l.Enabled).Select(l => new FxEffectLight
            {
                Begin = l.Begin, Duration = l.Duration > 0 ? l.Duration : MathF.Max(0, asset.Length - l.Begin), Offset = new(l.Offset[0], l.Offset[1], l.Offset[2]),
                Color = new(l.Color[0], l.Color[1], l.Color[2]), Radius = l.Radius.ToFx(1), Intensity = l.Intensity.ToFx(1), Ev = l.Ev
            }).ToArray()
        };
    }

    private static string IdOr(VfxAsset asset) => asset.Id.Length > 0 ? asset.Id : "unsaved";

    public static FxEmitter ToEmitter(VfxEmitter e, uint seed)
    {
        var r = e.Renderer;
        var material = new FxMaterial { Shader = r.Drawer == FxDrawer.Mesh ? FxShader.Mesh : r.Shader, Template = r.TemplatePath };
        foreach (var (k, v) in r.Scalars) material.Scalars[k] = v;
        foreach (var (k, v) in r.Vectors) material.Vectors[k] = new(v[0], v[1], v[2], v.Length > 3 ? v[3] : 1);
        foreach (var (k, v) in r.Textures) material.Textures[k] = v;
        int index = 0;
        return new FxEmitter
        {
            Name = e.Name, Drawer = r.Drawer, PivotOffset = r.PivotOffset, StretchPerVelocity = r.Drawer == FxDrawer.MotionBlur ? r.StretchPerVelocity : 0,
            Orientation = new(r.Orientation[0], r.Orientation[1], r.Orientation[2]), Meshes = r.Drawer == FxDrawer.Mesh ? [.. r.Meshes] : [], MeshOrientation = r.MeshOrientation,
            Material = material, MaxParticles = e.MaxParticles, Loops = e.Loops, Duration = e.Duration, DurationLow = e.DurationLow, Delay = e.Delay, DelayLow = e.DelayLow, DelayOnce = e.DelayOnce,
            BirthRate = e.SpawnRate.ToFx(1), Bursts = e.Bursts.Select(b => new FxBurst(b.Time, b.Count, b.TimeRange, b.Repeat)).ToArray(), InitialParticles = e.InitialParticles,
            Local = e.Local, SubFrameEmission = e.SubFrameEmission, Sorted = e.Sorted, TexturesPerUnit = r.TexturesPerUnit,
            // The simulation runs initializers before modificators whatever the order: kept in the authored order within each.
            Modules = e.Modules.Where(m => m.Enabled).Select(m => VfxCatalog.ToFx(m, seed + (uint)(index++ * 131))).ToArray()
        };
    }

    // A box that holds what it can reach (the game culls by it): spawn shapes, speeds and sizes over the longest life.
    public static Bounds3 Bounds(VfxAsset asset)
    {
        float reach = .5f;
        foreach (var e in asset.Emitters.Where(e => e.Enabled))
        {
            float life = 1, speed = 0, shape = 0, size = .5f, push = 0;
            foreach (var m in e.Modules.Where(m => m.Enabled))
                switch (m.Kind)
                {
                    case FxModuleKind.LifeTime: life = MathF.Max(.01f, m.Value("lifetime").Magnitude(1)); break;
                    case FxModuleKind.Velocity: speed += m.Value("velocity").Magnitude(3) * MathF.Abs(m.Number("scale")) * 1.75f; break;
                    case FxModuleKind.SpawnSphere: shape = MathF.Max(shape, m.Value("outer_radius").Magnitude(1)); if (m.Flag("outward")) speed += m.Value("outward_speed").Magnitude(1); break;
                    case FxModuleKind.SpawnCircle: shape = MathF.Max(shape, m.Value("outer_radius").Magnitude(1)); break;
                    case FxModuleKind.SpawnBox: shape = MathF.Max(shape, m.Value("extents").Magnitude(3) * 1.75f); break;
                    case FxModuleKind.Position: shape += m.Value("offset").Magnitude(3) * 1.75f; break;
                    case FxModuleKind.Size: size = MathF.Max(size, m.Value("size").Magnitude(3) * MathF.Max(m.Number("scale"), 0)); break;
                    case FxModuleKind.Acceleration: push += m.Value("direction").Magnitude(3) * m.Value("strength").Magnitude(1); break;
                }
            reach = MathF.Max(reach, shape + speed * life + .5f * push * life * life + size * 2);
        }
        reach = MathF.Min(reach, 500);
        return new(new Vector3(-reach), new Vector3(reach));
    }

    // --- From the game's own files ------------------------------------------------------------------

    // A game particle system (or the systems of an effect) as an authored effect: modules the editor
    // knows, material parameters and textures kept as they are.
    public static VfxAsset FromGame(FxSystem system, string name, string source)
    {
        var asset = new VfxAsset { Name = name, Source = source, Prewarm = system.Prewarm, AutoHideDistance = system.AutoHideDistance, Loop = !system.OneShot, Length = 2 };
        foreach (var e in system.Emitters) asset.Emitters.Add(FromEmitter(e));
        if (system.OneShot) asset.Length = MathF.Max(1, system.Emitters.Max(e => e.Delay + e.Duration * MathF.Max(1, e.Loops)) + LongestLife(system));
        return asset.Validated();
    }

    public static VfxAsset FromGame(FxEffect effect, Func<string, FxSystem?> systems, string name)
    {
        var asset = new VfxAsset { Name = name, Source = "game:" + effect.Path, Length = effect.Length, Loop = effect.Loop is not null, LoopStart = effect.Loop?.Start ?? 0, LoopEnd = effect.Loop?.End ?? 0 };
        foreach (var item in effect.Particles)
        {
            if (systems(item.System) is not { } system) continue;
            asset.Prewarm = MathF.Max(asset.Prewarm, system.Prewarm);
            foreach (var e in system.Emitters)
            {
                var emitter = FromEmitter(e);
                // The item's start moves its emitters' delay; its scales are folded into what can be.
                emitter.Delay += item.Begin;
                emitter.Name = asset.UniqueEmitterName(emitter.Name);
                asset.Emitters.Add(emitter);
                if (asset.Emitters.Count >= VfxAsset.MaxEmitters) break;
            }
        }
        foreach (var s in effect.Sounds) asset.Sounds.Add(new() { Event = s.Event, Begin = s.Begin });
        foreach (var l in effect.Lights)
            asset.Lights.Add(new()
            {
                Begin = l.Begin, Duration = l.Duration, Offset = [l.Offset.X, l.Offset.Y, l.Offset.Z], Color = [l.Color.X, l.Color.Y, l.Color.Z],
                Radius = VfxValue.FromFx(l.Radius, 1), Intensity = VfxValue.FromFx(l.Intensity, 1), Ev = l.Ev
            });
        return asset.Validated();
    }

    private static float LongestLife(FxSystem system)
    {
        float life = 1;
        foreach (var e in system.Emitters) foreach (var m in e.Modules) if (m.Kind == FxModuleKind.LifeTime) life = MathF.Max(life, m.A.Magnitude());
        return MathF.Min(life, 30);
    }

    public static VfxEmitter FromEmitter(FxEmitter e)
    {
        var r = new VfxRenderer
        {
            // A template the editor does not draw (heat haze, liquids...) is kept, and exported, as it is.
            Drawer = e.Drawer, Shader = e.Material.Shader, Template = e.Material.Template,
            PivotOffset = e.PivotOffset, StretchPerVelocity = e.StretchPerVelocity, Orientation = [e.Orientation.X, e.Orientation.Y, e.Orientation.Z],
            Meshes = [.. e.Meshes], MeshOrientation = e.MeshOrientation, TexturesPerUnit = e.TexturesPerUnit
        };
        foreach (var (k, v) in e.Material.Scalars) r.Scalars[k] = v;
        foreach (var (k, v) in e.Material.Vectors) r.Vectors[k] = [v.X, v.Y, v.Z, v.W];
        foreach (var (k, v) in e.Material.Textures) r.Textures[k] = v;
        var o = new VfxEmitter
        {
            Name = e.Name.Length > 0 ? e.Name : "Emitter", MaxParticles = e.MaxParticles, Loops = e.Loops, Duration = e.Duration, DurationLow = e.DurationLow, Delay = e.Delay, DelayLow = e.DelayLow,
            DelayOnce = e.DelayOnce, SpawnRate = VfxValue.FromFx(e.BirthRate, 1), Bursts = e.Bursts.Select(b => new VfxBurst { Time = b.Time, Count = b.Count, TimeRange = b.TimeRange, Repeat = b.Repeat }).ToList(),
            InitialParticles = e.InitialParticles, Local = e.Local, SubFrameEmission = e.SubFrameEmission, Sorted = e.Sorted, Renderer = r,
            Modules = e.Modules.Where(m => VfxCatalog.Has(m.Kind)).Select(VfxCatalog.FromFx).ToList()
        };
        return o;
    }
}
