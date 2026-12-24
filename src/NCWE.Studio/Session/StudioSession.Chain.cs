// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using NCWE.Core;
using NCWE.Core.MeshEditing;

namespace NCWE.Studio.Session;

// Drawing wall by wall: each click is a corner, in eighths of a turn from the first wall. Back at the first
// corner the room is closed and gets its floor and ceiling; at a wall that stands, or at a second click on
// the last corner, it ends open. Nothing is in the project until then, one undo step for all of it.
internal sealed partial class StudioSession
{
    private sealed class WallChain
    {
        public required List<Vector3> Corners;
        public required float Yaw;
        public required bool Joined;
        public Vector3 Next;                    // the corner under the cursor
        public bool Closes, Meets;
        public string Refused = "";
    }

    private WallChain? _chain;
    // What the walls drawn from a standing wall have of it: its look and its height.
    private (WallKit Kit, float Height)? _drawAs;
    public bool Chaining => _chain is not null;

    // The walls near a place on a level, as plain segments along their backs, with who they are.
    private IEnumerable<(string Id, Vector3 From, Vector3 To)> Standing(Vector3 around, float level) =>
        StandingWalls(around, level, stacked: false).Select(w => { var x = Vector3.Transform(Vector3.UnitX, w.At.Rotation); return (w.Id, w.At.Position + x * w.Start * w.At.Scale.X, w.At.Position + x * (w.Start + w.Length) * w.At.Scale.X); });

    // Where a line drawn from a corner meets a wall that stands, near the length wanted. Null: none there.
    private float? MeetsWall(Vector3 from, Vector3 along, float length)
    {
        float? best = null;
        foreach (var (_, a, b) in Standing(from + along * length, from.Z))
        {
            var side = (b - a) with { Z = 0 }; float cross = along.X * side.Y - along.Y * side.X; if (MathF.Abs(cross) < .1f * side.Length()) continue;
            var off = a - from; float t = (off.X * side.Y - off.Y * side.X) / cross, s = (off.X * along.Y - off.Y * along.X) / cross;
            if (s is < -.05f or > 1.05f || t < .5f || MathF.Abs(t - length) > .6f) continue;
            if (best is not { } known || MathF.Abs(t - length) < MathF.Abs(known - length)) best = t;
        }
        return best;
    }

    // Walls started at a standing one go on in its look and at its height.
    private void TakeLookOf(string? wall)
    {
        _drawAs = null;
        if (wall is null || !Settings.DrawInherit || !Document.Project.Changes.Added.TryGetValue(wall, out var item) || KitOf(item.Mesh.Path, item.Mesh.Appearance) is not { } kit) return;
        _drawAs = (kit, TallOf(item)); _nextPlan = 0;
    }

    private void UpdateChain(Vector2 pixel, Vector2 viewport)
    {
        var (walls, tall, stretch) = DrawnWalls(); if (walls.Count == 0) return;
        if (_chain is not { } chain)
        {
            CancelDraw(); ClearBuild();
            if (StartOfDraw(pixel, viewport) is { } first) { _drawAt = first.Start; Status = first.Wall is null ? Loc.T("Click where the first wall starts. T: other shape.") : Loc.T("Click: start at this wall, in its look and at its height. T: other shape."); }
            return;
        }
        var last = chain.Corners[^1]; if (OnLevel(pixel, viewport, last.Z) is not { } to) return;
        var sizes = walls.Select(w => w.Wall).ToArray(); var drag = (to - last) with { Z = 0 }; float least = sizes.Min(w => w.Length) / 2;
        chain.Closes = chain.Meets = false; chain.Refused = "";
        if (chain.Corners.Count >= 3 && Vector2.Distance(new(to.X, to.Y), new(chain.Corners[0].X, chain.Corners[0].Y)) < .6f) { chain.Next = chain.Corners[0]; chain.Closes = true; }
        else if (drag.Length() < least) chain.Next = last;
        else
        {
            var along = RoomPlan.Eighth(drag, chain.Yaw); float want = Vector3.Dot(drag, along);
            float length = RoomPlan.Fit(want, sizes).Total;
            if (MeetsWall(last, along, want) is { } met) { length = met; chain.Meets = true; }
            chain.Next = last + along * length;
            // As near the first corner as makes no difference: that is where it ends.
            if (chain.Corners.Count >= 3 && Vector3.Distance(chain.Next, chain.Corners[0]) < .35f) { chain.Next = chain.Corners[0]; chain.Closes = true; chain.Meets = false; }
        }
        bool idle = chain.Next == last; var points = idle ? [.. chain.Corners] : chain.Closes ? chain.Corners.ToArray() : [.. chain.Corners, chain.Next];
        if (!idle && RoomPlan.Crosses(chain.Closes ? [.. chain.Corners, chain.Corners[0]] : points)) chain.Refused = Loc.T("This wall would cross one drawn before.");
        ShowChain(chain, points, chain.Closes, walls, tall, stretch);
        string size = points.Length > 1 ? Loc.F("{0} walls, the last {1} m", chain.Closes ? points.Length : points.Length - 1, Short(Vector3.Distance(last, chain.Next))) : Loc.T("First corner set");
        Status = chain.Refused.Length > 0 ? chain.Refused : idle && chain.Corners.Count > 1 ? Loc.F("{0} · click here again: end · Esc: take the last corner back", size)
            : chain.Closes ? Loc.F("{0} · click: close the room", size) : chain.Meets ? Loc.F("{0} · click: end at this wall", size)
            : Loc.F("{0} · click: corner · Enter: end · Esc: take the last corner back · R: turn the faces", size);
    }

