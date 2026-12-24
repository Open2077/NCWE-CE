// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;

namespace NCWE.Core;

// How a storey's walls are shown in the construction view (ConstructionCut.Lowered).
public enum WallView { Full, Front, Low }

// The construction view: one storey seen from above, without its ceiling and what is over it, some
// of its walls lowered to a stub. A way of looking only: nothing of it is saved or
// exported. View axes (Y up, metres). StudioSession.Construction makes it; the renderer leaves out
// what it hides and cuts the rest at Top; rays from the cursor go through what is gone.
public sealed class ConstructionCut(Vector3 focus, float radius, float level, float top, IReadOnlyList<ConstructionCut.Wall> hidden)
{
    // An upright panel as tall as a storey: a wall, whichever way it is turned.
    public readonly record struct Wall(string Id, Vector3 Center, Vector3 Normal, Vector3 Along, float HalfLength, float HalfThickness, float Low, float High);

    public Vector3 Focus { get; } = focus;
    public float Radius { get; } = radius;
    public float Level { get; } = level;
    public float Top { get; } = top;
    public IReadOnlyList<Wall> Hidden { get; } = hidden;

    // Things whose id starts with this are never left out: the piece on the cursor.
    public string? Keep { get; init; }
    public bool Keeps(string id) => Keep is not null && id.StartsWith(Keep, StringComparison.Ordinal);

    // How much of a lowered wall is left standing, from the storey's floor.
    public const float StubHeight = .5f;
    private readonly HashSet<string> _ids = [.. hidden.Select(w => w.Id)];

    // The height a lowered wall ends at; null: the thing is no lowered wall. What hangs in or on one
    // is left out whole (Hides).
    public float? Stub(string id, in InstanceBounds box) => _ids.Contains(id) && OnHidden(box) ? Level + StubHeight : null;

    // Under this a panel is furniture; over this it is thicker than a wall.
    private const float LeastHeight = 2.3f, MostThickness = .8f, LeastLength = .5f;

    public static Wall? AsWall(string id, Bounds3 local, Matrix4x4 model)
    {
        var half = local.Size / 2;
        var x = Vector3.TransformNormal(Vector3.UnitX, model) * half.X; var y = Vector3.TransformNormal(Vector3.UnitY, model) * half.Y; var z = Vector3.TransformNormal(Vector3.UnitZ, model) * half.Z;
        // Which of its axes stands: a mesh laid on its side is still a wall once raised.
        static bool Stands(Vector3 v) => v.Length() is > 1e-4f and var l && MathF.Abs(v.Y) / l > .985f;
        var (up, a, b) = Stands(y) ? (y, x, z) : Stands(x) ? (x, y, z) : Stands(z) ? (z, x, y) : default;
        if (up == default) return null;
        if (a.Length() < b.Length()) (a, b) = (b, a);
        float length = a.Length(), thickness = b.Length(), height = MathF.Abs(up.Y);
        if (height * 2 < LeastHeight || thickness * 2 > MostThickness || length * 2 < LeastLength || length < thickness * 1.2f) return null;
        var along = Vector3.Normalize(new Vector3(a.X, 0, a.Z)); var center = Vector3.Transform(local.Center, model);
        return new(id, center, new(-along.Z, 0, along.X), along, length, thickness, center.Y - height, center.Y + height);
    }

    // The floor to work on at a place seen at a height: the highest one that walls around it stand on
    // under that height (looked at from above, a house shows its roof first), or the height itself.
    public static float FloorAt(IEnumerable<Wall> walls, Vector3 at, float reach = 8)
    {
        var under = walls.Where(w => w.Low <= at.Y + .6f && at.Y - w.Low < 8.5f && Away(w, at) < reach).ToArray();
        if (under.Length == 0) return at.Y;
        float highest = under.Max(w => w.Low);
        // Of the walls that stand about there, the height most of them (by length) stand on.
        return under.Where(w => highest - w.Low < .3f).GroupBy(w => MathF.Round(w.Low * 10)).OrderByDescending(g => g.Sum(w => w.HalfLength)).First().Average(w => w.Low);
    }

