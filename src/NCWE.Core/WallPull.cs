// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;

namespace NCWE.Core;

// A wall already standing, pulled along its normal: the whole side moves, up to where other walls
// meet it; the walls that end at it grow or shrink with whole pieces of their own kit, and the
// tiles of the floor and the ceiling follow. Pure geometry in game axes (StudioSession.Pull reads
// the walls of the project, shows the plan and makes it one edit).
public static class WallPull
{
    // A straight wall piece: along its X from Start over Length, from Back to Front across. Kit: which
    // sizes it can be replaced with. Fixed: not to be replaced (it has an opening, or was edited).
    // Lengths and depths are the mesh's, before At's scale. Top: how high it stands in metres, 0 when not told.
    public readonly record struct Wall(string Id, PlacementTransform At, float Length, float Start, float Back, float Front, int Kit, bool Fixed, float Top = 0);

    // Why a piece is not read as a wall that stands.
    public enum Refusal { None, NotStraight, Tilted, Mirrored }

    // A wall made thinner, thicker, shorter or longer by its scale is a wall all the same: a lining, a
    // piece that fills the last bit of a side.
    public static Refusal Check(string path, PlacementTransform at) =>
        BuildCatalog.RunLength(path) is null ? Refusal.NotStraight
        : !(at.Scale is { X: > .001f, Y: > .001f, Z: > .001f }) ? Refusal.Mirrored
        : MathF.Abs(Vector3.Transform(Vector3.UnitZ, at.Rotation).Z) < .9999f ? Refusal.Tilted : Refusal.None;
    public readonly record struct Size(float Length, float Start);
    // A new piece; Like: the piece whose settings and folder it takes.
    public readonly record struct Piece(int Kit, int Size, PlacementTransform At, string Like);
    // The wall's frame: T along it, N the way its face looks; a point is Origin + T x + N y.
    public readonly record struct Frame(Vector3 Origin, Vector3 T, Vector3 N)
    {
        public Vector2 Of(Vector3 p) => new(Vector3.Dot(p - Origin, T), Vector3.Dot(p - Origin, N));
        public Vector3 At(float x, float y, float z) => (Origin + T * x + N * y) with { Z = z };
    }
    // Left to Right: the side along T; Near to Far: across it, before the pull.
    public sealed record Plan(float Distance, Frame Frame, float Left, float Right, float Near, float Far, IReadOnlyList<string> Side, IReadOnlyList<string> Dropped, IReadOnlyList<Piece> Added)
    {
        public Vector3 Move => Frame.N * Distance;
    }

    public readonly record struct Tile(string Id, PlacementTransform At, float Length, float Width, float StartX, float StartY, int Kit);
    // A rectangle to lay with tiles: Corner, then Width along T and Depth along N.
    public readonly record struct Lay(Vector3 Corner, float Width, float Depth, int Kit, string Like);
    public readonly record struct Rect(float X0, float Y0, float X1, float Y1)
    {
        public bool Empty => X1 - X0 < .02f || Y1 - Y0 < .02f;
        public Rect Meet(Rect o) => new(MathF.Max(X0, o.X0), MathF.Max(Y0, o.Y0), MathF.Min(X1, o.X1), MathF.Min(Y1, o.Y1));
        public IEnumerable<Rect> Without(Rect o)
        {
            var m = Meet(o);
            if (m.Empty) return [this];
            return new Rect[] { new(X0, Y0, X1, m.Y0), new(X0, m.Y1, X1, Y1), new(X0, m.Y0, m.X0, m.Y1), new(m.X1, m.Y0, X1, m.Y1) }.Where(r => !r.Empty);
        }
    }

    // Pieces touch within this; walls meet within Reach of each other's faces (metres).
    private const float Touch = .06f, Reach = .12f, Step = .25f, Least = .5f;

    private readonly record struct Flat(Wall Wall, Rect Box, bool Along, bool Same);
    private sealed record Run(List<Flat> Pieces)
    {
        public float X0 => Pieces[0].Box.X0;
        public float X1 => Pieces[0].Box.X1;
    }