    private void ShowChain(WallChain chain, Vector3[] points, bool closed, List<(KitPiece Piece, RoomPlan.Wall Wall)> walls, float tall, float stretch)
    {
        if (points.Length < 2) { CancelDraw(keepChain: true); return; }
        var kit = DrawnKit; if (kit is null) return;
        var plan = RoomPlan.Chain([.. walls.Select(w => w.Wall)], points, closed, kit.Outside && closed, _drawFlip);
        IReadOnlyList<RoomPlan.Plan> rooms = [];
        if (closed)
        {
            var turn = new EulerAngles(chain.Yaw, 0, 0).ToQuaternion(); var u = Vector3.Transform(Vector3.UnitX, turn); var v = Vector3.Transform(Vector3.UnitY, turn); var from = points[0];
            // Null for an outline askew: it has walls alone.
            if (RoomPlan.Cover([.. points.Select(p => new Vector2(Vector3.Dot(p - from, u), Vector3.Dot(p - from, v)))]) is { } rects)
                rooms = [.. rects.Select(r => new RoomPlan.Plan([], r.X1 - r.X0, r.Y1 - r.Y0, from + u * r.X0 + v * r.Y0, u, v))];
        }
        if (_draw is not { Corners: true }) { ClearBuild(); _draw = new() { Start = points[0], Yaw = chain.Yaw, Joined = chain.Joined, Around = true, Corners = true }; }
        ShowDraw(_draw, plan.Raised(stretch), rooms, walls, points[0].Z, tall, stretch, Settings.DrawSurfaces >= 1);
    }

    // A click: a corner, or the end. Returns what was built.
    private IReadOnlyList<string> ClickChain(Vector2 pixel, Vector2 viewport)
    {
        if (_chain is not { } chain)
        {
            if (StartOfDraw(pixel, viewport) is not { } first) return [];
            TakeLookOf(first.Wall);
            float level = first.Start.Z + (first.Joined || Settings.DrawSurfaces == 0 ? 0 : .02f);
            _chain = new() { Corners = [first.Start with { Z = level }], Yaw = first.Yaw, Joined = first.Joined, Next = first.Start with { Z = level } }; _buildMoved = true;
            UpdateChain(pixel, viewport); return [];
        }
        UpdateChain(pixel, viewport);
        if (chain.Refused.Length > 0) { Error = chain.Refused; return []; }
        if (chain.Next == chain.Corners[^1]) return FinishChain();
        if (chain.Closes) return EndChain();
        chain.Corners.Add(chain.Next);
        if (chain.Meets) return EndChain();
        return [];
    }

    // The walls up to the last corner clicked.
    public IReadOnlyList<string> FinishChain()
    {
        if (_chain is not { } chain) return [];
        if (chain.Corners.Count < 2) { DropChain(); return []; }
        var (walls, tall, stretch) = DrawnWalls(); if (walls.Count == 0) return [];
        chain.Closes = false; ShowChain(chain, [.. chain.Corners], false, walls, tall, stretch);
        return EndChain();
    }

    private IReadOnlyList<string> EndChain() { var made = EndDraw(); DropChain(); return made; }

    // Esc: the last corner back; the first one ends it. False: nothing was being drawn.
    public bool StepBackChain()
    {
        if (_chain is not { } chain) return false;
        chain.Corners.RemoveAt(chain.Corners.Count - 1); CancelDraw(keepChain: true); _buildMoved = true;
        if (chain.Corners.Count == 0) DropChain();
        return true;
    }

    public void DropChain() { if (_chain is null) return; _chain = null; _drawAs = null; CancelDraw(); _buildMoved = true; }

    // --- Lines to corners that stand ------------------------------------------------------------------------

