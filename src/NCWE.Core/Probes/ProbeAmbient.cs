// SPDX-License-Identifier: GPL-3.0-only
// The ambient light a reflection probe gives: six colours, one for each way a surface can face, and their mix at a point.
// Read in the game (2.5), in the compute passes of staticshader_final.cache:
// - m_reflectionProbeSH: a probe's six colours are the mean of its relit cube about each axis, weighed by the squared cosine,
//   the sky's part included. The lighting pass weighs the six by the squared normal and mixes the probes (ProbeMix).
// - m_reflectionProbeRelight: a texel that saw the sky takes the sky's colour times a float of the probe, a surface its albedo
//   times its light: the sun, the probe's lamps (windowed inverse square, no shadow) and the ambient cube of a probe; and what it
//   reflects of that probe toward the capture point (Reflected). A dark floor gives back as much by its sheen as by its colour.
// Taken here from the names, not read: that the float is the node's skyScale, and that the probe lighting the surfaces is the
// probe itself, bounce after bounce (the node's neighborMode picks it in the game).
// The reflection is the six colours along the reflected direction, where the game reads its blurred cube.
// Not in here: the emission of the captured surfaces, the sheen of the sun and the lamps on them, the node's simple fog.
// The sky's part is measured against the open sky of the view being drawn: a probe that saw nothing but sky, at a sky scale of 1,
// lights a surface as the open sky does there, less the face of the sky the game leaves black (SkyDrawn). So a sky scale of 0.5 is
// half the light of the street, as in the game, whatever brightness the editor draws its sky with.
using System.Numerics;

namespace NCWE.Core;

// What a probe's light depends on besides its box. Capture: the .envprobe. Sky: the node's skyScale, 0 with hideSkyColor.
// Dimming: the node's reflectionDimming, 1 unless set.
public sealed record ProbeLight(string Capture, float Sky, bool InShadow, uint LightChannels, Vector3 CaptureOffset, float Dimming = 1);

// A patch of a probe's capture, in the probe's frame: the way it lies, how far, how it faces, its diffuse colour, the share of it that
// is sky and the solid angle it fills. F0: what it reflects head on, 0 for nothing; Rough: its roughness.
public readonly record struct ProbeSurfel(Vector3 Direction, float Distance, Vector3 Normal, Vector3 Albedo, float Sky, float Solid, Vector3 F0 = default, float Rough = 1);

// A lamp as the editor's direct light draws it (view space, LampFunctions.cs). Source2: what is added to the squared distance. Half:
// half a capsule's axis. Softness: the power of the cone. Clamp: the most the falloff reaches.
public readonly record struct ProbeLamp(Vector3 Position, float Radius, Vector3 Color, float Source2, Vector3 Axis, float CosInner, float CosOuter, bool Cone, bool Linear, uint Channels,
    Vector3 Half = default, float Softness = 1, float Clamp = float.PositiveInfinity)
{
    // The light a surface of normal n gets at p, in the unit of the ambient: times the albedo, it is what the surface shows.
    public Vector3 At(Vector3 p, Vector3 n)
    {
        Vector3 to = Position - p, a = to - Half, b = to + Half;
        float la = a.Length(), lb = b.Length(), axis2 = Half.LengthSquared();
        if (la < 1e-4f || lb < 1e-4f) return default;
        float d2 = axis2 > 0 ? (Vector3.Dot(a, b) + la * lb) / 2 : to.LengthSquared(), reach2 = Radius * Radius;
        if (d2 >= reach2) return default;
        float facing = (Vector3.Dot(n, a) / la + Vector3.Dot(n, b) / lb) / 2;
        if (facing <= 0) return default;
        float ratio = d2 / reach2, window = 1 - ratio * ratio;
        float fall = Math.Min(Linear ? 1 - MathF.Sqrt(ratio) : window * window / Math.Max(d2 + Source2, 1e-4f), Clamp), cone = 1;
        if (Cone)
        {
            var c = axis2 > 0 ? a + 2 * Half * Math.Clamp(-Vector3.Dot(a, Half) / (2 * axis2), 0, 1) : to;
            cone = MathF.Pow(Math.Clamp((-Vector3.Dot(c, Axis) / Math.Max(c.Length(), 1e-4f) - CosOuter) / Math.Max(CosInner - CosOuter, 1e-3f), 0, 1), Softness);
        }
        return Color * (fall * facing * cone);
    }
}

