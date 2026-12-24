// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using System.Numerics;

namespace NCWE.Core;

public enum DoorSweepKind { Slides, Rises, Turns }

// One leaf of a door on its way from closed to open, in the door's own space (game axes): the box of
// its meshes closed, and where that box is taken at each step. A leaf that turns either way has two.
public sealed class DoorSweep
{
    private const float Lift = .03f;   // off the floor, so what lies on it does not fight with it
    private readonly Matrix4x4[] _steps;
    private readonly bool _alongY;

    public DoorSweepKind Kind { get; }
    public Bounds3 Closed { get; }
    // How far the middle of the leaf goes (sliding, rising), and how much it turns, in degrees.
    public Vector3 Travel { get; }
    public float Angle { get; }

    private DoorSweep(DoorSweepKind kind, Bounds3 closed, Matrix4x4[] steps, float angle)
    {
        Kind = kind; Closed = closed; _steps = steps; Angle = angle; _alongY = closed.Size.Y > closed.Size.X;
        Travel = Vector3.Transform(closed.Center, steps[^1]) - closed.Center;
    }

    // Parts: the box of each mesh in its own space (game axes) and the ways it goes. Meshes that move
    // together (panel, glass, handle) are one leaf; what barely moves, and handles alone, are left out.
    public static List<DoorSweep> Of(IEnumerable<(Bounds3 Box, ImmutableArray<ImmutableArray<PlacementTransform>> Ways)> parts)
    {
        var groups = new List<(int Way, Matrix4x4[] Steps, Bounds3 Closed)>();
        foreach (var (box, ways) in parts)
            for (int way = 0; way < ways.Length; way++)
            {
                if (ways[way].Length < 2 || !Matrix4x4.Invert(ways[way][0].GameMatrix, out var rest)) continue;
                Matrix4x4[] steps = [.. ways[way].Select(p => rest * p.GameMatrix)];
                var closed = Bounds3.From(Corners(box).Select(c => Vector3.Transform(c, ways[way][0].GameMatrix)));
                int same = groups.FindIndex(g => g.Way == way && Together(g.Steps[^1], steps[^1]));
                if (same < 0) groups.Add((way, steps, closed));
                else groups[same] = groups[same] with { Closed = new(Vector3.Min(groups[same].Closed.Min, closed.Min), Vector3.Max(groups[same].Closed.Max, closed.Max)) };
            }
        var sweeps = new List<DoorSweep>();
        foreach (var (_, steps, closed) in groups)
        {
            if (Math.Max(closed.Size.X, closed.Size.Y) < .3f || closed.Size.Z < .3f) continue;
            float angle = Matrix4x4.Decompose(steps[^1], out _, out var turn, out _) ? 2 * MathF.Acos(Math.Clamp(MathF.Abs(turn.W), 0, 1)) * 180 / MathF.PI : 0;
            var travel = Vector3.Transform(closed.Center, steps[^1]) - closed.Center;
            if (angle < 5 && travel.Length() < .05f) continue;
            sweeps.Add(new(angle >= 5 ? DoorSweepKind.Turns : MathF.Abs(travel.Z) > new Vector2(travel.X, travel.Y).Length() ? DoorSweepKind.Rises : DoorSweepKind.Slides, closed, steps, angle));
        }
        return sweeps;
    }

    private static bool Together(Matrix4x4 a, Matrix4x4 b)
    {
        foreach (var p in new[] { Vector3.Zero, Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ })
            if (Vector3.Distance(Vector3.Transform(p, a), Vector3.Transform(p, b)) > .02f) return false;
        return true;
    }

    private static IEnumerable<Vector3> Corners(Bounds3 b)
    {
        for (int i = 0; i < 8; i++) yield return new((i & 1) == 0 ? b.Min.X : b.Max.X, (i & 2) == 0 ? b.Min.Y : b.Max.Y, (i & 4) == 0 ? b.Min.Z : b.Max.Z);
    }

    // A point of the closed leaf's middle plane: across its width and up its height, 0 to 1.
    private Vector3 At(float across, float up)
    {
        var c = Closed.Center; var s = Closed.Size;
        return (_alongY ? new Vector3(c.X, Closed.Min.Y + s.Y * across, 0) : new Vector3(Closed.Min.X + s.X * across, c.Y, 0)) + Vector3.UnitZ * (Closed.Min.Z + s.Z * up);
    }

    // The outline of the leaf fully open, four corners in order.
    public Vector3[] Open()
        => [.. new[] { At(0, 0), At(1, 0), At(1, 1), At(0, 1) }.Select(p => Vector3.Transform(p, _steps[^1]))];

    // The floor a turning leaf sweeps: its hinge, and the path of its free edge from closed to open.
    public (Vector3 Hinge, Vector3[] Edge) Floor()
    {
        Vector3 a = At(0, 0) + Vector3.UnitZ * Lift, b = At(1, 0) + Vector3.UnitZ * Lift;
        float Goes(Vector3 p) => Vector3.Distance(p, Vector3.Transform(p, _steps[^1]));
        var (hinge, free) = Goes(a) <= Goes(b) ? (a, b) : (b, a);
        return (hinge, [.. _steps.Select(s => Vector3.Transform(free, s))]);
    }

    // The outline of a flat arrow the way the leaf goes, on its middle plane (sliding and rising
    // leaves), a closed loop of seven corners.
    public Vector3[] Arrow()
    {
        var from = At(.5f, .5f); var to = from + Travel; float length = Travel.Length();
        var along = Travel / length; var side = Kind == DoorSweepKind.Rises ? (_alongY ? Vector3.UnitY : Vector3.UnitX) : Vector3.UnitZ;
        float head = Math.Min(.35f, length * .45f), half = head * .55f, shaft = half * .4f; var neck = to - along * head;
        return [from + side * shaft, neck + side * shaft, neck + side * half, to, neck - side * half, neck - side * shaft, from - side * shaft];
    }

    // Where a leaf that slides must have wall on both sides once open: points on its middle plane past
    // the closed leaf, and the direction across the wall, PocketColumn points up the leaf at a time, from the
    // doorway outwards. Empty for the others.
    public const int PocketColumn = 3;
    public (Vector3[] Points, Vector3 Across) Pocket()
    {
        if (Kind != DoorSweepKind.Slides) return ([], default);
        var axis = _alongY ? Vector3.UnitY : Vector3.UnitX;
        float shift = Vector3.Dot(Travel, axis), width = Vector3.Dot(Closed.Size, axis);
        if (MathF.Abs(shift) < .2f) return ([], default);
        // Only the part that leaves the doorway: the rest stays in front of the opening.
        float past = Math.Min(MathF.Abs(shift), width) / width; var points = new List<Vector3>();
        foreach (float u in new[] { .12f, .35f, .6f, .8f, .97f })
            foreach (float up in new[] { .15f, .5f, .85f })
                points.Add(Vector3.Transform(At(shift > 0 ? 1 - past + past * u : past - past * u, up), _steps[^1]));
        return ([.. points], _alongY ? Vector3.UnitX : Vector3.UnitY);
    }
}
