// SPDX-License-Identifier: GPL-3.0-only
using NCWE.Core.Fx;
using WolvenKit.RED4.Types;
using RedVector2 = WolvenKit.RED4.Types.Vector2;
using RedVector3 = WolvenKit.RED4.Types.Vector3;
using RedVector4 = WolvenKit.RED4.Types.Vector4;
using Vector4 = System.Numerics.Vector4;

namespace NCWE.Formats.Fx;

// The particle modules and evaluators of an emitter as the game's files hold them: the inverse of
// ParticleReader's Module/Float/Vector/Color, so that reading what is written gives back the same
// FxModule and FxValue (curves keyed linearly, colours as CColor bytes or HDR curves).
public static class VfxResourceModules
{
    // --- Evaluators ------------------------------------------------------------------------------

    public static IEvaluatorFloat Float(FxValue v)
    {
        switch (v.Kind)
        {
            case FxValue.Mode.Random: return new CEvaluatorFloatRandomUniform { Min = v.A.X, Max = v.B.X };
            case FxValue.Mode.StartEnd: return new CEvaluatorFloatStartEnd { Start = v.A.X, End = v.B.X };
            case FxValue.Mode.Curve:
            {
                var keys = Keys(v, 1);
                if (keys.Count == 0) return new CEvaluatorFloatConst { Value = 0 };
                var curve = new CLegacySingleChannelCurve<CFloat> { InterpolationType = Enums.EInterpolationType.Linear, LinkType = Enums.ESegmentsLinkType.ESLT_Normal };
                foreach (var (time, value) in keys) curve.Add(time, value.X);
                return new CEvaluatorFloatCurve { Curves = curve, NumberOfCurveSamples = Samples(keys) };
            }
            default: return new CEvaluatorFloatConst { Value = v.A.X };
        }
    }

    public static IEvaluatorVector Vector(FxValue v)
    {
        IEvaluatorVector e;
        switch (v.Kind)
        {
            case FxValue.Mode.Random:
                // One draw for every channel (PerChannel off) is every axis locked to the first.
                bool all = !v.PerChannel;
                e = new CEvaluatorVectorRandomUniform { Min = V(v.A), Max = V(v.B), LockX = all || v.LockX, LockY = all || v.LockY, LockZ = all || v.LockZ, LockW = all || v.LockW };
                break;
            case FxValue.Mode.StartEnd: e = new CEvaluatorVectorStartEnd { Start = V(v.A), End = V(v.B) }; break;
            case FxValue.Mode.Curve:
            {
                var keys = Keys(v, 4);
                if (keys.Count == 0) { e = new CEvaluatorVectorConst { Value = V(Vector4.Zero) }; break; }
                var curve = new CLegacySingleChannelCurve<RedVector4> { InterpolationType = Enums.EInterpolationType.Linear, LinkType = Enums.ESegmentsLinkType.ESLT_Normal };
                foreach (var (time, value) in keys) curve.Add(time, V(value));
                e = new CEvaluatorVectorCurve { Curves = curve, NumberOfCurveSamples = Samples(keys) };
                break;
            }
            default: e = new CEvaluatorVectorConst { Value = V(v.A) }; break;
        }
        e.FreeAxes = Math.Clamp(v.FreeAxes, 1, 4) switch { 1 => Enums.EFreeVectorAxes.FVA_One, 2 => Enums.EFreeVectorAxes.FVA_Two, 3 => Enums.EFreeVectorAxes.FVA_Three, _ => Enums.EFreeVectorAxes.FVA_Four };
        e.Spill = v.Spill;
        return e;
    }

