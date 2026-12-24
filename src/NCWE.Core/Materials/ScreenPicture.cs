// SPDX-License-Identifier: GPL-3.0-only
// The colors of the game's lit pictures, as its compiled shaders make them.
using System.Numerics;

namespace NCWE.Core;

// parallaxscreen.mt: one picture seen at three depths (Weights, Separation apart along the view), stacked as
// 1 - (1 - a)(1 - b)(1 - c), then its hue turned and its saturation scaled: the same grey or golden picture makes the blue,
// the red and the green screens. Turn: (hue in turns, saturation, value); its transparent sibling only has that part here
// (Weights zero: ScreenLook has its depths). Black: how much the unlit parts are lifted.
public sealed record ScreenPicture(Vector3 Turn, Vector3 Weights = default, float Separation = 0, float Scale = 1, float Black = 0)
{
    public bool Turns => Turn != new Vector3(0, 1, 1);

    public Vector3 Shown(Vector3 color)
    {
        float top = MathF.Max(color.X, MathF.Max(color.Y, color.Z)), range = top - MathF.Min(color.X, MathF.Min(color.Y, color.Z));
        if (range <= 0) return color * Turn.Z;
        float hue = color.X >= top ? (color.Y - color.Z) / range : color.Y >= top ? (color.Z - color.X) / range + 2 : (color.X - color.Y) / range + 4;
        hue = hue / 6 + Turn.X; hue = (hue - MathF.Floor(hue)) * 6;
        float saturation = Turn.Y * range / top;
        float Channel(float v) => ((Math.Clamp(v, 0, 1) - 1) * saturation + 1) * top * Turn.Z;
        return new(Channel(MathF.Abs(hue - 3) - 1), Channel(2 - MathF.Abs(hue - 2)), Channel(2 - MathF.Abs(hue - 4)));
    }
}

// signages.mt where its color is not one: the picture's red picks one of six colors, the brightest running from the
// material's own color to End. Uniform: the material's own color all over.
public sealed record SignColors(bool Uniform, Vector3 End, Vector3 Two, Vector3 Three, Vector3 Four, Vector3 Five, Vector3 Six,
    float GradientScale, float GradientAcross, float GradientStart);
