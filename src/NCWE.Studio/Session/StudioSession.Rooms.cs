// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using System.Text.RegularExpressions;
using NCWE.Core;
using NCWE.Core.MeshEditing;
using NCWE.Render;

namespace NCWE.Studio.Session;

// What a wall piece of a kit draws: a room, one straight wall, walls around a floor, or wall by wall (StudioSession.Chain).
public enum DrawShape { Room, Wall, Around, Chain }

// Drawing walls and rooms: with a wall piece of a building kit on the cursor, a drag over the floor
// draws a room (or one straight wall) made of the kit's whole pieces (RoomPlan), with a floor and a
// ceiling if wanted. Shown while the button is held; letting go adds it, one undo step. Or, with a click,
// walls around a floor already there. How high they are and which lengths they use is the user's choice.
internal sealed partial class StudioSession
{
    // More pieces than this in one drag: it stops growing.
    private const int MostRoomPieces = 600;

    // Centimetres for walls (Width: how high it is, 0 when its name does not say), metres for tiles.
    private sealed record KitPiece(MeshReference Mesh, int Length, int Width);
    // What the piece on the cursor draws with: its lengths, and the tiles for the floor and the ceiling.
    // Others: the same wall in the other heights the kit has.
    private sealed record WallKit(IReadOnlyList<KitPiece> Walls, IReadOnlyList<KitPiece> Others, IReadOnlyList<KitPiece> Floors, IReadOnlyList<KitPiece> Ceilings, bool Outside);
    private sealed class RoomDraw
    {
        public required Vector3 Start;
        public required float Yaw;
        public required bool Joined;            // starts at a wall already there, at its height
        public Vector2 Pixel;
        public Vector3 To;
        public RoomPlan.Plan? Plan;
        public List<(MeshReference Mesh, PlacementTransform At)> Pieces = [];
        public float Top;                       // where its walls end
        public bool Around;                     // walls around a floor: shown before the click
        public bool Corners;                    // wall by wall: so too, up to the cursor
    }

    private static readonly Regex WallPiece = BuildCatalog.WallName;
    private static readonly Regex HeightToken = BuildCatalog.HeightToken;
    private static readonly Regex LengthToken = BuildCatalog.LengthToken;
    // Not a straight run of wall: turned pieces, corners, trims, what hangs on walls.
    private static readonly Regex NotRun = BuildCatalog.NotRun;
    private const string CommonKit = @"base\environment\architecture\common\int\int_common_a\int_common_a";

    private string? _kitPath, _kitWorn;
    private WallKit? _kit;
    private RoomDraw? _draw;
    private bool _drawFlip;
    // The place on the floor under the cursor, while walls are drawn in the construction mode.
    private Vector3? _drawAt;
    private DrawShape Drawn => (DrawShape)Math.Clamp(Settings.DrawShape, 0, 3);

    // A wall piece of a kit is on the cursor: a drag draws with it.
    public bool DrawsWalls => BuildArmed && Settings.PlacePreview && _armedMesh is not null && _buildKind is null && Kit is not null;
    public bool Drawing => _draw is { Around: false };

    private WallKit? Kit
    {
        get
        {
            string? path = _armedMesh?.Path;
            if (path != _kitPath || _armedLook != _kitWorn) { _kitPath = path; _kitWorn = _armedLook; _kit = path is null ? null : KitOf(path, _armedLook); if (_kit is not null && Settings.DrawKitLook != _armedLook) { Settings.DrawKitLook = _armedLook; Settings.Save(); } if (_kit is not null && Settings.DrawKit != path) { Settings.DrawKit = path!; Settings.Save(); } }
            return _kit;
        }
    }

