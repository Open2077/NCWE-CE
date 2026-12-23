// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using NCWE.Core;
using NCWE.Core.MeshEditing;
using NCWE.Render;

namespace NCWE.Studio.Session;

// What a click in the construction mode takes: a whole wall, a room with all that is in it, or a door or
// window in its wall.
public enum StructureKind { Wall, Room, Opening }

// Walls and rooms as one thing. A room is not stored: it is read from the walls that stand (RoomShape),
// so that it is one however it was built. What is done to it is made of the document's own edits, one
// undo step each.
internal sealed partial class StudioSession
{
    public sealed class Structure
    {
        public required StructureKind Kind;
        public required IReadOnlyList<string> Ids;      // what is selected
        public required IReadOnlyList<string> Walls;    // its walls, those of a neighbour's too
        public IReadOnlyList<string> Tiles = [];
        // Pieces called walls in or around it that do not count as such, and why.
        public IReadOnlyList<(string Id, string Name, string Why)> LeftOut = [];
        // What goes with a room without being selected, the loose collisions of walls the neighbour keeps, and what stays (RoomContents).
        public IReadOnlyList<string> Along = [];
        public IReadOnlyList<(string Collision, string Wall)> Copied = [];
        public IReadOnlyList<(string Id, string Name, string Why)> Left = [];
        public RoomShape? Room;
        // The lines shown to part the room along, while one is chosen.
        public IReadOnlyList<(Vector2 A, Vector2 B)>? Splits;
        public float Level, Top;
        // A wall of each side, for its handle.
        public IReadOnlyList<(string Wall, Vector3 Middle, Vector3 Normal)> Sides = [];
        public long Revision;
    }

    private Structure? _structure;
    private (Vector3 At, float Level)? _roomNext;
    // The look taken with "copy finish": of a wall, a floor and a ceiling.
    private (MeshReference? Wall, MeshReference? Floor, MeshReference? Ceiling)? _finish;
    public bool HasFinish => _finish is not null;
    // The meshes an exchange waits for, for the streamer.
    private IReadOnlyList<MeshReference> _refitMeshes = [];

    // What the selection is, while it is what the click took.
    public Structure? Picked
    {
        get
        {
            if (_structure is not { } now) return null;
            if (!Constructing || _selection.Count != now.Ids.Count || !now.Ids.All(_selectionSet.Contains)) return _structure = null;
            if (now.Revision == Document.Revision) return now;
            // Something was edited (an undo, a pull): the same thing again, or no more.
            if (now.Kind == StructureKind.Room) return ReadRoom(new(now.Room!.Inside, now.Level + .5f), now.Level) is { } again && again.Ids.Count == now.Ids.Count && again.Ids.All(_selectionSet.Contains) ? _structure = again : _structure = null;
            return now.Ids.All(id => Document.TryGetObject(id) is { Deleted: false }) ? _structure = now.Kind == StructureKind.Wall ? ReadWall(now.Walls[0]) : ReadOpening(now.Ids[0]) : _structure = null;
        }
    }

    // --- Reading ------------------------------------------------------------------------------------------

    // level: those of that floor, with what stands on them up to its ceiling (WallStack); stacked false: only what stands on it.
    private List<WallPull.Wall> StandingWalls(Vector3 around, float? level = null, bool stacked = true)
    {
        var walls = new List<WallPull.Wall>();
        foreach (var item in Document.Project.Changes.Added.Values)
        {
            float off = item.Transform.Position.Z - (level ?? 0);
            if (level is not null && (off < -.3f || off > .3f && !stacked) || Vector3.Distance(item.Transform.Position, around) > PullReach || !IsShown(item.Id) || StraightWall(item) is not { Wall: var wall }) continue;
            var box = MeshBox(item.Mesh)!.Value;
            walls.Add(new(item.Id, item.Transform, wall.Length, wall.Start, box.Min.Y, box.Max.Y, 0, item.MeshEdit is { Ops.IsDefaultOrEmpty: false } edit && edit.Ops.Any(op => op is not CutBoxOp) || item.Template is not null || IsLocked(item.Id), item.Transform.Position.Z + TallOf(item)));
        }
        return level is { } z && walls.Any(w => w.At.Position.Z > z + .3f) ? WallStack.Standing(walls, z, Beneath(around)) : walls;
    }

    // What may stand under a wall piece without being called a wall: windows, sills; and the tiles, which part the storeys.
    private List<WallStack.Other> Beneath(Vector3 around)
    {
        var found = new List<WallStack.Other>(); bool Here(string id, Vector3 at) => Vector3.Distance(at, around) < PullReach && IsShown(id);
        foreach (var item in Document.Project.Changes.Added.Values)
            if (Here(item.Id, item.Transform.Position) && MeshBox(item.Mesh) is { } box && StraightWall(item) is null) found.Add(new(box, item.Transform, TileSize(item.Mesh.Path) is not null));
        foreach (var element in Document.Project.Changes.Elements.Values)
            if (WallFit.KindOf(element.Properties.Resource ?? "") is not null && Here(element.Id, element.Transform.Position) && Document.TryGetObject(element.Id) is { } piece && PieceBox([piece], piece.Transform) is { } size) found.Add(new(size, element.Transform));
        return found;
    }

    private RoomScene Scene() => new(Document, MeshBox, TileSize) { Shown = IsShown, Locked = IsLocked };

    // The pieces called walls that StandingWalls passes over at a level, and why (for a script: in English).
    private List<(string Id, string Name, string Why)> PassedOver(IReadOnlyList<WallPull.Wall> read, float level, float top, Func<Vector3, Vector3, bool> there)
    {
        var found = new List<(string, string, string)>(); var walls = read.Select(w => w.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var item in Document.Project.Changes.Added.Values)
        {
            if (walls.Contains(item.Id) || !BuildCatalog.NamedWall(item.Mesh.Path) && BuildCatalog.RunLength(item.Mesh.Path) is null) continue;
            var at = item.Transform; var box = MeshBox(item.Mesh); Vector3 centre = at.Position, half = default;
            if (box is { } size)
            {
                centre += Vector3.Transform(size.Center * at.Scale, at.Rotation); var extent = size.Size / 2 * Vector3.Abs(at.Scale);
                foreach (var axis in new[] { Vector3.UnitX * extent.X, Vector3.UnitY * extent.Y, Vector3.UnitZ * extent.Z }) half += Vector3.Abs(Vector3.Transform(axis, at.Rotation));
            }
            if (centre.Z + half.Z < level + .1f || centre.Z - half.Z > top || !there(centre, half)) continue;
            string? why = WallPull.Check(item.Mesh.Path, at) switch
            {
                WallPull.Refusal.NotStraight => "not a straight run of wall by its name",
                WallPull.Refusal.Tilted => "tilted",
                WallPull.Refusal.Mirrored => "mirrored or flat (a scale of zero or less)",
                _ => !IsShown(item.Id) ? "hidden" : box is null ? "its mesh is not loaded" : StraightWall(item) is null ? "its mesh does not run along its X axis"
                    : MathF.Abs(at.Position.Z - level) > .3f ? FormattableString.Invariant($"stands at z {at.Position.Z:0.##}, not on this floor") : null
            };
            if (why is not null) found.Add((item.Id, item.Name, why));
        }
        return found;
    }