    // Colours 0..1 per channel as the game's bytes; a colour beyond 1 (HDR) as a keyed curve of
    // floats, which the reader takes as they are (a constant: one key; a ramp: two). A random
    // draw has no HDR form: clamped.
    public static IEvaluatorColor Color(FxValue v, Action<string>? note = null, string where = "")
    {
        // Colour evaluators have no free axes: a value authored for fewer channels (one number
        // for the whole colour) is written with its spill done.
        var a = Spilled(v.A, v); var b = Spilled(v.B, v);
        switch (v.Kind)
        {
            case FxValue.Mode.Random:
            {
                if (!InRange(a) || !InRange(b)) note?.Invoke($"{where}: a random colour beyond 0..1 (HDR) is clamped to 0..1 (CEvaluatorColorRandom holds bytes).");
                // One draw for the colour: not per channel, all channels locked together, or one free axis spilled.
                bool perChannel = v.PerChannel && !(v.LockX && v.LockY && v.LockZ) && !(v.Spill && v.FreeAxes <= 1);
                if (perChannel && (v.LockX || v.LockY || v.LockZ))
                    note?.Invoke($"{where}: a random colour with some channels locked together is drawn per channel (the game's colours lock all or none).");
                return new CEvaluatorColorRandom { Min = Byte(a), Max = Byte(b), RandomPerChannel = perChannel };
            }
            case FxValue.Mode.StartEnd:
                if (InRange(a) && InRange(b)) return new CEvaluatorColorStartEnd { Start = Byte(a), End = Byte(b) };
                return ColorCurve([(0, a), (1, b)]);
            case FxValue.Mode.Curve:
            {
                var keys = Keys(v, 4).Select(k => (k.Time, Spilled(k.Value, v))).ToList();
                return keys.Count == 0 ? new CEvaluatorColorConst { Value = Byte(Vector4.One) } : ColorCurve(keys);
            }
            default:
                return InRange(a) ? new CEvaluatorColorConst { Value = Byte(a) } : ColorCurve([(0, a)]);
        }
    }

    private static Vector4 Spilled(Vector4 c, FxValue v)
    {
        if (!v.Spill || v.FreeAxes >= 4) return c;
        float last = v.FreeAxes <= 1 ? c.X : v.FreeAxes == 2 ? c.Y : c.Z;
        if (v.FreeAxes <= 1) c.Y = last;
        if (v.FreeAxes <= 2) c.Z = last;
        c.W = last;
        return c;
    }

    private static CEvaluatorColorCurve ColorCurve(List<(float Time, Vector4 Value)> keys)
    {
        var curve = new CLegacySingleChannelCurve<RedVector4> { InterpolationType = Enums.EInterpolationType.Linear, LinkType = Enums.ESegmentsLinkType.ESLT_Normal };
        // Only red, green and blue reach the particles; the game's colour curves keep their alpha at 1 or with the others.
        foreach (var (time, value) in keys) curve.Add(time, new RedVector4 { X = value.X, Y = value.Y, Z = value.Z, W = 1 });
        return new CEvaluatorColorCurve { Curves = curve, NumberOfCurveSamples = Samples(keys) };
    }

    // Colour channels in 0..1 (red, green, blue: alpha is not read from colour evaluators).
    private static bool InRange(Vector4 c) => c.X is >= 0 and <= 1 && c.Y is >= 0 and <= 1 && c.Z is >= 0 and <= 1;

    // Colour evaluators carry an opaque alpha, as the game's do.
    public static CColor Byte(Vector4 c) => new() { Red = B(c.X), Green = B(c.Y), Blue = B(c.Z), Alpha = 255 };
    public static CColor ByteWithAlpha(Vector4 c) => new() { Red = B(c.X), Green = B(c.Y), Blue = B(c.Z), Alpha = B(c.W) };
    private static byte B(float v) => (byte)Math.Clamp(MathF.Round((float.IsFinite(v) ? v : 0) * 255), 0, 255);

    public static RedVector4 V(Vector4 v) => new() { X = v.X, Y = v.Y, Z = v.Z, W = v.W };

    // A curve's keys on one time line: every time any channel has a key, each channel sampled
    // there (exact for straight segments), in time order, times kept to 0..1 order as authored.
    internal static List<(float Time, Vector4 Value)> Keys(FxValue v, int channels)
    {
        var result = new List<(float, Vector4)>();
        if (v.Times.Length == 0 || v.Values.Length == 0) return result;
        int used = Math.Min(channels, v.Times.Length);
        var times = new SortedSet<float>();
        for (int c = 0; c < used; c++)
            foreach (float t in v.Times[c]) if (float.IsFinite(t)) times.Add(t);
        if (times.Count > 4096) return result;
        // The value's own channels, without the spill of its free axes (the evaluator spills them again).
        var raw = new FxValue { Kind = FxValue.Mode.Curve, Times = v.Times, Values = v.Values, Spill = false };
        foreach (float t in times) result.Add((t, raw.Evaluate(t, default)));
        return result;
    }

