// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using NCWE.Core;

// The faces of a shadow cube that see an object (CubeFaces).
static class CubeFacesTests
{
    public static void Run(Action<bool, string> check)
    {
        var random = new Random(41);
        float R(float a, float b) => a + (b - a) * random.NextSingle();
        int missed = 0, points = 0, faces = 0; const int boxes = 20_000;
        for (int n = 0; n < boxes; n++)
        {
            Vector3 centre = new(R(-12, 12), R(-12, 12), R(-12, 12)), half = new(R(0, 3), R(0, 3), R(0, 3));
            int seen = CubeFaces.Seen(centre, half); faces += BitOperations.PopCount((uint)seen);
            for (int k = 0; k < 24; k++)
            {
                // Corners first, then points inside.
                Vector3 at = centre + half * (k < 8 ? new Vector3((k & 1) * 2 - 1, (k & 2) - 1, (k & 4) / 2 - 1) : new(R(-1, 1), R(-1, 1), R(-1, 1)));
                points++; if ((seen & 1 << Face(at)) == 0) missed++;
            }
        }
        check(missed == 0, $"Shadow cube: every point of an object is in a face that draws it ({missed} of {points} missed)");
        check(faces < boxes * 2.2, $"Shadow cube: an object is drawn in few faces ({faces / (float)boxes:0.00} of 6)");
        check(CubeFaces.Seen(Vector3.Zero, new(.1f)) == 63 && CubeFaces.Seen(new(5, 0, 0), new(.5f)) == 1 && CubeFaces.Seen(new(0, -5, 0), new(.5f)) == 8 && CubeFaces.Seen(new(0, 0, 5), new(.5f)) == 16
            && CubeFaces.Seen(new(5, 5, 0), new(.5f)) == 5, "Shadow cube: an object around the lamp is in all faces, one on an axis in its own, one on a seam in both");
    }

    // D3D's cube: the axis the point is farthest along.
    private static int Face(Vector3 p)
    {
        Vector3 a = Vector3.Abs(p);
        return a.X >= a.Y && a.X >= a.Z ? (p.X >= 0 ? 0 : 1) : a.Y >= a.Z ? (p.Y >= 0 ? 2 : 3) : p.Z >= 0 ? 4 : 5;
    }
}
