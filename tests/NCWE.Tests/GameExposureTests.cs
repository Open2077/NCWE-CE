// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using System.Runtime.InteropServices;
using NCWE.Core;

// The game's exposure, daylight and vignette (GameExposure), and the colour LUT run backwards (GradeInverse).
static class GameExposureTests
{
    public static void Run(Action<bool, string> check)
    {
        static bool Near(float a, float b, float share = .02f) => Math.Abs(a - b) <= Math.Abs(b) * share + 1e-6f;
        float Flat(float value) => GameExposure.Level(Enumerable.Repeat(value, 4096).ToArray());
        check(Near(Flat(.3f), .3f) && Near(Flat(4f), 4f), $"Exposure: an even frame measures itself ({Flat(.3f):0.000}, {Flat(4f):0.000})");
        check(Flat(0) == 0 && GameExposure.Level([]) == 0 && float.IsFinite(GameExposure.Exposure(0, 12)), "Exposure: a black frame has no level and a finite exposure");
        // 2 % of black specks and 3 % of lamps do not move it.
        float[] specks = [.. Enumerable.Repeat(.005f, 80), .. Enumerable.Repeat(.5f, 3796), .. Enumerable.Repeat(200f, 120)];
        check(Near(GameExposure.Level(specks), .5f, .03f), $"Exposure: a few lamps and specks are left out ({GameExposure.Level(specks):0.000})");
        float[] halves = [.. Enumerable.Repeat(.25f, 2000), .. Enumerable.Repeat(1f, 2000)];
        check(Near(GameExposure.Level(halves), .5f, .03f), $"Exposure: the mean is geometric ({GameExposure.Level(halves):0.000})");
        // Within the bounds every place comes out at one brightness; outside them it does not.
        check(Near(GameExposure.Exposure(1, 12)*1, .0664f, .01f) && Near(GameExposure.Exposure(3, 12)*3, .0664f, .01f), "Exposure: rooms within the bounds end equally bright");
        check(GameExposure.Exposure(.01f, 12) == GameExposure.Exposure(.02f, 0) && Near(GameExposure.Exposure(.01f, 12), 1.22f, .01f), $"Exposure: a dark room stays dark ({GameExposure.Exposure(.01f, 12):0.00})");
        check(GameExposure.Exposure(5, 0) > GameExposure.Exposure(5, 12)*3, "Exposure: at night a bright place burns out");
        check(Near(GameExposure.MaximumEv(12), 5.38f) && Near(GameExposure.MaximumEv(23), 1) && Near(GameExposure.MaximumEv(0), 1) && Near(GameExposure.MaximumEv(4.5f), 2.2f), "Exposure: the bound follows the hour");
        // The grid: even at night, and denser at the centre by day; always on the frame.
        check(Vector2.Distance(GameExposure.Tap(0, 0, 0), new(.5f/128)) < 1e-5f && Vector2.Distance(GameExposure.Tap(127, 64, 0), new(127.5f/128, 64.5f/128)) < 1e-5f, "Exposure: an even grid at night");
        float Inner(float centre) { int n = 0; for (int y = 0; y < 128; y++) for (int x = 0; x < 128; x++) { var p = GameExposure.Tap(x, y, centre); if (Math.Abs(p.X - .5f) < .25f && Math.Abs(p.Y - .5f) < .25f) n++; } return n/16384f; }
        check(Near(Inner(0), .25f, .05f) && Inner(2.25f) > .4f, $"Exposure: by day the centre counts more ({Inner(0):0.00}, {Inner(2.25f):0.00})");
        // Daylight against the lamps.
        check(GameExposure.DayGain(0, .3f) == 1 && GameExposure.DayGain(12, .356f) is > 23 and < 25, $"Daylight: how the noon sky outweighs the lamps ({GameExposure.DayGain(12, .356f):0.0})");
        bool falls = true; for (float h = 12; h < 21; h += .25f) falls &= GameExposure.SkyLight(h + .25f) <= GameExposure.SkyLight(h);
        check(falls && GameExposure.SkyLight(22) == 0, "Daylight: the sky dims to the night");
        check(GameExposure.Vignette(new(.5f), 1.78f) == 1 && Near(GameExposure.Vignette(Vector2.Zero, 1.78f), MathF.Pow(1.24f, -8)) && GameExposure.Vignette(new(0, .5f), 1.78f) < GameExposure.Vignette(new(.5f, 0), 1.78f), "Vignette: none at the centre, darkest in the corners");
        // A LUT that only bends the light: backwards it gives the light back, grey or coloured.
        const int size = 32;
        var lut = new Vector4[size*size*size];
        for (int b = 0; b < size; b++) for (int g = 0; g < size; g++) for (int r = 0; r < size; r++)
        {
            float Curve(int i) { float c = i/31f, x = c > .149658f ? (MathF.Pow(10, (c - .385537f)/.24719f) - .052272f)/5.555556f : (c - .092809f)/5.367655f; return Math.Clamp(x/(x + .6f), 0, 1); }
            lut[(b*size + g)*size + r] = new(Curve(r), Curve(g), Curve(b), 1);
        }
        var texels = MemoryMarshal.AsBytes(lut.AsSpan()).ToArray();
        var inverse = new GradeInverse(texels, size, 2, 0);
        float worst = 0; string where = "";
        foreach (var x in new Vector3[] { new(.004f), new(.01f), new(.05f), new(.2f), new(.8f), new(2.5f), new(.3f, .1f, .05f), new(.02f, .05f, .12f), new(.9f, .7f, .4f) })
        {
            var d = GradeInverse.Forward(texels, size, 2, 0, x);
            float want = .2126f*x.X + .7152f*x.Y + .0722f*x.Z, off = Math.Abs(MathF.Log2(inverse.Luminance(d.X, d.Y, d.Z)/want));
            if (off > worst) { worst = off; where = $"{x}: {inverse.Luminance(d.X, d.Y, d.Z):0.0000} for {want:0.0000}"; }
        }
        check(worst < .25f, $"Colour LUT backwards: within a quarter of a stop ({worst:0.00} stop at {where})");
    }
}
