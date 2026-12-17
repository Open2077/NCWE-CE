// SPDX-License-Identifier: GPL-3.0-only
using NCWE.Core;
using NCWE.Core.Fx;
using NCWE.Formats.CustomMeshes;
using WolvenKit.RED4.Types;
using RedVector3 = WolvenKit.RED4.Types.Vector3;
using RedVector4 = WolvenKit.RED4.Types.Vector4;

namespace NCWE.Formats.Fx;

// The game files of an effect of the VFX library: ncwe\vfx\<id>\<id>.particle (CParticleSystem: each
// emitter's modules, drawer, local material instance and cooked blob), ncwe\vfx\<id>\<id>.effect
// (worldEffect: the particle item, lights, sounds, loop) and the pictures of the library it names
// (ncwe\vfx\textures\<name>.xbm). What is written is what the editor plays (VfxCompiler.ToSystem
// and ToEffect), in the shapes the game's own files have (one detail level per emitter, the
// template's material instance, one track per item mirrored in the effect's events), so that
// ParticleReader reads it back as the same FxSystem and FxEffect.
public static class VfxResourceWriter
{
    // What the game's emitters name as their material beside the local instance (the instance's
    // base material is the template that draws them).
    public const string EmitterMaterial = @"engine\materials\particles_generic.remt";
    public const int MaxTextureSide = 2048;

    // texturePng: the PNG of a library picture by its name (VfxPaths.TextureName), null when missing.
    public static IReadOnlyList<CookedFile> Cook(VfxAsset asset, Func<string, byte[]?> texturePng, List<string>? notes = null)
    {
        ArgumentNullException.ThrowIfNull(asset); ArgumentNullException.ThrowIfNull(texturePng);
        asset = asset.Clone();
        void Note(string text) { if (notes is not null && !notes.Contains(text)) notes.Add(text); }
        if (asset.Id.Length == 0) Note("The effect has no library id: written as \"unsaved\".");
        else if (!CustomMeshPaths.IsValidId(asset.Id)) Note($"The id \"{asset.Id}\" is not a valid depot name.");

        var compiled = VfxCompiler.ToSystem(asset);
        var effect = VfxCompiler.ToEffect(asset);
        var files = new List<CookedFile>
        {
            new(compiled.Path, CustomCr2w.Write(BuildSystem(compiled, Note))),
            new(effect.Path, CustomCr2w.Write(BuildEffect(effect, asset.Id)))
        };
        if (compiled.Emitters.Length == 0) Note("No enabled emitter: the particle system is empty.");

        // The library's pictures, once each; the game's own textures are referenced as they are.
        var names = compiled.Emitters.SelectMany(e => e.Material.Textures.Values).Select(VfxPaths.TextureName).Where(n => n is not null).Select(n => n!).Distinct(StringComparer.Ordinal);
        foreach (var name in names)
        {
            var png = texturePng(name);
            if (png is null) { Note($"Picture \"{name}\" is missing from the library: {VfxPaths.Texture(name)} is referenced but not written."); continue; }
            try { files.Add(new(VfxPaths.Texture(name), CustomCr2w.Write(BuildTexture(TextureFiles.Load(png))))); }
            catch (Exception ex) when (ex is ArgumentException or InvalidDataException or NotSupportedException or SixLabors.ImageSharp.ImageFormatException)
            { Note($"Picture \"{name}\" could not be read ({ex.Message}): not written."); }
        }
        return files;
    }

    // --- Pictures --------------------------------------------------------------------------------

    // A library picture as a game texture: power-of-two sides (at most 2048), BC7 with its alpha
    // and every mip. Not gamma: the editor samples library pictures as stored (linear), so the
    // game reads the same numbers (the channels of a fire sheet are data, not colour).
    public static CBitmapTexture BuildTexture(RgbaImage image)
    {
        var texture = XbmWriter.Build(TextureFiles.Fit(image, MaxTextureSide), TextureKind.ColorAlpha);
        texture.Setup.IsGamma = false;
        return texture;
    }

    // --- Particle system -------------------------------------------------------------------------

