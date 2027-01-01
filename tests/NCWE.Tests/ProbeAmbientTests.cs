// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using NCWE.Core;

// The ambient light the probes give a surface (ProbeAmbient): from the capture, the sky scale and the lamps to the colour.
static class ProbeAmbientTests
{
    // Every way out of a point, evenly (a Fibonacci sphere), as a capture: what is seen there is up to the caller.
    static ProbeSurfel[] Capture(Func<Vector3, ProbeSurfel> seen, int count = 4096)
    {
        var all = new ProbeSurfel[count];
        for (int i = 0; i < count; i++)
        {
            float z = 1 - (2 * i + 1f) / count, r = MathF.Sqrt(1 - z * z), a = i * 2.39996323f;
            all[i] = seen(new(r * MathF.Cos(a), r * MathF.Sin(a), z)) with { Solid = 4 * MathF.PI / count };
        }
        return all;
    }

    static ProbeSurfel Sky(Vector3 d) => new(d, 1000, -d, default, 1, 0);
    // The inside of a sphere of 3 m.
    static ProbeSurfel Wall(Vector3 d, float albedo) => new(d, 3, -d, new(albedo), 0, 0);

    static bool Near(Vector3 a, Vector3 b, float by = .01f) => Vector3.Distance(a, b) <= by * MathF.Max(1, b.Length());

    public static void Run(Action<bool, string> check)
    {
        // A sky brighter above; a surface under it gets an ambient of its own, as the editor's does.
        static Vector3 Drawn(Vector3 d) => new Vector3(1, 1.5f, 2) * (1 + d.Y);
        static Vector3 Open(Vector3 n) => new Vector3(.5f, .6f, .8f) * (1 + .5f * n.Y);
        var sky = new ProbeSky(Drawn, Open, Vector3.UnitY, new(3));
        ProbeColors LightIn(ProbeSurfel[] capture, ProbeSky under) => ProbeAmbient.Light(capture, Quaternion.Identity, default, under, [], null);
        ProbeColors Light(ProbeSurfel[] capture, IReadOnlyList<ProbeLamp>? lamps = null, float[]? sunlit = null, Quaternion? turn = null) =>
            ProbeAmbient.Light(capture, turn ?? Quaternion.Identity, default, sky, lamps ?? [], sunlit);
        Vector3[] Six(ProbeColors c, float scale) => [.. Enumerable.Range(0, 6).Select(a => c.Ambient(a, scale))];
        Vector3[] faces = [Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ];

        // A room with an opening in its ceiling (game z is up).
        var room = Capture(d => d.Z > .9f ? Sky(d) : Wall(d, .5f));
        var lit = Light(room);
        check(Six(lit, 0).All(c => c == default), "Probe light: a sky scale of 0 and no lamp leave the room black");
        Vector3 floor3 = ProbeAmbient.Toward(Six(lit, .3f), Vector3.UnitY), floor4 = ProbeAmbient.Toward(Six(lit, .4f), Vector3.UnitY);
        check(floor3.Length() > .001f && Near(floor4 * .75f, floor3, 1e-4f) && floor4 != floor3, "Probe light: sky scales of 0.3 and 0.4 give different light, in that ratio");
        check(ProbeAmbient.Toward(Six(lit, 1), -Vector3.UnitY).Length() is > 0 and var below && below < ProbeAmbient.Toward(Six(lit, 1), Vector3.UnitY).Length(), "Probe light: under a skylight the floor gets more than the ceiling, which still gets the light handed on");

        // The game leaves the bottom face of its sky's cube undrawn. Of what each of the six gathers (the squared cosine), that face
        // is 1/3 + 2 / (pi sqrt 3) looking down and a quarter of the rest to each side.
        float under = 1 / 3f + 2 / (MathF.PI * MathF.Sqrt(3)), aside = (1 - under) / 4;
        float Left(Vector3 f) => 1 - (f.Y < 0 ? under : f.Y > 0 ? 0 : aside);
        var even = new ProbeSky(_ => Vector3.One, Open, Vector3.UnitY, default);
        var street = LightIn(Capture(Sky, 40000), even);
        check(faces.All(f => Near(ProbeAmbient.Toward(Six(street, 1), f), Open(f) * Left(f), 3e-3f)), "Probe light: nothing but sky at a scale of 1 is the open sky of the view, less the face the game leaves black");
        check(faces.All(f => Near(ProbeAmbient.Toward(Six(street, .5f), f), ProbeAmbient.Toward(Six(street, 1), f) / 2, 1e-4f)), "Probe light: half the sky scale, half the light");
        var turned = ProbeAmbient.Light(Capture(Sky, 40000), Quaternion.CreateFromYawPitchRoll(.4f, 1, .7f), default, even, [], null);
        check(faces.All(f => Near(ProbeAmbient.Toward(Six(turned, 1), f), Open(f) * Left(f), 3e-3f)), "Probe light: the black face is the world's, however the probe is turned");

        // The day's sky: the horizon goes on below it down to that face, so a ceiling gets its colour, and little of it.
        Vector3 low = new(.35f, .4f, .5f), high = new(.03f, .08f, .2f);
        var drawn = LightIn(Capture(Sky, 40000), new ProbeSky(d => ProbeAmbient.SkyAt(d, low, high), n => ProbeAmbient.SkyMean(n, low, high), Vector3.UnitY, default));
        Vector3 DaySky(Vector3 f) => ProbeAmbient.SkyMean(f, low, high) - low * (1 - Left(f));
        check(faces.All(f => Near(ProbeAmbient.Toward([.. drawn.Sky], f), DaySky(f), 3e-3f) && Near(ProbeAmbient.Toward([.. drawn.SkyMirror], f), DaySky(f), 3e-3f)), "Probe light: the mean of the sky about each direction");
        check(Near(ProbeAmbient.SkyMean(-Vector3.UnitY, low, high), low) && ProbeAmbient.SkyMean(Vector3.UnitY, low, high).X < ProbeAmbient.SkyMean(Vector3.UnitX, low, high).X, "Probe light: the sky under the horizon keeps the horizon's colour");

        // A closed room of one colour, a light of 1 on all of it: the sum of the rounds is a / (1 - a) with an albedo of a.
        foreach (float a in new[] { .2f, .5f, .8f })
        {
            var closed = Capture(d => Wall(d, a));
            var lamp = new ProbeLamp(default, 1000, new(9), 0, Vector3.UnitY, 1, 0, false, false, 511);
            var c = Light(closed, [lamp]);
            // The lamp in the middle: 9 / 3 m squared = 1 on every wall, head on.
            check(faces.All(f => Near(ProbeAmbient.Toward(Six(c, 0), f), new(a / (1 - a)), .02f)), $"Probe light: a closed room of albedo {a} gathers all its bounces");
        }

        // Turned with the probe: red to the probe's right (+X), nothing elsewhere.
        var side = Capture(d => d.X > .5f ? Wall(d, 0) with { Albedo = new(1, 0, 0) } : Wall(d, 0));
        ProbeLamp middle = new(default, 1000, new(9), 0, Vector3.UnitY, 1, 0, false, false, 511);
        var right = Six(Light(side, [middle]), 0);
        var quarter = Six(Light(side, [middle], turn: Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2)), 0);
        Vector3 toRight = Coordinates.GameToView(Vector3.UnitX), toFront = Coordinates.GameToView(Vector3.UnitY);
        // Weighed by the squared cosine, the red cap is 7/8 of what is seen to the right, 0.156 of what is seen to the front, and
        // the bounces between its own patches add a little.
        float ahead = ProbeAmbient.Toward(right, toFront).X;
        check(ProbeAmbient.Toward(right, toRight).X is > .87f and < 1 && ahead is > .15f and < .2f && ProbeAmbient.Toward(right, -toRight).X < .001f, "Probe light: a surface is lit by what it faces");
        check(Near(ProbeAmbient.Toward(quarter, toFront), ProbeAmbient.Toward(right, toRight)) && ProbeAmbient.Toward(quarter, toRight).X is > .15f and < .2f && ProbeAmbient.Toward(quarter, -toFront).X < .001f, "Probe light: the capture turns with the probe");