// The sky and the sun of a view (view space). Sky: the colour drawn that way. Open: what a surface facing that way gets under the
// open sky. Sun: its colour over pi, so that times the cosine and the albedo it is what a sunlit surface shows.
public sealed record ProbeSky(Func<Vector3, Vector3> Sky, Func<Vector3, Vector3> Open, Vector3 SunDirection, Vector3 Sun);

// Six colours, +X -X +Y -Y +Z -Z of view space: the light of the surfaces the probe saw, and of the sky at a sky scale of 1.
// SkyMirror: the sky's part for a reflection, in the brightness the sky is drawn with.
public sealed record ProbeColors(Vector3[] Surfaces, Vector3[] Sky, Vector3[] SkyMirror)
{
    public Vector3 Ambient(int axis, float skyScale) => Surfaces[axis] + Sky[axis] * skyScale;
    public Vector3 Mirror(int axis, float skyScale) => Surfaces[axis] + SkyMirror[axis] * skyScale;
}

public static class ProbeAmbient
{
    // Light between the captured surfaces goes on until a round adds less than this share of the sum: the game feeds each frame's
    // ambient into the next, without end. The limit is for a capture of nearly white surfaces, which would hardly settle.
    private const float Settled = .001f;
    private const int MostRounds = 128;

    private static readonly Vector3[] Axes = [Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ];

    // The six colours seen by a surface of this normal.
    public static Vector3 Toward(ReadOnlySpan<Vector3> colors, Vector3 normal)
    {
        var sum = Vector3.Zero;
        for (int a = 0; a < 6; a++)
        {
            float c = Math.Max(Vector3.Dot(Axes[a], normal), 0);
            sum += colors[a] * (c * c);
        }
        return sum;
    }

    // The day sky a probe sees: from the horizon's colour up to the zenith's, and the horizon's below it. The game draws no ground
    // under its sky: every m_shaderSkyColor* pass holds the height at a least value (max(z, cb6[32].w)) and blends its two
    // colours by saturate(z).
    private const float SkyCurve = .55f;

    public static Vector3 SkyAt(Vector3 direction, Vector3 horizon, Vector3 zenith) => Vector3.Lerp(horizon, zenith, MathF.Pow(Math.Clamp(direction.Y, 0, 1), SkyCurve));

    // Its mean over what one of the six colours gathers (the squared cosine), n being one of the six directions.
    public static Vector3 SkyMean(Vector3 n, Vector3 horizon, Vector3 zenith)
    {
        const float above = 3 / (SkyCurve + 3), beside = .75f * (1 / (SkyCurve + 1) - 1 / (SkyCurve + 3));
        return Vector3.Lerp(horizon, zenith, n.Y > .5f ? above : n.Y < -.5f ? 0 : beside);
    }

    // The game draws the cube of the sky its probes see without the bottom face. Read in Cyberpunk2077.exe 2.5: the faces to draw are
    // 0x2f of 0x3f for the usual sky (a flag of the sky draws all six), face 4 is the one whose view is turned to -Z, and the next
    // pass is m_reflectionProbeSH_TopOnly; the relight reads that face for what lies below (t2 at -w). Not read: that it stays
    // black. The game's ceilings say so: lit by a probe that saw only sky they get 0.3 of the horizon, in the horizon's hue.
    public static bool SkyDrawn(Vector3 direction) => -direction.Y <= Math.Max(Math.Abs(direction.X), Math.Abs(direction.Z));

