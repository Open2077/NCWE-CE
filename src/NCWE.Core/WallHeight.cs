// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using System.Numerics;
using NCWE.Core.MeshEditing;

namespace NCWE.Core;

// The walls of a room given another height: only what ends at the ceiling changes. A piece with a doorway in
// it keeps its size, so that the door still fits: it is cut off at the top, or gets a plain piece on it.
public static class WallHeight
{
    // Base, Top and Full in the world: Full is where its mesh ends, Top where it is seen to end (cut off there).
    // Open: a doorway or a window is part of the piece; HoleTop: where that ends, when it can be told.
    public readonly record struct Piece(string Id, WallPull.Wall Wall, float Base, float Top, float Full, bool Open, float? HoleTop = null);

    // Tall: stretched to these metres. Cut: whole, ending at this height (null: where its mesh ends). Fill: a plain
    // piece goes on it, from its mesh's end up. Dropped: gone. TooLow: what does not fit under the new top.
    public sealed record Plan(Dictionary<string, float> Tall, Dictionary<string, float?> Cut, List<(string On, float From, float Tall)> Fill, List<string> Dropped, string? TooLow = null);

    // The least that is left of a piece, and what a doorway that cannot be measured needs (metres).
    private const float Least = .1f, Doorway = 2.2f;
    // How near the ceiling something ends that goes up to it.
    private const float Near = .3f;

    public static Plan For(IReadOnlyList<Piece> pieces, float level, float top)
    {
        var plan = new Plan([], [], [], []); if (pieces.Count == 0) return plan;
        float was = pieces.Max(p => p.Top); var gone = new HashSet<string>(StringComparer.Ordinal);
        // From the top down: a piece may be laid bare by one that goes.
        foreach (var p in pieces.OrderByDescending(p => p.Base))
        {
            if (pieces.Any(q => !gone.Contains(q.Id) && q.Base > p.Base + .05f && q.Base >= p.Top - .15f && WallStack.Over(q.Wall, p.Wall))) continue;
            // A parapet, or the sill of a window that goes up to the ceiling.
            if (p.Top < was - Near && p.Top - level < 1.5f) continue;
            float tall = top - p.Base;
            if (p.Open)
            {
                if (p.HoleTop is { } hole ? hole > top - .02f : top < p.Full && tall < Doorway) return plan with { TooLow = p.Id };
                if (top < p.Full - .02f) plan.Cut[p.Id] = top;
                else
                {
                    if (p.Top < p.Full - .01f) plan.Cut[p.Id] = null;
                    if (top > p.Full + .02f) plan.Fill.Add((p.Id, p.Full, top - p.Full));
                }
            }
            else if (tall >= Least) plan.Tall[p.Id] = tall;
            // The plain piece over a doorway goes when there is no more room for it.
            else if (pieces.Any(q => q.Open && MathF.Abs(q.Full - p.Base) < .15f && WallStack.Over(p.Wall, q.Wall))) { gone.Add(p.Id); plan.Dropped.Add(p.Id); }
            else return plan with { TooLow = p.Id };
        }
        return plan;
    }

    // --- A piece cut off at the top ------------------------------------------------------------------------

    public static CutBoxOp TopCut(Bounds3 box, float at)
    {
        var half = new Vector3(box.Size.X / 2 + .1f, box.Size.Y / 2 + .1f, (box.Max.Z + .1f - at) / 2);
        return new(Coordinates.GameToView(new(box.Center.X, box.Center.Y, at + half.Z)), Quaternion.Identity, new(half.X, half.Z, half.Y));
    }

    // A cut that takes all there is over a height, whoever made it.
    public static bool IsTopCut(MeshEditOp op, Bounds3 box)
    {
        if (op is not CutBoxOp { Link: null } cut || MathF.Abs(cut.Rotation.W) < .9999f) return false;
        var centre = Coordinates.ViewToGame(cut.Center); var half = new Vector3(cut.HalfSize.X, cut.HalfSize.Z, cut.HalfSize.Y);
        Vector3 low = centre - half, high = centre + half;
        return low.X <= box.Min.X + .01f && high.X >= box.Max.X - .01f && low.Y <= box.Min.Y + .01f && high.Y >= box.Max.Y - .01f && high.Z >= box.Max.Z - .01f && low.Z > box.Min.Z;
    }

    // Where a piece is seen to end, in its own height: where it was cut off, or its mesh's top.
    public static float TopOf(Bounds3 box, MeshEditDefinition? edit) => edit is { Ops.IsDefaultOrEmpty: false }
        ? edit.Ops.Where(op => IsTopCut(op, box)).Select(op => Coordinates.ViewToGame(((CutBoxOp)op).Center).Z - ((CutBoxOp)op).HalfSize.Y).Append(box.Max.Z).Min() : box.Max.Z;

    // --- What stands between the floor and the ceiling -----------------------------------------------------

    private static bool Upright(Quaternion turn) => Vector3.Transform(Vector3.UnitZ, turn).Z > .9999f;

    // Something that goes from the floor to the ceiling (a pillar, a corner piece), for the new top; null: it does not.
    public static PlacementTransform? Span(PlacementTransform at, Bounds3 box, float level, float was, float top)
    {
        if (!Upright(at.Rotation) || at.Scale.Z <= 0) return null;
        float low = at.Position.Z + box.Min.Z * at.Scale.Z, high = at.Position.Z + box.Max.Z * at.Scale.Z, end = high + top - was;
        if (MathF.Abs(low - level) > Near || MathF.Abs(high - was) > Near || end - low < Near) return null;
        float scale = at.Scale.Z * (end - low) / (high - low);
        return at with { Position = at.Position with { Z = low - box.Min.Z * scale }, Scale = at.Scale with { Z = scale } };
    }

    // A collision under the new top: the boxes that end at the ceiling end at the new one, and what lies flat up
    // there goes along; the rest, as the way through a door, keeps its height. Null: nothing changes.
    public static AuthoredCollision? Collision(AuthoredCollision collision, float was, float top)
    {
        var at = collision.Transform;
        if (collision.Whole is not null || !Upright(at.Rotation) || at.Scale.Z <= 0) return null;
        var shapes = ImmutableArray.CreateBuilder<CollisionShape>(); bool changed = false;
        foreach (var shape in collision.Shapes)
        {
            float low = at.Position.Z + (shape.Position.Z - shape.Size.Z) * at.Scale.Z, high = at.Position.Z + (shape.Position.Z + shape.Size.Z) * at.Scale.Z;
            if (shape.Kind != CollisionShapeKind.Box || !Upright(shape.Rotation) || high < was - Near || low > was + Near) { shapes.Add(shape); continue; }
            bool flat = low > was - 2 * Near && MathF.Min(shape.Size.X * MathF.Abs(at.Scale.X), shape.Size.Y * MathF.Abs(at.Scale.Y)) > .3f;
            if (flat) { shapes.Add(shape with { Position = shape.Position + new Vector3(0, 0, (top - was) / at.Scale.Z) }); changed = true; continue; }
            if (high > was + Near) { shapes.Add(shape); continue; }
            float end = high + top - was; changed = true;
            // What was over a doorway as high as the new ceiling is no more.
            if (end - low < .02f) continue;
            shapes.Add(shape with { Position = shape.Position with { Z = ((low + end) / 2 - at.Position.Z) / at.Scale.Z }, Size = shape.Size with { Z = (end - low) / 2 / at.Scale.Z } });
        }
        return changed && shapes.Count > 0 ? collision with { Shapes = shapes.ToImmutable() } : null;
    }
}