        // The sun: only where it reaches.
        var hall = Capture(d => Wall(d, .5f));
        float[] none = new float[hall.Length], all = [.. Enumerable.Repeat(1f, hall.Length)];
        check(Six(Light(hall, sunlit: none), 0).All(c => c == default) && Six(Light(hall, sunlit: all), 0)[3].X > .1f, "Probe light: the sun counts only on the surfaces it reaches");

        // What the captured surfaces reflect, besides their colour.
        ProbeSurfel Sheen(Vector3 d, float albedo, float f0, float rough) => Wall(d, albedo) with { F0 = new(f0), Rough = rough };
        float Gathered(float albedo, float f0, float rough) => ProbeAmbient.Toward(Six(Light(Capture(d => Sheen(d, albedo, f0, rough)), [middle]), 0), Vector3.UnitY).X;
        float back = .06f + ProbeAmbient.Reflected(new(.04f), .5f, 1).X;
        check(Math.Abs(ProbeAmbient.Reflected(new(1), 1, 1).X - .45f) < .002f && ProbeAmbient.Reflected(new(.04f), .5f, .05f).X > 1.5f * ProbeAmbient.Reflected(new(.04f), .5f, 1).X, "Probe light: a surface reflects more at a grazing angle");
        check(Math.Abs(Gathered(.06f, .04f, .5f) - .06f / (1 - back)) < .003f, "Probe light: a dark room gathers the sheen of its walls with their colour");
        check(Gathered(0, .9f, .3f) == 0 && ProbeAmbient.Toward(Six(Light(Capture(d => d.Z > .9f ? Sky(d) : Sheen(d, 0, .9f, .3f))), 1), -Vector3.UnitY).X > .05f, "Probe light: metal walls hand on the sky's light");
        Vector3[] dull = Six(Light(Capture(d => d.Z > .9f ? Sky(d) : Wall(d, .06f))), 1), shiny = Six(Light(Capture(d => d.Z > .9f ? Sky(d) : Sheen(d, .06f, .04f, .5f))), 1);
        check(ProbeAmbient.Toward(shiny, -Vector3.UnitY).X > 1.3f * ProbeAmbient.Toward(dull, -Vector3.UnitY).X && ProbeAmbient.Toward(shiny, Vector3.UnitY).X < 1.05f * ProbeAmbient.Toward(dull, Vector3.UnitY).X, "Probe light: over a dark floor the ceiling gets much of its light from the floor's sheen");

