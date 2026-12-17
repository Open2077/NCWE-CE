// SPDX-License-Identifier: GPL-3.0-only
using System.Buffers.Binary;
using WolvenKit.RED4.Types;
using static WolvenKit.RED4.Types.Enums;

namespace NCWE.Formats.Fx;

// Why a module (or an emitter) cannot be written into the cooked blob: the layout would be
// guessed, and one wrong block size shifts every block after it.
internal sealed class ParticleBlobRefusal(string reason) : Exception(reason);

// The bytes of a blob block, little endian, no alignment.
internal sealed class ParticleBlobBytes
{
    private readonly List<byte> _bytes = new(64);
    public int Length => _bytes.Count;
    public ParticleBlobBytes U8(bool value) { _bytes.Add(value ? (byte)1 : (byte)0); return this; }
    public ParticleBlobBytes Byte(int value) { _bytes.Add((byte)value); return this; }
    public ParticleBlobBytes U16(int value)
    {
        if (value is < 0 or > ushort.MaxValue) throw new ParticleBlobRefusal("evaluator table too large");
        _bytes.Add((byte)value); _bytes.Add((byte)(value >> 8)); return this;
    }
    public ParticleBlobBytes F32(float value)
    {
        uint bits = BitConverter.SingleToUInt32Bits(value);
        _bytes.Add((byte)bits); _bytes.Add((byte)(bits >> 8)); _bytes.Add((byte)(bits >> 16)); _bytes.Add((byte)(bits >> 24)); return this;
    }
    public ParticleBlobBytes Append(byte[] bytes) { _bytes.AddRange(bytes); return this; }
    public byte[] ToArray() => _bytes.ToArray();
}

// Evaluators (CEvaluator*) as the blob holds them: a table of rows, sampled curves
// (docs/particle-blob.md, "Evaluator block" and "Curves"). Every step is float32 in the order of
// the reference encoder (artifacts/verification/vfx-research/checks/blob_encoder.py): C# float
// arithmetic on x64 is IEEE single precision without contraction, so the same order gives the
// same bits.
internal static class ParticleBlobEvaluators
{
    // c · (1/255) in float32: the game's rounding (c / 255 is not).
    private static readonly float InverseByte = (float)(1.0 / 255.0);

    public static bool IsRandom(IEvaluator? evaluator) => evaluator is CEvaluatorFloatRandomUniform or CEvaluatorVectorRandomUniform or CEvaluatorColorRandom;

    public static bool IsCurve(IEvaluator? evaluator) => evaluator is CEvaluatorFloatCurve or CEvaluatorVectorCurve or CEvaluatorColorCurve or CEvaluatorVectorMultiCurve or CEvaluatorColorMultiCurve;

    // Free axes of a vector evaluator (4 for the others).
    public static int Axes(IEvaluator evaluator) => evaluator is IEvaluatorVector vector
        ? (EFreeVectorAxes)vector.FreeAxes switch { EFreeVectorAxes.FVA_One => 1, EFreeVectorAxes.FVA_Two => 2, EFreeVectorAxes.FVA_Three => 3, _ => 4 }
        : 4;

    // [u16 rows][u16 size][f32 rows · channels], rows multiplied by scale.
    public static byte[] Block(IEvaluator? evaluator, int channels, float scale = 1)
    {
        var rows = Rows(evaluator, channels, scale);
        var bytes = new ParticleBlobBytes().U16(rows.Length).U16(4 + 4 * rows.Length * channels);
        foreach (var row in rows) foreach (float x in row) bytes.F32(x);
        return bytes.ToArray();
    }

    // The 4-bit lock byte of a random size: 1 for FVA_One, then lockX, lockY, lockZ, lockW.
    public static int LockByte(IEvaluator evaluator)
    {
        int b = Axes(evaluator) == 1 ? 1 : 0;
        if (evaluator is CEvaluatorVectorRandomUniform r) b |= (r.LockX ? 2 : 0) | (r.LockY ? 4 : 0) | (r.LockZ ? 8 : 0) | (r.LockW ? 16 : 0);
        return b;
    }