    // How much of the ambient a surface reflects, seen at this cosine: the pass's own fit (the usual mobile one, roughness from 0.04).
    public static Vector3 Reflected(Vector3 f0, float rough, float cosine)
    {
        float r = Math.Clamp(rough, .04f, 1), smooth = 1 - r;
        float a = MathF.Min(smooth * smooth, MathF.Pow(2, -9.28f * Math.Clamp(cosine, 1e-4f, 1))) * smooth + .0425f - .0275f * r;
        return Vector3.Clamp(f0 * (1.04f - .572f * r - 1.04f * a) + new Vector3(1.04f * a + .022f * r - .04f), Vector3.Zero, Vector3.One);
    }

    // rotation: the probe's. at: its capture point (view space). sunlit: whether the sun reaches each surfel, null for none.
    public static ProbeColors Light(ReadOnlySpan<ProbeSurfel> capture, Quaternion rotation, Vector3 at, ProbeSky sky, IReadOnlyList<ProbeLamp> lamps, float[]? sunlit)
    {
        int n = capture.Length;
        var directions = new Vector3[n];
        var normals = new Vector3[n];
        var albedo = new Vector3[n];
        var sheen = new Vector3[n];
        var direct = new Vector3[n];
        var skies = new Vector3[n];
        var all = new Vector3[n];
        bool surfaces = false;
        for (int i = 0; i < n; i++)
        {
            var s = capture[i];
            var d = directions[i] = Coordinates.GameToView(Vector3.Transform(s.Direction, rotation));
            all[i] = sky.Sky(d);
            if (SkyDrawn(d)) skies[i] = all[i] * s.Sky;
            if (s.Sky >= 1) continue;
            surfaces = true;
            var normal = normals[i] = Coordinates.GameToView(Vector3.Transform(s.Normal, rotation));
            albedo[i] = s.Albedo * (1 - s.Sky);
            if (s.F0 != default) sheen[i] = Reflected(s.F0, s.Rough, Vector3.Dot(normal, -d)) * (1 - s.Sky);
            var light = sunlit is null ? default : sky.Sun * (Math.Max(Vector3.Dot(normal, sky.SunDirection), 0) * sunlit[i]);
            var p = at + d * s.Distance;
            foreach (var lamp in lamps) light += lamp.At(p, normal);
            direct[i] = albedo[i] * light;
        }
        var weights = new float[n * 6];
        var total = new float[6];
        for (int i = 0; i < n; i++)
            for (int a = 0; a < 6; a++)
            {
                float c = Math.Max(Vector3.Dot(Axes[a], directions[i]), 0);
                total[a] += weights[i * 6 + a] = capture[i].Solid * c * c;
            }
        Vector3[] Mean(Vector3[] radiance)
        {
            var mean = new Vector3[6];
            for (int i = 0; i < n; i++)
            {
                if (radiance[i] == default) continue;
                for (int a = 0; a < 6; a++) mean[a] += radiance[i] * weights[i * 6 + a];
            }
            for (int a = 0; a < 6; a++) mean[a] /= Math.Max(total[a], 1e-12f);
            return mean;
        }
        // One round is linear in the six colours: hand[a, b] is how much of colour b the surfaces give back to colour a.
        var hand = new Vector3[6, 6];
        if (surfaces)
            for (int i = 0; i < n; i++)
            {
                if (albedo[i] == default && sheen[i] == default) continue;
                var mirrored = Vector3.Reflect(directions[i], normals[i]);
                for (int b = 0; b < 6; b++)
                {
                    float c = Math.Max(Vector3.Dot(Axes[b], normals[i]), 0), r = Math.Max(Vector3.Dot(Axes[b], mirrored), 0);
                    var back = albedo[i] * (c * c) + sheen[i] * (r * r);
                    if (back == default) continue;
                    for (int a = 0; a < 6; a++) hand[a, b] += back * (weights[i * 6 + a] / Math.Max(total[a], 1e-12f));
                }
            }
        // What the surfaces hand on of an ambient, all rounds together.
        Vector3[] Handed(Vector3[] first)
        {
            var sum = new Vector3[6];
            if (!surfaces) return sum;
            var round = first;
            for (int k = 0; k < MostRounds; k++)
            {
                var next = new Vector3[6];
                float added = 0, whole = 0;
                for (int a = 0; a < 6; a++)
                {
                    for (int b = 0; b < 6; b++) next[a] += hand[a, b] * round[b];
                    sum[a] += next[a];
                    added += Vector3.Dot(next[a], Vector3.One);
                    whole += Vector3.Dot(sum[a], Vector3.One);
                }
                if (added <= whole * Settled) break;
                round = next;
            }
            return sum;
        }
        static Vector3[] Plus(Vector3[] a, Vector3[] b) => [.. a.Zip(b, (x, y) => x + y)];

        Vector3[] seen = Mean(skies), whole = Mean(all), open = new Vector3[6];
        for (int a = 0; a < 6; a++)
            open[a] = sky.Open(Axes[a]) * new Vector3(Share(seen[a].X, whole[a].X), Share(seen[a].Y, whole[a].Y), Share(seen[a].Z, whole[a].Z));
        var handed = Handed(open);
        var lit = Mean(direct);
        return new(Plus(lit, Handed(lit)), Plus(open, handed), Plus(seen, handed));
    }