    // The plan for a pull of about `want` metres along the wall's face (negative: the other way): the
    // nearest distance that whole pieces can follow. Null: the wall is not there. Distance 0: held.
    // floor: the walls of its floor (WallStack), those that stand on others too; null: those as low as it.
    public static Plan? Pull(IReadOnlyList<Wall> walls, string id, float want, IReadOnlyList<IReadOnlyList<Size>> kits, IReadOnlySet<string>? floor = null)
    {
        if (walls.FirstOrDefault(w => w.Id == id) is not { Id: not null } pulled) return null;
        var t = Vector3.Transform(Vector3.UnitX, pulled.At.Rotation); t = Vector3.Normalize(t with { Z = 0 });
        var frame = new Frame(pulled.At.Position, t, Vector3.Cross(Vector3.UnitZ, t));
        var all = new List<Flat>();
        foreach (var w in walls)
        {
            if (floor is null ? MathF.Abs(w.At.Position.Z - pulled.At.Position.Z) > .3f : !floor.Contains(w.Id)) continue;
            var x = Vector3.Transform(Vector3.UnitX, w.At.Rotation); float along = Vector3.Dot(x, frame.T), across = Vector3.Dot(x, frame.N);
            if (MathF.Abs(along) < .9995f && MathF.Abs(across) < .9995f) continue;
            var a = frame.Of(w.At.Apply(w.Start, w.Back)); var b = frame.Of(w.At.Apply(w.Start + w.Length, w.Front));
            all.Add(new(w, new(MathF.Min(a.X, b.X), MathF.Min(a.Y, b.Y), MathF.Max(a.X, b.X), MathF.Max(a.Y, b.Y)), MathF.Abs(along) > .9f, along > .9f));
        }
        var own = all.First(f => f.Wall.Id == id); float near = own.Box.Y0, far = own.Box.Y1, left = own.Box.X0, right = own.Box.X1;
        var across1 = all.Where(f => !f.Along).ToArray();
        bool Meets(Flat f, float x) => f.Box.X0 <= x + Touch && f.Box.X1 >= x - Touch && f.Box.Y0 <= far + Reach && f.Box.Y1 >= near - Reach;
        // The side: piece after piece in both directions, up to a wall that meets it at a joint.
        var side = new List<Flat> { own }; var line = all.Where(f => f.Along && f.Same && MathF.Abs(f.Box.Y0 - near) < .1f && f.Wall.Id != id).ToList();
        while (!across1.Any(f => Meets(f, right)) && line.FindIndex(f => MathF.Abs(f.Box.X0 - right) < Touch) is >= 0 and var i) { side.Add(line[i]); right = line[i].Box.X1; line.RemoveAt(i); }
        while (!across1.Any(f => Meets(f, left)) && line.FindIndex(f => MathF.Abs(f.Box.X1 - left) < Touch) is >= 0 and var i) { side.Add(line[i]); left = line[i].Box.X0; line.RemoveAt(i); }
        // The other face of the same wall (a room on each side): it goes along.
        foreach (var f in all)
            if (f.Along && !side.Contains(f) && f.Box.X0 >= left - Touch && f.Box.X1 <= right + Touch && f.Box.Y0 <= far + .03f && f.Box.Y1 >= near - .03f) side.Add(f);
        near = side.Min(f => f.Box.Y0); far = side.Max(f => f.Box.Y1);
        var standing = all.Where(f => f.Along && !side.Contains(f)).ToArray();

        // The walls across, as runs of touching pieces, from the lowest y.
        var runs = new List<Run>();
        foreach (var f in across1.Where(f => f.Box.X0 <= right + Touch && f.Box.X1 >= left - Touch).OrderBy(f => f.Box.Y0))
            if (runs.FirstOrDefault(r => r.Pieces[^1] is var last && last.Same == f.Same && last.Wall.Kit == f.Wall.Kit && MathF.Abs(last.Wall.At.Position.Z - f.Wall.At.Position.Z) < .03f && MathF.Abs(last.Box.X0 - f.Box.X0) < .05f && MathF.Abs(last.Box.Y1 - f.Box.Y0) < Touch) is { } run) run.Pieces.Add(f);
            else runs.Add(new([f]));

        Plan Make(float d, List<string> dropped, List<Piece> added) => new(d, frame, left, right, near, far, [.. side.Select(f => f.Wall.Id)], dropped, added);
        want = Math.Clamp(want, -RoomPlan.Longest, RoomPlan.Longest); float sign = want < 0 ? -1 : 1;
        // Not into the next wall that way.
        float free = standing.Where(f => MathF.Min(f.Box.X1, right) - MathF.Max(f.Box.X0, left) > .1f).Select(f => sign > 0 ? f.Box.Y0 - far : near - f.Box.Y1).Where(g => g > -.05f).DefaultIfEmpty(float.PositiveInfinity).Min();
        int steps = (int)MathF.Round(MathF.Abs(want) / Step), most = (int)MathF.Min(RoomPlan.Longest / Step, MathF.Floor(MathF.Max(0, free - Least) / Step + .01f));
        // The nearest one to the cursor, the shorter first.
        for (int off = 0; off <= steps; off++)
            foreach (int n in off == 0 ? new[] { steps } : [steps - off, steps + off])
                if (n > 0 && n <= most && off < 16 | n < steps && Follow(n * Step * sign) is { } plan) return plan;
        return Make(0, [], []);

        Plan? Follow(float d)
        {
            var dropped = new List<string>(); var added = new List<Piece>(); bool up = d > 0; float a = MathF.Abs(d);
            // Seen along the pull: the run's end behind the wall and the one ahead of it.
            float Behind(Run r) => up ? r.Pieces[0].Box.Y0 : -r.Pieces[^1].Box.Y1;
            float Ahead(Run r) => up ? r.Pieces[^1].Box.Y1 : -r.Pieces[0].Box.Y0;
            float low = up ? near : -far, high = up ? far : -near;
            bool At(float y) => y >= low - Reach && y <= high + Reach;
            // Another wall that stays stands at the run's end.
            bool Held(Run r) => standing.Any(f => f.Box.X0 <= r.X1 + Touch && f.Box.X1 >= r.X0 - Touch && (up ? f.Box.Y0 : -f.Box.Y1) <= high + Reach && (up ? f.Box.Y1 : -f.Box.Y0) >= low - Reach);
            float level = runs.Select(r => At(Ahead(r)) ? Ahead(r) : At(Behind(r)) ? Behind(r) : float.NaN).Where(float.IsFinite).DefaultIfEmpty(up ? 0 : -0f).First();
            foreach (var run in runs)
            {
                float behind = Behind(run), ahead = Ahead(run);
                if (At(ahead) && !At(behind))
                {
                    // It ends at the wall: it follows, unless a wall that stays goes on from it.
                    if (runs.Any(o => o != run && MathF.Abs((o.X0 + o.X1 - run.X0 - run.X1) / 2) < .35f && At(Behind(o)) && !At(Ahead(o)) && Held(o))) continue;
                    if (!Grow(run, a)) return null;
                }
                else if (At(behind) && !Held(run)) { if (ahead - behind - a < Least - .01f || !Shrink(run, a)) return null; }
                // One that goes on past the wall is long enough, or grows to where the wall ends up.
                else if (behind <= high && level + a - ahead > .02f && !Grow(run, level + a - ahead)) return null;
            }
            return Make(d, dropped, added);

            bool Grow(Run run, float by)
            {
                // Short pieces at its end are made into longer ones on the way.
                var pieces = up ? run.Pieces : Enumerable.Reverse(run.Pieces).ToList();
                float longest = kits[pieces[^1].Wall.Kit].Select(s => s.Length).DefaultIfEmpty(0).Max(), taken = 0; int from = pieces.Count;
                while (from > 0 && !pieces[from - 1].Wall.Fixed && pieces[from - 1].Wall.Length < longest - .01f) taken += pieces[--from].Wall.Length;
                float end = up ? pieces[^1].Box.Y1 : pieces[^1].Box.Y0;
                if (taken > 0 && Lay(pieces[^1].Wall, up ? end - taken : end - by, taken + by)) { dropped.AddRange(pieces.Skip(from).Select(f => f.Wall.Id)); return true; }
                return Lay(pieces[^1].Wall, up ? end : end - by, by);
            }

            bool Shrink(Run run, float by)
            {
                var pieces = up ? run.Pieces : Enumerable.Reverse(run.Pieces).ToList(); float gone = 0; int count = 0;
                while (gone < by - .01f)
                {
                    if (count == pieces.Count || pieces[count].Wall.Fixed) return false;
                    gone += pieces[count++].Wall.Length;
                }
                float start = up ? pieces[0].Box.Y0 : pieces[0].Box.Y1, rest = gone - by;
                if (rest > .01f && !Lay(pieces[count - 1].Wall, up ? start + by : start - gone, rest)) return false;
                dropped.AddRange(pieces.Take(count).Select(f => f.Wall.Id));
                return true;
            }

            // Whole pieces over exactly this length, from the lower y on, standing as `like` does.
            bool Lay(Wall like, float from, float length)
            {
                var sizes = kits[like.Kit];
                if (sizes.Count == 0) return false;
                var (total, pieces) = RoomPlan.Fit(length, [.. sizes.Select(s => new RoomPlan.Wall(s.Length, s.Start, 0, 0))]);
                if (MathF.Abs(total - length) > .011f) return false;
                bool with = Vector3.Dot(Vector3.Transform(Vector3.UnitX, like.At.Rotation), frame.N) > 0; float x = frame.Of(like.At.Position).X;
                foreach (int i in up ? pieces : pieces.Reverse())
                {
                    float origin = with ? from - sizes[i].Start : from + sizes[i].Start + sizes[i].Length;
                    added.Add(new(like.Kit, i, like.At with { Position = frame.At(x, origin, like.At.Position.Z), Scale = like.At.Scale with { X = 1 } }, like.Id));
                    from += sizes[i].Length;
                }
                return true;
            }
        }
    }

