// SPDX-License-Identifier: GPL-3.0-only
// Which reflection probe gives each surface its ambient light, mixed the way the game mixes them.
// Read in the game (2.5): the mixing in the lighting pass of staticshader_final.cache (DXIL, the loop over ENV_PROBES), the
// constants it takes in the routine that fills them. The passes and fields have no names left there: what each one is
// comes from what is done with it.
// - A probe's box is -1 to +1 of its transform. The weight at a point is saturate(min over the axes of (1 - |q|) x falloff),
//   with falloff = clamp(1 / (1 - edgeScale), 1, 100) per axis: full inside |q| <= edgeScale, none on the box's face.
//   An edgeScale of 1 still fades over the last hundredth of the half size.
// - A probe is skipped when its volume channels share none with the pixel's, or its weight is 0.0001 or less.
// - The probes come lowest priority first. One of a higher priority wipes what is below it by its weight, a whole
//   step of priority being enough; probes of equal priority add up, so they share the pixel by weight.
// - eOVERRIDE_GI_AMBIENT counts in full, eALLOW_AMBIENT_CONTRIBUTION by how little baked GI covers the point,
//   eNO_AMBIENT_CONTRIBUTION not at all. What the probes leave uncovered is the baked GI's.
// - At most 32 probes a view.
// Not in here: the slow fade of a probe that has just streamed in or is about to stream out.
using System.Numerics;

namespace NCWE.Core;

// One probe as the mix needs it. Id: an object id (a game placement or a project element). Ambient: the index of its mode
// in ReflectionProbeSettings.AmbientModes. Edge: the node's edgeScale. Light: what its light is made from (ProbeAmbient).
public sealed record ProbeBox(string Id, string Name, bool Project, PlacementTransform Transform, Matrix4x4 InverseBoxView, Vector3 Edge, int Priority, int Ambient, uint VolumeChannels, ProbeLight? Light = null)
{
    public static ProbeBox? Of(string id, string name, bool project, PlacementTransform transform, Vector3 edge, int priority, int ambient, uint channels, ProbeLight? light = null) =>
        Matrix4x4.Invert(transform.BoxViewMatrix, out var inverse) ? new(id, name, project, transform, inverse, edge, priority, ambient, channels, light) : null;

    // A project probe, or null for any other element.
    public static ProbeBox? Of(AuthoredElement element, PlacementTransform at)
    {
        if (element.Properties.Kind != ElementKind.ReflectionProbe) return null;
        var settings = element.Properties.Probe ?? new ReflectionProbeSettings();
        return Of(element.Id, element.Name, true, at, settings.EdgeScale, settings.Priority, ReflectionProbeSettings.AmbientModes.IndexOf(settings.AmbientMode), settings.VolumeChannels,
            new(element.Properties.Resource ?? "", 1, settings.AllInShadow, settings.LightChannels, default));
    }

    // The metres from a point (view space) to the box, 0 inside.
    public float Distance(Vector3 view)
    {
        var outside = Vector3.Max(Vector3.Abs(Vector3.Transform(view, InverseBoxView)) - Vector3.One, Vector3.Zero) * Vector3.Abs(Transform.Scale);
        return outside.Length();
    }
}

public static class ProbeMix
{
    public const int MaxProbes = 32;
    public const float LeastWeight = .0001f;

    public static Vector3 Falloff(Vector3 edge)
    {
        static float Axis(float e) => e >= 1 ? 100 : Math.Clamp(1 / (1 - e), 1, 100);
        return new(Axis(edge.X), Axis(edge.Y), Axis(edge.Z));
    }

    // The weight at a point of the box's own space.
    public static float Weight(Vector3 q, Vector3 falloff)
    {
        var d = (Vector3.One - Vector3.Abs(q)) * falloff;
        return Math.Clamp(Math.Min(d.X, Math.Min(d.Y, d.Z)), 0, 1);
    }