    // Rows of the evaluator table: every row has `channels` floats.
    public static float[][] Rows(IEvaluator? evaluator, int channels, float scale = 1)
    {
        float s = scale;
        float[] Sc(float[] row) { var o = new float[channels]; for (int i = 0; i < channels; i++) o[i] = (i < row.Length ? row[i] : 0f) * s; return o; }
        float[] Fill(float v) { var o = new float[channels]; Array.Fill(o, v); return o; }
        switch (evaluator)
        {
            case null: throw new ParticleBlobRefusal("missing evaluator");
            case CEvaluatorFloatConst c: return [Sc(Fill(c.Value)), Sc(Fill(c.Value))];
            case CEvaluatorFloatRandomUniform r: return [Sc(Fill(r.Min)), Sc(Fill(r.Max))];
            case CEvaluatorFloatStartEnd se: return [Sc(Fill(se.Start)), Sc(Fill(se.End))];
            case CEvaluatorVectorConst c: { var v = Spread(V(c.Value), c, channels); return [Sc(v), Sc(v)]; }
            case CEvaluatorVectorRandomUniform r: return [Sc(Spread(V(r.Min), r, channels)), Sc(Spread(V(r.Max), r, channels))];
            case CEvaluatorVectorStartEnd se: return [Sc(Spread(V(se.Start), se, channels)), Sc(Spread(V(se.End), se, channels))];
            case CEvaluatorColorConst c: { var v = WhiteIfUnset(c.Value); return [Sc(v), Sc(v)]; }
            case CEvaluatorColorRandom r: return [Sc(Color01(r.Min)), Sc(WhiteIfUnset(r.Max))];   // an unset max reads as black in WolvenKit, white in the game
            case CEvaluatorColorStartEnd se: return [Sc(Color01(se.Start)), Sc(Color01(se.End))];
            case CEvaluatorFloatCurve c: return CurveRows(c, c.Curves, (int)(uint)c.NumberOfCurveSamples, channels, s, Kind.Float);
            case CEvaluatorVectorCurve c: return CurveRows(c, c.Curves, (int)(uint)c.NumberOfCurveSamples, channels, s, Kind.Vector);
            case CEvaluatorColorCurve c: return CurveRows(c, c.Curves, (int)(uint)c.NumberOfCurveSamples, channels, s, Kind.Color);
            case CEvaluatorVectorMultiCurve c: return MultiCurveRows(c, c.Curves, (int)(uint)c.NumberOfCurveSamples, channels, s, color: false);
            case CEvaluatorColorMultiCurve c: return MultiCurveRows(c, c.Curves, (int)(uint)c.NumberOfCurveSamples, channels, s, color: true);
            default: throw new ParticleBlobRefusal("unknown evaluator " + evaluator.GetType().Name);
        }
    }

    private enum Kind { Float, Vector, Color }

    private static float[] V(WolvenKit.RED4.Types.Vector4? v) => v is null ? [0, 0, 0, 0] : [v.X, v.Y, v.Z, v.W];

    // Free axes: FVA_One copies x to every channel; FVA_Two keeps x, y (z = y with spill, else 0); the others keep x, y, z.
    private static float[] Spread(float[] v, IEvaluator evaluator, int channels)
    {
        var o = new float[channels];
        int axes = Axes(evaluator);
        float At(int i) => i < v.Length ? v[i] : 0f;
        if (axes == 1) { Array.Fill(o, At(0)); return o; }
        if (axes == 2 && channels >= 3)
        {
            bool spill = evaluator is IEvaluatorVector vector && vector.Spill;
            o[0] = At(0); o[1] = At(1);
            for (int i = 2; i < channels; i++) o[i] = spill ? At(1) : 0f;
            return o;
        }
        for (int i = 0; i < channels; i++) o[i] = At(i);
        return o;
    }

    // WolvenKit reads an absent CColor as (0, 0, 0, 0); the game's default is opaque white.
    private static float[] WhiteIfUnset(CColor? c) => c is null || (c.Red == 0 && c.Green == 0 && c.Blue == 0 && c.Alpha == 0) ? Color01(255, 255, 255, 255) : Color01(c);
    private static float[] Color01(CColor? c) => c is null ? Color01(0, 0, 0, 0) : Color01(c.Red, c.Green, c.Blue, c.Alpha);
    private static float[] Color01(byte r, byte g, byte b, byte a) => [r * InverseByte, g * InverseByte, b * InverseByte, a * InverseByte];

