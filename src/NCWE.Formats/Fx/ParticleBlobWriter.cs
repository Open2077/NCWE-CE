// SPDX-License-Identifier: GPL-3.0-only
using WolvenKit.RED4.Types;
using static WolvenKit.RED4.Types.Enums;

namespace NCWE.Formats.Fx;

// The cooked half of a particle emitter (CParticleEmitter.renderResourceBlob: rendRenderParticleBlob,
// header version 12) made from its authored half (modules, drawer, LODs, flags), as the game's own
// cooker makes it: the game plays the blob, not the modules (docs/particle-blob.md). A C# port of
// artifacts/verification/vfx-research/checks/blob_encoder.py, same float32 operation order; the
// probe's "--fx-dump all --blob-roundtrip" measures it against every v12 emitter of the game.
public static class ParticleBlobWriter
{
    public const uint Version = 12;

    // Whether the emitter's modules can be encoded (reason: why not, for the export's report).
    public static bool CanEncode(CParticleEmitter emitter, out string reason)
    {
        var refusals = Encode(emitter).Refusals;
        reason = string.Join("; ", refusals);
        return refusals.Count == 0;
    }

    // The blob for an emitter whose modules, drawer, LODs and flags are set. Throws
    // InvalidOperationException when CanEncode refuses it.
    public static rendRenderParticleBlob Build(CParticleEmitter emitter)
    {
        var encoding = Encode(emitter);
        if (encoding.Refusals.Count > 0) throw new InvalidOperationException("particle blob: " + string.Join("; ", encoding.Refusals));
        return encoding.Blob;
    }

    // Drawer class (exact type: the drawers derive from one another) -> (ParticleType, VertexDrawerType).
    private static readonly Dictionary<string, (uint Particle, uint Vertex)> DrawerTypes = new(StringComparer.Ordinal)
    {
        ["CParticleDrawerBillboard"] = (0, 0), ["CParticleDrawerScreen"] = (0, 1), ["CParticleDrawerEmitterOrientation"] = (0, 2), ["CParticleDrawerSphereAligned"] = (0, 3),
        ["CParticleDrawerMotionBlur"] = (0, 5), ["CParticleDrawerTrail"] = (2, 6), ["CParticleDrawerFacingTrail"] = (3, 8), ["CParticleDrawerMesh"] = (4, 7),
        ["CParticleDrawerBeam"] = (5, 9), ["CParticleDrawerFacingBeam"] = (6, 10),
    };