    // Where the walls around a place end, over a floor: the middle one of the nearest. A floor may lie
    // anywhere up those walls (a landing, a platform); without walls, 4 m.
    public static float TopOf(float level, IEnumerable<Wall> walls, Vector3 at)
    {
        var tops = walls.Where(w => w.Low <= level + .5f && w.High >= level + 1.5f).OrderBy(w => Away(w, at)).Take(8).Select(w => w.High).Order().ToArray();
        return tops.Length == 0 ? level + 4 : MathF.Min(tops[tops.Length / 2], level + 20);
    }

    // How far a place is from a wall, seen from above.
    private static float Away(Wall wall, Vector3 at)
    {
        var from = (at - wall.Center) with { Y = 0 }; float along = Vector3.Dot(from, wall.Along);
        return (from - wall.Along * Math.Clamp(along, -wall.HalfLength, wall.HalfLength)).Length();
    }

    // What stands on each side of a storey's wall. Between: rooms on both; Outer: the way out of the
    // house it closes; neither: a wall by itself.
    public readonly record struct Side(Wall Wall, bool Between, Vector3? Outer);

    // The walls of a storey, each told from inside or outside. The floor plan is filled from its
    // edge: what is not reached is a room. Where the walls leave a way in (a storefront, a room half
    // built), a place with walls on most sides counts as one.
    public static IReadOnlyList<Side> Sides(IEnumerable<Wall> walls, float level)
    {
        var storey = walls.Where(w => w.Low <= level + 1 && w.High >= level + 1.5f).ToArray();
        if (storey.Length == 0) return [];
        const float step = .25f, margin = 1;
        float reachX(Wall w) => MathF.Abs(w.Along.X) * w.HalfLength + MathF.Abs(w.Normal.X) * w.HalfThickness;
        float reachZ(Wall w) => MathF.Abs(w.Along.Z) * w.HalfLength + MathF.Abs(w.Normal.Z) * w.HalfThickness;
        float left = storey.Min(w => w.Center.X - reachX(w)) - margin, near = storey.Min(w => w.Center.Z - reachZ(w)) - margin;
        int width = (int)MathF.Ceiling((storey.Max(w => w.Center.X + reachX(w)) + margin - left) / step), depth = (int)MathF.Ceiling((storey.Max(w => w.Center.Z + reachZ(w)) + margin - near) / step);
        // 1: a wall, 2: reached from outside.
        var plan = new byte[width * depth];
        foreach (var wall in storey)
        {
            // Modules that do not quite meet still close the room.
            float along = wall.HalfLength + .3f, across = wall.HalfThickness + .15f, x = MathF.Abs(wall.Along.X) * along + MathF.Abs(wall.Normal.X) * across, z = MathF.Abs(wall.Along.Z) * along + MathF.Abs(wall.Normal.Z) * across;
            for (int i = Math.Max(0, (int)((wall.Center.X - x - left) / step)); i <= Math.Min(width - 1, (int)((wall.Center.X + x - left) / step)); i++)
            for (int j = Math.Max(0, (int)((wall.Center.Z - z - near) / step)); j <= Math.Min(depth - 1, (int)((wall.Center.Z + z - near) / step)); j++)
            {
                var from = new Vector3(left + (i + .5f) * step - wall.Center.X, 0, near + (j + .5f) * step - wall.Center.Z);
                if (MathF.Abs(Vector3.Dot(from, wall.Along)) <= along && MathF.Abs(Vector3.Dot(from, wall.Normal)) <= across) plan[j * width + i] = 1;
            }
        }
        var open = new Stack<int>();
        void Reach(int i, int j) { if (i >= 0 && j >= 0 && i < width && j < depth && plan[j * width + i] == 0) { plan[j * width + i] = 2; open.Push(j * width + i); } }
        for (int i = 0; i < width; i++) { Reach(i, 0); Reach(i, depth - 1); }
        for (int j = 0; j < depth; j++) { Reach(0, j); Reach(width - 1, j); }
        while (open.TryPop(out int at)) { int i = at % width, j = at / width; Reach(i - 1, j); Reach(i + 1, j); Reach(i, j - 1); Reach(i, j + 1); }
        bool Closed(Vector3 at)
        {
            int i = (int)MathF.Floor((at.X - left) / step), j = (int)MathF.Floor((at.Z - near) / step);
            return i >= 0 && j >= 0 && i < width && j < depth && plan[j * width + i] == 0;
        }

        var sides = new Side[storey.Length];
        for (int k = 0; k < storey.Length; k++)
        {
            var wall = storey[k]; var off = wall.Normal * (wall.HalfThickness + .5f);
            // Three places along it: one may fall on a wall that meets it there.
            bool Any(Vector3 off, Func<Vector3, bool> test) => test(wall.Center + off) || test(wall.Center + off + wall.Along * wall.HalfLength * .5f) || test(wall.Center + off - wall.Along * wall.HalfLength * .5f);
            bool front = Any(off, Closed), back = Any(-off, Closed);
            if (!front && !back) { front = Within(wall.Center + off); back = Within(wall.Center - off); }
            sides[k] = new(wall, front && back, front == back ? null : front ? -wall.Normal : wall.Normal);
        }
        return sides;

        // Walls on most sides. Beside a straight wall, half the ways around meet it at most.
        bool Within(Vector3 at)
        {
            var around = storey.Where(w => Flat(w.Center - at) < 15 + w.HalfLength).ToArray(); int met = 0;
            for (int i = 0; i < 12; i++)
            {
                var (sin, cos) = MathF.SinCos((i + .37f) * MathF.PI / 6); var way = new Vector3(cos, 0, sin);
                foreach (var wall in around)
                {
                    float across = Vector3.Dot(way, wall.Normal);
                    if (MathF.Abs(across) < 1e-4f) continue;
                    float far = Vector3.Dot(wall.Center - at, wall.Normal) / across;
                    if (far < 0 || far > 15 || MathF.Abs(Vector3.Dot(at + way * far - wall.Center, wall.Along)) > wall.HalfLength + .1f) continue;
                    met++; break;
                }
            }
            return met >= 8;
        }
    }