    // Samples of the table the game bakes a curve into: enough for the closest two keys.
    private static uint Samples(List<(float Time, Vector4 Value)> keys)
    {
        float closest = 1;
        for (int i = 1; i < keys.Count; i++) if (keys[i].Time - keys[i - 1].Time > 1e-6f) closest = MathF.Min(closest, keys[i].Time - keys[i - 1].Time);
        foreach (uint n in (uint[])[16, 32, 64, 128]) if (1f / (n - 1) <= closest + 1e-6f) return n;
        return 128;
    }

    // --- Modules ---------------------------------------------------------------------------------

    private static CHandle<IEvaluatorFloat> HF(FxValue v) => new(Float(v));
    private static CHandle<IEvaluatorFloat> HF(float v) => new(new CEvaluatorFloatConst { Value = v });
    private static CHandle<IEvaluatorVector> HV(FxValue v) => new(Vector(v));

    // The game module for a module of the simulation, or null for a kind the game files do not get from here.
    public static IParticleModule? Module(FxModule m, Action<string>? note = null, string where = "")
    {
        IParticleModule? module = m.Kind switch
        {
            FxModuleKind.LifeTime => new CParticleInitializerLifeTime { LifeTime = HF(m.A) },
            FxModuleKind.Position => new CParticleInitializerPosition { Position = HV(m.A), WorldSpace = m.WorldSpace },
            FxModuleKind.SpawnBox => new CParticleInitializerSpawnBox { Extents = HV(m.A), SurfaceOnly = m.SurfaceOnly, WorldSpace = m.WorldSpace },
            FxModuleKind.SpawnSphere => new CParticleInitializerSpawnSphere
            {
                InnerRadius = HF(m.A), OuterRadius = HF(m.B), ForceScale = HF(m.C), SurfaceOnly = m.SurfaceOnly, WorldSpace = m.WorldSpace, Velocity = m.Outward,
                SpawnPositiveX = (m.Sides & 1) != 0, SpawnNegativeX = (m.Sides & 2) != 0, SpawnPositiveY = (m.Sides & 4) != 0,
                SpawnNegativeY = (m.Sides & 8) != 0, SpawnPositiveZ = (m.Sides & 16) != 0, SpawnNegativeZ = (m.Sides & 32) != 0
            },
            FxModuleKind.SpawnCircle => new CParticleInitializerSpawnCircle
            {
                InnerRadius = HF(m.A), OuterRadius = HF(m.B), SurfaceOnly = m.SurfaceOnly, WorldSpace = m.WorldSpace,
                SpawnToLocal = new CMatrix
                {
                    X = new RedVector4 { X = m.Frame.M11, Y = m.Frame.M12, Z = m.Frame.M13, W = 0 }, Y = new RedVector4 { X = m.Frame.M21, Y = m.Frame.M22, Z = m.Frame.M23, W = 0 },
                    Z = new RedVector4 { X = m.Frame.M31, Y = m.Frame.M32, Z = m.Frame.M33, W = 0 }, W = new RedVector4 { X = 0, Y = 0, Z = 0, W = 1 }
                }
            },
            FxModuleKind.Velocity => new CParticleInitializerVelocity { Velocity = HV(m.A), Scale = m.Scale, WorldSpace = m.WorldSpace },
            // The editor turns the speed given so far and keeps its strength.
            FxModuleKind.VelocitySpread => new CParticleInitializerVelocitySpread { Scale = HF(m.A), ConserveMomentum = true },
            FxModuleKind.Size => new CParticleInitializerSize { Size = HV(m.A), Scale = m.Scale },
            FxModuleKind.Rotation => new CParticleInitializerRotation { Rotation = HF(m.A) },
            FxModuleKind.RotationRate => new CParticleInitializerRotationRate { RotationRate = HF(m.A) },
            FxModuleKind.Rotation3D => new CParticleInitializerRotation3D { Rotation = HV(m.A) },
            FxModuleKind.RotationRate3D => new CParticleInitializerRotationRate3D { RotationRate = HV(m.A) },
            FxModuleKind.Alpha => new CParticleInitializerAlpha { Alpha = HF(m.A) },
            FxModuleKind.Color => new CParticleInitializerColor { Color = new(Color(m.A, note, where)) },
            FxModuleKind.Acceleration => new CParticleModificatorAcceleration { Direction = HV(m.A), Scale = HF(m.B), WorldSpace = m.WorldSpace },
            FxModuleKind.Drag => new CParticleModificatorDrag { DragCoefficient = HF(m.A), Scale = m.Scale },
            FxModuleKind.VelocityOverLife => new CParticleModificatorVelocityOverLife { Velocity = HV(m.A), Scale = m.Scale, Modulate = m.Modulate, Absolute = m.Absolute },
            FxModuleKind.SizeOverLife => new CParticleModificatorSizeOverLife { Size = HV(m.A), Scale = m.Scale, Modulate = m.Modulate },
            FxModuleKind.AlphaOverLife => new CParticleModificatorAlphaOverLife { Alpha = HF(m.A), Modulate = m.Modulate },
            FxModuleKind.ColorOverLife => new CParticleModificatorColorOverLife { Color = new(Color(m.A, note, where)), Modulate = m.Modulate },
            FxModuleKind.RotationOverLife => new CParticleModificatorRotationOverLife { Rotation = HF(m.A), Modulate = m.Modulate },
            FxModuleKind.RotationRateOverLife => new CParticleModificatorRotationRateOverLife { RotationRate = HF(m.A), Modulate = m.Modulate },
            FxModuleKind.Rotation3DOverLife => new CParticleModificatorRotation3DOverLife { Rotation = HV(m.A), Modulate = m.Modulate },
            FxModuleKind.RotationRate3DOverLife => new CParticleModificatorRotationRate3DOverLife { RotationRate = HV(m.A) },
            FxModuleKind.TextureAnimation => new CParticleModificatorTextureAnimation
            {
                InitialFrame = HF(m.A), AnimationSpeed = HF(m.B), AnimationMode = m.BySpeed ? Enums.ETextureAnimationMode.TAM_Speed : Enums.ETextureAnimationMode.TAM_LifeTime
            },
            FxModuleKind.AlphaByDistance => new CParticleModificatorAlphaByDistance
            {
                NearBlendDistance = new RedVector2 { X = m.Distances.X, Y = m.Distances.Y }, FarBlendDistance = new RedVector2 { X = m.Distances.Z, Y = m.Distances.W }
            },
            FxModuleKind.SizeByDistance => new CParticleModificatorSizeByDistance
            {
                NearDistanceRangeStart = HF(m.Distances.X), NearDistanceRangeEnd = HF(m.Distances.Y), FarDistanceRangeStart = HF(m.Distances.Z), FarDistanceRangeEnd = HF(m.Distances.W),
                NearDistanceSizeMultiplier = HF(m.Multipliers.X), FarDistanceSizeMultiplier = HF(m.Multipliers.Y)
            },
            FxModuleKind.AlphaOverEffect => new CParticleModificatorAlphaOverEffect(),
            FxModuleKind.VelocityTurbulize => new CParticleModificatorVelocityTurbulize { Scale = HV(m.A), TimelifeLimit = HF(m.B), NoiseInterval = m.Interval, Duration = m.Duration, WorldSpace = m.WorldSpace },
            FxModuleKind.Noise => new CParticleModificatorNoise
            {
                Amplitude = HV(m.A), Frequency = HV(m.B), Offset = HV(m.C), ApplyToPosition = m.ToPosition,
                ChangeRate = new RedVector3 { X = m.Interval, Y = m.Interval, Z = m.Interval }
            },
            _ => null
        };
        if (module is null) { note?.Invoke($"{where}: the {m.Kind} module is not written (no game form from the editor)."); return null; }
        var (name, group) = Label(m.Kind);
        module.EditorName = name; module.EditorGroup = group; module.IsEnabled = true;
        // Initializers draw at random from their seed (modificators keep 0, as the game's).
        if (module is IParticleInitializer init and not IParticleModificator) init.Seed = m.Seed;
        return module;
    }