    public static CParticleSystem BuildSystem(FxSystem system, Action<string>? note = null)
    {
        var b = system.Bounds;
        var o = new CParticleSystem
        {
            PrewarmingTime = system.Prewarm, AutoHideDistance = system.AutoHideDistance, AutoHideRange = 0, LastLODFadeoutRange = 10,
            RenderingPlane = Enums.ERenderingPlane.RPl_Scene, CookingPlatform = Enums.ECookingPlatform.PLATFORM_PC,
            BoundingBox = new Box { Min = new RedVector4 { X = b.Min.X, Y = b.Min.Y, Z = b.Min.Z, W = 1 }, Max = new RedVector4 { X = b.Max.X, Y = b.Max.Y, Z = b.Max.Z, W = 1 } }
        };
        foreach (var e in system.Emitters) o.Emitters.Add(new CHandle<CParticleEmitter>(BuildEmitter(e, system.AutoHideDistance, note)));
        return o;
    }

    public static CParticleEmitter BuildEmitter(FxEmitter e, float autoHideDistance, Action<string>? note = null)
    {
        string where = $"Emitter \"{e.Name}\"";
        if (e.Loops > sbyte.MaxValue) note?.Invoke($"{where}: {e.Loops} cycles written as {sbyte.MaxValue} (the game's limit).");
        if (e.InitialParticles > byte.MaxValue) note?.Invoke($"{where}: {e.InitialParticles} initial particles written as {byte.MaxValue} (the game's limit).");
        var emitter = new CParticleEmitter
        {
            EditorName = e.Name, IsEnabled = true,
            MaxParticles = (ushort)Math.Clamp(e.MaxParticles, 1, ushort.MaxValue), EmitterLoops = (sbyte)Math.Clamp(e.Loops, 0, sbyte.MaxValue),
            InitialParticleCount = (byte)Math.Clamp(e.InitialParticles, 0, byte.MaxValue), KeepSimulationLocal = e.Local, UseSubFrameEmission = e.SubFrameEmission,
            DiffuseWrapFactor = .65f, BackLightingFactor = .5f, RenderObjectType = Enums.ERenderObjectType.ROT_Particle,
            EnvColorGroup = Enums.EEnvColorGroup.ECG_Default, EmitterGroup = Enums.EEmitterGroup.EG_Default,
            Color = new HDRColor { Red = 1, Green = 1, Blue = 1, Alpha = 1 }, Size = 1, Density = 1, Falloff = 1, NoiseScale = 1,
            Material = new CResourceReference<IMaterial>(EmitterMaterial),
            ParticleDrawer = new CHandle<IParticleDrawer>(VfxResourceModules.Drawer(e))
        };
        foreach (var m in e.Modules)
            if (VfxResourceModules.Module(m, note, where) is { } module) emitter.Modules.Add(new CHandle<IParticleModule>(module));

        // One detail level, as most of the game's emitters have, switching where the system hides.
        var lod = new SParticleEmitterLODLevel
        {
            EmitterDurationSettings = new EmitterDurationSettings { EmitterDuration = e.Duration, EmitterDurationLow = e.DurationLow >= 0 ? e.DurationLow : 0, UseEmitterDurationRange = e.DurationLow >= 0 },
            EmitterDelaySettings = new EmitterDelaySettings { EmitterDelay = e.Delay, EmitterDelayLow = e.DelayLow >= 0 ? e.DelayLow : 0, UseEmitterDelayRange = e.DelayLow >= 0, UseEmitterDelayOnce = e.DelayOnce },
            BirthRate = new CHandle<IEvaluatorFloat>(VfxResourceModules.Float(e.BirthRate)),
            SortingMode = e.Sorted ? Enums.rendEParticleSortingMode.PSM_Regular : Enums.rendEParticleSortingMode.PSM_None,
            LodSwitchDistance = autoHideDistance, IsEnabled = true
        };
        foreach (var burst in e.Bursts)
            lod.BurstList.Add(new ParticleBurst { BurstTime = burst.Time, SpawnCount = (uint)Math.Max(0, burst.Count), SpawnTimeRange = burst.TimeRange, RepeatTime = burst.Repeat });
        emitter.Lods.Add(lod);

        emitter.LocalMaterialInstance = new CHandle<IMaterial>(MaterialInstance(e, note, where));

        // The cooked half the game plays.
        try
        {
            if (ParticleBlobWriter.CanEncode(emitter, out string reason)) emitter.RenderResourceBlob = new CHandle<IRenderResourceBlob>(ParticleBlobWriter.Build(emitter));
            else note?.Invoke($"{where}: no cooked particle blob ({reason}); the game plays the blob, not the modules.");
        }
        catch (Exception ex) when (ex is NotImplementedException or NotSupportedException or InvalidOperationException or ArgumentException)
        { emitter.RenderResourceBlob = null; note?.Invoke($"{where}: the particle blob could not be built ({ex.Message})."); }
        return emitter;
    }

