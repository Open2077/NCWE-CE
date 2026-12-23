// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;

namespace NCWE.Core;

// The room around a point, read from the walls that stand there: the floor plan is filled from the point
// until walls stop it. Any outline will do (an L, a wall askew), however the walls came to stand. Pure
// geometry in game axes.
public sealed class RoomShape
{
    private const float Step = .1f, Margin = .6f;
    // Pieces that do not quite meet still close the room (metres added at a wall's ends and faces).
    private const float Seam = .12f, Face = .06f;
    // Less wall than this beside a room is a corner it touches, not a side of it.
    private const float Contact = .3f;

    private enum Cell : byte { Free, Wall, Room, Outside }

    private readonly Cell[] _plan;
    private readonly int _width, _depth;
    private readonly Vector2 _low;

    // Its walls: those seen from inside. Shared: those another room stands against as well, or that go on past this one.
    public IReadOnlyList<string> Walls { get; private init; } = [];
    public IReadOnlySet<string> Shared { get; private init; } = new HashSet<string>();
    // Walls right behind its own, which hide them: the wall a lining stands on, when no other room is seen from it.
    public IReadOnlyList<string> Behind { get; private init; } = [];
    // The lines (RoomDivider) that part it from what lies beyond them.
    public IReadOnlyList<string> Dividers { get; private init; } = [];
    public Vector2 Min { get; private init; }
    public Vector2 Max { get; private init; }
    // A place well inside, for finding the room again.
    public Vector2 Inside { get; private init; }
    public float Area { get; private init; }

    private RoomShape(Cell[] plan, int width, int depth, Vector2 low) { _plan = plan; _width = width; _depth = depth; _low = low; }

    public bool Contains(Vector3 at) => At(at.X, at.Y) == Cell.Room;
    // Inside it, or within reach of it: what hangs on its walls.
    public bool Near(Vector3 at, float reach)
    {
        if (Contains(at)) return true;
        for (int i = 0; i < 8; i++) { var (sin, cos) = MathF.SinCos(i * MathF.PI / 4); if (At(at.X + cos * reach, at.Y + sin * reach) == Cell.Room) return true; }
        return false;
    }

    private Cell At(float x, float y)
    {
        int i = (int)MathF.Floor((x - _low.X) / Step), j = (int)MathF.Floor((y - _low.Y) / Step);
        return i < 0 || j < 0 || i >= _width || j >= _depth ? Cell.Outside : _plan[j * _width + i];
    }

    private readonly record struct Flat(string Id, Vector2 Center, Vector2 Along, Vector2 Across, float HalfLength, float HalfDepth, float Bottom, float Top)
    {
        public Vector2 Nearest(Vector2 p) { var from = p - Center; return Center + Along * Math.Clamp(Vector2.Dot(from, Along), -HalfLength, HalfLength) + Across * Math.Clamp(Vector2.Dot(from, Across), -HalfDepth, HalfDepth); }
        // Whether the line between two points goes through it, and how far along (0 to 1).
        public float? Cuts(Vector2 a, Vector2 b)
        {
            float from = 0, to = 1;
            foreach (var (axis, half) in new[] { (Along, HalfLength), (Across, HalfDepth) })
            {
                float start = Vector2.Dot(a - Center, axis), way = Vector2.Dot(b - a, axis);
                if (MathF.Abs(way) < 1e-6f) { if (MathF.Abs(start) > half) return null; continue; }
                float x = (-half - start) / way, y = (half - start) / way;
                from = MathF.Max(from, MathF.Min(x, y)); to = MathF.Min(to, MathF.Max(x, y));
            }
            return from <= to ? from : null;
        }
    }