    // The names and groups the game's own editor gives its modules.
    private static (string Name, string Group) Label(FxModuleKind kind) => kind switch
    {
        FxModuleKind.LifeTime => ("Life time", "Default"),
        FxModuleKind.Position => ("Initial position", "Location"),
        FxModuleKind.SpawnBox => ("Spawn box", "Location"),
        FxModuleKind.SpawnSphere => ("Spawn sphere", "Location"),
        FxModuleKind.SpawnCircle => ("Spawn circle", "Deprecated"),
        FxModuleKind.Velocity => ("Initial velocity", "Velocity"),
        FxModuleKind.VelocitySpread => ("Velocity spread", "Velocity"),
        FxModuleKind.Size => ("Initial size", "Size"),
        FxModuleKind.Rotation => ("Inital rotation", "Rotation"),
        FxModuleKind.RotationRate => ("Inital rotation rate", "Rotation"),
        FxModuleKind.Rotation3D => ("Initial rotation 3D", "Rotation"),
        FxModuleKind.RotationRate3D => ("Initial rotation rate 3D", "Rotation"),
        FxModuleKind.Alpha => ("Initial alpha", "Material"),
        FxModuleKind.Color => ("Initial color", "Material"),
        FxModuleKind.Acceleration => ("Acceleration", "Velocity"),
        FxModuleKind.Drag => ("Drag", ""),
        FxModuleKind.VelocityOverLife => ("Velocity over life", "Velocity"),
        FxModuleKind.SizeOverLife => ("Size over life", "Size"),
        FxModuleKind.AlphaOverLife => ("Alpha over life", "Material"),
        FxModuleKind.ColorOverLife => ("Color over life", "Material"),
        FxModuleKind.RotationOverLife => ("Rotation over life", "Rotation"),
        FxModuleKind.RotationRateOverLife => ("Rotation rate over life", "Rotation"),
        FxModuleKind.Rotation3DOverLife => ("Rotation 3D over life", "Rotation"),
        FxModuleKind.RotationRate3DOverLife => ("Rotation rate 3D over life", "Rotation"),
        FxModuleKind.TextureAnimation => ("Texture animation", "Material"),
        FxModuleKind.AlphaByDistance => ("Alpha by distance", "Material"),
        FxModuleKind.SizeByDistance => ("Size by distance", "Size"),
        FxModuleKind.AlphaOverEffect => ("Effect alpha", "Material"),
        FxModuleKind.VelocityTurbulize => ("Turbulence", "Velocity"),
        FxModuleKind.Noise => ("Noise", "Position"),
        _ => (kind.ToString(), "")
    };