    // The whole encoding: the blob from every module that can be written (the others left out, as
    // the reference encoder does) and the reasons the emitter cannot be written as it is. A blob
    // with refusals is for measuring only: never export it.
    public static ParticleBlobEncoding Encode(CParticleEmitter emitter)
    {
        var refusals = new List<string>();
        void Refuse(string reason) { if (!refusals.Contains(reason)) refusals.Add(reason); }

        string? drawer = emitter.ParticleDrawer?.Chunk?.GetType().Name;
        if (drawer is null || !DrawerTypes.TryGetValue(drawer, out var types)) { Refuse(drawer is null ? "no particle drawer" : "unknown particle drawer " + drawer); types = (0, 0); }
        int particleType = (int)types.Particle;

        var modules = emitter.Modules.Select(h => h?.Chunk).Where(m => m is not null && m.IsEnabled).Cast<IParticleModule>().ToList();

        var init = new List<ParticleBlobBlock>(); var mod = new List<ParticleBlobBlock>();
        foreach (var m in modules)
        {
            if (m is IParticleEvent) continue;   // no Data block: EventSetMask and the updater's event fields, below
            if (m is not IParticleInitializer) { Refuse("unknown module " + m.GetType().Name); continue; }
            if (particleType is 2 or 5 or 6 && m is CParticleInitializerRotation or CParticleInitializerRotationRate or CParticleModificatorRotationOverLife or CParticleModificatorRotationRateOverLife)
                Refuse("2D rotation on a trail or beam (not observed in game data)");
            try
            {
                var blocks = ParticleBlobModules.Initializer(m, particleType);
                if (blocks is null) Refuse("unsupported initializer " + Short(m.GetType().Name));
                else foreach (var (bit, data) in blocks) init.Add(new(bit, data, m));
            }
            catch (ParticleBlobRefusal r) { Refuse(r.Message); }
            try
            {
                var blocks = ParticleBlobModules.Modifier(m, particleType);
                if (blocks is null) Refuse("unsupported modifier " + Short(m.GetType().Name) + Unknown(m));
                else foreach (var (bit, data) in blocks) mod.Add(new(bit, data, m));
            }
            catch (ParticleBlobRefusal r) { Refuse(r.Message); }
        }
        // Two modules of one kind are written as the game's cooker writes them (both blocks) when
        // they set different bits (a const and a random alpha: 26 of the game's 27 such emitters
        // match); on one bit the runtime would read one block and the next bit would read the
        // second: refused.
        foreach (var clash in init.GroupBy(b => b.Bit).Where(g => g.Count() > 1)) Refuse($"two modules on initializer bit {clash.Key} ({Short(clash.First().Module.GetType().Name)})");
        foreach (var clash in mod.GroupBy(b => b.Bit).Where(g => g.Count() > 1)) Refuse($"two modules on modifier bit {clash.Key} ({Short(clash.First().Module.GetType().Name)})");
        init = init.OrderBy(b => b.Bit).ToList();
        mod = mod.OrderBy(b => Array.IndexOf(ParticleBlobModules.ModifierOrder, b.Bit)).ToList();

        ulong initMask = 0, modMask = 0;
        foreach (var b in init) initMask |= 1UL << b.Bit;
        foreach (var b in mod) modMask |= 1UL << b.Bit;
        var initBytes = init.SelectMany(b => b.Data).ToArray();
        var allBytes = initBytes.Concat(mod.SelectMany(b => b.Data)).ToArray();

        var info = new rendRenderParticleBlobEmitterInfo
        {
            EmitterHash = 0, SimulationHash = 0, SimulationType = 0, ParticleType = types.Particle, VertexDrawerType = types.Vertex,
            InitializerSetMask = initMask, NumInitializers = (uint)init.Count, ModifierSetMask = modMask, NumModifiers = (uint)mod.Count, EventSetMask = 0,
            MaxParticles = (uint)(ushort)emitter.MaxParticles, InitialParticleCount = emitter.InitialParticleCount, EmitterLoops = emitter.EmitterLoops,
            KeepSimulationLocal = emitter.KeepSimulationLocal, KillOnCollision = emitter.KillOnCollision, UseSubFrameEmission = emitter.UseSubFrameEmission,
            WindInfluence = emitter.WindInfluence, InternalPriority = emitter.InternalPriority, DiffuseWrapFactor = emitter.DiffuseWrapFactor,
            BackLightingFactor = emitter.BackLightingFactor, LightingMipBias = emitter.LightingMipBias,
            MaskInsideCar = emitter.MaskInsideCar, MaskInsideInterior = emitter.MaskInsideInterior, MaskAboveWater = emitter.MaskAboveWater, MaskUnderWater = emitter.MaskUnderWater,
            EnvColorGroup = (uint)(EEnvColorGroup)emitter.EnvColorGroup, EmitterGroup = (uint)(EEmitterGroup)emitter.EmitterGroup,
            // ROT_Particle is written ROT_Static, the others stay (measured; meaning open).
            RenderObjectType = (ERenderObjectType)emitter.RenderObjectType == ERenderObjectType.ROT_Particle ? ERenderObjectType.ROT_Static : (ERenderObjectType)emitter.RenderObjectType,
            VolumetricParticleEnabled = emitter.Enabled, VolumetricParticleRelative = emitter.Relative, VolumetricParticleUseFogColor = emitter.UseEnvironmentFogColor,
            VolumetricParticleColor = VolumetricColor(emitter.Color),
            VolumetricParticleSize = emitter.Size, VolumetricParticleDensity = emitter.Density, VolumetricParticleFalloff = emitter.Falloff,
            VolumetricParticleNoiseScale = emitter.NoiseScale, VolumetricParticleNoiseThreshold = emitter.NoiseThreshold,
            VolumetricParticleNoiseVelocity = emitter.NoiseVelocity is { } v ? new WolvenKit.RED4.Types.Vector3 { X = v.X, Y = v.Y, Z = v.Z } : new WolvenKit.RED4.Types.Vector3(),
        };
        // One seed per initializer bit, in bit order: the seed of the module behind it.
        info.Seeds = new CArray<CUInt32>();
        foreach (var b in init) info.Seeds.Add(((IParticleInitializer)b.Module).Seed);
        info.Lods = new CArray<rendEmitterLOD>();
        foreach (var lod in emitter.Lods)
        {
            if (lod is null) continue;
            var o = new rendEmitterLOD
            {
                LodSwitchDistance = lod.LodSwitchDistance, SortingMode = lod.SortingMode, IsEnabled = lod.IsEnabled,
                EmitterDurationSettings = new rendEmitterDurationSettings
                {
                    EmitterDuration = lod.EmitterDurationSettings?.EmitterDuration ?? 0, EmitterDurationLow = lod.EmitterDurationSettings?.EmitterDurationLow ?? 0,
                    UseEmitterDurationRange = lod.EmitterDurationSettings?.UseEmitterDurationRange ?? false
                },
                EmitterDelaySettings = new rendEmitterDelaySettings
                {
                    EmitterDelay = lod.EmitterDelaySettings?.EmitterDelay ?? 0, EmitterDelayLow = lod.EmitterDelaySettings?.EmitterDelayLow ?? 0,
                    UseEmitterDelayRange = lod.EmitterDelaySettings?.UseEmitterDelayRange ?? false, UseEmitterDelayOnce = lod.EmitterDelaySettings?.UseEmitterDelayOnce ?? false
                },
                BurstList = new CArray<rendParticleBurst>(), BirthRate = new CArray<CFloat>()
            };
            foreach (var burst in lod.BurstList)
                if (burst is not null) o.BurstList.Add(new rendParticleBurst { BurstTime = burst.BurstTime, SpawnCount = burst.SpawnCount, SpawnTimeRange = burst.SpawnTimeRange, RepeatTime = burst.RepeatTime });
            // The birth-rate evaluator's rows (const [v, v], random [min, max], start-end, or the curve's samples).
            if (lod.BirthRate?.Chunk is { } rate)
                try { foreach (var row in ParticleBlobEvaluators.Rows(rate, 1)) o.BirthRate.Add(row[0]); }
                catch (ParticleBlobRefusal r) { Refuse("LOD birth rate: " + r.Message); }
            info.Lods.Add(o);
        }

        IParticleModule? First<T>() where T : IParticleModule => modules.FirstOrDefault(m => m.GetType() == typeof(T));
        var updater = new rendRenderParticleUpdaterData
        {
            Data = new DataBuffer(allBytes), ModifOffset = (uint)initBytes.Length, AnimFrameInit = new CArray<CFloat>(),
            // The CPU path does not use these: they keep their defaults even with a Collision module (measured).
            CollisionMask = 0, CollisionDynamicFriction = 0, CollisionStaticFriction = 0, CollisionRestitution = 0, CollisionVelocityDamp = 0,
            CollisionRadius = 0.1f, CollisionEffectMask = 0, MaxCollisions = 6, RandomPerChannel = true, NoiseType = 0
        };
        if (First<CParticleModificatorTextureAnimation>() is CParticleModificatorTextureAnimation anim && anim.InitialFrame?.Chunk is { } frame)
            try
            {
                var rows = ParticleBlobEvaluators.Rows(frame, 1);
                if (rows.Length > 0) { updater.AnimFrameInit.Add(rows[0][0]); updater.AnimFrameInit.Add(rows[^1][0]); }
            }
            catch (ParticleBlobRefusal r) { Refuse("TextureAnimation.initialFrame: " + r.Message); }
        if (particleType != 4 && First<CParticleModificatorVelocityTurbulize>() is CParticleModificatorVelocityTurbulize turbulence)
        { updater.TurbulenceNoiseInterval = turbulence.NoiseInterval; updater.TurbulenceDuration = turbulence.Duration; }
        if (First<CParticleModificatorNoise>() is CParticleModificatorNoise noise)
            updater.NoiseType = (byte)((ENoiseType)noise.NoiseType switch { ENoiseType.NT_Simplex2D => 1, ENoiseType.NT_Simplex3D => 2, _ => 0 });
        if (First<CParticleInitializerColor>() is CParticleInitializerColor color && color.Color?.Chunk is CEvaluatorColorRandom randomColor)
            updater.RandomPerChannel = randomColor.RandomPerChannel;
        // Events (measured on the game's 195 v12 emitters with one; 192 agree, the other 3 are
        // stale cooks): a generator sets the bit of its type (Death 1, OverLife 2, OverDistance 4,
        // Collision 8, Any 15 = all four, PlayOneShotSoundOnSpawn 256) and gives its name, frequency
        // and probability; a receiver spawning particles sets 0xF0 and gives its name. Forms the
        // game never has (two event modules, a generator with a receiver, decal spawns) are refused.
        var events = modules.OfType<IParticleEvent>().ToList();
        if (events.Count > 1) Refuse("more than one event module (not observed in game data)");
        ushort eventMask = 0;
        if (events.FirstOrDefault() is CParticleEventGenerator generator)
        {
            eventMask = (EParticleEventType)generator.EvtType switch
            {
                EParticleEventType.PET_Death => 1, EParticleEventType.PET_OverLife => 2, EParticleEventType.PET_OverDistance => 4, EParticleEventType.PET_Collision => 8,
                EParticleEventType.PET_Any => 15, EParticleEventType.PET_PlayOneShotSoundOnSpawn => 256, _ => 0
            };
            if (eventMask == 0) Refuse("unknown particle event type");
            updater.EventGenerate = generator.EventName; updater.EventFrequency = generator.Frequency; updater.EventProbability = generator.Probability;
        }
        else if (events.FirstOrDefault() is CParticleEventReceiverSpawn receiver)
        {
            if ((EParticleEventSpawnObject)receiver.SpawnObject != EParticleEventSpawnObject.PESO_Particle) Refuse("event receiver spawning decals (not observed in game data)");
            eventMask = 0xF0;
            updater.EventReceive = receiver.EventName; updater.EventFrequency = 1; updater.EventProbability = 1;
        }
        else if (events.Count > 0) Refuse("unknown event module " + events[0].GetType().Name);
        info.EventSetMask = eventMask;

        var blob = new rendRenderParticleBlob
        {
            Header = new rendRenderParticleBlobHeader { Version = Version, EmitterInfo = info },
            UpdaterData = updater,
            GpuSimShaders = new rendEmitterSimulationShaders()
        };
        return new ParticleBlobEncoding { Blob = blob, Refusals = refusals, Initializers = init, Modifiers = mod };
    }