    private static Vector3 Apply(this PlacementTransform at, float x, float y) => at.Position + Vector3.Transform(new Vector3(x, y, 0) * at.Scale, at.Rotation);

    // The tiles of one floor or one ceiling after a pull: those that go, and the rectangles to lay.
    // Only a room on one side of the wall changes it; between two rooms the tiles are there already.
    public static (IReadOnlyList<string> Dropped, IReadOnlyList<Lay> Laid) Tiles(Plan plan, IReadOnlyList<Tile> tiles)
    {
        if (plan.Distance == 0) return ([], []);
        bool up = plan.Distance > 0; float a = MathF.Abs(plan.Distance), low = up ? plan.Near : -plan.Far, high = up ? plan.Far : -plan.Near;
        var flat = new List<(Tile Tile, Rect Box)>();
        foreach (var tile in tiles)
        {
            if (MathF.Abs(Vector3.Dot(Vector3.Transform(Vector3.UnitX, tile.At.Rotation), plan.Frame.T)) is > .001f and < .9995f) continue;
            var p = plan.Frame.Of(tile.At.Apply(tile.StartX, tile.StartY)); var q = plan.Frame.Of(tile.At.Apply(tile.StartX + tile.Length, tile.StartY + tile.Width));
            // Across the wall as seen along the pull.
            float y0 = up ? MathF.Min(p.Y, q.Y) : -MathF.Max(p.Y, q.Y), y1 = up ? MathF.Max(p.Y, q.Y) : -MathF.Min(p.Y, q.Y);
            flat.Add((tile, new(MathF.Min(p.X, q.X), y0, MathF.Max(p.X, q.X), y1)));
        }
        bool At(float y) => y >= low - Reach && y <= high + Reach;
        var beside = flat.Where(f => MathF.Min(f.Box.X1, plan.Right) - MathF.Max(f.Box.X0, plan.Left) > .05f).ToArray();
        var behind = beside.Where(f => At(f.Box.Y1) && !At(f.Box.Y0)).ToArray(); var ahead = beside.Where(f => At(f.Box.Y0) && !At(f.Box.Y1)).ToArray();
        if (behind.Length > 0 == ahead.Length > 0 || beside.Any(f => f.Box.Y0 < low - Reach && f.Box.Y1 > high + Reach)) return ([], []);
        var dropped = new List<string>(); var laid = new List<Lay>();
        void Put(Rect r, Tile like) => laid.Add(new(plan.Frame.At(r.X0, up ? r.Y0 : -r.Y1, like.At.Position.Z), r.X1 - r.X0, r.Y1 - r.Y0, like.Kit, like.Id));
        if (behind.Length > 0)
        {
            float edge = behind.Max(f => f.Box.Y1); IEnumerable<Rect> bare = [new(plan.Left, edge, plan.Right, edge + a)];
            foreach (var f in flat) bare = bare.SelectMany(r => r.Without(f.Box)).ToArray();
            foreach (var r in bare) Put(r, behind[0].Tile);
        }
        else
        {
            float edge = ahead.Min(f => f.Box.Y0); var swept = new Rect(plan.Left, edge, plan.Right, edge + a);
            foreach (var (tile, box) in flat)
            {
                if (box.Meet(swept).Empty) continue;
                dropped.Add(tile.Id);
                foreach (var r in box.Without(swept)) Put(r, tile);
            }
        }
        return (dropped, laid);
    }
}