    // Why no room is found at a point (for a script: in English): where the walls leave a way out, between
    // which pieces, and which pieces there were passed over.
    public string WhyNoRoom(Vector3 at, float level)
    {
        var walls = StandingWalls(at, level); var added = Document.Project.Changes.Added; var text = new System.Text.StringBuilder();
        string Say(FormattableString s) => FormattableString.Invariant(s);
        string Name(string? id) => id is null ? "nothing" : $"\"{added[id].Name}\" ({id})";
        if (walls.Count == 0)
        {
            var levels = StandingWalls(at).Where(w => Vector3.Distance(w.At.Position, at) < 15).GroupBy(w => MathF.Round(w.At.Position.Z, 2)).OrderBy(g => MathF.Abs(g.Key - level)).Take(4).Select(g => Say($"{g.Key:0.##}")).ToArray();
            return Say($"No wall stands on a floor at z {level:0.##}") + (levels.Length > 0 ? $"; walls nearby stand at z {string.Join(", ", levels)}." : ".");
        }
        var open = RoomShape.Leaks(walls, at, Dividers);
        if (open.InWall is { } inside) return Say($"The point is in the wall {Name(inside)}: give one further in the room.");
        text.Append(Say($"The walls around the point do not close ({walls.Count} read on this floor)."));
        if (open.Leaks.Count == 0) text.Append(" No way out could be told: the point may stand outside every room.");
        foreach (var leak in open.Leaks)
        {
            text.Append(Say($" Open at [{leak.At.X:0.##}, {leak.At.Y:0.##}], {leak.Width:0.##} m wide, between {Name(leak.From)} and {Name(leak.To)}"));
            var here = PassedOver(walls, level, level + 2, (centre, half) => MathF.Abs(centre.X - leak.At.X) < half.X + leak.Width / 2 + .3f && MathF.Abs(centre.Y - leak.At.Y) < half.Y + leak.Width / 2 + .3f);
            text.Append(here.Count == 0 ? "." : ", where these are not read as walls: " + string.Join("; ", here.Take(6).Select(p => $"\"{p.Name}\" ({p.Id}): {p.Why}")) + (here.Count > 6 ? $"; and {here.Count - 6} more." : "."));
        }
        return text.ToString();
    }

    // How high a wall piece stands, without the trim that sticks out over it, and up to where it is cut off.
    private float TallOf(AuthoredPlacement wall) => MeshBox(wall.Mesh) is { } box ? MathF.Min(WholeOf(box), WallHeight.TopOf(box, wall.MeshEdit)) * wall.Transform.Scale.Z : 0;
    private static float WholeOf(Bounds3 box) => MathF.Floor(box.Max.Z * 10 + .1f) / 10;

    // The openings that are part of a wall piece's own mesh.
    private readonly Dictionary<ulong, IReadOnlyList<WallModule.Hole>> _holes = [];
    private IReadOnlyList<WallModule.Hole> HolesOf(MeshReference mesh)
    {
        if (_holes.TryGetValue(mesh.Hash, out var known)) return known;
        if (!_assets.TryGetValue(mesh.Hash, out var asset) || MeshBox(mesh) is not { } box) return [];
        var parts = asset.Parts.Where(p => p.LodMask == 0 || (p.LodMask & 1) != 0).ToArray();
        return _holes[mesh.Hash] = WallModule.Holes((parts.Length > 0 ? parts : asset.Parts).SelectMany(p => Enumerable.Range(0, p.Indices.Length / 3).Select(i =>
            (Coordinates.ViewToGame(p.Vertices[p.Indices[i * 3]].Position), Coordinates.ViewToGame(p.Vertices[p.Indices[i * 3 + 1]].Position), Coordinates.ViewToGame(p.Vertices[p.Indices[i * 3 + 2]].Position)))), box);
    }
    private bool IsModule(AuthoredPlacement wall) => WallModule.IsOpen(wall.Mesh.Path, HolesOf(wall.Mesh));

    private RoomDivider[] Dividers => [.. Document.RoomDividers.Values];

    private Structure? ReadWall(string id)
    {
        if (!Document.Project.Changes.Added.TryGetValue(id, out var item) || StraightWall(item) is null) return null;
        var near = StandingWalls(item.Transform.Position); if (near.All(w => w.Id != id)) return null;
        var others = Beneath(item.Transform.Position); float level = WallStack.LevelOf(near, id, others);
        var walls = WallStack.Standing(near, level, others); var floor = walls.Select(w => w.Id).ToHashSet(StringComparer.Ordinal);
        if (WallPull.Pull(walls, id, 0, [[]], floor) is not { } plan) return null;
        var side = SideOf(plan, id, level);
        return new() { Kind = StructureKind.Wall, Ids = plan.Side, Walls = [id, .. plan.Side.Where(w => w != id)], Level = level, Top = walls.Where(w => plan.Side.Contains(w.Id)).Max(w => w.Top), Sides = [side], Revision = Document.Revision };
    }

    private static (string Wall, Vector3 Middle, Vector3 Normal) SideOf(WallPull.Plan plan, string id, float level) =>
        (id, plan.Frame.At((plan.Left + plan.Right) / 2, (plan.Near + plan.Far) / 2, level + 1.1f), plan.Frame.N);

    private Structure? ReadOpening(string id) => Document.TryGetObject(id) is { } piece && Document.WallOf(id) is { } wall
        ? new() { Kind = StructureKind.Opening, Ids = [id], Walls = [wall], Level = piece.Transform.Position.Z, Top = piece.Transform.Position.Z + 2, Revision = Document.Revision } : null;