    // The emitter's own instance of its template: scalars as floats, vectors as the template's
    // colours (bytes) or vectors, textures as references.
    public static CMaterialInstance MaterialInstance(FxEmitter e, Action<string>? note = null, string where = "")
    {
        var m = e.Material;
        var instance = new CMaterialInstance { BaseMaterial = new CResourceReference<IMaterial>(m.Template), ResourceVersion = 4, CookingPlatform = Enums.ECookingPlatform.PLATFORM_None };
        var scalars = new Dictionary<string, float>(m.Scalars, StringComparer.OrdinalIgnoreCase);
        var vectors = new Dictionary<string, System.Numerics.Vector4>(m.Vectors, StringComparer.OrdinalIgnoreCase);
        // particles_generic: its tint is a byte colour, and the shader draws
        // ColorMultiplier * (Color * picture)^ColorPower: a tint beyond 1 (HDR, as other engines'
        // effects have) is brought into 0..1 and its excess moved into the multiplier, which
        // draws the same.
        if (m.Shader == FxShader.Generic && vectors.TryGetValue("Color", out var tint))
        {
            float most = MathF.Max(tint.X, MathF.Max(tint.Y, tint.Z));
            if (most > 1 && float.IsFinite(most))
            {
                float power = scalars.GetValueOrDefault("ColorPower", 1);
                vectors["Color"] = new(tint.X / most, tint.Y / most, tint.Z / most, tint.W);
                scalars["ColorMultiplier"] = scalars.GetValueOrDefault("ColorMultiplier", 1) * MathF.Pow(most, power);
            }
        }
        foreach (var (key, value) in scalars.OrderBy(p => p.Key, StringComparer.Ordinal)) instance.Values.Add(new CKeyValuePair(key, (CFloat)value));
        foreach (var (key, value) in vectors.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (IsColorParameter(m.Shader, key))
            {
                if (value.X is < 0 or > 1 || value.Y is < 0 or > 1 || value.Z is < 0 or > 1 || value.W is < 0 or > 1)
                    note?.Invoke($"{where}: material colour {key} beyond 0..1 is clamped (the template takes a byte colour).");
                instance.Values.Add(new CKeyValuePair(key, VfxResourceModules.ByteWithAlpha(value)));
            }
            else instance.Values.Add(new CKeyValuePair(key, VfxResourceModules.V(value)));
        }
        foreach (var (key, path) in m.Textures.OrderBy(p => p.Key, StringComparer.Ordinal))
            if (path.Length > 0) instance.Values.Add(new CKeyValuePair(key, new CResourceReference<ITexture>(path)));
        if (m.Shader == FxShader.Unsupported) note?.Invoke($"{where}: template {m.Template} is kept with its values; the editor does not draw it.");
        return instance;
    }

