// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;

namespace NCWE.Core;

// The way up a stair: where its steps are, how much of the floor above has to go for someone to walk up
// it, and a slope to walk on. Pure geometry in the stair's own game axes.
public sealed class StairFit
{
    // Over each step, as much as a person needs (metres).
    public const float Headroom = 2.1f;
    // A thing that rises less is a step or a kerb: nobody hits the ceiling on it.
    public const float LeastRise = 1.2f;
    private const float Cell = .1f;

    private readonly float[] _steps; private readonly int _width, _depth; private readonly Vector2 _low;

    // The lowest and the highest step, and the footprint of all of them.
    public float Bottom { get; }
    public float Top { get; }
    public RoomPlan.Rect Footprint { get; }

    private StairFit(float[] steps, int width, int depth, Vector2 low)
    {
        _steps = steps; _width = width; _depth = depth; _low = low;
        var there = steps.Where(float.IsFinite).ToArray(); Bottom = there.Min(); Top = there.Max(); Footprint = Around(_ => true)!.Value;
    }

    // From the mesh as it is drawn (view axes). Null: nothing in it goes up: a landing, an edge, a pillar.
    public static StairFit? Of(MeshAsset mesh)
    {
        var low = Coordinates.ViewToGame(mesh.Bounds.Min); var high = Coordinates.ViewToGame(mesh.Bounds.Max); (low, high) = (Vector3.Min(low, high), Vector3.Max(low, high));
        int width = (int)MathF.Ceiling((high.X - low.X) / Cell), depth = (int)MathF.Ceiling((high.Y - low.Y) / Cell);
        if (width < 1 || depth < 1 || (long)width * depth > 1_000_000 || high.Z - low.Z < LeastRise) return null;
        var top = new float[width * depth]; Array.Fill(top, float.NaN);
        foreach (var part in mesh.Parts)
            for (int f = 0; f + 2 < part.Indices.Length; f += 3)
            {
                var a = Coordinates.ViewToGame(part.Vertices[part.Indices[f]].Position); var b = Coordinates.ViewToGame(part.Vertices[part.Indices[f + 1]].Position); var c = Coordinates.ViewToGame(part.Vertices[part.Indices[f + 2]].Position);
                var normal = Vector3.Cross(b - a, c - a); float area = normal.Length();
                // Something to stand on: level, or as steep as a ramp.
                if (area < 1e-6f || MathF.Abs(normal.Z) / area < .75f) continue;
                int i0 = Math.Max(0, (int)MathF.Floor((MathF.Min(a.X, MathF.Min(b.X, c.X)) - low.X) / Cell)), i1 = Math.Min(width - 1, (int)((MathF.Max(a.X, MathF.Max(b.X, c.X)) - low.X) / Cell));
                int j0 = Math.Max(0, (int)MathF.Floor((MathF.Min(a.Y, MathF.Min(b.Y, c.Y)) - low.Y) / Cell)), j1 = Math.Min(depth - 1, (int)((MathF.Max(a.Y, MathF.Max(b.Y, c.Y)) - low.Y) / Cell));
                float whole = normal.Z;
                for (int j = j0; j <= j1; j++)
                    for (int i = i0; i <= i1; i++)
                    {
                        float x = low.X + (i + .5f) * Cell, y = low.Y + (j + .5f) * Cell;
                        float u = ((b.X - x) * (c.Y - y) - (b.Y - y) * (c.X - x)) / whole, v = ((c.X - x) * (a.Y - y) - (c.Y - y) * (a.X - x)) / whole, w = 1 - u - v;
                        if (u < -.001f || v < -.001f || w < -.001f) continue;
                        float z = u * a.Z + v * b.Z + w * c.Z; ref float known = ref top[j * width + i];
                        if (!(z <= known)) known = z;
                    }
            }
        // The middle one of its neighbours: a handrail, a hand wide, is not a step.
        var steps = new float[top.Length]; Array.Fill(steps, float.NaN); var near = new List<float>(25);
        for (int j = 0; j < depth; j++)
            for (int i = 0; i < width; i++)
            {
                near.Clear();
                for (int y = Math.Max(0, j - 2); y <= Math.Min(depth - 1, j + 2); y++) for (int x = Math.Max(0, i - 2); x <= Math.Min(width - 1, i + 2); x++) if (float.IsFinite(top[y * width + x])) near.Add(top[y * width + x]);
                if (float.IsNaN(top[j * width + i]) || near.Count < 6) continue;
                near.Sort(); steps[j * width + i] = near[near.Count / 2];
            }
        if (steps.Count(float.IsFinite) * Cell * Cell < .5f) return null;
        var stair = new StairFit(steps, width, depth, new(low.X, low.Y));
        // The side of a flight is as long and as high, but nobody walks on it.
        var foot = stair.Footprint;
        return stair.Top - stair.Bottom >= LeastRise && MathF.Min(foot.X1 - foot.X0, foot.Y1 - foot.Y0) >= .55f ? stair : null;
    }

