// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using NCWE.Core;

// The colour of the game's lamps (LampColour), their shape as the ambient sees it (ProbeLamp), its sky (GameSky) and its fog volumes
// (GameFogArea).
static class GameLightTests
{
    public static void Run(Action<bool, string> check)
    {
        static bool Near(float a, float b, float share = .02f) => Math.Abs(a - b) <= Math.Abs(b) * share + 1e-6f;
        static float Luminance(Vector3 c) => Vector3.Dot(c, new(.2126f, .7152f, .0722f));

        Vector3 warm = LampColour.Kelvin(2700), white = LampColour.Kelvin(6500), cold = LampColour.Kelvin(12000);
        check(Near(Luminance(warm), 1) && Near(Luminance(white), 1) && Near(Luminance(cold), 1), "Lamp colour: a temperature changes the hue, not the brightness");
        check(warm.X > warm.Y && warm.Y > warm.Z && cold.Z > cold.X && Vector3.Distance(white, Vector3.One) < .1f, $"Lamp colour: warm to cold, 6500 K white ({white})");
        check(LampColour.Kelvin(20000) == LampColour.Kelvin(15000) && LampColour.Kelvin(100) == LampColour.Kelvin(1000) && LampColour.Kelvin(1000).Z >= 0, "Lamp colour: temperatures out of range are held");
        check(Near(LampColour.Of(new(.5f), 0).X, .2140f) && LampColour.Of(Vector3.One, 0) == Vector3.One && LampColour.Of(Vector3.Zero, 4000) == Vector3.Zero, "Lamp colour: sRGB made linear, no temperature leaves it alone");

        // A lamp 2 m over a floor.
        var bulb = new ProbeLamp(new(0, 0, 2), 100, Vector3.One, 0, -Vector3.UnitZ, 0, 0, false, false, ~0u);
        check(Near(bulb.At(default, Vector3.UnitZ).X, .25f) && bulb.At(default, -Vector3.UnitZ) == default && (bulb with { Radius = 1.9f }).At(default, Vector3.UnitZ) == default, "Lamp: the square of the distance, from the front, within its reach");
        check(Near((bulb with { Position = new(0, 0, .1f), Clamp = 18 }).At(default, Vector3.UnitZ).X, 18) && (bulb with { Position = new(0, 0, .1f) }).At(default, Vector3.UnitZ).X > 90, "Lamp: a clamped one stops at its limit up close");
        var spot = bulb with { Cone = true, CosInner = 1, CosOuter = 0 };
        Vector3 aside = new(2, 0, 0);
        float soft = spot.At(aside, Vector3.UnitZ).X, hard = (spot with { Softness = 2 }).At(aside, Vector3.UnitZ).X, open = bulb.At(aside, Vector3.UnitZ).X;
        check(Near(soft / open, MathF.Sqrt(.5f)) && Near(hard / open, .5f) && spot.At(new(0, 0, 3), -Vector3.UnitZ) == default, $"Lamp: the cone fades to the power of its softness ({soft / open:0.000}, {hard / open:0.000})");
        // A tube gives next to nothing more than a bulb from far away, and spreads along itself up close.
        var tube = bulb with { Half = new(1, 0, 0) };
        Vector3 far = new(0, 0, -28);
        check(Near(tube.At(far, Vector3.UnitZ).X, bulb.At(far, Vector3.UnitZ).X, .01f), "Lamp: a tube seen from far is a bulb");
        check(tube.At(new(1, 0, 0), Vector3.UnitZ).X / tube.At(default, Vector3.UnitZ).X > bulb.At(new(1, 0, 0), Vector3.UnitZ).X / bulb.At(default, Vector3.UnitZ).X, "Lamp: a tube lights along itself");
        check(Near(tube.At(new(.7f, 1, 0), Vector3.UnitZ).X, tube.At(new(-.7f, 1, 0), Vector3.UnitZ).X, .001f), "Lamp: a tube lights both ways alike");

        // A material's layer: twice its tint, where its roughness texture lets it show.
        var paint = new MaterialLayer(1, 0, 0, 0, new(.2f, .1f, .05f), 1, default, 1, 1, new(1, 0, 1, 0), new(1, 0, 1, 0));
        check(paint.TintAt(0) == new Vector3(.4f, .2f, .1f) && paint.TintAt(1) == paint.TintAt(0), "Material: a layer's tint counts twice, everywhere unless its template says where");
        var worn = paint with { TintLevels = new(-2.68f, 2.68f, .06f, .94f) };
        check(Vector3.Distance(worn.TintAt(0), paint.TintAt(0)) < 1e-4f && Near(worn.TintAt(1).X, 1 - .94f * .6f) && (paint with { TintLevels = new(1, 0, 1, 0) }).TintAt(0) == Vector3.One, "Material: where the mask is off, the layer keeps its own picture");

        var plain = new ScreenPicture(new(0, 1, 1)); var blue = new ScreenPicture(new(.55f, .9f, 1)); Vector3 gold = new(1, .5f, 0), grey = new(.3f, .3f, .3f);
        check(!plain.Turns && Vector3.Distance(plain.Shown(gold), gold) < 1e-5f && blue.Turns && blue.Shown(grey) == grey, "Screen: an unturned picture keeps its colors, and grey stays grey");
        Vector3 shown = blue.Shown(gold);
        check(shown.Z > shown.Y && shown.Y > shown.X && Near(shown.Z, 1) && Near(shown.X, .1f), "Screen: the golden picture turned makes the blue screen, as bright");

        check(GameSky.At(3) is null && GameSky.At(22) is null && GameSky.At(36) == GameSky.At(12) && GameSky.At(-12) == GameSky.At(12), "Sky: the clear day's only, round the clock");
        check(GameSky.At(12) is { } noon && noon.Horizon == new Vector3(17.22f, 23.32f, 29.90f) && GameSky.At(11.5f) is { } late && Near(late.Zenith.Z, (13.87f + 13.88f) / 2), "Sky: the hours' own values, and between them");
        bool even = true;
        for (float h = GameSky.FirstHour; h + .05f <= GameSky.LastHour; h += .05f) even &= GameSky.At(h) is { } a && GameSky.At(h + .05f) is { } b && Vector3.Distance(a.Horizon, b.Horizon) < 2.5f && Vector3.Min(a.Horizon, a.Zenith).X >= 0;
        check(even, "Sky: no jump from an hour to the next");
        check(GameSky.At(12)!.Value.Zenith.Z > GameSky.At(12)!.Value.Zenith.X * 3 && GameSky.At(18.5f)!.Value.Horizon.X > GameSky.At(18.5f)!.Value.Horizon.Z * 2, "Sky: blue at noon, red at the horizon at dusk");

        var street = GameFogArea.Of(100, -1, 1, false, false, 0, 12);
        var room = GameFogArea.Of(.01f, -1, 1, true, false, 0, 12);
        check(Near(street.Density, .3f) && Near(street.Absorption, .04f) && Near(street.Ambient, GameFogArea.LocalAmbient(12)), "Fog volume: shares of the environment's own");
        check(room.Density == .01f && Near(room.Absorption, .04f) && room.Ambient == 1 && GameFogArea.Of(.01f, .5f, 1, true, false, 0, 12).Absorption == .5f, "Fog volume: an absolute one keeps its own");
        check(GameFogArea.Of(0, -1, 1, true, true, 10, 0).Density == 0, "Fog volume: clear air stays clear");
        check(GameFogArea.Of(1, -1, 1, true, true, 125, 12).Density == 1 && Near(GameFogArea.Of(1, -1, 1, true, true, 225, 12).Density, MathF.Exp(-1)) && GameFogArea.Of(1, -1, 1, true, false, 225, 12).Density == 1, "Fog volume: thinner high up, where it is asked to be");
        check(GameFogArea.Of(1, -1, 1, false, false, 0, 0).Ambient == 1 && GameFogArea.LocalAmbient(12) < .2f, "Fog volume: the ambient's share follows the hour and stops at one");

        // The shadows of the project's own meshes follow their node, as the export writes it.
        AuthoredPlacement wall = new("a:shadow-test", "wall", new(1, "wall.mesh"), new(default, Quaternion.Identity, Vector3.One));
        MeshShadowFlags.SetProject(wall);
        check(MeshShadowFlags.Casts(wall.Id, 1) == (true, true), "Mesh shadows: a project mesh casts unless its mesh says otherwise");

        // Which of the game's nets of light probes a point takes: the first volume that holds it says.
        Matrix4x4 there = Matrix4x4.CreateRotationZ(.6f) * Matrix4x4.CreateTranslation(1200, -640, 17);
        Vector3 At(float x, float y, float z) => Vector3.Transform(new(x, y, z), there);
        Vector2[] bend = [new(0, 0), new(10, 0), new(10, 4), new(4, 4), new(4, 10), new(0, 10)];
        GiVolume house = GiVolume.Upright(bend, 0, 3, there, true, 21)!, yard = GiVolume.Upright([new(1, 1), new(3, 1), new(3, 3), new(1, 3)], 0, 3, there, false, 40)!;
        check(house.Holds(At(8, 2, 1)) && house.Holds(At(2, 8, 2.9f)) && !house.Holds(At(7, 7, 1)) && !house.Holds(At(2, 8, 3.1f)) && !house.Holds(At(2, 8, -.1f)), "GI volume: an L holds its two arms and not the corner it leaves out");
        GiVolume box = GiVolume.Upright([new(-.5f, -.5f), new(.5f, -.5f), new(.5f, .5f), new(-.5f, .5f)], 0, 1, Matrix4x4.CreateScale(4) * there, true, 5)!;
        check(box.Holds(At(1, 1, 3.9f)) && !box.Holds(At(2.1f, 1, 1)) && !box.Holds(At(1, 1, 4.1f)), "GI volume: a box, sized by its scale");
        GiVolume[] ordered = GiVolume.Order([house, yard], At(2, 2, 1), 150, 96);
        check(GiVolume.NetAt(ordered, At(2, 2, 1)) == 0 && GiVolume.NetAt(ordered, At(8, 2, 1)) == 2 && GiVolume.NetAt(ordered, At(20, 2, 1)) == 0 && (house with { Group = 1 }).Net == 3, "GI volume: the higher priority decides, and outside every volume it is the open air");
        check(GiVolume.Order([house], At(400, 0, 0), 150, 96).Length == 0 && GiVolume.Order([house, yard], At(2, 2, 1), 150, 1).Length == 1, "GI volume: only the near ones, up to the bound");
        check(GiVolume.NetAt(GiVolume.Order([house with { Priority = 200, Runtime = false }, yard], At(8, 2, 1), 150, 96), At(8, 2, 1)) == 0, "GI volume: one made for the bake alone decides nothing");
        Points(check);
        Decals(check);
    }

