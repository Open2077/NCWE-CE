// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;

namespace NCWE.Core;

// Which wall pieces are of a floor: those that stand on it, and those that stand on each other from there up
// (a sill, a window, the piece over it). A beam over an open way and the walls of the next storey are not.
// Pure geometry in game axes.
public static class WallStack
{
    // Anything else that may stand under a wall piece (a window, a sill that is no wall), or a tile.
    public readonly record struct Other(Bounds3 Box, PlacementTransform At, bool Tile = false);

    // Nobody walks under a piece that begins this low, and one this high up closes the way.
    private const float Under = 1.3f, Closes = 1.9f;
    private const float Foot = .3f, Gap = .35f;
    // A wall by itself, from the floor on: what stands on it is another storey's, or what a wall was raised by.
    private const float Whole = 2, WholeOther = 2.5f;

    private static readonly float[] Along = [.1f, .3f, .5f, .7f, .9f];

    private sealed class Thing(string? id, Vector3 position, Quaternion turn, Vector2 low, Vector2 high, float bottom, float top)
    {
        public readonly string? Id = id;
        public readonly float Bottom = bottom, Top = top;
        private readonly Quaternion _back = Quaternion.Inverse(turn);
        public bool Holds(Vector3 place, float more)
        {
            var p = Vector3.Transform(place - position, _back);
            return p.X >= low.X - more && p.X <= high.X + more && p.Y >= low.Y - more && p.Y <= high.Y + more;
        }
        public Vector3 At(float along, float across = 0) => position + Vector3.Transform(new(low.X + (high.X - low.X) * along, (low.Y + high.Y) / 2 + across, 0), turn);
    }

    private static Thing Of(WallPull.Wall w)
    {
        var scale = w.At.Scale;
        return new(w.Id, w.At.Position, w.At.Rotation, new(w.Start * scale.X, w.Back * scale.Y), new((w.Start + w.Length) * scale.X, w.Front * scale.Y), w.At.Position.Z, w.Top > 0 ? w.Top : w.At.Position.Z + Whole);
    }

    private static Thing? Of(Other o)
    {
        // Upright, or lying on a side it does not matter which: only its plan and its heights are read.
        if (MathF.Abs(Vector3.Transform(Vector3.UnitZ, o.At.Rotation).Z) < .99f) return null;
        var a = o.Box.Min * o.At.Scale; var b = o.Box.Max * o.At.Scale; var low = Vector3.Min(a, b); var high = Vector3.Max(a, b); bool down = Vector3.Transform(Vector3.UnitZ, o.At.Rotation).Z < 0;
        return new(null, o.At.Position, o.At.Rotation, new(low.X, low.Y), new(high.X, high.Y), o.At.Position.Z + (down ? -high.Z : low.Z), o.At.Position.Z + (down ? -low.Z : high.Z));
    }

    // Whether a piece is over another: on the same line, along most of either.
    public static bool Over(WallPull.Wall upper, WallPull.Wall lower)
    {
        var a = Of(upper); var b = Of(lower);
        return Along.Count(t => b.Holds(a.At(t), .05f)) >= 3 || Along.Count(t => a.Holds(b.At(t), .05f)) >= 3;
    }

    // The floor a wall piece belongs to: its own height, or that of the walls it stands over.
    public static float LevelOf(IReadOnlyList<WallPull.Wall> walls, string id, IReadOnlyList<Other> others)
    {
        float own = walls.First(w => w.Id == id).At.Position.Z;
        foreach (float level in walls.Select(w => MathF.Round(w.At.Position.Z, 2)).Where(z => z < own - Foot && z > own - 10).Distinct().OrderDescending())
            if (Standing(walls, level, others).Any(w => w.Id == id)) return walls.Where(w => MathF.Abs(w.At.Position.Z - level) < .01f).Min(w => w.At.Position.Z);
        return own;
    }

    public static List<WallPull.Wall> Standing(IReadOnlyList<WallPull.Wall> walls, float level, IReadOnlyList<Other> others)
    {
        var found = walls.Where(w => MathF.Abs(w.At.Position.Z - level) <= Foot).ToList(); var high = walls.Where(w => w.At.Position.Z > level + Foot).ToArray();
        if (high.Length == 0) return found;
        Thing[] floor = [.. found.Select(Of)], tiles = [.. others.Where(o => o.Tile).Select(Of).OfType<Thing>()];
        Thing[] things = [.. floor, .. high.Select(Of), .. others.Where(o => !o.Tile).Select(Of).OfType<Thing>().Where(t => t.Top - t.Bottom > .1f && t.Bottom > level - 1)];
        foreach (var wall in high)
        {
            var piece = Of(wall); int held = 0, onWall = 0;
            if (piece.Bottom <= level + Under) { if (piece.Top >= level + Closes) found.Add(wall); continue; }
            foreach (float t in Along)
            {
                // Up from the floor, from one thing to what stands on it.
                var place = piece.At(t); Thing[] here = [.. things.Where(o => o.Id != wall.Id && o.Bottom < piece.Bottom && o.Holds(place, .12f))]; float reach = level + Under - Gap; bool whole = false, more = true;
                while (more && reach < piece.Bottom - Gap)
                {
                    more = false;
                    foreach (var o in here)
                        if (o.Bottom <= reach + Gap && o.Top > reach + .01f) { reach = o.Top; more = true; whole |= o.Bottom <= level + Foot && o.Top - o.Bottom >= (o.Id is null ? WholeOther : Whole); }
                }
                if (reach < piece.Bottom - Gap) continue;
                held++; if (whole) onWall++;
            }
            if (held < 3) continue;
            if (onWall * 2 > held)
            {
                // Walls beside it on this floor that go up as high: it is what this one was raised by.
                if (floor.Any(f => f.Top >= piece.Top - .1f && new[] { 0f, 1 }.Any(end => f.Holds(piece.At(end), .15f)))) found.Add(wall);
            }
            // A floor or a ceiling where it begins: the next storey.
            else if (!tiles.Any(o => MathF.Abs(o.Top - piece.Bottom) < Gap && Along.Any(t => o.Holds(piece.At(t, .4f), 0) || o.Holds(piece.At(t, -.4f), 0)))) found.Add(wall);
        }
        return found;
    }
}