    private RoomPlan.Rect? Around(Func<float, bool> wanted)
    {
        int i0 = int.MaxValue, i1 = -1, j0 = int.MaxValue, j1 = -1;
        for (int j = 0; j < _depth; j++)
            for (int i = 0; i < _width; i++)
                if (float.IsFinite(_steps[j * _width + i]) && wanted(_steps[j * _width + i])) { i0 = Math.Min(i0, i); i1 = Math.Max(i1, i); j0 = Math.Min(j0, j); j1 = Math.Max(j1, j); }
        return i1 < 0 ? null : new(_low.X + i0 * Cell, _low.Y + j0 * Cell, _low.X + (i1 + 1) * Cell, _low.Y + (j1 + 1) * Cell);
    }

    // What has to be open in a floor whose underside is this high: over every step that leaves less than the
    // headroom under it. Null: one walks under it.
    public RoomPlan.Rect? Opening(float underside) => Around(z => z + Headroom > underside);

    // A box to walk up on, from the first step to the last. Null for a stair that turns.
    public CollisionShape? Slope()
    {
        double n = 0, sx = 0, sy = 0, sz = 0, xx = 0, yy = 0, xy = 0, xz = 0, yz = 0, zz = 0;
        for (int j = 0; j < _depth; j++)
            for (int i = 0; i < _width; i++)
            {
                double z = _steps[j * _width + i]; if (!double.IsFinite(z)) continue;
                double x = i * Cell, y = j * Cell; n++; sx += x; sy += y; sz += z; xx += x * x; yy += y * y; xy += x * y; xz += x * z; yz += y * z; zz += z * z;
            }
        double cxx = xx - sx * sx / n, cyy = yy - sy * sy / n, cxz = xz - sx * sz / n, cyz = yz - sy * sz / n, czz = zz - sz * sz / n;
        if (cxx < 1e-6 || cyy < 1e-6 || czz < 1e-6) return null;
        bool alongX = Math.Abs(cxz / Math.Sqrt(cxx * czz)) > Math.Abs(cyz / Math.Sqrt(cyy * czz));
        double fits = alongX ? cxz / Math.Sqrt(cxx * czz) : cyz / Math.Sqrt(cyy * czz);
        if (Math.Abs(fits) < .93) return null;
        var foot = Footprint; float length = alongX ? foot.X1 - foot.X0 : foot.Y1 - foot.Y0, across = alongX ? foot.Y1 - foot.Y0 : foot.X1 - foot.X0, rise = Top - Bottom;
        float angle = MathF.Atan2(rise, length) * Math.Sign(fits); const float thick = .1f; float half = MathF.Sqrt(length * length + rise * rise) / 2;
        var turn = alongX ? Quaternion.CreateFromAxisAngle(Vector3.UnitY, -angle) : Quaternion.CreateFromAxisAngle(Vector3.UnitX, angle);
        var middle = new Vector3((foot.X0 + foot.X1) / 2, (foot.Y0 + foot.Y1) / 2, (Bottom + Top) / 2) - Vector3.Transform(Vector3.UnitZ, turn) * thick;
        return new(CollisionShapeKind.Box, middle, turn, alongX ? new(half, across / 2, thick) : new(across / 2, half, thick));
    }

    // Whether two rectangles, each in the axes of an object that stands upright, overlap from above.
    public static bool Overlap(RoomPlan.Rect a, PlacementTransform aAt, RoomPlan.Rect b, PlacementTransform bAt, float least = .02f)
    {
        static Vector2[] Corners(RoomPlan.Rect r, PlacementTransform at) => [.. new[] { (r.X0, r.Y0), (r.X1, r.Y0), (r.X1, r.Y1), (r.X0, r.Y1) }.Select(c => { var p = at.Position + Vector3.Transform(new Vector3(c.Item1, c.Item2, 0) * at.Scale, at.Rotation); return new Vector2(p.X, p.Y); })];
        var one = Corners(a, aAt); var two = Corners(b, bAt);
        foreach (var set in new[] { one, two })
            for (int i = 0; i < 2; i++)
            {
                var axis = Vector2.Normalize(set[i + 1] - set[i]);
                if (MathF.Min(one.Max(p => Vector2.Dot(p, axis)), two.Max(p => Vector2.Dot(p, axis))) - MathF.Max(one.Min(p => Vector2.Dot(p, axis)), two.Min(p => Vector2.Dot(p, axis))) < least) return false;
            }
        return true;
    }
}
