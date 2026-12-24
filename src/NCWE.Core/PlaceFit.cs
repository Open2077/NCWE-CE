// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;

namespace NCWE.Core;

public enum PlaceSurface { Floor, AgainstWall, OnWall, Ceiling }

// Where a piece on the cursor rests: on a floor or a table top, against a wall with its feet on the
// floor, flat on the wall (a picture, a sign), or under a ceiling. Pure geometry in game axes, shared
// by the preview and the click (StudioSession.Building).
public static class PlaceFit
{
    // Deeper, or taller, than this: furniture, which stands on the floor rather than hangs.
    private const float FlatDepth = .3f, FlatHeight = 1.6f;
    // The floor further than this under the cursor is another storey's.
    public const float Storey = 3;

    public static PlaceSurface On(Vector3 normal, Vector3 size) =>
        normal.Z > .35f ? PlaceSurface.Floor : normal.Z < -.35f ? PlaceSurface.Ceiling : IsFlat(size) ? PlaceSurface.OnWall : PlaceSurface.AgainstWall;

    public static bool IsFlat(Vector3 size)
    {
        float depth = MathF.Min(size.X, size.Y);
        return depth <= FlatDepth && size.Z <= FlatHeight && depth <= .35f * MathF.Max(size.Z, MathF.Max(size.X, size.Y));
    }

    // box: the piece's, in its own axes. turn: degrees about the vertical, from the world's axes on a
    // floor and from facing out of the wall on a wall. lift: metres added to its height. floor: the
    // floor before the wall. step: the grid's, 0 for none. centred: on a floor or a ceiling its middle is
    // at the point, not its origin (some furniture has it at a corner; building pieces count on theirs).
    public static PlacementTransform Rest(Bounds3 box, Vector3 point, Vector3 normal, float turn, float lift, float? floor = null, float step = 0, bool centred = false)
    {
        var size = box.Size; var on = On(normal, size);
        bool wall = on is PlaceSurface.AgainstWall or PlaceSurface.OnWall;
        float yaw = turn; var away = Vector3.Zero;
        if (wall)
        {
            away = Vector3.Normalize(new Vector3(normal.X, normal.Y, 0));
            // Something flat lies along the wall whichever way it was modelled.
            float quarter = on == PlaceSurface.OnWall && size.X < size.Y ? 0 : 90;
            yaw += MathF.Atan2(away.Y, away.X) * 180 / MathF.PI - quarter;
        }
        var rotation = new EulerAngles(yaw, 0, 0).ToQuaternion();
        if (step > 0)
        {
            float Round(float v) => MathF.Round(v / step) * step;
            if (wall) { var along = Vector3.Cross(Vector3.UnitZ, away); float at = Vector3.Dot(point, along); point += along * (Round(at) - at); }
            else point = new(Round(point.X), Round(point.Y), point.Z);
        }
        var position = point;
        if (centred && !wall) { var middle = Vector3.Transform(box.Center, rotation); position -= new Vector3(middle.X, middle.Y, 0); }
        if (wall)
        {
            // Its middle at the cursor along the wall, its nearest corner touching the wall.
            var middle = Vector3.Transform(box.Center, rotation); float back = float.PositiveInfinity;
            for (int i = 0; i < 4; i++)
                back = MathF.Min(back, Vector3.Dot(Vector3.Transform(new((i & 1) == 0 ? box.Min.X : box.Max.X, (i & 2) == 0 ? box.Min.Y : box.Max.Y, 0), rotation), away));
            position -= new Vector3(middle.X, middle.Y, 0);
            position += away * (Vector3.Dot(point - position, away) - back);
        }
        // A little of it under its origin (feet, a threshold) is meant to sink, as the game places it.
        float sunk = box.Min.Z is < 0 and > -.1f ? box.Min.Z : 0;
        float bottom = on switch
        {
            PlaceSurface.Ceiling => point.Z - size.Z,
            PlaceSurface.OnWall => MathF.Max(point.Z - size.Z / 2, floor ?? float.NegativeInfinity),
            PlaceSurface.AgainstWall => (floor is { } f && point.Z - f <= Storey ? f : point.Z) + sunk,
            _ => point.Z + sunk
        };
        return new(position with { Z = bottom - box.Min.Z + lift }, rotation, Vector3.One);
    }
}