    // The room around a point, with its floor, its ceiling, its doors and windows and what stands or hangs in it.
    private Structure? ReadRoom(Vector3 at, float level)
    {
        var walls = StandingWalls(at, level);
        if (RoomShape.Find(walls, at, Dividers) is not { } room) return null;
        var floor = walls.Select(w => w.Id).ToHashSet(StringComparer.Ordinal); float top = walls.Where(w => room.Walls.Contains(w.Id)).Max(w => w.Top);
        var with = RoomContents.Read(Scene(), room, floor, level, top);
        var sides = new List<(string, Vector3, Vector3)>(); var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string id in room.Walls)
            if (!seen.Contains(id) && WallPull.Pull(walls, id, 0, [[]], floor) is { } plan) { seen.UnionWith(plan.Side); sides.Add(SideOf(plan, id, level)); }
        return new() { Kind = StructureKind.Room, Ids = with.Ids, Walls = room.Walls, Tiles = with.Tiles, Along = with.Along, Copied = with.Copied, Left = with.Left, Room = room, Level = level, Top = top, Sides = sides,
            LeftOut = PassedOver(walls, level, top, (centre, _) => room.Near(centre, .3f)), Revision = Document.Revision };
    }

    // --- Taking -------------------------------------------------------------------------------------------

    // record: a click is a step of the undo history as any selection; what follows an edit is not.
    private bool Take(Structure? found, string status, bool record = false)
    {
        if (found is null || found.Ids.Count == 0) return false;
        SelectMany(found.Ids, record); found.Revision = Document.Revision;
        // A linked group completes the selection by itself: then that is what is selected.
        _structure = _selection.Count == found.Ids.Count ? found : null; _nextPlan = 0; Status = status;
        return true;
    }

    private static string AreaText(RoomShape room) => Loc.F("{0} × {1} m", Short(MathF.Round(room.Max.X - room.Min.X, 1)), Short(MathF.Round(room.Max.Y - room.Min.Y, 1)));

    // The room at a place. False: the walls around it do not close.
    public bool SelectRoom(Vector3 at, float level, bool record = false) => ReadRoom(at, level) is { } room && Take(room, room.Room!.Shared.Count == 0
        ? Loc.F("Room of {0} · {1} objects · click a wall again: that piece alone", AreaText(room.Room), room.Ids.Count)
        : Loc.F("Room of {0} · {1} objects · {2} walls are shared with a neighbour, who keeps them", AreaText(room.Room), room.Ids.Count, room.Room.Shared.Count), record);

    public bool SelectWall(string id, bool record = false) => ReadWall(id) is { } wall && Take(wall, Loc.T("Whole wall · click it again: its room · drag the handle: pull it"), record);

    public bool SelectOpening(string id) => Take(ReadOpening(id), "");

    // A click in the construction mode. A wall: the whole of it, then its room, then the piece. A floor:
    // its room, then the tile. False: anything else is picked as usual.
    public bool ClickStructure(Vector2 pixel, Vector2 viewport)
    {
        if (!Constructing || Layer != EditLayer.Scene || PopulationMode || _renderer.RenderedWorldCamera is not { } frame) return false;
        if (Picked is { Splits: { } lines } parted)
        {
            // One of the lines, or anything else: then the click is what it always is.
            parted.Splits = null;
            foreach (var (a, b) in lines)
                if (Enumerable.Range(0, 41).Any(i => Project(new(Vector2.Lerp(a, b, i / 40f), parted.Level + .03f), frame, viewport) is { } at && Vector2.Distance(at, pixel) < 12)) { SplitRoom(a, b); return true; }
        }
        var ray = ScenePicking.ViewRay(pixel, viewport, frame.View, frame.Projection);
        if (NearestDrawn(ray, frame) is not { } hit || !Document.Project.Changes.Added.TryGetValue(hit.Item.Id, out var item)) return false;
        var point = Coordinates.ViewToGame(ray.Origin + frame.Origin + ray.Direction * hit.Distance); var now = Picked;
        if (Document.WallOf(item.Id) is not null) return Take(ReadOpening(item.Id), Loc.F("{0} · in its wall: the opening follows it", item.Name), record: true);
        if (StraightWall(item) is not null)
        {
            if (now is { Kind: StructureKind.Wall } && now.Ids.Contains(item.Id))
            {
                // The room on the side looked at, else the one behind.
                var normal = Vector3.Transform(Vector3.UnitY, item.Transform.Rotation); if (Vector3.Dot(normal, Coordinates.ViewToGame(ray.Direction)) > 0) normal = -normal;
                float level = now.Level;
                if (new[] { .5f, -.5f, 1, -1 }.Any(off => SelectRoom((point + normal * off) with { Z = level + .5f }, level, record: true))) return true;
                Select(item.Id); Status = Loc.T("The walls here do not close a room: this piece alone."); return true;
            }
            if (now is { Kind: StructureKind.Room } && now.Walls.Contains(item.Id)) { Select(item.Id); Status = Loc.T("This piece alone."); return true; }
            return SelectWall(item.Id, record: true);
        }
        if (TileSize(item.Mesh.Path) is var (_, _, _))
        {
            if (now is { Kind: StructureKind.Room } && now.Tiles.Contains(item.Id)) return false;
            var level = item.Transform.Position.Z;
            return SelectRoom(point with { Z = level + .5f }, level, record: true);
        }
        return false;
    }

    // The room beside a wall, or the wall of a door.
    public bool RoomOf(Structure now)
    {
        if (now.Kind == StructureKind.Room) return true;
        if (Document.TryGetObject(now.Walls[0]) is not { } wall) return false;
        var normal = Vector3.Transform(Vector3.UnitY, wall.Transform.Rotation); float level = now.Kind == StructureKind.Wall ? now.Level : FloorOf(wall);
        var from = now.Kind == StructureKind.Wall ? now.Sides[0].Middle : Document.GetObject(now.Ids[0]).Transform.Position;
        // The one on the side of the eye first.
        if (Vector3.Dot(normal, Coordinates.ViewToGame(Camera.Eye) - from) < 0) normal = -normal;
        return new[] { .5f, 1, -.5f, -1 }.Any(off => SelectRoom((from + normal * off) with { Z = level + .5f }, level));
    }

    // The floor under a wall piece, which may stand on others.
    private float FloorOf(ScenePlacement wall)
    {
        var near = StandingWalls(wall.Transform.Position);
        return near.Any(w => w.Id == wall.Id) ? WallStack.LevelOf(near, wall.Id, Beneath(wall.Transform.Position)) : wall.Transform.Position.Z;
    }

    // Once a frame: a room that moved is taken again where it went.
    private void UpdateStructure()
    {
        if (_roomNext is not { } next) return;
        _roomNext = null; SelectRoom(next.At, next.Level);
        if (_stayed.Count > 0) Status = StayedText(_stayed);
        _stayed = [];
    }

    // What did not go with a room that moved: told when the room is taken again.
    private IReadOnlyList<(string Id, string Name, string Why)> _stayed = [];
    private static string StayedText(IReadOnlyList<(string Id, string Name, string Why)> left) => Loc.F("{0} things around the room stayed where they were: {1}", left.Count, string.Join(", ", left.Take(3).Select(l => l.Name)) + (left.Count > 3 ? "…" : ""));

    // --- Moving -------------------------------------------------------------------------------------------

    // A room moved as a whole: the walls it shares stay with the neighbour, it takes plain ones like them along.
    private bool MoveRoom(IReadOnlyDictionary<string, PlacementTransform> moves)
    {
        if (Picked is not { Kind: StructureKind.Room, Room: { } room } now || !now.Ids.All(moves.ContainsKey)) return false;
        string lead = now.Ids[0];
        if (!Matrix4x4.Invert(Document.GetObject(lead).Transform.ViewMatrix, out var back)) return false;
        var delta = back * moves[lead].ViewMatrix;
        PlacementTransform Go(PlacementTransform at) => PlacementTransform.FromViewMatrix(at.ViewMatrix * delta);
        var (added, collisions) = SharedCopies(now, Go); var all = new Dictionary<string, PlacementTransform>(moves, StringComparer.Ordinal);
        foreach (string id in now.Along) if (Document.TryGetObject(id) is { } item) all.TryAdd(id, Go(item.Transform));
        Document.Reshape(all, [], added, collisions, Loc.T("Move a room"), dividers: LinesOf(now, p => Go(PlacementTransform.Identity with { Position = p }).Position, move: true));
        _stayed = now.Left;
        var inside = Go(PlacementTransform.Identity with { Position = new(room.Inside, now.Level) }).Position;
        _roomNext = (inside + new Vector3(0, 0, .5f), inside.Z);
        return true;
    }

    private (List<(AuthoredPlacement, string)> Added, List<AuthoredCollision> Collisions) SharedCopies(Structure now, Func<PlacementTransform, PlacementTransform> go)
    {
        var added = new List<(AuthoredPlacement, string)>(); var collisions = new List<AuthoredCollision>(); var changes = Document.Project.Changes;
        foreach (string id in now.Room!.Shared)
        {
            // Without the neighbour's door in it.
            var copy = changes.Added[id] with { Id = EditorDocument.NewObjectId(), Transform = go(changes.Added[id].Transform), MeshEdit = null, Template = null, Replaces = [], NodeReference = "" };
            added.Add((copy, id));
            foreach (var box in changes.Collisions.Values.Where(c => c.AttachedTo == id))
                collisions.Add(box with { Id = AuthoredCollision.NewId(), Transform = copy.Transform, AttachedTo = copy.Id, Replaces = [], Shapes = box.Whole is { } whole ? [whole] : box.Shapes, Whole = null });
        }
        foreach (var (id, _) in now.Copied)
            if (changes.Collisions.TryGetValue(id, out var loose)) collisions.Add(loose with { Id = AuthoredCollision.NewId(), Transform = go(loose.Transform), AttachedTo = null, Replaces = [] });
        return (added, collisions);
    }

    // The lines that part a room, where it goes: copies of those another room needs as well, and of all when it is not moved.
    private RoomDivider[] LinesOf(Structure now, Func<Vector3, Vector3> go, bool move) => [.. now.Room!.Dividers.Select(id =>
    {
        var line = Document.RoomDividers[id]; Vector3 a = go(new(line.A, line.Level)), b = go(new(line.B, line.Level));
        return line with { Id = move && !PartsAnother(now, line) ? id : RoomDivider.NewId(), A = new(a.X, a.Y), B = new(b.X, b.Y), Level = a.Z };
    })];

    // Whether there is a room on the other side of a line too.
    private bool PartsAnother(Structure now, RoomDivider line)
    {
        var way = Vector2.Normalize(line.B - line.A); var across = new Vector2(-way.Y, way.X) * .35f; var walls = StandingWalls(new(now.Room!.Inside, now.Level), now.Level);
        return new[] { across, -across }.Select(off => new Vector3((line.A + line.B) / 2 + off, now.Level + .5f)).Any(p => !now.Room.Contains(p) && RoomShape.Find(walls, p, Dividers) is not null);
    }

    // --- Parting ------------------------------------------------------------------------------------------

    public IReadOnlyList<(Vector2 A, Vector2 B)> SplitsOf(Structure now) => now.Room is { } room ? RoomShape.Splits(StandingWalls(new(room.Inside, now.Level), now.Level), room) : [];

    // The lines the room may be parted along are shown; a click on one parts it.
    public void ShowSplits()
    {
        if (Picked is not { Kind: StructureKind.Room } now) return;
        if (SplitsOf(now) is not { Count: > 0 } lines) { Error = Loc.T("This room has no inner corner to part it at."); return; }
        now.Splits = lines; Status = Loc.T("Click a line on the floor: the room is parted there. Esc: cancel.");
    }

    public bool CancelSplits()
    {
        if (_structure is not { Splits: not null } now) return false;
        now.Splits = null; Status = ""; return true;
    }

    // Two rooms from one, along a line on the floor. Nothing is built: the line is the editor's alone.
    public bool SplitRoom(Vector2 a, Vector2 b)
    {
        if (Picked is not { Room: { } room } now) return false;
        var line = new RoomDivider(RoomDivider.NewId(), a, b, now.Level); var at = new Vector3(room.Inside, now.Level + .5f);
        if (Vector2.Distance(a, b) is < .1f or > 200 || RoomShape.Find(StandingWalls(at, now.Level), at, [.. Dividers, line]) is not { } half || half.Area > room.Area - .3f)
        { Error = Loc.T("That line does not part the room: it must go from wall to wall."); return false; }
        if (!Apply(() => Document.AddRoomDivider(line, Loc.T("Part a room")))) return false;
        return SelectRoom(at, now.Level) && (Status = Loc.T("The room is two now. Nothing was built: only the editor knows the line.")).Length > 0;
    }

    // Without the lines around it, the room and what is beyond them are one again.
    public bool JoinRoom()
    {
        if (Picked is not { Room: { } room } now) return false;
        if (room.Dividers.Count == 0) { Error = Loc.T("No line parts this room from another."); return false; }
        if (!Apply(() => Document.RemoveRoomDividers(room.Dividers, Loc.T("Join rooms")))) return false;
        return SelectRoom(new(room.Inside, now.Level + .5f), now.Level);
    }

    // A quarter turn about the middle, on the floor.
    public void TurnStructure(float degrees)
    {
        if (Picked is not { } now) return;
        if (now.Kind == StructureKind.Opening) { FlipOpening(now.Ids[0]); return; }
        var middle = now.Room is { } room ? new Vector3((room.Min + room.Max) / 2, now.Level) : now.Sides[0].Middle with { Z = now.Level };
        var turn = new EulerAngles(degrees, 0, 0).ToQuaternion();
        var moves = now.Ids.Select(Document.GetObject).ToDictionary(o => o.Id, o => o.Transform with { Position = middle + Vector3.Transform(o.Transform.Position - middle, turn), Rotation = Quaternion.Normalize(turn * o.Transform.Rotation) });
        if (RefuseRemoteLocked(moves.Keys)) return;
        Apply(() => CommitTransforms(moves));
    }

    // The other face out: the piece turns about its own middle.
    private void FlipOpening(string id)
    {
        if (Document.TryGetObject(id) is not { } piece || PieceBox([piece], piece.Transform) is not { } box) return;
        var turn = new EulerAngles(180, 0, 0).ToQuaternion(); var middle = piece.Transform.Position + Vector3.Transform(box.Center * piece.Transform.Scale, piece.Transform.Rotation);
        var at = piece.Transform with { Rotation = Quaternion.Normalize(turn * piece.Transform.Rotation), Position = middle + Vector3.Transform(piece.Transform.Position - middle, turn) };
        if (!RefuseRemoteLocked([id])) Apply(() => CommitTransforms(new Dictionary<string, PlacementTransform> { [id] = at }));
    }

    // A copy beside it, on the first side with nothing built there; it is what is selected then.
    public bool DuplicateStructure()
    {
        if (Picked is not { } now) return false;
        if (now.Kind != StructureKind.Room) { DuplicateSelected(); return true; }
        var room = now.Room!; var size = room.Max - room.Min + new Vector2(.6f); var others = StandingWalls(new(room.Inside, now.Level), now.Level);
        Vector2 Off(int i) => (i % 4) switch { 0 => new Vector2(size.X, 0), 1 => new Vector2(-size.X, 0), 2 => new Vector2(0, size.Y), _ => new Vector2(0, -size.Y) } * (1 + i / 4);
        bool Bare(Vector2 off) => !others.Any(w =>
        {
            foreach (float along in new[] { 0, .5f, 1 })
            {
                var p = w.At.Position + Vector3.Transform(new Vector3(w.Start + w.Length * along, 0, 0), w.At.Rotation);
                if (p.X > room.Min.X + off.X - .2f && p.X < room.Max.X + off.X + .2f && p.Y > room.Min.Y + off.Y - .2f && p.Y < room.Max.Y + off.Y + .2f) return true;
            }
            return false;
        });
        var off = Off(Enumerable.Range(0, 24).Where(i => Bare(Off(i))).DefaultIfEmpty(0).First()); var move = new Vector3(off, 0);
        // With the collision that follows each of them; the shared walls are copied whole.
        var ids = now.Ids.Concat(room.Shared).ToHashSet(StringComparer.Ordinal);
        ids.UnionWith(now.Along); ids.UnionWith(now.Copied.Select(c => c.Collision));
        ids.UnionWith(Document.Project.Changes.Collisions.Values.Where(c => c.AttachedTo is { } owner && ids.Contains(owner)).Select(c => c.Id).ToArray());
        if (!Apply(() => Document.DuplicateMany(ids, at => at with { Position = at.Position + move }, LinesOf(now, p => p + move, move: false)))) return false;
        ElementVersion++; _nextPlan = 0;
        return SelectRoom(new Vector3(room.Inside, now.Level + .5f) + move, now.Level);
    }

    public void DeleteStructure()
    {
        if (Picked is not { } now) return;
        var ids = now.Ids.ToList();
        // A wall takes the doors and windows in it along.
        if (now.Kind == StructureKind.Wall) ids.AddRange(now.Ids.SelectMany(Document.OpeningPieces));
        int seen = ids.Distinct().Count(id => !IsLocked(id)); ids.AddRange(now.Along); ids = [.. ids.Distinct().Where(id => !IsLocked(id))];
        if (ids.Count == 0 || RefuseRemoteLocked(ids)) return;
        string[] lines = [.. (now.Room?.Dividers ?? []).Where(id => !PartsAnother(now, Document.RoomDividers[id]))];
        if (!Apply(() => Document.DeleteMany(ids, lines))) return;
        Select(null, recordHistory: false); ElementVersion++;
        Status = now.Room is { Shared.Count: > 0 and var kept } ? Loc.F("Room deleted, {0} objects. {1} shared walls stay with the neighbour. Ctrl+Z brings it back.", seen, kept) : Loc.F("{0} objects deleted. Ctrl+Z brings them back.", seen);
        if (now.Left.Count > 0) Status += " " + StayedText(now.Left);
    }

    // --- Looks and heights --------------------------------------------------------------------------------

    // The looks of what is selected, for the copy of a finish and the colour lists.
    public MeshReference? LookOf(BuildCatalog.Kind kind)
    {
        if (Picked is not { } now) return null;
        var added = Document.Project.Changes.Added;
        if (kind == BuildCatalog.Kind.Wall) return now.Walls.Select(id => added.GetValueOrDefault(id)?.Mesh).OfType<MeshReference>().GroupBy(m => (m.Path, m.Appearance)).OrderByDescending(g => g.Count()).FirstOrDefault()?.First();
        return now.Tiles.Select(id => added.GetValueOrDefault(id)?.Mesh).OfType<MeshReference>().FirstOrDefault(m => TileSize(m.Path) is var (floor, _, _) && floor == (kind == BuildCatalog.Kind.Floor));
    }

    public void CopyFinish()
    {
        if (LookOf(BuildCatalog.Kind.Wall) is not { } wall) return;
        _finish = (wall, LookOf(BuildCatalog.Kind.Floor), LookOf(BuildCatalog.Kind.Ceiling));
        Status = Loc.T("Finish copied: pick another wall or room and paste it.");
    }

    public async Task<bool> PasteFinish()
    {
        if (_finish is not { } finish || Picked is not { } now) return false;
        bool room = now.Kind == StructureKind.Room;
        return await Refit(finish.Wall, room ? finish.Floor : null, room ? finish.Ceiling : null, null, Loc.T("Paste a finish"));
    }

    // Another look for the walls, the floor or the ceiling of what is selected.
    public Task<bool> Restyle(BuildCatalog.Kind kind, MeshReference look) =>
        Refit(kind == BuildCatalog.Kind.Wall ? look : null, kind == BuildCatalog.Kind.Floor ? look : null, kind == BuildCatalog.Kind.Ceiling ? look : null, null, Loc.T("Change the look"));

    public Task<bool> SetStructureHeight(float height) => Refit(null, null, null, Math.Clamp(MathF.Round(height, 2), .5f, 20), Loc.T("Change the height"));

    // The set of a kit's pieces nearest to a height, and what is missing to it.
    private (List<(KitPiece Piece, RoomPlan.Wall Wall)> Walls, float Stretch) Nearest(WallKit kit, float want)
    {
        float Tall(List<(KitPiece Piece, RoomPlan.Wall Wall)> set) => MathF.Floor(set.Min(w => MeshBox(w.Piece.Mesh)!.Value.Max.Z) * 10 + .1f) / 10;
        var own = WallsOf(kit.Walls); if (own.Count == 0) return (own, 1);
        var best = own; float height = Tall(own); int shortest = own.Min(w => w.Piece.Length);
        foreach (var set in kit.Others.GroupBy(p => p.Width).Select(g => WallsOf([.. g])))
            if (set.Count > 0 && set.Min(w => w.Piece.Length) <= shortest && Tall(set) is > .1f and var tall && MathF.Abs(MathF.Log(want / tall)) < MathF.Abs(MathF.Log(want / height)) - .01f) (best, height) = (set, tall);
        return (best, MathF.Abs(want / height - 1) < .004f ? 1 : want / height);
    }

    // The pieces with a doorway or a window in them that the last change of look left as they were.
    public IReadOnlyList<(string Id, string Name)> KeptLook { get; private set; } = [];

    // The plain walls beside one with a doorway: what goes on top of it is built of them.
    private WallKit? PlainKit(Structure now, HashSet<string> open, string on)
    {
        var added = Document.Project.Changes.Added; string Folder(string id) => added[id].Mesh.Path[..(added[id].Mesh.Path.LastIndexOf('\\') + 1)];
        return now.Walls.Where(id => !open.Contains(id)).OrderBy(id => Folder(id) == Folder(on) ? 0 : 1).ThenBy(id => Vector3.Distance(added[id].Transform.Position, added[on].Transform.Position))
            .Select(id => KitOf(added[id].Mesh.Path, added[id].Mesh.Appearance)).FirstOrDefault(k => k is not null);
    }

    private async Task<bool> Refit(MeshReference? wallLook, MeshReference? floorLook, MeshReference? ceilingLook, float? height, string name)
    {
        if (Picked is not { Kind: not StructureKind.Opening } now) { Error = Loc.T("Pick a wall or a room first."); return false; }
        var added = Document.Project.Changes.Added; var from = Document.Project;
        if (RefuseRemoteLocked(now.Walls.Concat(now.Tiles))) return false;
        if (now.Walls.Concat(now.Tiles).FirstOrDefault(IsLocked) is { } locked) { Error = LockedMessage(locked); return false; }
        // Pieces with a doorway or a window in them are never closed or squashed (WallModule).
        var open = now.Walls.Where(id => IsModule(added[id])).ToHashSet(StringComparer.Ordinal); WallHeight.Plan? plan = null; KeptLook = [];
        var standing = StandingWalls(added[now.Walls[0]].Transform.Position, now.Level).ToDictionary(w => w.Id, StringComparer.Ordinal);
        if (height is { } wanted)
        {
            plan = WallHeight.For([.. now.Walls.Where(standing.ContainsKey).Select(id =>
            {
                var item = added[id]; float z = item.Transform.Position.Z, tall = item.Transform.Scale.Z; var holes = HolesOf(item.Mesh);
                return new WallHeight.Piece(id, standing[id], z, standing[id].Top, z + WholeOf(MeshBox(item.Mesh)!.Value) * tall, open.Contains(id), holes.Count > 0 ? z + holes.Max(h => h.Top) * tall : null);
            })], now.Level, now.Level + wanted);
            if (plan.TooLow is { } held) { Error = Loc.F("The walls cannot be that low: “{0}” would not fit.", added[held].Name); return false; }
        }
        // Its kits, and their meshes loaded.
        var kits = new Dictionary<string, WallKit>(StringComparer.Ordinal); var fills = new Dictionary<string, WallKit>(StringComparer.Ordinal); var alike = new Dictionary<string, MeshReference>(StringComparer.Ordinal);
        if (wallLook is not null || height is not null)
            foreach (string id in plan is not null ? plan.Tall.Keys : now.Walls.Where(id => !open.Contains(id)))
            {
                var mesh = wallLook ?? added[id].Mesh;
                if (KitOf(mesh.Path, mesh.Appearance) is not { } kit) { Error = Loc.T("This look has no straight wall pieces to build with."); return false; }
                kits[id] = kits.Values.FirstOrDefault(k => k.Walls[0].Mesh == kit.Walls[0].Mesh) ?? kit;
            }
        foreach (var (on, _, _) in plan?.Fill ?? [])
        {
            if (PlainKit(now, open, on) is not { } plain) { Error = Loc.F("No plain wall stands beside “{0}”: there is nothing to build on top of it with.", added[on].Name); return false; }
            fills[on] = plain;
        }
        // The same doorway in the new look, if the kit has one.
        if (wallLook is not null)
            foreach (string id in open)
                if (WallModule.InLook(added[id].Mesh.Path, wallLook.Path) is { } path && Resource(path) is { } mesh) alike[id] = Worn(mesh.Hash, mesh.Path, wallLook.Appearance);
        IReadOnlyList<KitPiece> TilesFor(MeshReference? look) => look is null ? [] : [.. TileKitFor(look.Path).Select(t => t with { Mesh = Worn(t.Mesh.Hash, t.Mesh.Path, look.Appearance) })];
        var floors = TilesFor(floorLook); var ceilings = TilesFor(ceilingLook);
        if (floorLook is not null && floors.Count == 0 || ceilingLook is not null && ceilings.Count == 0) { Error = Loc.T("This look has no tiles of whole metres to cover it with."); return false; }
        _refitMeshes = [.. kits.Values.Concat(fills.Values).Distinct().SelectMany(k => k.Walls.Concat(k.Others)).Concat(floors).Concat(ceilings).Select(p => p.Mesh).Concat(alike.Values).DistinctBy(m => m.Hash)]; _nextPlan = 0;
        try
        {
            Status = Loc.T("Loading the pieces…");
            for (int i = 0; i < 80 && _refitMeshes.Any(m => MeshBox(m) is null); i++) { _nextPlan = 0; await Task.Delay(120); }
        }
        finally { _refitMeshes = []; }
        // Edited meanwhile, by this user or another: what was read is no more.
        if (!ReferenceEquals(from, Document.Project) || Picked is null) { Error = Loc.T("The project changed meanwhile: try again."); return false; }
        var swaps = new Dictionary<string, MeshSwap>(); var pieces = new List<(AuthoredPlacement, string)>(); var collisions = new List<AuthoredCollision>(); var dropped = new List<string>(); var moves = new Dictionary<string, PlacementTransform>();
        var boxed = Document.Project.Changes.Collisions.Values.Select(c => c.AttachedTo).OfType<string>().ToHashSet(StringComparer.Ordinal); float missing = 0;
        void Put(WallRefit.Result result, Func<int, MeshReference> mesh, bool wall = false, bool onTop = false)
        {
            if (missing == 0) missing = result.Missing;
            // A plain piece is as high as it is stretched to: not cut off any more.
            if (!onTop) foreach (var (id, (size, at)) in result.Swaps) swaps[id] = new(mesh(size), at, MeshBox(mesh(size))!.Value, wall ? float.PositiveInfinity : null);
            foreach (var (size, at, like) in onTop ? result.Swaps.Select(s => (s.Value.Size, s.Value.At, Like: s.Key)).Concat(result.Added) : result.Added)
            {
                var m = mesh(size); var box = MeshBox(m)!.Value;
                var item = added[like] with { Id = EditorDocument.NewObjectId(), Name = Path.GetFileNameWithoutExtension(m.Path), Mesh = m, Transform = at, MeshEdit = null, Template = null, Replaces = [], NodeReference = "", Materials = [], Physics = null };
                pieces.Add((item, like));
                if (boxed.Contains(like)) collisions.Add(new(AuthoredCollision.NewId(), item.Name + " collision", at, [CollisionShape.Box(Vector3.Max(box.Size / 2, new(.02f)), box.Center)]) { AttachedTo = item.Id });
            }
            dropped.AddRange(result.Dropped);
        }
        (List<(KitPiece Piece, RoomPlan.Wall Wall)> Set, WallPull.Wall[] Sizes, float Stretch) Pieces(WallKit kit, float tall)
        {
            var (set, stretch) = Nearest(kit, tall);
            return (set, [.. set.Select(s => MeshBox(s.Piece.Mesh)!.Value is var box ? new WallPull.Wall("", default, s.Wall.Length, s.Wall.Start, box.Min.Y, box.Max.Y, 0, false) : default)], stretch);
        }
        if (kits.Count > 0 || plan is not null || open.Count > 0 && wallLook is not null)
        {
            // What is in the walls must still fit under their new top.
            if (height is { } low && now.Walls.SelectMany(Document.OpeningPieces).Select(Document.TryGetObject).OfType<ScenePlacement>().FirstOrDefault(p => PieceBox([p], p.Transform) is { } box && p.Transform.Position.Z + box.Max.Z * p.Transform.Scale.Z > now.Level + low + .01f) is { } tall)
            { Error = Loc.F("“{0}” is taller than that: move it or take it out first.", tall.Name); return false; }
            foreach (var group in kits.Keys.Where(standing.ContainsKey).GroupBy(id => (Kit: kits[id], Tall: MathF.Round(plan is not null ? plan.Tall[id] : TallOf(added[id]), 2))))
            {
                var (set, sizes, stretch) = Pieces(group.Key.Kit, group.Key.Tall);
                if (set.Count == 0) { Error = Loc.T("The pieces of this look are still loading: try again."); return false; }
                Put(WallRefit.Walls([.. group.Select(id => standing[id])], sizes, stretch), i => set[i].Piece.Mesh, wall: true);
            }
            foreach (var (on, end) in plan?.Cut ?? [])
                if (added[on].Transform is var at) swaps[on] = new(added[on].Mesh, at, MeshBox(added[on].Mesh)!.Value, end is { } z ? (z - at.Position.Z) / at.Scale.Z : float.PositiveInfinity);
            foreach (var (on, foot, metres) in plan?.Fill ?? [])
            {
                var (set, sizes, stretch) = Pieces(fills[on], metres); var stands = standing[on];
                if (set.Count == 0) { Error = Loc.T("The pieces of this look are still loading: try again."); return false; }
                Put(WallRefit.Walls([stands with { At = stands.At with { Position = stands.At.Position with { Z = foot } }, Fixed = false }], sizes, stretch), i => set[i].Piece.Mesh, onTop: true);
            }
            if (wallLook is not null)
            {
                bool Fits(string id, MeshReference mesh)
                {
                    if (standing.GetValueOrDefault(id).Fixed || MeshBox(mesh) is not { } box || MeshBox(added[id].Mesh) is not { } was) return false;
                    IReadOnlyList<WallModule.Hole> now = HolesOf(added[id].Mesh), then = HolesOf(mesh);
                    return MathF.Abs(box.Min.X - was.Min.X) < .03f && MathF.Abs(box.Max.X - was.Max.X) < .03f && MathF.Abs(box.Max.Z - was.Max.Z) < .1f && now.Count == then.Count && now.All(h => then.Any(h.Alike));
                }
                foreach (string id in open) if (alike.TryGetValue(id, out var mesh) && Fits(id, mesh)) swaps[id] = new(mesh, added[id].Transform, MeshBox(mesh)!.Value);
                KeptLook = [.. open.Where(id => !swaps.ContainsKey(id)).Select(id => (id, added[id].Name))];
            }
            if (missing > 0) { Error = Loc.F("This look has no pieces that make up {0} m of wall. Choose one with shorter pieces.", Short(missing)); return false; }
        }
        foreach (var (set, floor) in new[] { (floors, true), (ceilings, false) })
        {
            if (set.Count == 0) continue;
            float Over(Bounds3 box) => floor && box.Max.Z > .03f ? box.Max.Z : 0;
            var loaded = set.Select(t => (Tile: t, Box: MeshBox(t.Mesh))).Where(t => t.Box is { } b && MathF.Abs(b.Size.X - t.Tile.Length) < .1f && MathF.Abs(b.Size.Y - t.Tile.Width) < .1f).ToArray();
            var stand = new List<(WallPull.Tile, float)>();
            foreach (string id in now.Tiles)
                if (TileSize(added[id].Mesh.Path) is var (walked, length, width) && walked == floor && MeshBox(added[id].Mesh) is { } box) stand.Add((new(id, added[id].Transform, length, width, KitStart(box.Min.X, length), KitStart(box.Min.Y, width), 0), Over(box)));
            if (stand.Count == 0) { Error = floor ? Loc.T("This room has no floor made of tiles. Draw it with a floor, or place one.") : Loc.T("This room has no ceiling made of tiles. Draw it with a ceiling, or place one."); return false; }
            Put(WallRefit.Tiles(stand, [.. loaded.Select(t => (new RoomPlan.Tile(t.Tile.Length, t.Tile.Width, KitStart(t.Box!.Value.Min.X, t.Tile.Length), KitStart(t.Box!.Value.Min.Y, t.Tile.Width)), Over(t.Box!.Value)))]), i => loaded[i].Tile.Mesh);
            if (missing > 0) { Error = Loc.T("This look has no tiles of whole metres to cover it with."); return false; }
        }
        // The ceiling, and what hangs from it, go up or down with the walls; what stands from the floor to the ceiling
        // ends at the new one, and so do the collisions that follow nothing.
        var shaped = new List<AuthoredCollision>();
        if (height is { } tallNow)
        {
            float to = now.Level + tallNow;
            foreach (string id in now.Room is null ? [] : now.Ids.Concat(now.Along).Except(now.Walls))
            {
                if (Document.TryGetObject(id) is not { IsCollision: false } item || swaps.ContainsKey(id) || Document.WallOf(id) is not null) continue;
                if (now.Tiles.Contains(id)) { if (TileSize(item.Mesh!.Path)?.Floor == false) moves[id] = Raised(item); }
                else if (added.TryGetValue(id, out var mesh) && WallFit.KindOf(mesh.Mesh.Path) is null && !IsModule(mesh) && MeshBox(mesh.Mesh) is { } box && WallHeight.Span(item.Transform, box, now.Level, now.Top, to) is { } span) moves[id] = span;
                else if (item.Transform.Position.Z > now.Top - .6f) moves[id] = Raised(item);
            }
            PlacementTransform Raised(ScenePlacement item) => item.Transform with { Position = item.Transform.Position + new Vector3(0, 0, to - now.Top) };
            var loose = now.Room is null ? RoomContents.LooseOn(Scene(), now.Walls) : now.Along.Concat(now.Copied.Select(c => c.Collision));
            shaped.AddRange(loose.Select(id => Document.Project.Changes.Collisions.GetValueOrDefault(id)).OfType<AuthoredCollision>().Select(c => WallHeight.Collision(c, now.Top, to)).OfType<AuthoredCollision>());
        }
        // A door that crosses the seam of new pieces opens each of them.
        ReopenIn(swaps, pieces);
        // Another piece, not this one stretched: its texture is as the kit has it.
        foreach (var (id, swap) in swaps) TextureScale.Lay(id, added[id].Transform.Scale, swap.At.Scale);
        if (!Apply(() => Document.Reshape(moves, [.. dropped, .. plan?.Dropped ?? []], pieces, collisions, name, swaps, shaped))) return false;
        ElementVersion++; _nextPlan = 0;
        bool again = now.Room is { } room ? SelectRoom(new(room.Inside, now.Level + .5f), now.Level) : SelectWall(now.Walls.First(Document.Project.Changes.Added.ContainsKey));
        Status = height is { } h ? Loc.F("Walls are {0} m high now.", Short(h)) : now.Room is { Shared.Count: > 0 } && wallLook is not null ? Loc.T("Look changed, on the walls shared with the neighbour too.") : Loc.T("Look changed.");
        if (KeptLook.Count > 0) Status += " " + Loc.F("{0} pieces with a door or a window in them keep the old look, so that it stays open: {1}", KeptLook.Count, string.Join(", ", KeptLook.Take(3).Select(k => k.Name)) + (KeptLook.Count > 3 ? "…" : ""));
        return true;
    }

    // The openings of the pieces that are laid again, in each new piece they reach.
    private void ReopenIn(Dictionary<string, MeshSwap> swaps, List<(AuthoredPlacement Item, string Like)> pieces)
    {
        var added = Document.Project.Changes.Added; var kept = new HashSet<string>(StringComparer.Ordinal);
        foreach (string id in swaps.Keys.Concat(pieces.Select(p => p.Like)).Distinct()) kept.UnionWith(Document.OpeningPieces(id));
        if (kept.Count == 0 || pieces.Count == 0) return;
        foreach (var (_, piece, link) in Document.OpeningsOf(kept).DistinctBy(o => o.Piece).ToArray())
        {
            if (Document.TryGetObject(piece) is not { } stands) continue;
            var opening = new CutBoxOp(link.Center, link.Rotation, link.HalfSize, CutJambs); var half = WallFit.HalfOf(opening, stands.Transform);
            for (int i = 0; i < pieces.Count; i++)
            {
                var (item, like) = pieces[i]; if (!_assets.TryGetValue(item.Mesh.Hash, out var asset)) continue;
                var span = WallFit.Span(asset.Bounds, item.Transform, opening, stands.Transform);
                if (WallFit.Taken(span, half) <= 0 || span.Min.Z > opening.HalfSize.Z || span.Max.Z < -opening.HalfSize.Z) continue;
                var edit = item.MeshEdit ?? new MeshEditDefinition(item.Id, item.Name, item.Mesh);
                pieces[i] = (item with { MeshEdit = edit with { Ops = edit.Ops.Add(link.Cut(stands.Transform, item.Transform, CutJambs)) } }, like);
            }
        }
    }

    // --- Another door or window in the place of one ---------------------------------------------------------

    // The piece on the cursor (just chosen) takes the place of a door or a window: its middle and its foot
    // stay, the opening gets its size.
    public async Task<bool> ExchangeOpening(string id)
    {
        if (Document.TryGetObject(id) is not { } old || Document.WallOf(id) is null || PieceBox([old], old.Transform) is not { } was) { Error = Loc.T("Pick a door or a window that stands in a wall."); return false; }
        if (RefuseRemoteLocked([id])) return false;
        SyncBuildPiece(); _nextPlan = 0; Status = Loc.T("Loading the pieces…"); Bounds3? size = null;
        for (int i = 0; i < 80 && size is null; i++) { if (BuildPiece(PlacementTransform.Identity) is { } probe) size = PieceBox([probe], PlacementTransform.Identity); if (size is null) { _nextPlan = 0; await Task.Delay(120); } }
        if (size is not { } box || Document.TryGetObject(id) is null || Document.OpeningsOf([id]) is not { Count: > 0 } linked) { Error = Loc.T("The new piece could not be read."); return false; }
        var extent = was.Size * Vector3.Abs(old.Transform.Scale); var thin = extent.Y <= extent.X ? Vector3.UnitY : Vector3.UnitX; var normal = Vector3.Transform(thin, old.Transform.Rotation);
        var middle = old.Transform.Position + Vector3.Transform(was.Center * old.Transform.Scale, old.Transform.Rotation);
        var at = WallFit.Stand(box, Vector3.One, middle, middle.Z - extent.Z / 2, normal);
        var opening = OpeningFor(box, Vector3.One, WallFit.Gap, false, OpeningDepth(box, Vector3.One), CutJambs);
        var ignore = new HashSet<string>(StringComparer.Ordinal) { id, BuildGhostId };
        var walls = WallAt(opening, at, ignore, [.. linked.Select(l => l.Wall)]);
        if (walls.Count == 0) { Error = Loc.T("It does not fit in this wall: it is wider or taller than the wall."); return false; }
        if (RefuseRemoteLocked(walls.Select(w => w.Wall))) return false;
        var piece = BuildPiece(at)!; AuthoredPlacement? mesh = null; AuthoredElement? element = null; AuthoredCollision? collision = null; string name;
        if (piece.Element is null)
        {
            name = CustomMeshes.ByHash(piece.Mesh!.Hash)?.Name ?? Path.GetFileNameWithoutExtension(piece.Mesh.Path); mesh = new(EditorDocument.NewObjectId(), name, piece.Mesh, at);
            if (_buildKind == WallPieceKind.Window && DefaultCollision.Enabled) collision = new(AuthoredCollision.NewId(), name + " collision", at, [CollisionShape.Box(Vector3.Max(box.Size / 2, new(.02f)), box.Center)]);
        }
        else { name = piece.Element.Name; element = new(AuthoredElement.NewId(), UniqueName(name), piece.Element.Properties, at); }
        string? made = null;
        if (!Apply(() => made = Document.PlaceInWall(walls[0].Wall, mesh, null, at, walls[0].Cut, Loc.T("Exchange a piece"), element: element, collision: collision, beside: walls[1..], insteadOf: id).Piece)) return false;
        ElementVersion++; _nextPlan = 0;
        return Take(ReadOpening(made!), Loc.F("{0} is in its place now.", name));
    }

    public async Task<IReadOnlyList<string>> LooksOf(MeshReference mesh)
    {
        if (Index is not { } index) return [];
        try { return await Task.Run(() => index.MeshAppearances(mesh.Hash)); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or InvalidOperationException) { return []; }
    }

    // The colours of what is selected: the same pieces in another appearance.
    public bool Recolour(BuildCatalog.Kind? kind, string look)
    {
        if (Picked is not { } now) return false;
        var added = Document.Project.Changes.Added;
        if (kind is null && Document.Project.Changes.Elements.TryGetValue(now.Ids[0], out var door)) return Apply(() => Document.UpdateElement(door with { Properties = door.Properties with { Appearance = look } }));
        var ids = kind switch { null => now.Kind == StructureKind.Room ? now.Walls : now.Ids, BuildCatalog.Kind.Wall => now.Walls, _ => now.Tiles.Where(id => TileSize(added[id].Mesh.Path)?.Floor == (kind == BuildCatalog.Kind.Floor)) };
        var swaps = ids.Where(id => added.ContainsKey(id) && !IsLocked(id) && MeshBox(added[id].Mesh) is not null && (look is "" or "default" || Worn(added[id].Mesh.Hash, added[id].Mesh.Path, look).Appearance == look)).ToDictionary(id => id, id => new MeshSwap(added[id].Mesh with { Appearance = look }, added[id].Transform, MeshBox(added[id].Mesh)!.Value));
        if (swaps.Count == 0) { Status = Loc.F("None of these pieces has the look “{0}”.", look); return false; }
        if (RefuseRemoteLocked(swaps.Keys)) return false;
        bool done = Apply(() => Document.Reshape(new Dictionary<string, PlacementTransform>(), [], [], [], Loc.T("Change the colour"), swaps));
        if (done) Status = Loc.F("{0} pieces are “{1}” now.", swaps.Count, look);
        return done;
    }

    // --- Handles ------------------------------------------------------------------------------------------

    // Where the handles of the sides are drawn, and which one is under the cursor.
    public IEnumerable<(string Wall, Vector2 Screen, Vector2 Way)> SideHandles(Vector2 viewport)
    {
        if (Pulling || Drawing || PullArmed || Picked is not { Kind: not StructureKind.Opening } now || _renderer.RenderedWorldCamera is not { } frame) yield break;
        foreach (var (wall, middle, normal) in now.Sides)
            if (Project(middle, frame, viewport) is { } at && Project(middle + normal * .3f, frame, viewport) is { } way) yield return (wall, at, way - at is { } w && w.LengthSquared() > .01f ? Vector2.Normalize(w) : Vector2.UnitX);
    }

    public string? HandleAt(Vector2 pixel, Vector2 viewport) => SideHandles(viewport).Where(h => Vector2.Distance(h.Screen, pixel) < 16).OrderBy(h => Vector2.Distance(h.Screen, pixel)).Select(h => h.Wall).FirstOrDefault();

    public bool BeginHandle(string wall) => Picked is { } now && now.Sides.FirstOrDefault(s => s.Wall == wall) is { Wall: not null } side && BeginPull(wall, side.Middle);

    // After a pull by its handle, the room or the wall as it is now.
    public void TakeAgain(Structure was)
    {
        if (was.Kind == StructureKind.Room) { if (!SelectRoom(new(was.Room!.Inside, was.Level + .5f), was.Level)) Select(null, recordHistory: false); }
        else if (Document.Project.Changes.Added.ContainsKey(was.Walls[0])) SelectWall(was.Walls[0]);
    }

    // Where the bar of the selection goes: beside it, in pixels.
    public Vector2? StructureAnchor(Vector2 viewport)
    {
        if (Picked is not { } now || Pulling || _previews is not null || _renderer.RenderedWorldCamera is not { } frame) return null;
        var points = now.Room is { } room ? new[] { new Vector2(room.Min.X, room.Min.Y), new(room.Max.X, room.Min.Y), new(room.Min.X, room.Max.Y), new(room.Max.X, room.Max.Y) }.Select(p => new Vector3(p, now.Level + .5f))
            : now.Kind == StructureKind.Wall ? [now.Sides[0].Middle with { Z = now.Top }] : [Document.GetObject(now.Ids[0]).Transform.Position + new Vector3(0, 0, 1)];
        var seen = points.Select(p => Project(p, frame, viewport)).OfType<Vector2>().ToArray();
        return seen.Length == 0 ? null : new((seen.Min(p => p.X) + seen.Max(p => p.X)) / 2, seen.Min(p => p.Y));
    }

    private IEnumerable<ScenePlacement> RefitMeshes() => _refitMeshes.Select((mesh, i) => new ScenePlacement($"{BuildGhostId}refit{i}", "", mesh, PlacementTransform.Identity with { Position = Coordinates.ViewToGame(Camera.Eye) }, null, false, false, null)).ToArray();

    // The room's outline on the floor.
    private void StructureOverlay()
    {
        StairOverlay();
        // The door or window in the way of the one on the cursor.
        if (_buildGhost is { Wall: not null } && _taken is { } there && Document.TryGetObject(there) is { Mesh: { } own } other && _assets.TryGetValue(own.Hash, out var shape)) D3DRenderer.AddBox(_renderer.OverlayLines, shape.Bounds, other.Transform.ViewMatrix, new(1, .3f, .25f, 1));
        var picked = Picked;
        // The lines that part rooms on this floor, dashed; and those one may be parted along.
        void Line(Vector2 a, Vector2 b, float level, Vector4 colour, int dashes)
        {
            Vector3 At(float t) => Coordinates.GameToView(new(Vector2.Lerp(a, b, t), level + .04f));
            for (int i = 0; i < dashes; i++) _renderer.OverlayLines.Add(new(At(i / (float)dashes), At((i + (dashes > 1 ? .55f : 1)) / dashes), colour));
        }
        if (Constructing)
            foreach (var line in Document.RoomDividers.Values)
                if (Vector2.Distance((line.A + line.B) / 2, new(Coordinates.ViewToGame(Camera.Eye).X, Coordinates.ViewToGame(Camera.Eye).Y)) < PullReach) Line(line.A, line.B, line.Level, new(1, .75f, .2f, 1), Math.Max(2, (int)(Vector2.Distance(line.A, line.B) / .3f)));
        foreach (var (a, b) in picked?.Splits ?? []) Line(a, b, picked!.Level, new(.3f, 1, .45f, 1), 1);
        if (Pulling || picked is not { Room: { } room } now) return;
        var colour = new Vector4(.35f, .85f, 1, .9f); float z = now.Level + .03f;
        Vector3[] c = [new(room.Min.X, room.Min.Y, z), new(room.Max.X, room.Min.Y, z), new(room.Max.X, room.Max.Y, z), new(room.Min.X, room.Max.Y, z)];
        if (room.Area > (room.Max.X - room.Min.X) * (room.Max.Y - room.Min.Y) * .93f) for (int i = 0; i < 4; i++) _renderer.OverlayLines.Add(new(Coordinates.GameToView(c[i]), Coordinates.GameToView(c[(i + 1) % 4]), colour));
    }
}