    // The corners of standing walls the drawn one's end is in line with, along its axes.
    private IEnumerable<(Vector3 From, Vector3 To)> Alignments()
    {
        if (_draw is not { Plan: { } plan } draw || draw.Around && !draw.Corners) yield break;
        var end = _chain?.Next ?? draw.To; if (_chain is null) { var far = plan.Corner + plan.U * plan.Width + plan.V * plan.Depth; end = Vector3.Distance(plan.Corner with { Z = 0 }, draw.Start with { Z = 0 }) > .1f ? plan.Corner : far; }
        var turn = new EulerAngles(draw.Yaw, 0, 0).ToQuaternion(); var corners = Standing(end, end.Z).SelectMany(w => new[] { w.From, w.To }).Concat(_chain?.Corners.SkipLast(1) ?? []).ToArray();
        foreach (var axis in new[] { Vector3.Transform(Vector3.UnitX, turn), Vector3.Transform(Vector3.UnitY, turn) })
        {
            var inLine = corners.Where(c => { var off = (c - end) with { Z = 0 }; float t = Vector3.Dot(off, axis); return MathF.Abs(t) is > .5f and < 40 && (off - axis * t).Length() < .03f; }).OrderBy(c => Vector3.Distance(c, end)).ToArray();
            if (inLine.Length > 0) yield return (end, inLine[0] with { Z = end.Z });
        }
    }

    // --- Beside the cursor ----------------------------------------------------------------------------------

    // Why the piece on the cursor does not go in the wall it points at.
    private string _noFit = "";
    // The door or window that is where the one on the cursor would go.
    private string? _taken;

    // What matters now, in few words: how large, which keys, or why it cannot be. Null: nothing to say.
    public (string Text, bool Warn)? CursorTip
    {
        get
        {
            if (!Settings.CursorHints) return null;
            var culture = System.Globalization.CultureInfo.CurrentCulture;
            if (_pull is { Plan: { } pulled } pull)
            {
                if (pull.Locked is { } locked) return (LockedMessage(locked), true);
                if (pull.InWay.Count > 0) return (Loc.F("{0} m\n{1} objects are in its way", Short(pulled.Distance), pull.InWay.Count), true);
                return pulled.Distance != 0 ? (Loc.F("{0} m", Short(pulled.Distance)), false) : MathF.Abs(pull.Want) > .6f ? (Loc.T("Held: a door, another wall or a size the kit does not have"), true) : null;
            }
            if (_chain is { } chain)
                return chain.Refused.Length > 0 ? (chain.Refused, true) : chain.Closes ? (Loc.T("Click: close the room"), false) : chain.Meets ? (Loc.T("Click: end at this wall"), false)
                    : chain.Next == chain.Corners[^1] ? (Loc.T(chain.Corners.Count > 1 ? "Click again: end · Esc: back" : "Move, then click the next corner"), false) : (Loc.T("Click: corner · Enter: end · Esc: back"), false);
            if (_draw is { } draw) return (draw.Around ? Loc.F("{0}\nClick: build · R: faces", SizeText(draw)) : Loc.F("{0}\nR: faces · F: floor, ceiling · Esc", SizeText(draw)), false);
            if (!BuildArmed) return null;
            if (_noFit.Length > 0) return (_noFit, true);
            if (_buildGhost is { Wall: not null } hung) return _taken is not null ? (Loc.T("Another door or window is here"), true) : (Loc.F("{0} m from the floor\nWheel: height · R: turn round", hung.Height.ToString("0.00", culture)), false);
            if (DrawsWalls && Drawn is DrawShape.Chain or DrawShape.Around) return (Loc.T(Drawn == DrawShape.Chain ? "Click: start · T: shape" : "Point at a floor of the project · T: shape"), false);
            if (_buildGhost is null) return null;
            if (_stairs is { } stair && _buildGhost is { Wall: null })
                return stair.Fit is null ? (Loc.T("This piece does not go up: it opens no floor"), true) : stair.Opening is { } o ? (Loc.F("Opens the floor above (tiles: {0})\nZ, C: turn", o.Tiles.Count), false) : (Loc.F("Rises {0} m · no floor above\nZ, C: turn", Short(stair.Fit.Top - stair.Fit.Bottom)), false);
            string text = DrawsWalls ? Loc.T("Drag: draw · click: one piece") : _buildKind is not null && Settings.FitWalls ? Loc.T("Point at a wall") : Loc.T("Z, C: turn · wheel: height");
            return (_buildLift != 0 ? Loc.F("{0} m up\n{1}", _buildLift.ToString("0.00", culture), text) : text, false);
        }
    }

    private void FindTaken(string wall, CutBoxOp cut)
    {
        _taken = null;
        if (Document.Project.Changes.Added.GetValueOrDefault(wall)?.MeshEdit is not { Ops.IsDefaultOrEmpty: false } edit) return;
        static Vector3 Half(CutBoxOp op) => Vector3.Abs(Vector3.Transform(new(op.HalfSize.X, 0, 0), op.Rotation)) + Vector3.Abs(Vector3.Transform(new(0, op.HalfSize.Y, 0), op.Rotation)) + Vector3.Abs(Vector3.Transform(new(0, 0, op.HalfSize.Z), op.Rotation));
        var half = Half(cut);
        foreach (var other in edit.Ops.OfType<CutBoxOp>())
        {
            var gap = Vector3.Abs(other.Center - cut.Center) - Half(other) - half;
            if (other.Link is { } link && MathF.Max(gap.X, MathF.Max(gap.Y, gap.Z)) < -.01f) { _taken = link.Piece; return; }
        }
    }
}