    // The emitter's volumetric color, except its default white, which the game's blobs hold as
    // (0, 0, 0, 0) as WolvenKit reads them (12,053 v12 emitters, volumetric on or off:
    // the cooker leaves the default out); any other color is copied.
    private static HDRColor VolumetricColor(HDRColor? c) =>
        c is null || (c.Red == 1f && c.Green == 1f && c.Blue == 1f && c.Alpha == 1f) ? new HDRColor { Red = 0, Green = 0, Blue = 0, Alpha = 0 } : new HDRColor { Red = c.Red, Green = c.Green, Blue = c.Blue, Alpha = c.Alpha };

    private static string Short(string type) => type.Replace("CParticleInitializer", "I.").Replace("CParticleModificator", "M.");

    private static string Unknown(IParticleModule m) => m switch
    {
        CParticleModificatorTargetNode => " (modifier bit 23?)",
        CParticleModificatorVectorFieldAttractor => " (modifier bit 29?)",
        _ => " (no bit known)"
    };
}

// What ParticleBlobWriter.Encode made of an emitter. Refusals empty: the blob can be exported.
public sealed class ParticleBlobEncoding
{
    public required rendRenderParticleBlob Blob { get; init; }
    public required IReadOnlyList<string> Refusals { get; init; }
    // The blocks of UpdaterData.Data in their order (initializers, then modifiers), with the
    // bit each one sets and the module it comes from.
    public required IReadOnlyList<ParticleBlobBlock> Initializers { get; init; }
    public required IReadOnlyList<ParticleBlobBlock> Modifiers { get; init; }
    public bool Encodable => Refusals.Count == 0;
}

public sealed record ParticleBlobBlock(int Bit, byte[] Data, IParticleModule Module);
