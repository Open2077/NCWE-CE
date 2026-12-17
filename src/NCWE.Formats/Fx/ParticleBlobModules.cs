// SPDX-License-Identifier: GPL-3.0-only
using WolvenKit.RED4.Types;
using static NCWE.Formats.Fx.ParticleBlobEvaluators;
using static WolvenKit.RED4.Types.Enums;

namespace NCWE.Formats.Fx;

// The two bit tables of the cooked blob (docs/particle-blob.md, "Initializer bits" and "Modifier
// bits"): for one enabled module, the bits it sets and the block each bit reads from Data.
internal static class ParticleBlobModules
{
    // Order in which the runtime calls the modifier functions, each reading its block at a running
    // offset (0x41826c): Data must be laid out in this order. Initializers run in bit order.
    public static readonly int[] ModifierOrder = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 14, 15, 16, 12, 13, 18, 19, 20, 21, 23, 22, 24, 25, 26, 27, 28, 29, 30, 31, 32, 33, 34];

    private static IEvaluator Ev(IRedBaseHandle? handle, string module, string property) =>
        handle?.GetValue() as IEvaluator ?? throw new ParticleBlobRefusal($"{module}.{property}: no evaluator");

    private static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();
    private static byte[] U8(bool value) => [value ? (byte)1 : (byte)0];
    private static byte[] F32(params float[] values) { var b = new ParticleBlobBytes(); foreach (float v in values) b.F32(v); return b.ToArray(); }

    // Initializer side: (bit, block) pairs; empty when the module adds nothing there (or is dropped
    // for this particle type); null for an initializer class the table does not know.
    public static (int Bit, byte[] Data)[]? Initializer(IParticleModule m, int particleType)
    {
        bool mesh = particleType == 4;
        switch (m)
        {
            // 2D rotations: billboard-family particles only; 3D rotations: mesh particles only (measured).
            case CParticleInitializerRotation or CParticleInitializerRotationRate when particleType != 0: return [];
            case CParticleInitializerRotation3D or CParticleInitializerRotationRate3D when !mesh: return [];
            case CParticleInitializerAlpha a: { var e = Ev(a.Alpha, "Alpha", "alpha"); return [(IsRandom(e) ? 1 : 0, Block(e, 1))]; }
            case CParticleInitializerColor c: { var e = Ev(c.Color, "Color", "color"); return [(IsRandom(e) ? 3 : 2, Block(e, 3))]; }
            case CParticleInitializerLifeTime l: { var e = Ev(l.LifeTime, "LifeTime", "lifeTime"); return [(IsRandom(e) ? 5 : 4, Block(e, 1))]; }
            case CParticleInitializerPosition p: { var e = Ev(p.Position, "Position", "position"); return [(IsRandom(e) ? 7 : 6, Concat(Block(e, 3), F32(p.Offset)))]; }
            case CParticleInitializerRotation r: { var e = Ev(r.Rotation, "Rotation", "rotation"); return [(IsRandom(e) ? 9 : 8, Block(e, 1))]; }
            case CParticleInitializerRotation3D r: { var e = Ev(r.Rotation, "Rotation3D", "rotation"); return [(IsRandom(e) ? 11 : 10, Block(e, 3))]; }
            case CParticleInitializerRotationRate r: { var e = Ev(r.RotationRate, "RotationRate", "rotationRate"); return [(IsRandom(e) ? 13 : 12, Block(e, 1))]; }
            case CParticleInitializerRotationRate3D r: { var e = Ev(r.RotationRate, "RotationRate3D", "rotationRate"); return [(IsRandom(e) ? 15 : 14, Block(e, 3))]; }
            case CParticleInitializerSize s:
            {
                var e = Ev(s.Size, "Size", "size"); bool random = IsRandom(e);
                var b = Block(e, mesh ? 3 : 2, s.Scale);
                if (random) b = Concat(b, [(byte)LockByte(e)]);
                return [(mesh ? (random ? 19 : 18) : (random ? 17 : 16), b)];
            }
            case CParticleInitializerSpawnBox s: return [(20, Concat(Block(Ev(s.Extents, "SpawnBox", "extents"), 3), U8(s.WorldSpace), U8(s.SurfaceOnly)))];
            case CParticleInitializerSpawnCircle s:
            {
                // surfaceOnly, three floats (0 in every game file: all have an identity spawnToLocal; its W row, hypothesis), worldSpace.
                var w = s.SpawnToLocal?.W;
                return [(21, Concat(Block(Ev(s.OuterRadius, "SpawnCircle", "outerRadius"), 1), Block(Ev(s.InnerRadius, "SpawnCircle", "innerRadius"), 1), U8(s.SurfaceOnly),
                    w is null ? F32(0, 0, 0) : F32(w.X, w.Y, w.Z), U8(s.WorldSpace)))];
            }
            case CParticleInitializerSpawnSphere s:
                return [(22, Concat(U8(s.SpawnPositiveX), U8(s.SpawnNegativeX), U8(s.SpawnPositiveY), U8(s.SpawnNegativeY), U8(s.SpawnPositiveZ), U8(s.SpawnNegativeZ), U8(s.WorldSpace),
                    Block(Ev(s.OuterRadius, "SpawnSphere", "outerRadius"), 1), Block(Ev(s.InnerRadius, "SpawnSphere", "innerRadius"), 1), Block(Ev(s.ForceScale, "SpawnSphere", "forceScale"), 1),
                    U8(s.SurfaceOnly), U8(s.Velocity)))];
            case CParticleInitializerVelocity v: { var e = Ev(v.Velocity, "Velocity", "velocity"); return [(IsRandom(e) ? 24 : 23, Concat(Block(e, 3, v.Scale), U8(v.WorldSpace)))]; }
            case CParticleInitializerVelocityInherit v: { var e = Ev(v.Scale, "VelocityInherit", "scale"); return [(IsRandom(e) ? 26 : 25, Block(e, 1))]; }
            case CParticleInitializerVelocitySpread v: return [(27, Concat(Block(Ev(v.Scale, "VelocitySpread", "scale"), 1), U8(v.ConserveMomentum)))];
            // Modifiers that also set an initializer bit, with no data.
            case CParticleModificatorTextureAnimation t: return [(IsRandom(t.InitialFrame?.GetValue() as IEvaluator) ? 29 : 28, [])];
            case CParticleModificatorCollision: return [(30, [])];
            case IParticleModificator: return [];
            default: return null;
        }
    }

    // Modifier side: same contract.
    public static (int Bit, byte[] Data)[]? Modifier(IParticleModule m, int particleType)
    {
        bool mesh = particleType == 4;
        switch (m)
        {
            case IParticleInitializer when m is not IParticleModificator: return [];
            case CParticleModificatorVelocityTurbulize or CParticleModificatorOrbit when mesh: return [];   // not simulated for mesh particles
            case CParticleModificatorRotationOverLife or CParticleModificatorRotationRateOverLife when particleType != 0: return [];
            case CParticleModificatorRotation3DOverLife or CParticleModificatorRotationRate3DOverLife when !mesh: return [];
            case CParticleModificatorVelocityOverLife v: return [(v.Modulate ? 1 : 0, Block(Ev(v.Velocity, "VelocityOverLife", "velocity"), 3, v.Scale))];
            case CParticleModificatorAcceleration a: return [(a.WorldSpace ? 3 : 2, Concat(Block(Ev(a.Direction, "Acceleration", "direction"), 3), Block(Ev(a.Scale, "Acceleration", "scale"), 1)))];
            case CParticleModificatorAlphaOverLife a: return [(a.Modulate ? 5 : 4, Block(Ev(a.Alpha, "AlphaOverLife", "alpha"), 1))];
            case CParticleModificatorColorOverLife c: return [(c.Modulate ? 7 : 6, Block(Ev(c.Color, "ColorOverLife", "color"), 3))];
            case CParticleModificatorRotationOverLife r: return [(r.Modulate ? 9 : 8, Block(Ev(r.Rotation, "RotationOverLife", "rotation"), 1))];
            case CParticleModificatorRotationRateOverLife r: return [(r.Modulate ? 11 : 10, Block(Ev(r.RotationRate, "RotationRateOverLife", "rotationRate"), 1))];
            case CParticleModificatorSizeOverLife s: return [(mesh ? (s.Modulate ? 19 : 18) : (s.Modulate ? 13 : 12), Block(Ev(s.Size, "SizeOverLife", "size"), mesh ? 3 : 2, s.Scale))];
            case CParticleModificatorRotation3DOverLife r: return [(r.Modulate ? 15 : 14, Block(Ev(r.Rotation, "Rotation3DOverLife", "rotation"), 3))];
            case CParticleModificatorRotationRate3DOverLife r: return [(16, Block(Ev(r.RotationRate, "RotationRate3DOverLife", "rotationRate"), 3))];
            case CParticleModificatorTextureAnimation t:
            {
                var speed = Ev(t.AnimationSpeed, "TextureAnimation", "animationSpeed");
                bool lifeTime = (ETextureAnimationMode)t.AnimationMode == ETextureAnimationMode.TAM_LifeTime;
                return [(lifeTime ? 21 : 20, Concat(Block(speed, 1), U8(lifeTime && speed is CEvaluatorFloatCurve)))];
            }
            case CParticleModificatorTarget t:
                return [(22, Concat(Block(Ev(t.Position, "Target", "position"), 3), Block(Ev(t.ForceScale, "Target", "forceScale"), 1), Block(Ev(t.KillRadius, "Target", "killRadius"), 1), F32(t.MaxForce)))];
            case CParticleModificatorVelocityTurbulize v: return [(24, Concat(Block(Ev(v.TimelifeLimit, "VelocityTurbulize", "timelifeLimit"), 1), Block(Ev(v.Scale, "VelocityTurbulize", "scale"), 3), U8(v.WorldSpace)))];
            case CParticleModificatorAlphaOverEffect: return [(25, [])];
            case CParticleModificatorCollision: return [(26, [])];
            case CParticleModificatorAlphaByDistance a:
            {
                var n = a.NearBlendDistance; var f = a.FarBlendDistance;
                return [(27, F32(n?.X ?? 0, n?.Y ?? 0, f?.X ?? 0, f?.Y ?? 0))];
            }
            case CParticleModificatorNoise n:
            {
                var c = n.ChangeRate;
                return [(28, Concat(Block(Ev(n.Amplitude, "Noise", "amplitude"), 3), Block(Ev(n.Offset, "Noise", "offset"), 3), Block(Ev(n.Frequency, "Noise", "frequency"), 3),
                    c is null ? F32(0, 0, 0) : F32(c.X, c.Y, c.Z), U8(n.ApplyToPosition), U8(n.WorldSpaceOffset)))];
            }
            case CParticleModificatorForce f:
            {
                var p = f.Pivot; float r = f.Radius;
                return [(30, Concat(p is null ? F32(0, 0, 0) : F32(p.X, p.Y, p.Z), F32(r * r), Block(Ev(f.Scale, "Force", "scale"), 1), Block(Ev(f.Damp, "Force", "damp"), 3)))];
            }
            case CParticleModificatorOrbit o: return [(31, Orbit(o))];
            case CParticleModificatorDrag d: return [(32, Concat(F32(d.Scale), Block(Ev(d.DragCoefficient, "Drag", "dragCoefficient"), 1)))];
            case CParticleModificatorSizeByDistance s:
                return [(mesh ? 34 : 33, Concat(Block(Ev(s.NearDistanceRangeStart, "SizeByDistance", "nearDistanceRangeStart"), 1), Block(Ev(s.NearDistanceRangeEnd, "SizeByDistance", "nearDistanceRangeEnd"), 1),
                    Block(Ev(s.NearDistanceSizeMultiplier, "SizeByDistance", "nearDistanceSizeMultiplier"), 1), Block(Ev(s.FarDistanceRangeStart, "SizeByDistance", "farDistanceRangeStart"), 1),
                    Block(Ev(s.FarDistanceRangeEnd, "SizeByDistance", "farDistanceRangeEnd"), 1), Block(Ev(s.FarDistanceSizeMultiplier, "SizeByDistance", "farDistanceSizeMultiplier"), 1)))];
            case IParticleModificator: return null;
            default: return [];
        }
    }

    // Orbit: three n = 2 blocks of (base, range) rows, value = base + random · range. Offsets are
    // halved; frequency and phase in radians, z turning the other way; the phase gets π/2 on z, and
    // on x when the frequency's x is not 0 (the rule that fits 47 of the game's modules).
    private static byte[] Orbit(CParticleModificatorOrbit o)
    {
        float[][] LoHi(IRedBaseHandle? handle, string property)
        {
            var e = Ev(handle, "Orbit", property);
            if (IsCurve(e)) throw new ParticleBlobRefusal("Orbit with a curve (not decoded)");
            var rows = Rows(e, 3);
            if (rows.Length != 2) throw new ParticleBlobRefusal("Orbit with a curve (not decoded)");
            return rows;
        }
        float tau = (float)(2 * Math.PI), halfPi = (float)(Math.PI / 2);
        float[] k = [tau, tau, -tau];
        var off = LoHi(o.Offset, "offset"); var fq = LoHi(o.Frequency, "frequency"); var ph = LoHi(o.Phase, "phase");
        static float[] BaseRange(float[] lo, float[] hi, float[] ks, float[]? add)
        {
            var r = new float[6];
            for (int i = 0; i < 3; i++)
            {
                float a = lo[i] * ks[i], b = hi[i] * ks[i];
                if (add is not null) { a += add[i]; b += add[i]; }
                r[i] = a; r[3 + i] = b - a;
            }
            return r;
        }
        var offset = BaseRange(off[0], off[1], [0.5f, 0.5f, 0.5f], null);
        var frequency = BaseRange(fq[0], fq[1], k, null);
        bool shiftX = fq[0][0] != 0 || fq[1][0] != 0;
        var phase = BaseRange(ph[0], ph[1], k, [shiftX ? halfPi : 0f, 0f, halfPi]);
        var b = new ParticleBlobBytes();
        foreach (var v in new[] { offset, frequency, phase }) { b.U16(2).U16(28); foreach (float x in v) b.F32(x); }
        return b.U8(o.OverridePosition).ToArray();
    }
}