    // The eighth of a turn the camera looks from (SceneCamera.Yaw). Only it says which walls are in
    // front: moving, or looking further up or down, changes none, so walls do not flicker.
    public static int Sector(float yaw) => ((int)MathF.Round(yaw / (MathF.PI / 4)) % 8 + 8) % 8;

    // The walls lowered to a stub. Front: those between rooms, and those of the outline whose outer
    // side faces the camera. Low: all of the storey.
    public static IReadOnlyList<Wall> Lowered(IReadOnlyList<Side> sides, WallView view, int sector)
    {
        if (view == WallView.Full) return [];
        var (sin, cos) = MathF.SinCos(sector * MathF.PI / 4); var camera = new Vector3(sin, 0, cos);
        // Within an eighth and a half to either side.
        return [.. sides.Where(s => view == WallView.Low || s.Between || s.Outer is { } outer && Vector3.Dot(outer, camera) > .3827f).Select(s => s.Wall)];
    }

    // The hidden walls by the cells of the floor plan they reach: asked for every instance of a frame.
    private const float Cell = 4;
    private readonly Dictionary<(int X, int Z), List<Wall>> _near = Cells(hidden);

    private static Dictionary<(int X, int Z), List<Wall>> Cells(IReadOnlyList<Wall> walls)
    {
        var cells = new Dictionary<(int X, int Z), List<Wall>>();
        foreach (var wall in walls)
        {
            float x = MathF.Abs(wall.Along.X) * wall.HalfLength + MathF.Abs(wall.Normal.X) * wall.HalfThickness + .5f, z = MathF.Abs(wall.Along.Z) * wall.HalfLength + MathF.Abs(wall.Normal.Z) * wall.HalfThickness + .5f;
            for (int i = CellOf(wall.Center.X - x); i <= CellOf(wall.Center.X + x); i++)
            for (int j = CellOf(wall.Center.Z - z); j <= CellOf(wall.Center.Z + z); j++)
                if (cells.TryGetValue((i, j), out var list)) list.Add(wall); else cells[(i, j)] = [wall];
        }
        return cells;
    }
    private static int CellOf(float at) => (int)MathF.Floor(at / Cell);

