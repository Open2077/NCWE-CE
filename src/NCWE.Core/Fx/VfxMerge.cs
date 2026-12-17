// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;

namespace NCWE.Core.Fx;

// Two modules of one kind in an emitter (converters of other engines' effects make them) as one,
// doing what the pair does: the game's cooked emitter has one block per module and value form, and
// two on the same one cannot be written. Initializers that set a value keep the last one (it wins
// in the simulation too); speeds, offsets, pushes and drags add up; over-life multipliers multiply
// into one curve. What cannot be joined exactly keeps the last one and says so.
public static class VfxMerge
{
    private const int CurveKeys = 16;

    public static VfxEmitter MergeDuplicates(VfxEmitter emitter, List<string>? notes = null)
    {
        var e = emitter.Clone();
        var merged = new List<VfxModule>();
        foreach (var m in e.Modules)
        {
            if (!m.Enabled) { merged.Add(m); continue; }
            int at = merged.FindIndex(x => x.Enabled && x.Kind == m.Kind);
            if (at < 0) { merged.Add(m); continue; }
            var joined = Join(merged[at], m, out string? loss);
            if (loss is not null) notes?.Add($"Emitter \"{e.Name}\": two {VfxCatalog.Module(m.Kind).Label} modules: {loss}.");
            merged[at] = joined;
        }
        e.Modules = merged;
        return e;
    }

    private static VfxModule Join(VfxModule first, VfxModule second, out string? loss)
    {
        loss = null;
        var def = first.Def;
        switch (first.Kind)
        {
            case FxModuleKind.Velocity or FxModuleKind.Position:
            {
                if (first.Flag("world_space") != second.Flag("world_space")) { loss = "one in world axes and one in the emitter's: the last one kept"; return second; }
                string key = first.Kind == FxModuleKind.Velocity ? "velocity" : "offset";
                float s1 = first.Kind == FxModuleKind.Velocity ? first.Number("scale") : 1, s2 = first.Kind == FxModuleKind.Velocity ? second.Number("scale") : 1;
                var a = first.Value(key); var b = second.Value(key);
                if (a.Mode == FxValue.Mode.Curve || b.Mode == FxValue.Mode.Curve) { loss = "a curve cannot be added: the last one kept"; return second; }
                var sum = new VfxValue
                {
                    Mode = a.Mode == FxValue.Mode.Random || b.Mode == FxValue.Mode.Random ? FxValue.Mode.Random : a.Mode == FxValue.Mode.StartEnd || b.Mode == FxValue.Mode.StartEnd ? FxValue.Mode.StartEnd : FxValue.Mode.Constant,
                    A = Add(Scale(a.A, s1), Scale(b.A, s2)), B = Add(Scale(a.Mode == FxValue.Mode.Constant ? a.A : a.B, s1), Scale(b.Mode == FxValue.Mode.Constant ? b.A : b.B, s2))
                };
                if (a.Mode == FxValue.Mode.Random && b.Mode == FxValue.Mode.Random) loss = "two random ranges added (their sum is spread evenly, not as two draws)";
                var o = second.Clone().Set(key, sum);
                if (first.Kind == FxModuleKind.Velocity) o.Set("scale", 1f);
                return o;
            }
            case FxModuleKind.Acceleration:
            {
                if (first.Flag("world_space") != second.Flag("world_space")) { loss = "one in world axes and one in the emitter's: the last one kept"; return second; }
                var d1 = first.Value("direction"); var d2 = second.Value("direction"); var k1 = first.Value("strength"); var k2 = second.Value("strength");
                if (new[] { d1, d2, k1, k2 }.Any(v => v.Mode != FxValue.Mode.Constant)) { loss = "pushes that change cannot be added: the last one kept"; return second; }
                var total = Xyz(d1.A) * k1.A[0] + Xyz(d2.A) * k2.A[0];
                float strength = total.Length();
                var dir = strength > 1e-6f ? total / strength : Vector3.UnitZ;
                return second.Clone().Set("direction", VfxValue.Of(dir.X, dir.Y, dir.Z)).Set("strength", VfxValue.Of(strength));
            }
            case FxModuleKind.Drag:
            {
                var a = first.Value("drag"); var b = second.Value("drag");
                if (a.Mode != FxValue.Mode.Constant || b.Mode != FxValue.Mode.Constant) return Product(first, second, "drag", 1, ref loss, add: true);
                return second.Clone().Set("drag", VfxValue.Of(a.A[0] * first.Number("scale") + b.A[0] * second.Number("scale"))).Set("scale", 1f);
            }
            case FxModuleKind.AlphaOverLife: return Product(first, second, "alpha", 1, ref loss);
            case FxModuleKind.SizeOverLife: return Product(first, second, "size", 3, ref loss);
            case FxModuleKind.ColorOverLife: return Product(first, second, "color", 3, ref loss);
            case FxModuleKind.VelocityOverLife: return Product(first, second, "velocity", 3, ref loss);
            case FxModuleKind.LifeTime or FxModuleKind.Size or FxModuleKind.Rotation or FxModuleKind.RotationRate or FxModuleKind.Rotation3D or FxModuleKind.RotationRate3D
                or FxModuleKind.Alpha or FxModuleKind.Color:
                return second;   // the later one sets the value: the earlier one did nothing
            default:
                loss = "they cannot be joined: the last one kept";
                return second;
        }
    }

    // Over the life: the first's value (its multiplier folded in) times the second's, sampled into one curve.
    // A second that sets (not modulate) replaces whatever came before. add: sums instead (drags).
    private static VfxModule Product(VfxModule first, VfxModule second, string key, int channels, ref string? loss, bool add = false)
    {
        bool hasModulate = first.Def.Param("modulate") is not null;
        if (hasModulate && !second.Flag("modulate")) return second;
        float s1 = first.Def.Param("scale") is not null ? first.Number("scale") : 1, s2 = second.Def.Param("scale") is not null ? second.Number("scale") : 1;
        var a = first.Value(key).ToFx(channels); var b = second.Value(key).ToFx(channels);
        if (first.Value(key).Mode == FxValue.Mode.Random || second.Value(key).Mode == FxValue.Mode.Random) loss = "random values joined at their middle";
        var keys = new List<VfxKey>();
        for (int i = 0; i < CurveKeys; i++)
        {
            float t = i / (float)(CurveKeys - 1);
            var va = a.Evaluate(t, new(.5f)) * s1; var vb = b.Evaluate(t, new(.5f)) * s2;
            var v = add ? va + vb : va * vb;
            keys.Add(new VfxKey(t, v.X, v.Y, v.Z, v.W));
        }
        var value = new VfxValue { Mode = FxValue.Mode.Curve, Keys = keys, Uniform = first.Value(key).Uniform && second.Value(key).Uniform };
        value.Validate();
        var o = first.Clone().Set(key, value);
        if (first.Def.Param("scale") is not null) o.Set("scale", 1f);
        return o;
    }

    private static Vector3 Xyz(float[] v) => new(v[0], v[1], v[2]);
    private static float[] Scale(float[] v, float s) => [v[0] * s, v[1] * s, v[2] * s, v[3] * s];
    private static float[] Add(float[] a, float[] b) => [a[0] + b[0], a[1] + b[1], a[2] + b[2], a[3] + b[3]];
}
