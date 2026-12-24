// SPDX-License-Identifier: GPL-3.0-only
// Which probes can reach a pixel, by where it is on the screen: a bit for each probe in each tile of a coarse grid over the view.
// The way from the eye to a point stays on one pixel, so a box is met by it, or holds its end, only where the box is drawn: the
// tiles its outline touches. The shader (AmbientMask in MaterialRendering.cs) visits only those probes, in the same order; the
// others would have weighed nothing, so the picture is the same.
using System.Numerics;

namespace NCWE.Core;

public static class ProbeTiles
{
    public const int Across = 64, Down = 36;

    // What lies nearer the camera's plane than this is cut off (metres), and what a tile is widened by, in tiles.
    private const double Near = 1e-3, Margin = .02;

    // Sets the probe's bit in the tiles its box touches. boxToClip: from the box's own space (-1 to 1) to the view's clip space.
    public static void Mark(Span<uint> tiles, int probe, Matrix4x4 boxToClip)
    {
        Span<(double X, double Y, double W)> corners = stackalloc (double, double, double)[8];
        // The fog's boxes, the larger ones (ProbeAmbient.AirBox).
        const float size = 1 / ProbeAmbient.AirBox;
        for (int i = 0; i < 8; i++)
        {
            var c = Vector4.Transform(new Vector3((i & 1) == 0 ? -size : size, (i & 2) == 0 ? -size : size, (i & 4) == 0 ? -size : size), boxToClip);
            corners[i] = (c.X, c.Y, c.W);
        }
        // The outline lies on the box's edges, cut at the camera's plane, and on those of the cut.
        Span<(double X, double Y)> from = stackalloc (double, double)[12 + 66], to = stackalloc (double, double)[12 + 66], cut = stackalloc (double, double)[12];
        int lines = 0, cuts = 0;
        static (double, double) Tile(double x, double y, double w) => ((x / w * .5 + .5) * Across, (.5 - y / w * .5) * Down);
        for (int i = 0; i < 8; i++)
            for (int axis = 1; axis < 8; axis <<= 1)
            {
                if ((i & axis) != 0) continue;
                var (a, b) = (corners[i], corners[i | axis]);
                if (a.W < Near && b.W < Near) continue;
                if (a.W < Near || b.W < Near)
                {
                    if (a.W < Near) (a, b) = (b, a);
                    double t = (a.W - Near) / (a.W - b.W);
                    b = (a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, Near);
                    cut[cuts++] = Tile(b.X, b.Y, b.W);
                }
                (from[lines], to[lines++]) = (Tile(a.X, a.Y, a.W), Tile(b.X, b.Y, b.W));
            }
        for (int i = 0; i < cuts; i++)
            for (int j = i + 1; j < cuts; j++) (from[lines], to[lines++]) = (cut[i], cut[j]);
        uint bit = 1u << probe;
        for (int row = 0; row < Down; row++)
        {
            double top = row - Margin, bottom = row + 1 + Margin, left = double.PositiveInfinity, right = double.NegativeInfinity;
            for (int i = 0; i < lines; i++)
            {
                var (a, b) = from[i].Y <= to[i].Y ? (from[i], to[i]) : (to[i], from[i]);
                if (b.Y < top || a.Y > bottom) continue;
                double slope = b.Y > a.Y ? (b.X - a.X) / (b.Y - a.Y) : 0;
                double first = a.Y < top ? a.X + slope * (top - a.Y) : a.X, last = b.Y > bottom ? a.X + slope * (bottom - a.Y) : b.X;
                left = Math.Min(left, Math.Min(first, last));
                right = Math.Max(right, Math.Max(first, last));
            }
            if (right < left) continue;
            int low = (int)Math.Clamp(Math.Floor(left - Margin), 0, Across), high = (int)Math.Clamp(Math.Floor(right + Margin), -1, Across - 1);
            for (int x = low; x <= high; x++) tiles[row * Across + x] |= bit;
        }
    }
}