    // The share of the ambient each probe gives at a point (view space), in the order given, and what is left to the
    // baked GI in Bare. The probes come lowest priority first. giCoverage: how much of the point the baked GI covers.
    public static (float[] Shares, float Bare) At(IReadOnlyList<ProbeBox> probes, Vector3 view, uint pixelChannels = 256, float giCoverage = 0)
    {
        var shares = new float[probes.Count];
        float cover = 0, previous = -1;
        for (int i = 0; i < probes.Count; i++)
        {
            var p = probes[i];
            if ((p.VolumeChannels & pixelChannels) == 0) continue;
            float w = Weight(Vector3.Transform(view, p.InverseBoxView), Falloff(p.Edge));
            if (w <= LeastWeight) continue;
            float ambient = p.Ambient switch { 2 => 1, 1 => 1 - giCoverage, _ => 0 };
            float wiped = Math.Clamp(p.Priority - previous, 0, 1) * w;
            float under = previous > 0 ? previous : p.Priority;
            previous = under + (p.Priority - under) * w;
            float kept = 1 - wiped * ambient;
            for (int j = 0; j < i; j++) shares[j] *= kept;
            shares[i] = w * ambient;
            cover = cover * kept + w * ambient;
        }
        float bare = Math.Max(1 - cover, 0), total = Math.Max(cover, 1);
        for (int i = 0; i < shares.Length; i++) shares[i] /= total;
        return (shares, bare);
    }

    // The probes a view takes: the nearest within reach, then lowest priority first.
    // Which 32 the game keeps when more are around was not read; nearest is this editor's choice.
    public static ProbeBox[] Choose(IEnumerable<ProbeBox> probes, Vector3 eyeView, float reach, out int left)
    {
        var near = probes.Select(p => (Probe: p, Distance: p.Distance(eyeView))).Where(p => p.Distance <= reach).OrderBy(p => p.Distance).ThenBy(p => p.Probe.Id, StringComparer.Ordinal).ToArray();
        left = Math.Max(near.Length - MaxProbes, 0);
        return [.. near.Take(MaxProbes).Select(p => p.Probe).OrderBy(p => p.Priority).ThenBy(p => p.Id, StringComparer.Ordinal)];
    }
}

// The probes around the camera, for the coverage view and the ambient light, and the colour the view paints each one with.
public static class ProbeCoverageState
{
    private static ProbeBox[] _probes = [];
    public static ProbeBox[] Probes { get => Volatile.Read(ref _probes); set => Volatile.Write(ref _probes, value); }
    // Probes within reach beyond the 32 kept.
    public static int Left { get; set; }

    // Red is kept for what no probe covers.
    public static readonly Vector3 Uncovered = new(1, .05f, .05f);

    private static readonly Dictionary<string, int> Numbers = new(StringComparer.Ordinal);

    // A probe keeps its colour while the editor runs, however many come and go around it.
    public static Vector3 ColorOf(string id)
    {
        int n;
        lock (Numbers) n = Numbers.TryGetValue(id, out int known) ? known : Numbers[id] = Numbers.Count;
        return Color(n);
    }

    // Hues a golden step apart, 40 to 320 degrees, so none comes near red; three brightnesses in turn.
    public static Vector3 Color(int number)
    {
        float hue = 40 + 280 * (number * .61803399f % 1);
        float value = (number % 3) switch { 0 => 1, 1 => .72f, _ => .88f }, saturation = (number % 2) == 0 ? .95f : .7f;
        float h = hue / 60, c = value * saturation, x = c * (1 - Math.Abs(h % 2 - 1)), m = value - c;
        return new Vector3(m) + (int)h switch { 0 => new(c, x, 0), 1 => new(x, c, 0), 2 => new(0, c, x), 3 => new Vector3(0, x, c), 4 => new(x, 0, c), _ => new(c, 0, x) };
    }

    public static string Hex(Vector3 color) => $"#{(int)MathF.Round(color.X * 255):X2}{(int)MathF.Round(color.Y * 255):X2}{(int)MathF.Round(color.Z * 255):X2}";
}
