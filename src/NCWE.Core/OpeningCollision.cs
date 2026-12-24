// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using System.Numerics;
using NCWE.Core.MeshEditing;

namespace NCWE.Core;

// A wall's collision box with its openings left out: without this a door cut in a wall of the project
// shows a way through that the player cannot take. A floor over a stair the same way, seen from above.
public static class OpeningCollision
{
    private const float Least = .01f;

    // A box that lies square in the wall's own axes; anything else is left as it is.
    public static bool IsPlain(CollisionShape shape) => shape.Kind == CollisionShapeKind.Box && MathF.Abs(shape.Rotation.W) > .99999f;

    // The boxes left of `whole` around the cuts (in the wall's mesh space); [whole] when none crosses it.
    public static ImmutableArray<CollisionShape> Around(CollisionShape whole, IEnumerable<CutBoxOp> cuts)
    {
        // Flat: its plan is what the holes are in.
        if (whole.Size.Z < MathF.Min(whole.Size.X, whole.Size.Y))
        {
            var upright = whole with { Position = Lay(whole.Position), Size = Vector3.Abs(Lay(whole.Size)) };
            var parts = Around(upright, cuts, Lay);
            return parts.Length == 1 && parts[0] == upright ? [whole] : [.. parts.Select(p => whole with { Position = Lay(p.Position), Size = Vector3.Abs(Lay(p.Size)) })];
        }
        return Around(whole, cuts, v => v);
    }

    // The part of the way through an opening (0 to 1) that a collision stands in, from near to far across
    // it (metres from its middle). Shapes that are no boxes count as the box around them.
    public static float Blocked(AuthoredCollision collision, CutBoxOp opening, PlacementTransform at, float near, float far)
    {
        // From the piece: far from the world's origin a float holds little.
        var frame = (at with { Position = Vector3.Zero }).ViewMatrix; int met = 0, all = 0;
        var through = Coordinates.ViewToGame(Vector3.Normalize(Vector3.TransformNormal(Vector3.Transform(Vector3.UnitZ, opening.Rotation), frame)));
        var stands = collision.Transform; var from = stands.Position - at.Position; var back = Quaternion.Inverse(stands.Rotation);
        for (int i = -2; i <= 2; i++)
        for (int j = -3; j <= 3; j++)
        {
            all++;
            var middle = Coordinates.ViewToGame(Vector3.Transform(opening.Center + Vector3.Transform(new Vector3(opening.HalfSize.X * i * .4f, opening.HalfSize.Y * j * .28f, 0), opening.Rotation), frame));
            var a = Vector3.Transform(middle + through * near - from, back) / stands.Scale; var b = Vector3.Transform(middle + through * far - from, back) / stands.Scale;
            if (collision.Shapes.Any(s => Meets(s, a, b))) met++;
        }
        return (float)met / all;
    }

    private static bool Meets(CollisionShape shape, Vector3 a, Vector3 b)
    {
        var turn = Quaternion.Inverse(shape.Rotation); var p = Vector3.Transform(a - shape.Position, turn); var way = Vector3.Transform(b - a, turn); float from = 0, to = 1;
        for (int k = 0; k < 3; k++)
        {
            if (MathF.Abs(way[k]) < 1e-7f) { if (MathF.Abs(p[k]) >= shape.Size[k]) return false; continue; }
            float x = (-shape.Size[k] - p[k]) / way[k], y = (shape.Size[k] - p[k]) / way[k];
            from = MathF.Max(from, MathF.Min(x, y)); to = MathF.Min(to, MathF.Max(x, y));
        }
        return from < to;
    }

    // Its depth and its height change places; the same again puts them back.
    private static Vector3 Lay(Vector3 v) => new(v.X, v.Z, v.Y);

    private static ImmutableArray<CollisionShape> Around(CollisionShape whole, IEnumerable<CutBoxOp> cuts, Func<Vector3, Vector3> axes)
    {
        bool alongX = whole.Size.X >= whole.Size.Y;
        float Along(Vector3 v) => alongX ? v.X : v.Y; float Deep(Vector3 v) => alongX ? v.Y : v.X;
        Vector3 low = whole.Position - whole.Size, high = whole.Position + whole.Size;
        var holes = new List<(float Left, float Right, float Bottom, float Top)>();
        foreach (var cut in cuts)
        {
            Vector3 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
            for (int i = 0; i < 8; i++)
            {
                var corner = axes(Coordinates.ViewToGame(cut.Center + Vector3.Transform(cut.HalfSize * new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1), cut.Rotation)));
                min = Vector3.Min(min, corner); max = Vector3.Max(max, corner);
            }
            if (Deep(max) <= Deep(low) || Deep(min) >= Deep(high)) continue;
            var hole = (Left: MathF.Max(Along(min), Along(low)), Right: MathF.Min(Along(max), Along(high)), Bottom: MathF.Max(min.Z, low.Z), Top: MathF.Min(max.Z, high.Z));
            if (hole.Right - hole.Left > Least && hole.Top - hole.Bottom > Least) holes.Add(hole);
        }
        if (holes.Count == 0) return [whole];
        // Upright strips between the holes' sides; in each, what is under, between and over the holes.
        var edges = holes.SelectMany(h => new[] { h.Left, h.Right }).Append(Along(low)).Append(Along(high)).Distinct().Order().ToArray();
        var left = new List<(float Left, float Right, float Bottom, float Top)>();
        for (int i = 0; i + 1 < edges.Length; i++)
        {
            float a = edges[i], b = edges[i + 1], middle = (a + b) / 2, from = low.Z;
            if (b - a < Least) continue;
            foreach (var h in holes.Where(h => h.Left < middle && h.Right > middle).OrderBy(h => h.Bottom).Append((0, 0, high.Z, high.Z)))
            {
                if (h.Bottom - from > Least) left.Add((a, b, from, h.Bottom));
                from = MathF.Max(from, h.Top);
            }
        }
        // A wall that is all hole, or cut into more than a collision holds, keeps its box.
        if (left.Count > 64) return [whole];
        // All hole: a wall keeps its box; of a tile right over a stair only a crumb stays, which nobody meets.
        if (left.Count == 0) return axes(Vector3.UnitY).Z == 0 ? [whole] : [whole with { Position = whole.Position - whole.Size + new Vector3(Least), Size = new(Least) }];
        return [.. left.Select(r =>
        {
            float along = (r.Left + r.Right) / 2, half = (r.Right - r.Left) / 2;
            return whole with
            {
                Position = alongX ? new(along, whole.Position.Y, (r.Bottom + r.Top) / 2) : new(whole.Position.X, along, (r.Bottom + r.Top) / 2),
                Size = alongX ? new(half, whole.Size.Y, (r.Top - r.Bottom) / 2) : new(whole.Size.X, half, (r.Top - r.Bottom) / 2)
            };
        })];
    }
}
