// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using NCWE.Core;

// The game's mix of reflection probes (ProbeMix), and the probes and colours of the coverage view.
static class ProbeCoverageTests
{
    static ProbeBox Box(string id, Vector3 at, Vector3 half, float edge = .5f, int priority = 25, int ambient = 2, uint channels = 511, float yaw = 0) =>
        ProbeBox.Of(id, id, true, new PlacementTransform(at, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, yaw * MathF.PI / 180), half), new(edge), priority, ambient, channels)!;

    static bool Near(float a, float b, float by = 1e-3f) => MathF.Abs(a - b) <= by;

    public static void Run(Action<bool, string> check)
    {
        static (float[] Shares, float Bare) At(ProbeBox[] probes, Vector3 game, uint channels = 256, float gi = 0) => ProbeMix.At(probes, Coordinates.GameToView(game), channels, gi);

        check(Vector3.Distance(ProbeMix.Falloff(new(0, .5f, .98f)), new(1, 2, 50)) < .01f, "Probe mix: the edge scale becomes a falloff an axis, as the game does");
        check(ProbeMix.Falloff(new(1)) == new Vector3(100) && ProbeMix.Falloff(new(.999f)) == new Vector3(100), "Probe mix: an edge of 1 still fades, over a hundredth");

        ProbeBox[] one = [Box("a", new(10, 20, 3), new(4, 2, 1.5f))];
        check(At(one, new(10, 20, 3)) is { Shares: [1], Bare: 0 }, "Probe mix: one probe lights the middle of its box alone");
        check(At(one, new(11.99f, 20, 3)).Shares[0] == 1 && Near(At(one, new(13, 20, 3)).Shares[0], .5f), "Probe mix: whole up to the edge, then falling to the face");
        check(At(one, new(14.01f, 20, 3)) is { Shares: [0], Bare: 1 }, "Probe mix: nothing outside the box");
        check(At(one, new(14, 20, 3)).Bare > .99f, "Probe mix: a wall right on the box's face gets nothing");
        ProbeBox[] uneven = [ProbeBox.Of("u", "u", true, new(Vector3.Zero, Quaternion.Identity, new(2)), new(.9f, .5f, 0), 1, 2, 511)!];
        check(Near(At(uneven, new(1.5f, 0, 0)).Shares[0], 1) && Near(At(uneven, new(0, 1.5f, 0)).Shares[0], .5f) && Near(At(uneven, new(0, 0, 1.5f)).Shares[0], .25f), "Probe mix: each axis has its own edge");

        ProbeBox[] turned = [Box("t", Vector3.Zero, new(4, 1, 1), 1, yaw: 90)];
        check(At(turned, new(0, 3.5f, 0)).Shares[0] == 1 && At(turned, new(3.5f, 0, 0)).Shares[0] == 0, "Probe mix: the box turns with the probe");

        ProbeBox[] pair = [Box("l", new(-1, 0, 0), new(2)), Box("r", new(1, 0, 0), new(2))];
        var middle = At(pair, Vector3.Zero);
        check(Near(middle.Shares[0], .5f) && Near(middle.Shares[1], .5f) && middle.Bare == 0, "Probe mix: equal probes share the overlap by weight");
        check(At(pair, new(-1, 0, 0)) is { Shares: [1, 0] }, "Probe mix: away from the overlap each room has its own probe");
        ProbeBox[] thin = [Box("p", Vector3.Zero, new(2), .5f), Box("q", new(3, 0, 0), new(2), .5f)];
        var weak = At(thin, new(1.5f, 0, 0));
        check(Near(weak.Shares[0], .5f) && Near(weak.Shares[1], .5f) && Near(weak.Bare, 0), "Probe mix: two half weights make a whole");
        ProbeBox[] apart = [Box("p", Vector3.Zero, new(2), .9f), Box("q", new(4.2f, 0, 0), new(2), .9f)];
        check(At(apart, new(2.1f, 0, 0)).Bare == 1, "Probe mix: a gap between two probes is left bare");

        ProbeBox[] over = [Box("low", Vector3.Zero, new(5), 1, 25), Box("high", Vector3.Zero, new(2), .5f, 26)];
        check(At(over, Vector3.Zero) is { Shares: [0, 1] }, "Probe mix: one step of priority wipes the probe below");
        var fade = At(over, new(1.5f, 0, 0));
        check(Near(fade.Shares[0], .5f) && Near(fade.Shares[1], .5f), "Probe mix: a higher probe fades into the one below at its edge");
        ProbeBox[] three = [Box("a", Vector3.Zero, new(5), 1, 1), Box("b", Vector3.Zero, new(5), 1, 2), Box("c", Vector3.Zero, new(5), 1, 2)];
        check(At(three, Vector3.Zero).Shares is [0, .5f, .5f], "Probe mix: two of the same priority share what they both wiped");

        ProbeBox[] world = [Box("w", Vector3.Zero, new(2), channels: 256)];
        check(At(world, Vector3.Zero, 1) is { Shares: [0], Bare: 1 } && At(world, Vector3.Zero, 257).Bare == 0, "Probe mix: a probe lights only its channels");
        ProbeBox[] none = [Box("n", Vector3.Zero, new(2), ambient: 0)], allow = [Box("y", Vector3.Zero, new(2), ambient: 1)];
        check(At(none, Vector3.Zero).Bare == 1, "Probe mix: a probe without ambient lights nothing");
        check(Near(At(allow, Vector3.Zero, gi: .75f).Shares[0], .25f) && At(one, new(10, 20, 3), gi: .75f).Shares[0] == 1, "Probe mix: an allowing probe yields to the baked GI, an overriding one does not");

        var many = Enumerable.Range(0, 40).Select(i => Box($"m{i:00}", new(10 * i, 0, 0), new(1), priority: 40 - i)).ToArray();
        var chosen = ProbeMix.Choose(many, Vector3.Zero, 1000, out int left);
        check(chosen.Length == 32 && left == 8 && chosen.All(p => p.Transform.Position.X < 320), "Probe coverage: the 32 nearest are kept and the rest counted");
        check(chosen.Zip(chosen.Skip(1)).All(p => p.First.Priority <= p.Second.Priority), "Probe coverage: lowest priority first");
        check(ProbeMix.Choose(many, Vector3.Zero, 25, out _).Length == 3, "Probe coverage: none beyond the reach");
        check(Near(Box("d", new(5, 0, 0), new(2, 1, 1)).Distance(Vector3.Zero), 3), "Probe coverage: the distance is to the box, in metres");

        var element = new AuthoredElement("e:1", "Room", new ElementProperties(ElementKind.ReflectionProbe) { Probe = new() { EdgeScale = new(.9f, .8f, .7f), Priority = 30, VolumeChannels = 256, AmbientMode = "eALLOW_AMBIENT_CONTRIBUTION" } }, new(new(1, 2, 3), Quaternion.Identity, new(4, 3, 2)));
        check(ProbeBox.Of(element, element.Transform) is { Project: true, Priority: 30, Ambient: 1, VolumeChannels: 256, Edge: { X: .9f, Z: .7f } } box && Vector3.Distance(Vector3.Transform(Coordinates.GameToView(new(5, 2, 3)), box.InverseBoxView), Vector3.UnitX) < 1e-4f, "Probe coverage: a project probe is read with its own values");
        check(ProbeBox.Of(element with { Properties = new(ElementKind.Light) }, element.Transform) is null, "Probe coverage: other elements are not probes");

        var colors = Enumerable.Range(0, 32).Select(ProbeCoverageState.Color).ToArray();
        check(colors.All(c => c is { X: >= 0 and <= 1, Y: >= 0 and <= 1, Z: >= 0 and <= 1 } && Vector3.Distance(c, ProbeCoverageState.Uncovered) > .35f), "Probe coverage: no probe is painted red");
        check(Enumerable.Range(0, 8).All(i => Enumerable.Range(0, i).All(j => Vector3.Distance(colors[i], colors[j]) > .2f)), "Probe coverage: the first eight colours are told apart");
        var first = ProbeCoverageState.ColorOf("x1");
        check(ProbeCoverageState.ColorOf("x2") != first && ProbeCoverageState.ColorOf("x1") == first && ProbeCoverageState.Hex(new(1, .05f, 0)) == "#FF0D00", "Probe coverage: a probe keeps its colour");
    }
}