    // Colour parameters of the game's particle templates (CMaterialParameterColor: bytes); the
    // others are vectors. Names counted on the game's emitters, then the catalog, then the name.
    private static readonly HashSet<string> ColorNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Albedo", "ArtifactColor", "Color", "ColorBlue", "ColorParam", "ColorThick", "ColorThin", "DarkSmoke", "DarkSmoke0", "DarkSmoke1", "EmissiveColor", "GlassSpecularColor",
        "GridColor", "LightSmoke", "LightSmoke0", "LightSmoke1", "Recolor", "ScatteringColorThick", "ScatteringColorThin", "Tint", "TintColor"
    };
    private static readonly HashSet<string> VectorNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "AlphaTexCoordSpeed", "BaseColorScale", "CoverAnimParams", "DistortTilingAndScrolling", "GlitchTexCoordSpeed", "MaskTilingAndSpeed", "MixAlpha", "NormalTilingAndScrolling",
        "RefractionTextureOffset", "RefractionTextureSpeed", "ShiftAnimParams", "ShiftCellSizeDepth", "SignalFrequencyParams", "StencilOffset", "TexCoordDistortSpeed",
        "TexCoordDtortScale", "TexCoordDtortSpeed", "TexCoordScale", "TexCoordSpeed", "VectorColor"
    };

    public static bool IsColorParameter(FxShader shader, string name)
    {
        if (ColorNames.Contains(name)) return true;
        if (VectorNames.Contains(name)) return false;
        if (VfxCatalog.MaterialParams(shader).FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } param) return param.Kind == "color";
        return (name.Contains("color", StringComparison.OrdinalIgnoreCase) || name.Contains("tint", StringComparison.OrdinalIgnoreCase)) && !name.Contains("scale", StringComparison.OrdinalIgnoreCase);
    }

    // --- Effect ----------------------------------------------------------------------------------

    public static worldEffect BuildEffect(FxEffect effect, string id = "")
    {
        var o = new worldEffect { Length = effect.Length, CookingPlatform = Enums.ECookingPlatform.PLATFORM_PC };
        var root = new effectTrackGroup();
        var ruids = new Ruids(id.Length > 0 ? id : effect.Path);
        void Track(effectTrackItem item)
        {
            item.Ruid = ruids.Next();
            var track = new effectTrack();
            track.Items.Add(new CHandle<effectTrackItem>(item));
            root.Tracks.Add(new CHandle<effectTrackBase>(track));
            // The game's effects list every item of their tracks again as events (the same items).
            o.Events.Add(new CHandle<effectTrackItem>(item));
        }
        if (effect.Loop is { } loop)
        {
            o.EffectLoops.Add(new effectLoopData { StartTime = loop.Start, EndTime = loop.End });
            Track(new effectTrackItemLoopMarker { TimeBegin = loop.Start, TimeDuration = MathF.Max(0, loop.End - loop.Start) });
        }
        foreach (var p in effect.Particles)
            Track(new effectTrackItemParticles
            {
                ParticleSystem = new CResourceReference<CParticleSystem>(p.System), TimeBegin = p.Begin,
                // To the end of the effect when the item has no length of its own (as the editor plays it).
                TimeDuration = p.Duration > 0 ? p.Duration : MathF.Max(0, effect.Length - p.Begin),
                EmissionScale = Parameter(p.EmissionScale), Alpha = Parameter(p.Alpha), Size = Parameter(p.Size), Velocity = Parameter(p.Velocity),
                SoundPositionOffset = new RedVector3(), RenderLayerMask = Enums.RenderSceneLayerMask.Default
            });
        foreach (var l in effect.Lights)
            Track(new effectTrackItemPointLight
            {
                TimeBegin = l.Begin, TimeDuration = l.Duration, Offset = new RedVector3 { X = l.Offset.X, Y = l.Offset.Y, Z = l.Offset.Z },
                Color = VfxResourceModules.Byte(new(l.Color, 1)), Radius = Parameter(l.Radius), Intensity = Parameter(l.Intensity), EV = l.Ev,
                // No tint (the game's lights leave it at zero), lighting particles and transparent surfaces as most of the game's.
                Tint = new effectEffectParameterEvaluatorColor { Evaluator = new CHandle<IEvaluatorColor>(new CEvaluatorColorConst { Value = new CColor() }) },
                EnvColorGroup = Enums.EEnvColorGroup.ECG_Default, ColorGroupSaturation = 100, UseInTransparents = true, UseInParticles = true, SceneDiffuse = true, SceneSpecular = true,
                Flicker = new rendSLightFlickering { FlickerPeriod = .2f, FlickerStrength = 0, PositionOffset = 0 }
            });
        foreach (var s in effect.Sounds)
            Track(new effectTrackItemSound
            {
                EventName = s.Event, TimeBegin = s.Begin, TimeDuration = .1f,
                RtpcValue = new CHandle<IEvaluatorFloat>(new CEvaluatorFloatConst { Value = 0 })
            });
        o.TrackRoot = new CHandle<effectTrackGroup>(root);
        return o;
    }

    private static effectEffectParameterEvaluatorFloat Parameter(FxValue v) => new() { Evaluator = new CHandle<IEvaluatorFloat>(VfxResourceModules.Float(v)) };

    // Track item ids: from the effect's id, distinct within the file, the same at every export.
    private sealed class Ruids(string seed)
    {
        private readonly HashSet<ulong> _used = [];
        private int _n;
        public CRUID Next()
        {
            while (true)
            {
                ulong v = CustomMeshInfo.Fnv1a64($"ncwe-vfx/{seed}/{_n++}") & 0x3FFF_FFFF_FFFF_FFFFUL;
                if (v != 0 && _used.Add(v)) return (CRUID)v;
            }
        }
    }
}
