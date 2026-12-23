// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;

namespace NCWE.Core;

// Standing walls and tiles given other pieces: another look, another height. What stands keeps its place
// and as many of its objects as it can (their openings and folders stay with them); where the new kit has
// not the same lengths, the whole run is laid again over the same metres. Pure geometry in game axes.
public static class WallRefit
{
    public sealed record Result(Dictionary<string, (int Size, PlacementTransform At)> Swaps, List<(int Size, PlacementTransform At, string Like)> Added, List<string> Dropped)
    {
        // The first run (metres) the new pieces cannot cover exactly; 0: all are covered.
        public float Missing { get; set; }
    }

    private const float Same = .02f;

    // The plane a room's corners are laid on: the wall's back, or its origin when that is within it.
    private static float Base(float back, float front) => back <= .05f && front >= -.05f ? 0 : back;

    // stretch: the new pieces' own Z scale. kept: walls left as they are (WallModule); those beside them end there.
    public static Result Walls(IReadOnlyList<WallPull.Wall> walls, IReadOnlyList<WallPull.Wall> sizes, float stretch, IReadOnlySet<string>? kept = null)
    {
        var result = new Result([], [], []);
        foreach (var run in Runs(kept is null ? walls : [.. walls.Where(w => !kept.Contains(w.Id))]))
        {
            // A thinned or thickened wall stays as thick as it is, whatever the new pieces are.
            var first = run[0]; float Thick(int size) => MathF.Abs(first.At.Scale.Y - 1) < .002f || sizes[size].Front - sizes[size].Back < .001f ? 1 : first.At.Scale.Y * (first.Front - first.Back) / (sizes[size].Front - sizes[size].Back);
            var along = Vector3.Transform(Vector3.UnitX, first.At.Rotation); var across = Vector3.Transform(Vector3.UnitY, first.At.Rotation);
            PlacementTransform At(WallPull.Wall like, int size, float from, float x = 1) => new(like.At.Position + along * (from - Vector3.Dot(like.At.Position - first.At.Position, along) - sizes[size].Start * x) + across * (Base(first.Back, first.Front) * first.At.Scale.Y - Base(sizes[size].Back, sizes[size].Front) * Thick(size)),
                like.At.Rotation, new(x, Thick(size), stretch));
            float From(WallPull.Wall w) => Vector3.Dot(w.At.Position - first.At.Position, along) + w.Start * w.At.Scale.X;
            int[] alike = [.. run.Select(w => Enumerable.Range(0, sizes.Count).Where(i => MathF.Abs(sizes[i].Length - w.Length) < Same).DefaultIfEmpty(-1).First())];
            if (alike.All(i => i >= 0)) { for (int k = 0; k < run.Count; k++) result.Swaps[run[k].Id] = (alike[k], At(run[k], alike[k], From(run[k]), run[k].At.Scale.X)); continue; }
            // Walls that were stretched to end where another stands are again.
            bool stretched = run.Any(w => MathF.Abs(w.At.Scale.X - 1) > .002f);
            float start = From(first), length = From(run[^1]) + run[^1].Length * run[^1].At.Scale.X - start;
            var (total, pieces) = RoomPlan.Fit(length, [.. sizes.Select(s => new RoomPlan.Wall(s.Length, s.Start, 0, 0))]);
            if (length > RoomPlan.Longest || run.Any(w => w.Fixed) || MathF.Abs(total - length) > (stretched ? length / 5 : Same)) { if (result.Missing == 0) result.Missing = length; continue; }
            float at = start, fit = stretched ? length / total : 1;
            for (int k = 0; k < pieces.Count; k++)
            {
                if (k < run.Count) result.Swaps[run[k].Id] = (pieces[k], At(first, pieces[k], at, fit)); else result.Added.Add((pieces[k], At(first, pieces[k], at, fit), first.Id));
                at += sizes[pieces[k]].Length * fit;
            }
            result.Dropped.AddRange(run.Skip(pieces.Count).Select(w => w.Id));
        }
        return result;
    }

    // Pieces that touch end to end, in one line, as thick and turned the same way, from the lowest place on.
    public static IReadOnlyList<List<WallPull.Wall>> Runs(IReadOnlyList<WallPull.Wall> walls)
    {
        var left = walls.ToList(); var runs = new List<List<WallPull.Wall>>();
        while (left.Count > 0)
        {
            var seed = left[0]; var along = Vector3.Transform(Vector3.UnitX, seed.At.Rotation);
            float From(WallPull.Wall w) => Vector3.Dot(w.At.Position - seed.At.Position, along) + w.Start * w.At.Scale.X;
            var line = left.Where(w =>
            {
                var off = w.At.Position - seed.At.Position;
                return MathF.Abs(Quaternion.Dot(w.At.Rotation, seed.At.Rotation)) > .99999f && MathF.Abs(w.At.Scale.Y - seed.At.Scale.Y) < .002f && (off - along * Vector3.Dot(off, along)).Length() < .03f;
            }).OrderBy(From).ToList();
            int at = line.FindIndex(w => w.Id == seed.Id), low = at, high = at;
            while (low > 0 && MathF.Abs(From(line[low - 1]) + line[low - 1].Length * line[low - 1].At.Scale.X - From(line[low])) < .05f) low--;
            while (high + 1 < line.Count && MathF.Abs(From(line[high]) + line[high].Length * line[high].At.Scale.X - From(line[high + 1])) < .05f) high++;
            var run = line.GetRange(low, high - low + 1); runs.Add(run); left.RemoveAll(run.Contains);
        }
        return runs;
    }

    // Tiles of another look over each tile that stands. Tops: how much a new tile stands over its origin, and the old one.
    public static Result Tiles(IReadOnlyList<(WallPull.Tile Tile, float Top)> tiles, IReadOnlyList<(RoomPlan.Tile Tile, float Top)> sizes)
    {
        var result = new Result([], [], []);
        foreach (var (tile, top) in tiles)
        {
            var scale = tile.At.Scale; float length = tile.Length * scale.X, width = tile.Width * scale.Y;
            var u = Vector3.Transform(Vector3.UnitX, tile.At.Rotation); var v = Vector3.Transform(Vector3.UnitY, tile.At.Rotation);
            var corner = tile.At.Position + u * tile.StartX * scale.X + v * tile.StartY * scale.Y;
            var laid = RoomPlan.Fill(new([], length, width, corner, u, v), [.. sizes.Select(s => s.Tile)], corner.Z, float.PositiveInfinity);
            if (laid.Count == 0) { if (result.Missing == 0) result.Missing = MathF.Max(length, width); continue; }
            for (int k = 0; k < laid.Count; k++)
            {
                var at = laid[k].At with { Position = laid[k].At.Position with { Z = tile.At.Position.Z + top * scale.Z - sizes[laid[k].Index].Top } };
                if (k == 0) result.Swaps[tile.Id] = (laid[k].Index, at); else result.Added.Add((laid[k].Index, at, tile.Id));
            }
        }
        return result;
    }
}
