// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using System.Text.RegularExpressions;
using NCWE.Core.MeshEditing;

namespace NCWE.Core;

// Pieces of a wall kit that come with a doorway or a window in them: another look or another height must
// not close or squash it. Told by the name, or by the hole in the mesh.
public static class WallModule
{
    // An opening through a piece, in its own game axes: along X and up.
    public readonly record struct Hole(float Left, float Right, float Bottom, float Top)
    {
        public bool Alike(Hole other) => MathF.Abs(Left - other.Left) < .06f && MathF.Abs(Right - other.Right) < .06f && MathF.Abs(Bottom - other.Bottom) < .06f && MathF.Abs(Top - other.Top) < .06f;
    }

    private static readonly Regex Named = new(@"(?<!in|out)door(?!bell|knob|handle|mat|stop)|window(?!_?(light|blind|curtain|ac(_|$)))|(^|_)(gate|entrance|passage|hatch)(_|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // The letter of a look, after the sizes.
    private static readonly Regex Letter = new(@"(?<=_[lhw]\d+)_[a-z]{1,2}$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool IsOpen(string path, IReadOnlyList<Hole> holes)
    {
        if (holes.Count > 0) return true;
        // What a kit is called says nothing of each of its pieces.
        string name = NameOnly(path); var wall = BuildCatalog.WallName.Match(name);
        return Named.IsMatch(wall.Success ? wall.Groups["rest"].Value : name);
    }

    // The openings through a mesh as seen from its face: what no triangle covers, and does not reach its ends.
    public static IReadOnlyList<Hole> Holes(IEnumerable<(Vector3 A, Vector3 B, Vector3 C)> triangles, Bounds3 box)
    {
        const float step = .05f; int wide = (int)MathF.Round(box.Size.X / step), high = (int)MathF.Round(box.Size.Z / step);
        if (wide < 4 || high < 4 || (long)wide * high > 400_000) return [];
        float dx = box.Size.X / wide, dz = box.Size.Z / high; var covered = new bool[wide * high];
        foreach (var (a, b, c) in triangles)
        {
            float area = (b.X - a.X) * (c.Z - a.Z) - (c.X - a.X) * (b.Z - a.Z);
            if (MathF.Abs(area) < 1e-8f) continue;
            int i0 = Math.Max(0, (int)MathF.Floor((MathF.Min(a.X, MathF.Min(b.X, c.X)) - box.Min.X) / dx - .5f)), i1 = Math.Min(wide - 1, (int)MathF.Ceiling((MathF.Max(a.X, MathF.Max(b.X, c.X)) - box.Min.X) / dx - .5f));
            int j0 = Math.Max(0, (int)MathF.Floor((MathF.Min(a.Z, MathF.Min(b.Z, c.Z)) - box.Min.Z) / dz - .5f)), j1 = Math.Min(high - 1, (int)MathF.Ceiling((MathF.Max(a.Z, MathF.Max(b.Z, c.Z)) - box.Min.Z) / dz - .5f));
            for (int j = j0; j <= j1; j++)
                for (int i = i0; i <= i1; i++)
                {
                    float x = box.Min.X + (i + .5f) * dx, z = box.Min.Z + (j + .5f) * dz;
                    float u = ((b.X - x) * (c.Z - z) - (c.X - x) * (b.Z - z)) / area, v = ((c.X - x) * (a.Z - z) - (a.X - x) * (c.Z - z)) / area;
                    if (u >= -.001f && v >= -.001f && u + v <= 1.001f) covered[j * wide + i] = true;
                }
        }
        var holes = new List<Hole>(); var open = new Stack<int>();
        for (int from = 0; from < covered.Length; from++)
        {
            if (covered[from]) continue;
            int left = wide, right = -1, low = high, up = -1, count = 0; covered[from] = true; open.Push(from);
            while (open.TryPop(out int c))
            {
                int i = c % wide, j = c / wide; count++; left = Math.Min(left, i); right = Math.Max(right, i); low = Math.Min(low, j); up = Math.Max(up, j);
                void Go(int x, int y) { if (x >= 0 && y >= 0 && x < wide && y < high && !covered[y * wide + x]) { covered[y * wide + x] = true; open.Push(y * wide + x); } }
                Go(i - 1, j); Go(i + 1, j); Go(i, j - 1); Go(i, j + 1);
            }
            float across = (right - left + 1) * dx, tall = (up - low + 1) * dz;
            if (left > 0 && right < wide - 1 && across >= .4f && tall >= .4f && count * dx * dz > across * tall * .6f)
                holes.Add(new(box.Min.X + left * dx, box.Min.X + (right + 1) * dx, box.Min.Z + low * dz, box.Min.Z + (up + 1) * dz));
        }
        return holes;
    }

    // The same piece in the look of another wall: where its mesh would be, by the names kits have. Null: not told.
    public static string? InLook(string path, string look)
    {
        var from = BuildCatalog.WallName.Match(NameOnly(path)); var to = BuildCatalog.WallName.Match(NameOnly(look));
        if (!from.Success || !to.Success) return null;
        return look[..(look.LastIndexOf('\\') + 1)] + to.Groups["kit"].Value + (to.Groups["kit"].Length > 0 ? "_wall" : "wall") + Letter.Replace(from.Groups["rest"].Value, "") + Letter.Match(NameOnly(look)).Value + ".mesh";
    }

    private static string NameOnly(string path) { string file = path[(path.LastIndexOf('\\') + 1)..]; int dot = file.LastIndexOf('.'); return dot < 0 ? file : file[..dot]; }
}