    private static float Share(float part, float whole) => whole > 1e-9f ? Math.Clamp(part / whole, 0, 1) : 0;

    // The ambient light at a point on a surface of this normal (view space), and how much of the point the probes cover: the
    // rest is the baked GI's. The shader's ProbeAmbient (MaterialRendering.cs) does the same. colors: each probe's six, in the
    // order of probes; with the Mirror ones and the reflected direction for a normal, it is what a rough surface reflects.
    public static (Vector3 Light, float Cover) At(IReadOnlyList<ProbeBox> probes, IReadOnlyList<Vector3[]> colors, Vector3 view, Vector3 normal, uint pixelChannels = 256, float giCoverage = 0)
    {
        var (shares, bare) = ProbeMix.At(probes, view, pixelChannels, giCoverage);
        var light = Vector3.Zero;
        for (int i = 0; i < shares.Length; i++)
            if (shares[i] > 0) light += Toward(colors[i], normal) * shares[i];
        return (light, 1 - bare);
    }

    // The boxes the fog is lit in are a twentieth larger than those of the surfaces.
    internal const float AirBox = .95f;

    // The light of the air from the eye to a point (view space) and how much of that way the probes cover: each box counts by the
    // share of the way inside it, at its weight halfway through. The shader's ProbeAir (MaterialRendering.cs) does the same.
    public static (Vector3 Light, float Cover) Air(IReadOnlyList<ProbeBox> probes, IReadOnlyList<Vector3[]> colors, Vector3 eye, Vector3 to)
    {
        var light = Vector3.Zero;
        float cover = 0, previous = -1;
        for (int i = 0; i < probes.Count; i++)
        {
            var p = probes[i];
            if (p.VolumeChannels == 0) continue;
            Vector3 q = Vector3.Transform(eye, p.InverseBoxView) * AirBox, way = Vector3.Transform(to, p.InverseBoxView) * AirBox - q;
            float enter = 0, leave = 1;
            for (int a = 0; a < 3; a++)
            {
                float s = way[a] < 0 ? Math.Min(way[a], -1e-6f) : Math.Max(way[a], 1e-6f), first = (-1 - q[a]) / s, second = (1 - q[a]) / s;
                enter = Math.Max(enter, Math.Min(first, second));
                leave = Math.Min(leave, Math.Max(first, second));
            }
            if (leave <= enter) continue;
            float w = (leave - enter) * ProbeMix.Weight(q + way * ((enter + leave) / 2), ProbeMix.Falloff(p.Edge)), kept = 1 - Math.Clamp(p.Priority - previous, 0, 1) * w;
            float under = previous > 0 ? previous : p.Priority;
            previous = under + (p.Priority - under) * w;
            cover = cover * kept + w;
            light = light * kept + colors[i].Aggregate(Vector3.Zero, (x, y) => x + y) * (w / 6);
        }
        return (light / Math.Max(cover, 1), Math.Min(cover, 1));
    }
}