    // t starts at 0 and accumulates a float32 step of 1/(n − 1).
    public static float[] SampleTimes(int n)
    {
        var o = new float[Math.Max(n, 0)];
        float t = 0, step = n > 1 ? 1f / (n - 1) : 0f;
        for (int i = 0; i < o.Length; i++) { o[i] = t; t += step; }
        return o;
    }

    // The class default of an unset curve: linear 0 → 1 at 0.33 → 1 at 0.66 → 0 at 1 for float and
    // vector curves, constant white for color curves.
    private static (float T, float[] V)[] DefaultCurve(Kind kind) => kind == Kind.Color
        ? [(0f, new float[] { 1, 1, 1, 1 }), (1f, new float[] { 1, 1, 1, 1 })]
        : [(0f, new float[] { 0, 0, 0, 0 }), (0.33f, new float[] { 1, 1, 1, 1 }), (0.66f, new float[] { 1, 1, 1, 1 }), (1f, new float[] { 0, 0, 0, 0 })];

    private static float[][] CurveRows(IEvaluator evaluator, IRedLegacySingleChannelCurve? curve, int n, int channels, float s, Kind kind)
    {
        if (n < 0 || n > 16384) throw new ParticleBlobRefusal("curve sample count out of range");
        (float T, float[] V)[] points;
        var interp = EInterpolationType.Linear;
        if (curve is null) points = DefaultCurve(kind);
        else
        {
            interp = curve.InterpolationType;
            // Stable sort by time (as the reference's sorted()).
            points = curve.GetCurvePoints().Select(p => ((float)p.GetPoint(), Value(p.GetValue()))).OrderBy(p => p.Item1).ToArray();
        }
        var rows = new float[n][];
        if (points.Length == 0) { for (int i = 0; i < n; i++) rows[i] = new float[channels]; return rows; }   // zeros (· scale)
        var chans = new (float T, float V)[channels][];
        for (int ch = 0; ch < channels; ch++)
            chans[ch] = points.Select(p => (p.T, kind switch
            {
                Kind.Float => p.V[0],
                Kind.Vector => Spread(p.V, evaluator, channels)[ch],
                _ => ch < p.V.Length ? p.V[ch] : 0f
            })).ToArray();
        var times = SampleTimes(n);
        for (int i = 0; i < n; i++)
        {
            var row = new float[channels];
            for (int ch = 0; ch < channels; ch++)
            {
                float x = Eval(interp, chans[ch], times[i]);
                if (kind == Kind.Color) x = Clamp01(x);
                row[ch] = x * s;
            }
            rows[i] = row;
        }
        return rows;
    }

    // A curve point's value as floats (CColor in 0..1).
    private static float[] Value(IRedType? value) => value switch
    {
        CFloat f => [(float)f],
        WolvenKit.RED4.Types.Vector4 v => [v.X, v.Y, v.Z, v.W],
        WolvenKit.RED4.Types.Vector3 v => [v.X, v.Y, v.Z],
        WolvenKit.RED4.Types.Vector2 v => [v.X, v.Y],
        HDRColor h => [h.Red, h.Green, h.Blue, h.Alpha],
        CColor c => Color01(c),
        _ => throw new ParticleBlobRefusal("unknown curve value " + (value?.GetType().Name ?? "null"))
    };

    // max(x, 0) then min(·, 1) with the reference's argument order (a −0 stays −0).
    private static float Clamp01(float x) { x = 0f > x ? 0f : x; return 1f < x ? 1f : x; }

    private static float[][] MultiCurveRows(IEvaluator evaluator, IRedMultiChannelCurve? curve, int n, int channels, float s, bool color)
    {
        if (n < 0 || n > 16384) throw new ParticleBlobRefusal("curve sample count out of range");
        var chans = curve is null ? [] : MultiCurveChannels(curve);
        var interp = curve?.InterpolationType ?? EInterpolationType.Linear;
        var rows = new float[n][];
        var times = SampleTimes(n);
        for (int i = 0; i < n; i++)
        {
            var vals = new float[4];
            for (int ch = 0; ch < 4; ch++) vals[ch] = chans.Length > 0 ? Eval(interp, chans[Math.Min(ch, chans.Length - 1)], times[i]) : 0f;
            if (!color) vals = Spread(vals, evaluator, channels);
            else for (int ch = 0; ch < 4; ch++) vals[ch] = Clamp01(vals[ch]);
            var row = new float[channels];
            for (int ch = 0; ch < channels; ch++) row[ch] = (ch < vals.Length ? vals[ch] : 0f) * s;
            rows[i] = row;
        }
        return rows;
    }