    private static void Points(Action<bool, string> check)
    {
        uint p = GiPoints.Pack(5 | 3 << 4 | 14 << 8, 255, 128, 0);
        check(Vector3.Distance(GiPoints.Place(p, Vector3.UnitZ), new Vector3(1.25f, .75f, 3.625f)) < 1e-5f, "GI point: a quarter of a metre a step, half a step off along its facing");
        Vector3 colour = GiPoints.Colour(p);
        check(colour.X == 1f && MathF.Abs(colour.Y - .254f) < .01f && colour.Z == 0f, "GI point: its colour is the stored one squared");
        check(GiPoints.Returned(Vector3.Zero) == new Vector3(.5f) && GiPoints.Returned(Vector3.One) == Vector3.One, "GI point: black sends half of a probe's light back, white all of it");
        // A brick with two walls' worth of points, one white and one black, a probe near each end and one nearer that does not see it.
        Vector3[] probes = [new(-1, 2, 2), new(5, 2, 2), new(2, 2, 2)];
        uint left = GiPoints.Pack(0 | 8 << 4 | 8 << 8, 255, 255, 255), right = GiPoints.Pack(15 | 8 << 4 | 8 << 8, 0, 0, 0);
        var back = new List<(int Probe, Vector3 Share)>();
        GiPoints.Bounces([left, left, left, right], Vector3.Zero, Vector3.UnitZ, [0, 1], probes, back);
        check(back.Count == 2 && back[0].Probe == 0 && back[1].Probe == 1 && MathF.Abs(back[0].Share.X - .75f) < 1e-5f && MathF.Abs(back[1].Share.X - .125f) < 1e-5f, "GI points: each takes the light of the nearest probe that sees its brick, by its share of it");
        GiPoints.Bounces([left], Vector3.Zero, Vector3.UnitZ, [], probes, back);
        check(back.Count == 0, "GI points: a brick no probe sees gets nothing back");
    }

    private static void Decals(Action<bool, string> check)
    {
        var seam = new DecalBlend(2, .75f, 0);
        check(MathF.Abs(seam.Steep - 1) < 1e-5f && MathF.Abs(seam.Share(.5f, 1) - .5f) < 1e-5f && seam.Share(1, 1) == 1 && MathF.Abs(seam.Share(.1f, 1) - .02f) < 1e-5f, "decal: its colour goes by the square of the mask, times its strength");
        check(new DecalBlend(0, 1, 0).Share(1, 1) == 0, "decal: one with relief alone adds no colour");
        check(MathF.Abs((seam with { SecondShare = .5f, Colour = 1 }).Share(1, 1) - .5f) < 1e-5f, "decal: the second mask takes its share away");
        var recolored = new DecalBlend(1, 0, 0) { Gradient = 1 };
        check(MathF.Abs(recolored.Share(.5f, 1) - .5f) < 1e-5f && MathF.Abs((recolored with { Contrast = .9f }).Share(.6f, 1) - 1) < 1e-3f, "decal: a recolored one goes by the mask itself, cut sharper by its contrast");
    }
}