    private static List<Flat> Flatten(IReadOnlyList<WallPull.Wall> walls)
    {
        var flat = new List<Flat>();
        foreach (var w in walls)
        {
            var x = Vector3.Transform(Vector3.UnitX, w.At.Rotation); var along = new Vector2(x.X, x.Y);
            if (along.LengthSquared() < .5f) continue;
            along = Vector2.Normalize(along); var across = new Vector2(-along.Y, along.X);
            var scale = Vector3.Abs(w.At.Scale);
            var center = new Vector2(w.At.Position.X, w.At.Position.Y) + along * (w.Start + w.Length / 2) * scale.X + across * (w.Back + w.Front) / 2 * scale.Y;
            flat.Add(new(w.Id, center, along, across, w.Length / 2 * scale.X, MathF.Max(.03f, (w.Front - w.Back) / 2 * scale.Y), w.At.Position.Z, w.Top));
        }
        return flat;
    }

    private static IEnumerable<RoomDivider> OnFloor(IReadOnlyCollection<RoomDivider>? dividers, Vector3 at) => dividers?.Where(d => MathF.Abs(d.Level - at.Z) < 1.5f) ?? [];

    // Null: the point is in a wall, or the walls around it do not close (Leaks says where). dividers: those of the
    // project; the ones on another floor than the point's are passed over.
    public static RoomShape? Find(IReadOnlyList<WallPull.Wall> walls, Vector3 at, IReadOnlyCollection<RoomDivider>? dividers = null)
    {
        var flat = Flatten(walls);
        if (flat.Count == 0) return null;
        static Vector2 Reach(Flat f, float more) => Vector2.Abs(f.Along) * (f.HalfLength + more) + Vector2.Abs(f.Across) * (f.HalfDepth + more);
        var low = flat.Select(f => f.Center - Reach(f, Margin)).Aggregate(Vector2.Min); var high = flat.Select(f => f.Center + Reach(f, Margin)).Aggregate(Vector2.Max);
        int width = (int)MathF.Ceiling((high.X - low.X) / Step), depth = (int)MathF.Ceiling((high.Y - low.Y) / Step);
        if ((long)width * depth > 6_000_000) return null;
        var plan = new Cell[width * depth];
        Vector2 Middle(int i, int j) => low + new Vector2(i + .5f, j + .5f) * Step;
        void Each(Flat f, float ends, float faces, Action<int, Vector2> seen)
        {
            var reach = Vector2.Abs(f.Along) * (f.HalfLength + MathF.Max(ends, 0)) + Vector2.Abs(f.Across) * (f.HalfDepth + faces);
            for (int j = Math.Max(0, (int)((f.Center.Y - reach.Y - low.Y) / Step)); j <= Math.Min(depth - 1, (int)((f.Center.Y + reach.Y - low.Y) / Step)); j++)
            for (int i = Math.Max(0, (int)((f.Center.X - reach.X - low.X) / Step)); i <= Math.Min(width - 1, (int)((f.Center.X + reach.X - low.X) / Step)); i++)
            {
                var from = Middle(i, j) - f.Center; var own = new Vector2(Vector2.Dot(from, f.Along), Vector2.Dot(from, f.Across));
                if (MathF.Abs(own.X) <= f.HalfLength + ends && MathF.Abs(own.Y) <= f.HalfDepth + faces) seen(j * width + i, own);
            }
        }
        foreach (var f in flat) Each(f, Seam, Face, (cell, _) => plan[cell] = Cell.Wall);
        // A line parts what is on its two sides; its own cells go to the side they are on.
        var lines = OnFloor(dividers, at).Where(d => Reached(d) is not null).Select(d => (d.Id, Line: Line(Reached(d)!), On: new List<(int Cell, int Side)>())).ToArray(); var parted = new Dictionary<int, int>();
        foreach (var (_, line, on) in lines) Each(line, Seam, 0, (cell, where) => { if (plan[cell] == Cell.Free) { plan[cell] = Cell.Wall; int beyond = Next(line, cell, where); on.Add((cell, beyond)); parted[cell] = beyond; } });
        // From its middle to the walls on both sides, wherever they were pulled to since. Null: a wall is over it.
        RoomDivider? Reached(RoomDivider d)
        {
            var middle = (d.A + d.B) / 2; var way = Vector2.Normalize(d.B - d.A); float half = Vector2.Distance(d.A, d.B) / 2;
            bool Wall(Vector2 p) { int i = (int)MathF.Floor((p.X - low.X) / Step), j = (int)MathF.Floor((p.Y - low.Y) / Step); return i >= 0 && j >= 0 && i < width && j < depth && plan[j * width + i] == Cell.Wall; }
            Vector2 To(Vector2 dir) { for (float t = 0; t < half + 3; t += Step / 2) if (Wall(middle + dir * t)) return middle + dir * t; return middle + dir * half; }
            return Wall(middle) ? null : d with { A = To(-way), B = To(way) };
        }
        int Next(Flat line, int cell, Vector2 where)
        {
            var p = Middle(cell % width, cell / width) + line.Across * (where.Y >= 0 ? .2f : -.2f); int i = (int)MathF.Floor((p.X - low.X) / Step), j = (int)MathF.Floor((p.Y - low.Y) / Step);
            return i < 0 || j < 0 || i >= width || j >= depth ? cell : j * width + i;
        }
        var open = new Stack<int>();
        void Fill(int from, Cell with)
        {
            if (plan[from] != Cell.Free) return;
            plan[from] = with; open.Push(from);
            while (open.TryPop(out int c))
            {
                int i = c % width, j = c / width;
                void Go(int x, int y) { if (x >= 0 && y >= 0 && x < width && y < depth && plan[y * width + x] == Cell.Free) { plan[y * width + x] = with; open.Push(y * width + x); } }
                Go(i - 1, j); Go(i + 1, j); Go(i, j - 1); Go(i, j + 1);
            }
        }
        for (int i = 0; i < width; i++) { Fill(i, Cell.Outside); Fill((depth - 1) * width + i, Cell.Outside); }
        for (int j = 0; j < depth; j++) { Fill(j * width, Cell.Outside); Fill(j * width + width - 1, Cell.Outside); }
        int a = (int)MathF.Floor((at.X - low.X) / Step), b = (int)MathF.Floor((at.Y - low.Y) / Step);
        if (a < 0 || b < 0 || a >= width || b >= depth) return null;
        int first = b * width + a; if (parted.TryGetValue(first, out int side)) first = side;
        if (plan[first] != Cell.Free) return null;
        Fill(first, Cell.Room);
        var touched = new List<string>();
        foreach (var (id, _, on) in lines)
        {
            var mine = on.Where(c => plan[c.Side] == Cell.Room).ToArray(); if (mine.Length == 0) continue;
            foreach (var (cell, _) in mine) plan[cell] = Cell.Room;
            touched.Add(id);
        }

        // Beside each wall, short of its ends: whether this room is there, and whether another is. What stands
        // behind another wall, as the wall a lining is on, is not seen from there.
        var sides = new List<string>(); var behind = new List<string>(); var shared = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in flat)
        {
            var own = new HashSet<int>(); var others = new HashSet<int>(); var hidden = new HashSet<int>();
            var before = flat.Where(g => g != f && MathF.Abs(Vector2.Dot(g.Along, f.Along)) > .97f && g.Top >= f.Top - .3f && g.Bottom <= f.Bottom + .3f && Vector2.Distance(g.Nearest(f.Center), f.Center) < f.HalfLength + 1).ToArray();
            bool Seen(int cell, Vector2 where)
            {
                var from = Middle(cell % width, cell / width); float gap = MathF.Abs(where.Y) - f.HalfDepth - .005f;
                if (gap <= 0) return true;
                var face = from - f.Across * MathF.Sign(where.Y) * gap;
                return !before.Any(g => g.Cuts(from, face) is not null);
            }
            Each(f, -MathF.Min(.1f, f.HalfLength / 2), Face + .25f, (cell, where) =>
            {
                if (plan[cell] is not (Cell.Room or Cell.Free)) return;
                int bin = (int)MathF.Floor(where.X / Step);
                if (Seen(cell, where)) (plan[cell] == Cell.Room ? own : others).Add(bin); else if (plan[cell] == Cell.Room) hidden.Add(bin);
            });
            if (own.Count * Step < MathF.Min(Contact, f.HalfLength))
            {
                if (others.Count * Step < Contact && hidden.Count * Step >= MathF.Min(Contact, f.HalfLength)) behind.Add(f.Id);
                continue;
            }
            sides.Add(f.Id);
            if (others.Count * Step >= Contact) shared.Add(f.Id);
        }
        var cells = Enumerable.Range(0, plan.Length).Where(c => plan[c] == Cell.Room).ToArray();
        var min = new Vector2(cells.Min(c => c % width), cells.Min(c => c / width)); var max = new Vector2(cells.Max(c => c % width) + 1, cells.Max(c => c / width) + 1);
        // The cell nearest the middle that has room around it; of an L, in its arm.
        var middle = Vector2.Zero; foreach (int c in cells) middle += new Vector2(c % width, c / width); middle /= cells.Length;
        bool Clear(int c) { int i = c % width, j = c / width; for (int y = -2; y <= 2; y++) for (int x = -2; x <= 2; x++) if (i + x < 0 || j + y < 0 || i + x >= width || j + y >= depth || plan[(j + y) * width + i + x] != Cell.Room) return false; return true; }
        int inside = cells.OrderBy(c => Vector2.DistanceSquared(new(c % width, c / width), middle)).Take(4000).FirstOrDefault(Clear, cells[0]);
        return new(plan, width, depth, low) { Walls = sides, Shared = shared, Behind = behind, Dividers = touched, Min = low + min * Step - new Vector2(Face), Max = low + max * Step + new Vector2(Face), Inside = Middle(inside % width, inside / width), Area = cells.Length * Step * Step };
    }

    // A divider as thin as the plan lets it be and still hold.
    private static Flat Line(RoomDivider d) { var along = Vector2.Normalize(d.B - d.A); return new("", (d.A + d.B) / 2, along, new(-along.Y, along.X), Vector2.Distance(d.A, d.B) / 2, Step * .75f, d.Level, d.Level); }

    // Lines a room could be parted along: a wall that ends at an inner corner, carried on to the wall across.
    public static IReadOnlyList<(Vector2 A, Vector2 B)> Splits(IReadOnlyList<WallPull.Wall> walls, RoomShape room)
    {
        var found = new List<(Vector2 A, Vector2 B)>(); bool In(Vector2 p) => room.At(p.X, p.Y) == Cell.Room;
        foreach (var f in Flatten([.. walls.Where(w => room.Walls.Contains(w.Id))]))
            foreach (float end in new[] { 1f, -1 }) foreach (float face in new[] { 1f, -1 })
            {
                // Along the face the room sees, on past the end of the wall, with the room all around there.
                var way = f.Along * end; var corner = f.Center + way * f.HalfLength + f.Across * face * f.HalfDepth;
                if (!In(corner - way * .3f + f.Across * face * .2f)) continue;
                float from = 0; while (from < .6f && !In(corner + way * from)) from += Step / 2;
                var past = corner + way * (from + .3f);
                if (from >= .6f || !In(past) || !In(past + f.Across * .3f) || !In(past - f.Across * .3f)) continue;
                float to = from; while (to < Longest && In(corner + way * to)) to += Step / 2;
                if (to < .5f || to >= Longest) continue;
                Vector2 a = corner - way * .1f, b = corner + way * (to + .1f), middle = (a + b) / 2;
                if (!found.Any(l => Vector2.Distance((l.A + l.B) / 2, middle) < .35f && MathF.Abs(Vector2.Dot(Vector2.Normalize(l.B - l.A), way)) > .97f)) found.Add((a, b));
            }
        return found;
    }
    private const float Longest = 12;

    // --- Where it does not close ----------------------------------------------------------------------

    // A place where the walls around a point leave a way out: its middle, how wide it is (metres), and the
    // walls on its two sides.
    public readonly record struct Leak(Vector2 At, float Width, string? From, string? To);
    private static string? Told(string? id) => id is { Length: > 0 } ? id : null;

    // InWall: the wall the point stands in. Leaks: the ways out, the widest first; none when the point is
    // in no building at all, or the room closes.
    public sealed record Open(string? InWall, IReadOnlyList<Leak> Leaks);

    private const int MostLeaks = 4;

    public static Open Leaks(IReadOnlyList<WallPull.Wall> walls, Vector3 at, IReadOnlyCollection<RoomDivider>? dividers = null)
    {
        var flat = Flatten(walls); flat.AddRange(OnFloor(dividers, at).Select(Line)); var point = new Vector2(at.X, at.Y); var leaks = new List<Leak>();
        if (flat.Count == 0) return new(null, leaks);
        // The very cells of Find, with more of the outside around them: what is open there is open here.
        const int cap = 25;
        static Vector2 Reach(Flat f, float more) => Vector2.Abs(f.Along) * (f.HalfLength + more) + Vector2.Abs(f.Across) * (f.HalfDepth + more);
        var low = flat.Select(f => f.Center - Reach(f, Margin)).Aggregate(Vector2.Min) - new Vector2(cap * Step); var high = flat.Select(f => f.Center + Reach(f, Margin)).Aggregate(Vector2.Max) + new Vector2(cap * Step);
        int width = (int)MathF.Ceiling((high.X - low.X) / Step), depth = (int)MathF.Ceiling((high.Y - low.Y) / Step), a = (int)MathF.Floor((at.X - low.X) / Step), b = (int)MathF.Floor((at.Y - low.Y) / Step);
        if ((long)width * depth > 6_000_000 || a < 0 || b < 0 || a >= width || b >= depth) return new(null, leaks);
        Vector2 Middle(int c) => low + new Vector2(c % width + .5f, c / width + .5f) * Step;
        // How far each place is from a wall, in cells, up to cap.
        var clear = new float[width * depth]; Array.Fill(clear, cap);
        foreach (var f in flat)
        {
            var reach = Reach(f, 0) + new Vector2(cap * Step);
            for (int j = Math.Max(0, (int)((f.Center.Y - reach.Y - low.Y) / Step)); j <= Math.Min(depth - 1, (int)((f.Center.Y + reach.Y - low.Y) / Step)); j++)
            for (int i = Math.Max(0, (int)((f.Center.X - reach.X - low.X) / Step)); i <= Math.Min(width - 1, (int)((f.Center.X + reach.X - low.X) / Step)); i++)
            {
                int c = j * width + i; var from = Middle(c) - f.Center;
                float x = MathF.Max(0, MathF.Abs(Vector2.Dot(from, f.Along)) - f.HalfLength - Seam), y = MathF.Max(0, MathF.Abs(Vector2.Dot(from, f.Across)) - f.HalfDepth - Face);
                clear[c] = MathF.Min(clear[c], MathF.Sqrt(x * x + y * y) / Step);
            }
        }
        IEnumerable<int> Around(int c)
        {
            int i = c % width, j = c / width;
            if (i > 0) yield return c - 1; if (i < width - 1) yield return c + 1; if (j > 0) yield return c - width; if (j < depth - 1) yield return c + width;
        }
        int start = b * width + a;
        if (clear[start] <= 0) return new(Told(flat.MinBy(f => Vector2.DistanceSquared(f.Nearest(point), point)).Id), leaks);
        // From the middle of the room, not from beside a wall.
        while (Around(start).MaxBy(c => clear[c]) is var next && clear[next] > clear[start]) start = next;

        var came = new int[width * depth]; var queue = new PriorityQueue<int, (float, int)>();
        while (leaks.Count < MostLeaks && WayOut() is { } way)
        {
            // The first narrow place on it: a doorway, a gap. Another further on is of the next room.
            float most = 0, least = float.PositiveInfinity; int neck = -1;
            foreach (int c in way)
            {
                if (neck < 0 && clear[c] > most) most = clear[c];
                if (clear[c] < most * .75f && clear[c] < least) { least = clear[c]; neck = c; }
                if (neck >= 0 && clear[c] * .75f > least) break;
            }
            var leak = neck < 0 ? OpenSide(Middle(start)) : Across(Middle(neck));
            if (leak is not { } found) break;
            if (!leaks.Any(l => Vector2.Distance(l.At, found.At) < .3f)) leaks.Add(found);
            if (neck < 0) break;
            // Closed, for the next way out.
            float plug = clear[neck] + 1.5f; int reach = (int)plug + 1, x0 = neck % width, y0 = neck / width;
            for (int j = Math.Max(0, y0 - reach); j <= Math.Min(depth - 1, y0 + reach); j++)
            for (int i = Math.Max(0, x0 - reach); i <= Math.Min(width - 1, x0 + reach); i++)
                if ((i - x0) * (i - x0) + (j - y0) * (j - y0) <= plug * plug) clear[j * width + i] = 0;
        }
        return new(null, leaks);

        // The way to the outside that keeps furthest from the walls; null: there is none.
        List<int>? WayOut()
        {
            if (clear[start] <= 0) return null;
            Array.Fill(came, -1); queue.Clear(); came[start] = start; queue.Enqueue(start, (-clear[start], 0));
            while (queue.TryDequeue(out int c, out var key))
            {
                int i = c % width, j = c / width;
                if (i == 0 || j == 0 || i == width - 1 || j == depth - 1)
                {
                    var way = new List<int> { c }; while (came[c] != c) way.Add(c = came[c]);
                    way.Reverse(); return way;
                }
                foreach (int n in Around(c)) if (came[n] < 0 && clear[n] > 0) { came[n] = c; queue.Enqueue(n, (MathF.Max(key.Item1, -clear[n]), key.Item2 + 1)); }
            }
            return null;
        }

        // The two walls a narrow place is between.
        Leak Across(Vector2 p)
        {
            var near = flat.Select(f => (f.Id, At: f.Nearest(p))).OrderBy(f => Vector2.DistanceSquared(f.At, p)).ToArray(); var one = near[0]; var side = Vector2.Normalize(one.At - p);
            foreach (var other in near.Skip(1))
                if (Vector2.Dot(Vector2.Normalize(other.At - p), side) < -.5f) return new((one.At + other.At) / 2, Vector2.Distance(one.At, other.At), Told(one.Id), Told(other.Id));
            return new(p, Vector2.Distance(one.At, p) * 2, Told(one.Id), null);
        }

        // As wide as the room itself: the widest angle with no wall in it.
        Leak? OpenSide(Vector2 p)
        {
            const int rays = 72; float far = Vector2.Distance(low, high); var hits = new (string Id, Vector2 At)?[rays];
            for (int r = 0; r < rays; r++)
            {
                var (sin, cos) = MathF.SinCos(r * MathF.Tau / rays); var end = p + new Vector2(cos, sin) * far; float best = 2;
                foreach (var f in flat) if (f.Cuts(p, end) is { } t && t < best) { best = t; hits[r] = (f.Id, Vector2.Lerp(p, end, t)); }
            }
            // The outside begins where no wall is hit, or one far beyond its neighbour.
            int from = -1; float widest = 0;
            for (int r = 0; r < rays; r++)
            {
                if (hits[r] is not { } here) continue;
                int next = 1; while (next < rays && hits[(r + next) % rays] is not { } ) next++;
                if (hits[(r + next) % rays] is { } there && Vector2.Distance(here.At, there.At) is var gap && (next > 1 || here.Id != there.Id) && gap > widest) { widest = gap; from = r; }
            }
            if (from < 0) return null;
            int to = 1; while (hits[(from + to) % rays] is null) to++;
            var (left, right) = (hits[from]!.Value, hits[(from + to) % rays]!.Value);
            return new((left.At + right.At) / 2, widest, Told(left.Id), Told(right.Id));
        }
    }
}