        // Lamps.
        ProbeLamp plain = new(new(0, 2, 0), 4, new(1, 1, 1), 0, -Vector3.UnitY, MathF.Cos(.3f), MathF.Cos(.5f), false, false, 511);
        float window = 1 - 1f / 16;
        check(Near(plain.At(default, Vector3.UnitY), new(window * window / 4), 1e-4f) && plain.At(default, -Vector3.UnitY) == default && plain.At(new(0, -3, 0), Vector3.UnitY) == default, "Probe light: a lamp falls with the square of the distance, to its radius, on the side that faces it");
        check((plain with { Linear = true }).At(default, Vector3.UnitY).X > plain.At(default, Vector3.UnitY).X && Near((plain with { Source2 = 4 }).At(default, Vector3.UnitY), new(window * window / 8), 1e-4f), "Probe light: linear falloff and the size of the source count");
        var cone = plain with { Cone = true };
        check(cone.At(default, Vector3.UnitY) == plain.At(default, Vector3.UnitY) && cone.At(new(1.9f, 0, 0), Vector3.UnitY) == default && plain.At(new(1.9f, 0, 0), Vector3.UnitY) != default, "Probe light: a cone lights nothing outside itself");

        // The mix at a point, each probe one flat colour.
        static ProbeBox Box(string id, Vector3 half, float edge = 1, int priority = 25, int ambient = 2, uint channels = 511, float yaw = 0, Vector3 at = default) =>
            ProbeBox.Of(id, id, true, new PlacementTransform(at, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, yaw * MathF.PI / 180), half), new(edge), priority, ambient, channels)!;
        static Vector3[] Flat(float x, float y) => [.. Enumerable.Repeat(new Vector3(x, y, 0), 6)];
        static (Vector3 Light, float Cover) At(ProbeBox[] probes, Vector3[][] colors, Vector3 game, uint channels = 256, float gi = 0) => ProbeAmbient.At(probes, colors, Coordinates.GameToView(game), Vector3.UnitY, channels, gi);
        Vector3[] red = Flat(1, 0), green = Flat(0, 1);
        check(At([Box("a", new(4)), Box("b", new(2), priority: 26)], [red, green], new(1, 0, 0)) is { Light: { X: 0, Y: 1 }, Cover: 1 }, "Probe light: the higher priority replaces the one under it");
        check(Near(At([Box("a", new(4)), Box("b", new(2))], [red, green], new(1, 0, 0)).Light, new(.5f, .5f, 0), 1e-4f), "Probe light: equal priorities share the point");
        check(At([Box("a", new(4), channels: 2), Box("b", new(4), priority: 1)], [red, green], new(1, 0, 0)).Light == new Vector3(0, 1, 0), "Probe light: a probe of other channels gives this surface nothing");
        check(At([Box("long", new(4, 1, 1), yaw: 90)], [red], new(0, 3, 0)).Cover == 1 && At([Box("long", new(4, 1, 1), yaw: 90)], [red], new(3, 0, 0)) is { Light: { X: 0 }, Cover: 0 }, "Probe light: the box turns with the probe");
        var uneven = ProbeBox.Of("u", "u", true, new(default, Quaternion.Identity, new(2)), new(.9f, .5f, 0), 1, 2, 511)!;
        check(Near(new(At([uneven], [red], new(1.5f, 0, 0)).Cover, At([uneven], [red], new(0, 1.5f, 0)).Cover, At([uneven], [red], new(0, 0, 1.5f)).Cover), new(1, .5f, .25f), 1e-3f), "Probe light: each axis fades by its own edge");
        check(Near(new(At([Box("g", new(4), ambient: 1)], [red], default, gi: .25f).Cover, At([Box("g", new(4), ambient: 0)], [red], default).Cover, At([Box("g", new(4))], [red], default, gi: 1).Cover), new(.75f, 0, 1), 1e-4f), "Probe light: the ambient mode says what the baked light keeps");

        // The probes each tile of the view keeps: none that weighs on a surface or on the air before it may be missing.
        var dice = new Random(5);
        float D(float from, float to) => from + (to - from) * dice.NextSingle();
        int lost = 0, weighed = 0, kept = 0, seen = 0;
        for (int scene = 0; scene < 300; scene++)
        {
            var eye = new Vector3(D(-6, 6), D(-2, 2), D(-6, 6));
            var turn = Quaternion.CreateFromYawPitchRoll(D(0, 6.28f), D(-1.4f, 1.4f), 0);
            float near = .05f, tall = 1 / MathF.Tan(D(.25f, .8f)), aspect = D(.6f, 2.4f);
            var clip = Matrix4x4.CreateLookAt(eye, eye + Vector3.Transform(-Vector3.UnitZ, turn), Vector3.Transform(Vector3.UnitY, turn)) * new Matrix4x4(tall / aspect, 0, 0, 0, 0, tall, 0, 0, 0, 0, 0, -1, 0, 0, near, 0);
            var boxes = Enumerable.Range(0, 32).Select(i => ProbeBox.Of("t" + i, "", true, new(Coordinates.ViewToGame(new(D(-20, 20), D(-6, 6), D(-20, 20))), Quaternion.CreateFromYawPitchRoll(D(0, 6), D(0, .5f), 0), new(D(.3f, 8), D(.3f, 8), D(.3f, 3))), new(.9f), 0, 2, 511)!).ToArray();
            var tiles = new uint[ProbeTiles.Across * ProbeTiles.Down];
            for (int i = 0; i < boxes.Length; i++) ProbeTiles.Mark(tiles, i, boxes[i].Transform.BoxViewMatrix * clip);
            Matrix4x4.Invert(clip, out var unclip);
            for (int n = 0; n < 60; n++)
            {
                float x = D(-1, 1), y = D(-1, 1), away = MathF.Exp(D(-3, 5));
                var far = Vector4.Transform(new Vector4(x, y, .001f, 1), unclip);
                var at = eye + Vector3.Normalize(new Vector3(far.X, far.Y, far.Z) / far.W - eye) * away;
                uint mask = tiles[Math.Min((int)((.5f - y * .5f) * ProbeTiles.Down), ProbeTiles.Down - 1) * ProbeTiles.Across + Math.Min((int)((x * .5f + .5f) * ProbeTiles.Across), ProbeTiles.Across - 1)];
                kept += BitOperations.PopCount(mask);
                seen++;
                for (int i = 0; i < boxes.Length; i++)
                {
                    bool counts = ProbeMix.Weight(Vector3.Transform(at, boxes[i].InverseBoxView), ProbeMix.Falloff(boxes[i].Edge)) > 0 || ProbeAmbient.Air([boxes[i]], [red], eye, at).Cover > 1e-4f;
                    if (counts) weighed++;
                    if (counts && (mask >> i & 1) == 0) lost++;
                }
            }
        }
        check(lost == 0 && weighed > 10000, $"Probe tiles: no probe that weighs on a pixel is left out ({lost} of {weighed})");
        check(kept < seen * 32 / 3, $"Probe tiles: a pixel visits few of the 32 probes ({(float)kept / seen:0.0})");

        // The air between the eye and a point.
        static (Vector3 Light, float Cover) Air(ProbeBox[] probes, Vector3[][] colors, Vector3 eye, Vector3 to) => ProbeAmbient.Air(probes, colors, Coordinates.GameToView(eye), Coordinates.GameToView(to));
        check(Air([Box("a", new(4))], [red], new(-3, 0, 0), new(3, 1, 0)) is { Cover: > .999f, Light: { X: > .999f, Y: 0 } }, "Probe fog: inside a room the air has the light of its probe");
        check(Air([Box("a", new(4))], [red], default, new(400, 0, 0)).Cover is > .01f and < .011f && Air([Box("a", new(4))], [red], new(0, 9, 0), new(400, 9, 0)).Cover == 0, "Probe fog: through the window the street's air keeps the sky's light");
        check(Near(Air([Box("a", new(3), at: new(-3, 0, 0)), Box("b", new(3), at: new(3, 0, 0))], [red, green], new(-5, 0, 0), new(5, 0, 0)).Light, new(.5f, .5f, 0), .02f), "Probe fog: two rooms share the way by their lengths");
        check(Near(Air([Box("a", new(4)), Box("b", new(4), priority: 26)], [red, green], new(-3, 0, 0), new(3, 0, 0)).Light, new(0, 1, 0), 1e-4f), "Probe fog: the higher priority replaces the one under it");
    }
}