    private WallKit? KitOf(string path, string look = "default")
    {
        if (Index is not { } index) return null;
        int slash = path.LastIndexOf('\\'); string folder = path[..(slash + 1)], name = Path.GetFileNameWithoutExtension(path);
        // A wall as the kits name them; else one the catalog knows by its size.
        var wall = WallPiece.Match(name); bool named = wall.Success && !NotRun.IsMatch(name) && LengthToken.IsMatch(name);
        var known = named ? null : BuildCatalog.Of(path) is { Style: { Kind: BuildCatalog.Kind.Wall } } k ? k : ((BuildCatalog.Style Style, BuildCatalog.Piece Piece)?)null;
        if (!named && known is null) return null;
        string family = LengthToken.Replace(name, "_l#"), anyHeight = HeightToken.Replace(family, "_h#"), kit = wall.Success ? wall.Groups["kit"].Value : name;
        var walls = new List<KitPiece>(); var others = new List<KitPiece>(); var beside = new List<(string Name, MeshReference Mesh)>(); var common = new List<(string Name, MeshReference Mesh)>();
        string commonFolder = CommonKit[..(CommonKit.LastIndexOf('\\') + 1)];
        foreach (var mesh in index.Meshes)
        {
            bool own = mesh.Path.StartsWith(folder, StringComparison.OrdinalIgnoreCase), shared = mesh.Path.StartsWith(commonFolder, StringComparison.OrdinalIgnoreCase);
            if (!own && !shared) continue;
            string file = Path.GetFileNameWithoutExtension(mesh.Path); var reference = new MeshReference(mesh.Hash, mesh.Path);
            if (own && mesh.Path.LastIndexOf('\\') == slash)
            {
                if (LengthToken.Match(file) is { Success: true } length && named && LengthToken.Replace(file, "_l#") is var alike && string.Equals(HeightToken.Replace(alike, "_h#"), anyHeight, StringComparison.OrdinalIgnoreCase))
                    (string.Equals(alike, family, StringComparison.OrdinalIgnoreCase) ? walls : others).Add(new(Worn(mesh.Hash, mesh.Path, look), int.Parse(length.Groups[1].Value), HeightToken.Match(file) is { Success: true } high ? int.Parse(high.Groups[1].Value) : 0));
                else beside.Add((file, reference));
            }
            if (shared) common.Add((file, reference));
        }
        if (known is { } from)
            foreach (var piece in from.Style.Pieces)
                if (Resource(piece.Path) is { } mesh) (MathF.Abs(piece.Height - from.Piece.Height) < .15f ? walls : others).Add(new(Worn(mesh.Hash, mesh.Path, look), (int)MathF.Round(piece.Length * 100), (int)MathF.Round(piece.Height * 10) * 10));
        if (walls.Count == 0) return null;
        // The look chosen in the catalog; or the kit's own tiles when they can fill any room, else the common ones.
        IReadOnlyList<KitPiece> Tiles(string kind) => (kind == "floor" ? Settings.DrawFloor : Settings.DrawCeiling) is { Length: > 0 } wanted && TileKitFor(wanted) is { Count: > 0 } chosen ? [.. chosen.Select(t => t with { Mesh = Worn(t.Mesh.Hash, t.Mesh.Path, kind == "floor" ? Settings.DrawFloorLook : Settings.DrawCeilingLook) })] : TilesOf(beside, kit + "_" + kind) is { Count: > 0 } own ? own : TilesOf(common, "int_common_a_" + kind);
        bool inside = path.Contains(@"\int\", StringComparison.OrdinalIgnoreCase) || name.StartsWith("int_", StringComparison.OrdinalIgnoreCase) || name.Contains("drywall", StringComparison.OrdinalIgnoreCase);
        return new(walls, others, Tiles("floor"), Tiles("ceiling"), !inside);
    }

    // Tiles named `<stem>_l300_w200_a`, all of one look (the last letters), sizes in whole metres. A
    // look without a tile of one metre cannot fill every room and is passed over.
    private static List<KitPiece> TilesOf(IEnumerable<(string Name, MeshReference Mesh)> meshes, string stem)
    {
        var tile = new Regex("^" + Regex.Escape(stem) + @"_l(?<l>\d+)(_w(?<w>\d+))?(?<look>(_[a-z]{1,2})?)$", RegexOptions.IgnoreCase);
        var looks = new SortedDictionary<string, List<KitPiece>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, mesh) in meshes)
        {
            if (tile.Match(name) is not { Success: true } m) continue;
            int l = int.Parse(m.Groups["l"].Value), w = m.Groups["w"].Success ? int.Parse(m.Groups["w"].Value) : l;
            if (l % 100 != 0 || w % 100 != 0 || l == 0 || w == 0 || l > 1000 || w > 1000) continue;
            if (!looks.TryGetValue(m.Groups["look"].Value, out var set)) looks[m.Groups["look"].Value] = set = [];
            set.Add(new(mesh, l / 100, w / 100));
        }
        return looks.Values.FirstOrDefault(set => set.Any(t => t is { Length: 1, Width: 1 })) ?? [];
    }

    // The kit's meshes, for the streamer.
    private IEnumerable<ScenePlacement> KitMeshes()
    {
        if (!DrawsWalls || DrawnKit is not { } kit) return [];
        var at = PlacementTransform.Identity with { Position = Coordinates.ViewToGame(Camera.Eye) };
        return kit.Walls.Concat(Settings.DrawHeight > 0 || _drawAs is not null ? kit.Others : []).Concat(Settings.DrawSurfaces >= 1 ? kit.Floors : []).Concat(Settings.DrawSurfaces >= 2 ? kit.Ceilings : [])
            .Select((piece, i) => new ScenePlacement($"{BuildGhostId}kit{i}", "", piece.Mesh, at, null, false, false, null)).ToArray();
    }

    private Bounds3? MeshBox(MeshReference mesh)
    {
        if (!_assets.TryGetValue(mesh.Hash, out var asset)) return null;
        var a = Coordinates.ViewToGame(asset.Bounds.Min); var b = Coordinates.ViewToGame(asset.Bounds.Max);
        return new(Vector3.Min(a, b), Vector3.Max(a, b));
    }

    // Where a kit piece starts along an axis: its origin is at one end (or the middle), whatever its trims stick out.
    private static float KitStart(float min, float length) =>
        new[] { -length, 0, -length / 2 }.OrderBy(s => MathF.Abs(s - min)).First() is var near && MathF.Abs(near - min) < .12f ? near : min;

    // The wall pieces that are loaded and are what their name says: a straight run along X.
    private List<(KitPiece Piece, RoomPlan.Wall Wall)> KitWalls() => WallsOf(DrawnKit?.Walls ?? []);
    // The kit of the piece on the cursor, or of the wall the drawing started at.
    private WallKit? DrawnKit => _drawAs?.Kit ?? Kit;

    private List<(KitPiece Piece, RoomPlan.Wall Wall)> WallsOf(IReadOnlyList<KitPiece> pieces)
    {
        var walls = new List<(KitPiece, RoomPlan.Wall)>();
        foreach (var piece in pieces)
        {
            if (MeshBox(piece.Mesh) is not { } box) continue;
            float length = piece.Length / 100f;
            if (box.Size.X < box.Size.Y || length <= 0) continue;
            if (MathF.Abs(box.Size.X - length) > .15f) length = box.Size.X;
            float back = box.Min.Y;
            walls.Add((piece, new(length, KitStart(box.Min.X, length), back <= .05f && box.Max.Y >= -.05f ? 0 : back, box.Max.Y)));
        }
        return walls;
    }

    // The walls a drag draws with: those of the wanted length, if there are any, from the height of the
    // kit nearest to the wanted one; Stretch: what is missing to it.
    private (List<(KitPiece Piece, RoomPlan.Wall Wall)> Walls, float Height, float Stretch) DrawnWalls()
    {
        var own = KitWalls(); if (own.Count == 0) return (own, 0, 1);
        float Tall(List<(KitPiece Piece, RoomPlan.Wall Wall)> set) => MathF.Floor(set.Min(w => MeshBox(w.Piece.Mesh)!.Value.Max.Z) * 10 + .1f) / 10;
        var walls = own; float height = Tall(own), want = _drawAs?.Height ?? Settings.DrawHeight;
        if (want > 0 && DrawnKit is { } kit)
        {
            // A height without the short pieces would not close every room.
            int shortest = own.Min(w => w.Piece.Length);
            foreach (var set in kit.Others.GroupBy(p => p.Width).Select(g => WallsOf([.. g])))
                if (set.Count > 0 && set.Min(w => w.Piece.Length) <= shortest && Tall(set) is > .1f and var tall && MathF.Abs(MathF.Log(want / tall)) < MathF.Abs(MathF.Log(want / height)) - .01f) (walls, height) = (set, tall);
        }
        if (Settings.DrawLength > 0 && walls.Where(w => w.Piece.Length == Settings.DrawLength).ToList() is { Count: > 0 } chosen) walls = chosen;
        return (walls, want > 0 ? want : height, want > 0 ? want / height : 1);
    }

    // For the options over the view: the lengths this kit has (centimetres) and how high its walls get.
    public IReadOnlyList<int> KitLengths => Kit is null ? [] : [.. KitWalls().Select(w => w.Piece.Length).Distinct().Order()];
    public float DrawHeight => DrawnWalls().Height;
    public void SetDraw(DrawShape? shape = null, float? height = null, int? length = null, int? surfaces = null, string? floor = null, string? ceiling = null, string? floorLook = null, string? ceilingLook = null)
    {
        // Tiles of another look than the wall's (a mesh of the look; empty: the wall's own). Read again with the kit.
        if (floor is not null) { Settings.DrawFloor = floor; _kitPath = null; }
        if (ceiling is not null) { Settings.DrawCeiling = ceiling; _kitPath = null; }
        // A colour belongs to the look it was chosen for.
        if (floor is not null || floorLook is not null) { Settings.DrawFloorLook = floorLook ?? ""; _kitPath = null; }
        if (ceiling is not null || ceilingLook is not null) { Settings.DrawCeilingLook = ceilingLook ?? ""; _kitPath = null; }
        if (shape is { } s) { Settings.DrawShape = (int)s; DropChain(); CancelDraw(); }
        if (height is { } h) Settings.DrawHeight = h <= 0 ? 0 : Math.Clamp(MathF.Round(h, 2), .5f, 20);
        if (length is { } l) Settings.DrawLength = l;
        if (surfaces is { } f) Settings.DrawSurfaces = Math.Clamp(f, 0, 2);
        Settings.Save(); _nextPlan = 0; PlanDraw();
    }

    // The button went down on the floor and the cursor moves: a room starts there.
    public bool BeginDraw(Vector2 pixel, Vector2 viewport)
    {
        if (!DrawsWalls || Drawn is DrawShape.Around or DrawShape.Chain || KitWalls().Count == 0) return false;
        if (StartOfDraw(pixel, viewport) is not { } first) return false;
        ClearBuild(); CancelDraw();
        if (Drawn == DrawShape.Wall) TakeLookOf(first.Wall);
        _draw = new() { Start = first.Start, Yaw = first.Yaw, Joined = first.Joined, To = first.Start };
        UpdateDraw(pixel, viewport);
        return true;
    }

    // Where walls drawn from a pixel start, and the standing wall they start at.
    private (Vector3 Start, float Yaw, bool Joined, string? Wall)? StartOfDraw(Vector2 pixel, Vector2 viewport)
    {
        // Where the drag starts, on the floor: before a wall, at its foot.
        var surface = SurfaceUnder(pixel, viewport, NotBuilding);
        var point = surface?.Point ?? PlacementPoint(pixel, viewport);
        if (surface is { } on && on.Normal.Z < .35f && GroundBelow(point + on.Normal * .05f, 0, 40, new HashSet<string>(StringComparer.Ordinal) { BuildGhostId }) is { } ground) point.Z = ground.Z;
        // In the construction mode the floor is the one chosen there, whatever is seen under the cursor.
        if (WorkFloor is { } floor) { if (OnLevel(pixel, viewport, floor.Level) is not { } on2) return null; point = on2; }
        float yaw = _buildTurn; bool joined = false; string? wall = null; float nearest = float.PositiveInfinity; var start = point;
        // Beside a wall of the project: on its grid, at its height, so that rooms join. Looked for where the
        // cursor is on that wall's own level: on a slope the ground under the cursor is somewhere else.
        foreach (var added in Document.Project.Changes.Added.Values)
        {
            if (WorkFloor is { } at && MathF.Abs(added.Transform.Position.Z - at.Level) > .5f) continue;
            if (Vector3.Distance(added.Transform.Position, point) > 16 || OnLevel(pixel, viewport, added.Transform.Position.Z) is not { } here || Vector3.Distance(here, point) > 6) continue;
            if (BuildCatalog.RunLength(added.Mesh.Path) is not { } run || MeshBox(added.Mesh) is not { } box || box.Size.X < box.Size.Y) continue;
            float length = run / 100f, turn = EulerAngles.FromQuaternion(added.Transform.Rotation).Yaw;
            if (RoomPlan.Join(here, added.Transform, turn, KitStart(box.Min.X, length), length) is not { } corner) continue;
            float away = Vector2.Distance(new(corner.X, corner.Y), new(here.X, here.Y));
            if (away < nearest) { nearest = away; start = corner; yaw = turn; joined = true; wall = added.Id; }
        }
        if (!joined && Snapping.StudioSnapOn && Snapping.TranslateStep is > 0 and var step) start = new(MathF.Round(start.X / step) * step, MathF.Round(start.Y / step) * step, start.Z);
        return (start, yaw, joined, wall);
    }

    public void UpdateDraw(Vector2 pixel, Vector2 viewport)
    {
        if (_draw is not { } draw) return;
        draw.Pixel = pixel;
        // On the level the room stands on, whatever is in the way; above the horizon the last point stands.
        if (OnLevel(pixel, viewport, draw.Start.Z) is { } to) draw.To = to;
        PlanDraw();
    }

    // Where the cursor meets a height (game axes), or null above the horizon.
    private Vector3? OnLevel(Vector2 pixel, Vector2 viewport, float height)
    {
        if (_renderer.RenderedWorldCamera is not { } frame) return null;
        var ray = ScenePicking.ViewRay(pixel, viewport, frame.View, frame.Projection);
        float down = ray.Direction.Y, drop = Coordinates.GameToView(new Vector3(0, 0, height)).Y - (ray.Origin.Y + frame.Origin.Y);
        return MathF.Abs(down) > 1e-4f && drop / down is > 0 and < 400 and var distance ? Coordinates.ViewToGame(ray.Origin + frame.Origin + ray.Direction * distance) : null;
    }

    private void PlanDraw()
    {
        if (_draw is not { } draw || DrawnKit is not { } kit) return;
        if (draw.Around) return;
        var (walls, tall, stretch) = DrawnWalls(); if (walls.Count == 0) return;
        var sizes = walls.Select(w => w.Wall).ToArray(); var viewer = Coordinates.ViewToGame(Camera.Eye);
        var drag = (draw.To - draw.Start) with { Z = 0 };
        // A floor on the ground would flicker with it: a little above, unless it goes on from a wall.
        float level = draw.Start.Z + _buildLift + (draw.Joined || Settings.DrawSurfaces == 0 ? 0 : .02f);
        var corner = draw.Start with { Z = level };
        RoomPlan.Plan plan;
        if (Drawn == DrawShape.Wall)
        {
            var along = drag.LengthSquared() < 1e-6f ? RoomPlan.Eighth(Vector3.UnitX, draw.Yaw) : RoomPlan.Eighth(drag, draw.Yaw);
            float length = Vector3.Dot(drag, along);
            plan = RoomPlan.Line(sizes, corner, along, length, _drawFlip, viewer);
            // Up to a wall that stands there: exactly to it, whatever the pieces add up to.
            if (MeetsWall(corner, along, length) is { } met) { bool left = Vector3.Dot(plan.V, Vector3.Cross(Vector3.UnitZ, along)) > 0; plan = RoomPlan.Chain(sizes, [corner, corner + along * met], false, false, !left) with { Width = met, Corner = corner, U = along, V = plan.V }; }
        }
        else
        {
            var turn = new EulerAngles(draw.Yaw, 0, 0).ToQuaternion();
            plan = RoomPlan.Room(sizes, corner, draw.Yaw, Vector3.Dot(drag, Vector3.Transform(Vector3.UnitX, turn)), Vector3.Dot(drag, Vector3.Transform(Vector3.UnitY, turn)), kit.Outside != _drawFlip, viewer);
        }
        ShowDraw(draw, plan.Raised(stretch), [plan], walls, level, tall, stretch, Settings.DrawSurfaces >= 1);
    }

    // The walls of a plan, and over each of its rooms the tiles wanted.
    private void ShowDraw(RoomDraw draw, RoomPlan.Plan plan, IReadOnlyList<RoomPlan.Plan> rooms, List<(KitPiece Piece, RoomPlan.Wall Wall)> walls, float level, float tall, float stretch, bool floor)
    {
        if (DrawnKit is not { } kit) return;
        var pieces = plan.Walls.Select(p => (walls[p.Index].Piece.Mesh, p.At)).ToList();
        // Some floors stand on their origin instead of ending there: walked on at the same height all the same.
        static float Over(Bounds3 box, bool walked) => walked && box.Max.Z > .03f ? box.Max.Z : 0;
        void Fill(IReadOnlyList<KitPiece> set, float height, bool walked)
        {
            var loaded = set.Select(t => (Tile: t, Box: MeshBox(t.Mesh))).Where(t => t.Box is { } b && MathF.Abs(b.Size.X - t.Tile.Length) < .1f && MathF.Abs(b.Size.Y - t.Tile.Width) < .1f).ToArray();
            var tiles = loaded.Select(t => new RoomPlan.Tile(t.Tile.Length, t.Tile.Width, KitStart(t.Box!.Value.Min.X, t.Tile.Length), KitStart(t.Box!.Value.Min.Y, t.Tile.Width))).ToArray();
            foreach (var room in rooms) pieces.AddRange(RoomPlan.Fill(room, tiles, height, float.PositiveInfinity).Select(p => (loaded[p.Index].Tile.Mesh, p.At with { Position = p.At.Position with { Z = height - Over(loaded[p.Index].Box!.Value, walked) } })));
        }
        if (floor) Fill(kit.Floors, level, true);
        // The ceiling lies on the walls: the height most of a wall reaches, to the next ten centimetres under it.
        if (Settings.DrawSurfaces >= 2) Fill(kit.Ceilings, level + tall, false);
        if (pieces.Count > MostRoomPieces) return;
        if (!pieces.SequenceEqual(draw.Pieces)) { draw.Pieces = pieces; _buildMoved = true; }
        draw.Plan = plan; draw.Top = level + tall;
        string size = SizeText(draw) + " · " + Loc.F("{0} m high", Short(tall));
        // Past half as much again the picture on the wall is visibly pulled long.
        if (stretch is > 1.5f or < .6f) size += " " + Loc.F("(stretched {0}×)", Short(stretch));
        if (!draw.Corners) Status = draw.Around ? Loc.F("{0} · {1} pieces · click: build · F: {2} · R: turn the faces · T: other shape", size, pieces.Count, Settings.DrawSurfaces == 2 ? Loc.T("with a ceiling") : Loc.T("walls only"))
            : Loc.F("{0} · {1} pieces · let go: build · T: {2} · F: {3} · R: turn the faces · wheel: height · Esc: cancel", size, pieces.Count, ShapeName, SurfacesName);
    }

    private static string Short(float value) => value.ToString("0.##", System.Globalization.CultureInfo.CurrentCulture);
    private static string SizeText(RoomDraw draw) => draw is not { Plan: { } plan } ? "" : draw.Corners ? plan.Depth > 0 ? Loc.F("Room of {0} walls", plan.Sides.Count) : Loc.F("{0} walls", plan.Sides.Count) : draw.Around ? Loc.F("Walls around a floor of {0} × {1} m", Short(plan.Width), Short(plan.Depth))
        : plan.Depth > 0 ? Loc.F("Room {0} × {1} m", Short(plan.Width), Short(plan.Depth)) : Loc.F("Wall {0} m", Short(plan.Width));
    private string ShapeName => Drawn switch { DrawShape.Room => Loc.T("room"), DrawShape.Wall => Loc.T("wall"), DrawShape.Chain => Loc.T("wall by wall"), _ => Loc.T("around a floor") };

    // Walls around a floor: the flat piece of the project under the cursor and those that go on from it,
    // side by side on one level. Shown at once; the click builds them.
    private void UpdateAround(Vector2 pixel, Vector2 viewport)
    {
        if (FloorUnder(pixel, viewport) is not { } floor)
        {
            CancelDraw(); Status = Loc.T("Point at a floor of the project (a flat piece you placed): its edge gets walls. T: other shape."); return;
        }
        var (walls, tall, stretch) = DrawnWalls(); if (walls.Count == 0) return;
        var plan = RoomPlan.Around([.. walls.Select(w => w.Wall)], floor.Rects, floor.Origin, floor.Yaw, Kit!.Outside != _drawFlip);
        var turn = new EulerAngles(floor.Yaw, 0, 0).ToQuaternion();
        var rooms = floor.Rects.Select(r => new RoomPlan.Plan([], r.X1 - r.X0, r.Y1 - r.Y0, floor.Origin + Vector3.Transform(new(r.X0, r.Y0, 0), turn), Vector3.Transform(Vector3.UnitX, turn), Vector3.Transform(Vector3.UnitY, turn))).ToArray();
        if (_draw is not { Around: true }) { ClearBuild(); _draw = new() { Start = floor.Origin, Yaw = floor.Yaw, Joined = true, Around = true }; }
        ShowDraw(_draw, plan.Raised(stretch), rooms, walls, floor.Origin.Z, tall, stretch, false);
    }

    private (List<RoomPlan.Rect> Rects, Vector3 Origin, float Yaw)? FloorUnder(Vector2 pixel, Vector2 viewport)
    {
        if (_renderer.RenderedWorldCamera is not { } frame) return null;
        var ray = ScenePicking.ViewRay(pixel, viewport, frame.View, frame.Projection);
        if (NearestDrawn(ray, frame, NotBuilding) is not { } hit || !Document.Project.Changes.Added.TryGetValue(hit.Item.Id, out var under) || Slab(under) is not { } first) return null;
        float yaw = EulerAngles.FromQuaternion(under.Transform.Rotation).Yaw; var back = new EulerAngles(-yaw, 0, 0).ToQuaternion();
        var origin = under.Transform.Position with { Z = first.Top };
        // From above, in the axes of the piece pointed at; null when it lies askew to it or on another level.
        RoomPlan.Rect? Flat(AuthoredPlacement item)
        {
            if (Slab(item) is not { } slab || MathF.Abs(slab.Top - first.Top) > .05f) return null;
            float askew = MathF.Abs(MathF.IEEERemainder(EulerAngles.FromQuaternion(item.Transform.Rotation).Yaw - yaw, 90)); if (askew > .3f) return null;
            Vector3 Of(Vector3 p) => Vector3.Transform(item.Transform.Position + Vector3.Transform(p * item.Transform.Scale, item.Transform.Rotation) - origin, back);
            var a = Of(slab.Box.Min); var b = Of(slab.Box.Max);
            return new(MathF.Min(a.X, b.X), MathF.Min(a.Y, b.Y), MathF.Max(a.X, b.X), MathF.Max(a.Y, b.Y));
        }
        var left = Document.Project.Changes.Added.Values.Where(a => a.Id != under.Id && Vector3.Distance(a.Transform.Position, origin) < 80 && IsShown(a.Id)).Select(Flat).OfType<RoomPlan.Rect>().ToList();
        var rects = new List<RoomPlan.Rect> { Flat(under)!.Value }; const float touch = .03f;
        for (int i = 0; i < rects.Count && rects.Count < 400; i++)
        {
            var r = rects[i];
            // Side by side along some length: a corner alone does not join them.
            bool Joins(RoomPlan.Rect o)
            {
                float x = MathF.Min(r.X1, o.X1) - MathF.Max(r.X0, o.X0), y = MathF.Min(r.Y1, o.Y1) - MathF.Max(r.Y0, o.Y0);
                return x > -touch && y > -touch && (x > .1f || y > .1f);
            }
            rects.AddRange(left.Where(Joins)); left.RemoveAll(Joins);
        }
        return (rects, origin, yaw);
    }

    // A piece to stand on: flat, upright, at least half a metre each way.
    private (Bounds3 Box, float Top)? Slab(AuthoredPlacement item)
    {
        if (MeshBox(item.Mesh) is not { } box || Vector3.Transform(Vector3.UnitZ, item.Transform.Rotation).Z < .9999f) return null;
        var size = box.Size * Vector3.Abs(item.Transform.Scale);
        return size.X >= .5f && size.Y >= .5f && size.Z <= MathF.Min(1.2f, MathF.Min(size.X, size.Y)) ? (box, item.Transform.Position.Z + MathF.Max(box.Max.Z * item.Transform.Scale.Z, box.Min.Z * item.Transform.Scale.Z)) : null;
    }

    private string SurfacesName => Settings.DrawSurfaces switch { 0 => Loc.T("walls only"), 1 => Loc.T("with a floor"), _ => Loc.T("with floor and ceiling") };

    // What a drag will draw, for the piece's status line.
    private string DrawHint => Loc.F("drag: draw a {0}, {1} (T, F)", ShapeName, SurfacesName);

    // While one is drawn, only what a drag draws.
    public void NextDrawShape()
    {
        if (Drawing) { Settings.DrawShape = Drawn == DrawShape.Room ? 1 : 0; Settings.Save(); PlanDraw(); return; }
        SetDraw(Drawn switch { DrawShape.Room => DrawShape.Wall, DrawShape.Wall => DrawShape.Chain, DrawShape.Chain => DrawShape.Around, _ => DrawShape.Room });
    }
    public void NextDrawSurfaces() { Settings.DrawSurfaces = (Settings.DrawSurfaces + 1) % 3; Settings.Save(); _nextPlan = 0; PlanDraw(); }
    public void FlipDraw() { _drawFlip = !_drawFlip; PlanDraw(); }

    public void CancelDraw(bool keepChain = false) { if (!keepChain && _chain is null) _drawAs = null; if (_draw is null) return; _draw = null; _buildMoved = true; }

    // The button is let go: the room as shown, one undo step, in a folder of its own.
    public IReadOnlyList<string> EndDraw()
    {
        if (_draw is not { Plan: { } plan, Pieces.Count: > 0 } draw) { CancelDraw(); return []; }
        if (WorkFloor is not null && _floor is { } now) _floor = (now.Level, MathF.Max(now.Top, draw.Top));
        var objects = new List<AuthoredPlacement>(); var collisions = new List<AuthoredCollision>();
        foreach (var (mesh, at) in draw.Pieces)
        {
            var item = new AuthoredPlacement(EditorDocument.NewObjectId(), Path.GetFileNameWithoutExtension(mesh.Path), mesh, at);
            objects.Add(item);
            // The box every placed mesh gets, in the same step.
            if (DefaultCollision.Enabled && MeshBox(mesh) is { } box)
                collisions.Add(new(AuthoredCollision.NewId(), item.Name + " collision", at, [CollisionShape.Box(Vector3.Max(box.Size / 2, new(.02f)), box.Center)]) { AttachedTo = item.Id });
        }
        string name = SizeText(draw);
        IReadOnlyList<string> made = [];
        if (Apply(() => made = Document.AddBatch(objects, [], collisions, plan.Depth > 0 ? Loc.T("Draw a room") : Loc.T("Draw a wall"), name)))
        {
            Select(null, recordHistory: false); _nextPlan = 0;
            Status = draw.Around ? Loc.F("{0} built with {1} pieces. A door or a window opens them.", name, objects.Count) : Loc.F("{0} built with {1} pieces. Drag again for another; a door or a window opens its walls.", name, objects.Count);
        }
        CancelDraw();
        return made;
    }

    private void AddDrawInstances(List<RenderPlacement> instances)
    {
        if (_draw is not { } draw) return;
        for (int i = 0; i < draw.Pieces.Count; i++) AddInstance(instances, $"{BuildGhostId}{i}", draw.Pieces[i].Mesh, draw.Pieces[i].At, true);
    }

    // The outline on the floor, through what hides it.
    private void DrawOverlay()
    {
        void Dashed(Vector3 from, Vector3 to)
        {
            var guide = new Vector4(1, .82f, .25f, .9f); float length = Vector3.Distance(from, to); var way = (to - from) / length;
            for (float t = 0; t < length; t += .5f) _renderer.OverlayLines.Add(new(Coordinates.GameToView(from + way * t), Coordinates.GameToView(from + way * MathF.Min(t + .3f, length)), guide));
        }
        // The corner a click would start at.
        if (_draw is null && _drawAt is { } start && DrawsWalls && Drawn == DrawShape.Chain)
            foreach (var way in new[] { Vector3.UnitX, Vector3.UnitY }) _renderer.OverlayLines.Add(new(Coordinates.GameToView(start - way * .3f), Coordinates.GameToView(start + way * .3f), new(.35f, .85f, 1, .9f)));
        if (_draw is not { Plan: { } plan }) return;
        var colour = new Vector4(.35f, .85f, 1, .8f); float depth = MathF.Max(plan.Depth, .02f);
        foreach (var (from, to) in Alignments()) Dashed(from, to);
        if (_draw.Around) { foreach (var (from, to) in plan.Sides) _renderer.OverlayLines.Add(new(Coordinates.GameToView(from), Coordinates.GameToView(to), colour)); return; }
        var turn = Matrix4x4.CreateTranslation(Coordinates.GameToView(plan.Corner + plan.U * plan.Width / 2 + plan.V * plan.Depth / 2));
        var rotation = new PlacementTransform(Vector3.Zero, new EulerAngles(MathF.Atan2(plan.U.Y, plan.U.X) * 180 / MathF.PI, 0, 0).ToQuaternion(), Vector3.One).ViewMatrix;
        var half = Vector3.Abs(Coordinates.GameToView(new Vector3(plan.Width / 2, depth / 2, .01f)));
        D3DRenderer.AddBox(_renderer.OverlayLines, new(-half, half), rotation * turn, colour);
    }

    // What the view writes beside the walls being drawn: the length of each side, and their height.
    public IEnumerable<(Vector2 Screen, string Text)> DrawLabels(Vector2 viewport)
    {
        if (_draw is not { Plan: { } plan } draw || _renderer.RenderedWorldCamera is not { } frame) yield break;
        // Of a room, a side each way: the ones nearer to the eye. Around a floor, every side of some length.
        var eye = Coordinates.ViewToGame(Camera.Eye);
        IEnumerable<(Vector3 From, Vector3 To)> sides = draw.Around ? plan.Sides.Where(s => Vector3.Distance(s.From, s.To) > .4f).Take(24)
            : plan.Sides.Select((s, i) => (Side: s, Way: i % 2)).GroupBy(s => s.Way).Select(g => g.MinBy(s => Vector3.Distance((s.Side.From + s.Side.To) / 2, eye)).Side);
        foreach (var (from, to) in sides)
            if (Project((from + to) / 2, frame, viewport) is { } at) yield return (at, Short(Vector3.Distance(from, to)) + " m");
        var post = plan.Sides.Select(s => s.From).MinBy(p => Vector3.Distance(p, eye));
        if (Project(post with { Z = (post.Z + draw.Top) / 2 }, frame, viewport) is { } up) yield return (up, Loc.F("{0} m high", Short(draw.Top - post.Z)));
    }
}