    // --- Drawers ---------------------------------------------------------------------------------

    public static IParticleDrawer Drawer(FxEmitter e)
    {
        IParticleDrawer d = e.Drawer switch
        {
            FxDrawer.MotionBlur => new CParticleDrawerMotionBlur { StretchPerVelocity = e.StretchPerVelocity },
            FxDrawer.EmitterOrientation => new CParticleDrawerEmitterOrientation { CoordinateSystem = new EulerAngles { Pitch = e.Orientation.X, Yaw = e.Orientation.Y, Roll = e.Orientation.Z } },
            FxDrawer.Mesh => Mesh(e),
            FxDrawer.Screen => new CParticleDrawerScreen(),
            FxDrawer.SphereAligned => new CParticleDrawerSphereAligned(),
            // Trails and beams with the settings most of the game's have.
            FxDrawer.Trail => new CParticleDrawerTrail { TexturesPerUnit = e.TexturesPerUnit, MinSegmentsPer360Degrees = 40, RibbonTesselationDelta = 10 },
            FxDrawer.FacingTrail => new CParticleDrawerFacingTrail { TexturesPerUnit = e.TexturesPerUnit, MinSegmentsPer360Degrees = 40, RibbonTesselationDelta = 10 },
            FxDrawer.Beam => new CParticleDrawerBeam { TexturesPerUnit = e.TexturesPerUnit, NumSegments = 10 },
            FxDrawer.FacingBeam => new CParticleDrawerFacingBeam { TexturesPerUnit = e.TexturesPerUnit, NumSegments = 10 },
            _ => new CParticleDrawerBillboard()
        };
        d.PivotOffset = e.PivotOffset;
        return d;
    }

    private static CParticleDrawerMesh Mesh(FxEmitter e)
    {
        var d = new CParticleDrawerMesh
        {
            OrientationMode = e.MeshOrientation switch
            {
                FxMeshOrientation.MovementDirection => Enums.EMeshParticleOrientationMode.MPOM_MovementDirection,
                FxMeshOrientation.NoRotation => Enums.EMeshParticleOrientationMode.MPOM_NoRotation,
                _ => Enums.EMeshParticleOrientationMode.MPOM_Normal
            }
        };
        foreach (var mesh in e.Meshes) d.Meshes.Add(new CResourceReference<CMesh>(mesh));
        return d;
    }
}