    // Per channel {i32 count, i32 timesOffset, i32 valuesOffset}, offsets from the buffer start,
    // then count float times and count float values (control points are points too). Buffer order.
    private static (float T, float V)[][] MultiCurveChannels(IRedMultiChannelCurve curve)
    {
        var data = curve.Data ?? [];
        int count = (int)Math.Min(curve.NumChannels, 64u);
        var o = new (float T, float V)[count][];
        for (int ch = 0; ch < count; ch++)
        {
            if (ch * 12 + 12 > data.Length) throw new ParticleBlobRefusal("multi-curve buffer too short");
            int n = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(ch * 12)), ta = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(ch * 12 + 4)), va = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(ch * 12 + 8));
            if (n < 0 || ta < 0 || va < 0 || (long)ta + 4L * n > data.Length || (long)va + 4L * n > data.Length) throw new ParticleBlobRefusal("multi-curve buffer out of range");
            o[ch] = new (float, float)[n];
            for (int i = 0; i < n; i++) o[ch][i] = (BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(ta + 4 * i)), BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(va + 4 * i)));
        }
        return o;
    }

    // One channel of a curve at t (docs/particle-blob.md, "Curves"). Linear: every point is a key;
    // BezierQuadratic: key, control, key... (stride 2); BezierCubic and Hermite: key, c1, c2, key...
    // (stride 3). A segment's parameter is u = (t − t0)/(t1 − t0) over its two keys.
    public static float Eval(EInterpolationType interp, (float T, float V)[] p, float t)
    {
        if (p.Length == 0) return 0f;
        if (interp == EInterpolationType.Constant)
        {
            float c = p[0].V;
            foreach (var q in p) if (q.T <= t) c = q.V;
            return c;
        }
        int stride = interp switch { EInterpolationType.BezierQuadratic => 2, EInterpolationType.BezierCubic => 3, EInterpolationType.Hermite => 3, _ => 1 };
        int keys = (p.Length + stride - 1) / stride, last = (keys - 1) * stride;
        if (t >= p[last].T) return p[last].V;
        if (keys < 2) return p[0].V;
        int a = (keys - 2) * stride, b = last;
        for (int k = 0; k + 1 < keys; k++)
            if (t < p[(k + 1) * stride].T) { a = k * stride; b = (k + 1) * stride; break; }
        float t0 = p[a].T, t1 = p[b].T;
        if (t1 == t0) return p[b].V;
        float u = (t - t0) / (t1 - t0);
        if (u < 0) u = 0f;
        float it = 1f - u;
        if (stride == 1)
        {
            float l0 = p[a].V * it, l1 = p[b].V * u;
            return l0 + l1;
        }
        if (stride == 2)
        {
            float q0 = it * it * p[a].V, q1 = 2f * u * it * p[a + 1].V, q2 = u * u * p[a + 2].V;
            float q01 = q0 + q1;
            return q01 + q2;
        }
        float v0 = p[a].V, v1 = p[a + 1].V, v2 = p[a + 2].V, v3 = p[a + 3].V;
        if (interp == EInterpolationType.BezierCubic)
        {
            float b0 = it * it * it, b1 = 3f * u * it * it, b2 = 3f * u * u * it, b3 = u * u * u;   // left to right: ((3·u)·it)·it...
            float c0 = b0 * v0, c1 = b1 * v1, c2 = b2 * v2, c3 = b3 * v3;
            float s01 = c0 + c1, s23 = c2 + c3;
            return s01 + s23;
        }
        // Hermite: p0, m0, m1, p1 (tangents not scaled by the segment length).
        float u2 = u * u, u3 = u2 * u;
        float h00 = 2f * u3 - 3f * u2 + 1f, h10 = u3 - 2f * u2 + u, h11 = u3 - u2, h01 = -2f * u3 + 3f * u2;
        float e0 = h00 * v0, e1 = h10 * v1, e2 = h11 * v2, e3 = h01 * v3;
        float e01 = e0 + e1, e23 = e2 + e3;
        return e01 + e23;
    }
}