    private static float Flat(Vector3 v) => MathF.Sqrt(v.X * v.X + v.Z * v.Z);

    // Whether a thing is left out whole: over the storey, its ceiling, or what hangs in or on a lowered
    // wall. A lowered wall answers yes too: ask Stub first.
    public bool Hides(in InstanceBounds box)
    {
        float dx = box.Center.X - Focus.X, dz = box.Center.Z - Focus.Z;
        if (dx * dx + dz * dz > Radius * Radius) return false;
        float low = box.Center.Y - box.Extents.Y;
        if (low >= Top - .6f) return true;
        if (low >= Level + 2 && box.Extents.Y < .35f && MathF.Max(box.Extents.X, box.Extents.Z) > .4f) return true;
        return OnHidden(box);
    }

    private bool OnHidden(in InstanceBounds box)
    {
        if (!_near.TryGetValue((CellOf(box.Center.X), CellOf(box.Center.Z)), out var near)) return false;
        foreach (var wall in near)
        {
            var from = box.Center - wall.Center;
            if (from.Y > wall.High - wall.Center.Y || from.Y < wall.Low - wall.Center.Y) continue;
            if (MathF.Abs(Vector3.Dot(from, wall.Normal)) > wall.HalfThickness + .3f || MathF.Abs(Vector3.Dot(from, wall.Along)) > wall.HalfLength + .05f) continue;
            // Its reach across the wall: a floor or a table that only touches it stays. The box of a
            // turned thing is larger than the thing: measured against a wall's own box turned the same.
            float across = MathF.Abs(wall.Normal.X) * box.Extents.X + MathF.Abs(wall.Normal.Z) * box.Extents.Z;
            float along = MathF.Abs(wall.Along.X) * box.Extents.X + MathF.Abs(wall.Along.Z) * box.Extents.Z;
            float skew = 2 * MathF.Abs(wall.Normal.X * wall.Normal.Z);
            if (across - skew * along <= MathF.Max(.3f, wall.HalfThickness + .1f) && box.Extents.Y > .1f) return true;
        }
        return false;
    }

    // The part of a ray that runs where everything is cut away, if any: over Top, around the focus.
    // stub: over the height of a lowered wall instead.
    public (float From, float To)? Gone(Ray3 ray, float? stub = null)
    {
        float Top = stub ?? this.Top;
        float from = 0, to = float.PositiveInfinity;
        if (MathF.Abs(ray.Direction.Y) < 1e-6f) { if (ray.Origin.Y <= Top) return null; }
        else
        {
            float at = (Top - ray.Origin.Y) / ray.Direction.Y;
            if (ray.Direction.Y < 0) to = at; else from = MathF.Max(0, at);
        }
        var o = new Vector2(ray.Origin.X - Focus.X, ray.Origin.Z - Focus.Z); var d = new Vector2(ray.Direction.X, ray.Direction.Z);
        float a = d.LengthSquared(), b = Vector2.Dot(o, d), c = o.LengthSquared() - Radius * Radius;
        if (a < 1e-12f) { if (c > 0) return null; }
        else
        {
            float root = b * b - a * c;
            if (root <= 0) return null;
            root = MathF.Sqrt(root); from = MathF.Max(from, (-b - root) / a); to = MathF.Min(to, (-b + root) / a);
        }
        return to > from ? (from, to) : null;
    }

    // The first hit that is not cut away; `hit` answers the nearest along a ray. offset: the ray's
    // origin is relative to it.
    public float? Through(Ray3 ray, Vector3 offset, Func<Ray3, float?> hit, float? stub = null)
    {
        var first = hit(ray);
        if (first is not { } distance || Gone(new(ray.Origin + offset, ray.Direction), stub) is not { } gone || distance <= gone.From || distance >= gone.To) return first;
        if (float.IsPositiveInfinity(gone.To)) return null;
        return hit(new(ray.Origin + ray.Direction * gone.To, ray.Direction)) is { } later ? gone.To + later : null;
    }
}
