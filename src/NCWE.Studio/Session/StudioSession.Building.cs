// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using System.Numerics;
using NCWE.Core;
using NCWE.Core.MeshEditing;
using NCWE.Formats;
using NCWE.Render;

namespace NCWE.Studio.Session;

// Building with the cursor. Any mesh or entity chosen in the Library shows where it will go before the
// click: resting on the floor or the table under the cursor, against a wall, on it, or under a ceiling
// (PlaceFit), turned with Z and C. A window or a door chosen in the Library stands in the wall under the
// cursor, facing out, a door on the floor and a window at its usual height, and the wall is drawn
// with the hole it will get. The click makes the piece and its opening in one undo step
// (EditorDocument.PlaceInWall). Nothing of the preview is in the project.
internal sealed partial class StudioSession
{
    private const string BuildGhostId = "a:~build";
    // What stands before a wall within this distance of it (a curtain, a pipe) does not hide it (metres).
    private const float BeforeWall = .6f;

    // Wall and Cut: a window or a door in its wall; null: a piece resting on something.
    private sealed record BuildGhost(string? Wall, PlacementTransform At, CutBoxOp? Cut, float Height);

    // The mesh the Place tool holds (the window's asset list owns it), or null.
    public ArchiveResource? ArmedMesh
    {
        get => _armedMesh;
        set { if (ReferenceEquals(_armedMesh, value)) return; _armedMesh = value; SyncBuildPiece(); if (!BuildArmed) ClearBuild(); }
    }
    private ArchiveResource? _armedMesh;
    // The appearance it is placed with (set before the mesh).
    public string ArmedLook { get => _armedLook; set { if (value.Length == 0) value = "default"; if (_armedLook == value) return; _armedLook = value; _buildWanted = true; ClearBuild(); } }
    private string _armedLook = "default";
    // A mesh in the appearance asked for, or as it comes when it has no such one.
    private MeshReference Worn(ulong hash, string path, string look) => look is "" or "default" || Index?.MeshAppearances(hash).Contains(look, StringComparer.Ordinal) != true ? new(hash, path) : new(hash, path, look);

    // For a piece whose name does not say what it is, but the user does.
    public void SetBuildAs(WallPieceKind? kind) { if (BuildArmed && _buildKind != kind) SetBuildKind(kind); }

    private string? _buildPath;
    private WallPieceKind? _buildKind;
    private float _buildHeight;
    private bool _buildFlip, _buildWanted, _buildMoved;
    // A piece out of a wall: its turn (degrees) and what is added to its height. Kept from one click to the next.
    private float _buildTurn, _buildLift;
    private Vector3 _buildNormal = Vector3.UnitZ;
    private PlaceSurface? _buildOn;
    private BuildGhost? _buildGhost;
    private string? _publishedOpening;

    // The wall drawn with its hole: under one of two keys, so that a new hole never changes a mesh in use.
    private sealed class BuildWall
    {
        public required string Id;
        public required EditableMesh Base;       // the wall without the new hole
        public required EditableSource Source;
        public required PlacementTransform At;
        public required string Appearance;
        public CutBoxOp? Shown;                  // the hole in what is drawn
        public ulong Key;                        // 0: nothing to draw yet
        public MeshAsset? Asset;
        public (CutBoxOp Cut, Task<(EditableMesh Mesh, MeshAsset Asset)> Task)? Work;
    }
    private BuildWall? _buildWall;
    // The wall under the cursor while its hole is not ready: still drawn as it is.
    private BuildWall? _buildNext;
    private int _buildGeneration;
    // The wall drawn with a hole a moment ago. What the cursor's rays meet is made again once a second
    // at most and may still lack it: without this the window would leave its wall for that second.
    private (BuildWall Wall, double Until)? _buildLeft;
    // After an edit it is made again with the next drawing: the wall just opened has its hole there too.
    private bool _gridAtOnce;
    // The wall under the cursor is still being read: the piece waits rather than rest on its face.
    private bool _buildReading;
    private long _buildRevision = -1;
    // Walls read for the cursor alone: the last few are kept.
    private readonly List<ulong> _buildSources = [];

    // A mesh or an entity template is on the cursor, and it is shown there before the click.
    public bool BuildArmed { get { SyncBuildPiece(); return _buildPath is not null && (Settings.PlacePreview || BuildFits) && !MeshEditing; } }
    private bool BuildFits => _buildKind is not null && Settings.FitWalls;
    // Z and C turn it: everywhere but in a wall, where R does.
    public bool BuildTurns => BuildArmed && _buildGhost is { Wall: null };
    // For automation: what is on the cursor and where it would go.
    internal object BuildState => new
    {
        armed = BuildArmed, kind = _buildKind?.ToString().ToLowerInvariant(), height = _buildHeight, flipped = _buildFlip, wall = _buildGhost?.Wall,
        shown = _buildGhost is not null, on = _buildGhost is { Wall: null } ? _buildOn?.ToString() : null, turn = _buildTurn, lift = _buildLift,
        position = _buildGhost is { } g ? new[] { g.At.Position.X, g.At.Position.Y, g.At.Position.Z } : null, yaw = _buildGhost is { } y ? EulerAngles.FromQuaternion(y.At.Rotation).Yaw : (float?)null,
        parts = BuildPiece(PlacementTransform.Identity) is { Element: { } e } && ElementParts(e) is { IsDefaultOrEmpty: false } own
            ? own.Select(p => new { mesh = Path.GetFileName(p.Mesh.Path), size = _assets.ContainsKey(p.Mesh.Hash) ? new[] { PartSize(p).X, PartSize(p).Y, PartSize(p).Z } : null }).ToArray() : null,
        hole = _buildWall is { Key: not 0 } w && _buildGhost is { } now && w.Id == now.Wall && w.Shown == now.Cut
    };

    // The door or entity template the Elements tool holds, when it can stand in a wall.
    private ElementStamp? BuildStamp => ArmedElement is { Template: null, NifHelper: null, Properties.Kind: ElementKind.Door or ElementKind.Entity } stamp
        && ElevatorTypes.FindByTemplate(stamp.Properties.Resource) is null ? stamp : null;

    // Another piece: what it is comes from its name, and its height from what it is.
    private void SyncBuildPiece()
    {
        string? path = _armedMesh?.Path ?? BuildStamp?.Properties.Resource;
        if (path == _buildPath) return;
        _buildPath = path; _buildFlip = false; _buildTurn = _buildLift = 0;
        SetBuildKind(path is null ? null : WallFit.KindOf(path) ?? (BuildStamp?.Properties.Kind == ElementKind.Door ? WallPieceKind.Door : null));
    }

    private void SetBuildKind(WallPieceKind? kind) { _buildKind = kind; _buildHeight = kind == WallPieceKind.Window ? WallFit.WindowSill : 0; _buildWanted = true; ClearBuild(); }

    public void FlipBuild() { if (Drawing || _draw is { Around: true }) FlipDraw(); else if (BuildTurns) TurnBuild(180); else if (_buildKind is not null) _buildFlip = !_buildFlip; }

    public void TurnBuild(float degrees) { if (BuildTurns) _buildTurn = ((_buildTurn + degrees) % 360 + 360) % 360; }

    // Window, door, neither: for meshes whose name does not say it.
    public void NextBuildKind()
    {
        // A wall piece of a kit: what a drag draws.
        if (DrawsWalls) { NextDrawShape(); return; }
        SetBuildKind(_buildKind switch { WallPieceKind.Window => WallPieceKind.Door, WallPieceKind.Door => null, _ => WallPieceKind.Window });
        Status = _buildKind switch
        {
            WallPieceKind.Window => Loc.T("Placed as a window: point at a wall."),
            WallPieceKind.Door => Loc.T("Placed as a door: point at a wall."),
            _ => Loc.T("Placed like any other object.")
        };
    }

    // The wheel over a piece being placed: its height. False: the wheel keeps its usual use.
    public bool BuildWheel(float notches, bool fine)
    {
        if (Drawing) { _buildLift = Math.Clamp(MathF.Round(_buildLift + notches * (fine ? .01f : .05f), 3), -20, 20); PlanDraw(); return true; }
        if (_buildGhost is null) return false;
        if (_buildGhost.Wall is null) { _buildLift = Math.Clamp(MathF.Round(_buildLift + notches * (fine ? .01f : .05f), 3), -20, 20); return true; }
        _buildHeight = Math.Clamp(MathF.Round(_buildHeight + notches * (fine ? .01f : .05f), 3), 0, 20);
        return true;
    }

    // The piece as an object of the scene (not in the project).
    private ScenePlacement? BuildPiece(PlacementTransform at)
    {
        if (_armedMesh is { } mesh) return new(BuildGhostId, "", Worn(mesh.Hash, mesh.Path, _armedLook), at, null, false, false, null);
        return BuildStamp is { } stamp ? new(BuildGhostId, "", null, at, null, false, false, null) { Element = new(BuildGhostId, stamp.Name, Resolved(stamp).Properties, at) } : null;
    }

    // Its meshes, for the streamer: asked for as soon as it is chosen.
    private IEnumerable<ScenePlacement> BuildMeshes()
    {
        if (!BuildArmed || BuildPiece(PlacementTransform.Identity with { Position = Coordinates.ViewToGame(Camera.Eye) }) is not { } piece) return [];
        if (piece.Element is not { } element) return KitMeshes().Prepend(piece);
        var parts = ElementParts(element);
        return parts.IsDefaultOrEmpty ? [] : parts.Select((part, i) => new ScenePlacement($"{BuildGhostId}#{i}", "", part.Mesh, element.Transform.Apply(part.Local), null, false, false, null)).ToArray();
    }

    // The cursor moved, or something of the piece changed. True while the piece is shown.
    // free (Alt): its origin exactly where the cursor is, fitted to nothing.
    public bool UpdateBuild(Vector2? pixel, Vector2 viewport, bool free)
    {
        // A room being drawn: nothing else is on the cursor.
        if (Drawing) return true;
        _chainAt = pixel is { } seen ? (seen, viewport) : null;
        if (pixel is not { } cursor || !BuildArmed) { _drawAt = null; _noFit = ""; CancelDraw(); ClearBuild(); return false; }
        _drawAt = DrawsWalls && WorkFloor is { } floor ? OnLevel(cursor, viewport, floor.Level) : null;
        if (DrawsWalls && Drawn == DrawShape.Around) { ClearBuild(); UpdateAround(cursor, viewport); return true; }
        if (DrawsWalls && Drawn == DrawShape.Chain) { UpdateChain(cursor, viewport); return true; }
        _noFit = "";
        CancelDraw();
        _buildReading = false;
        return !free && BuildFits && UpdateInWall(cursor, viewport) || !_buildReading && Settings.PlacePreview && UpdateResting(cursor, viewport, free) || Hidden();
        bool Hidden() { ClearBuild(); return false; }
    }

    // Where the cursor was looked at last, for the click.
    private (Vector2 Pixel, Vector2 Viewport)? _chainAt;

    // The piece resting on what is under the cursor.
    private bool UpdateResting(Vector2 pixel, Vector2 viewport, bool free)
    {
        if (BuildPiece(PlacementTransform.Identity) is not { } piece || PieceBox([piece], PlacementTransform.Identity, whole: true) is not { } box) return false;
        if (_renderer.RenderedWorldCamera is null) return _buildGhost is { Wall: null };
        var surface = SurfaceUnder(pixel, viewport, NotBuilding);
        // Across an edge the surface has no normal: the last one stands.
        var point = surface?.Point ?? PlacementPoint(pixel, viewport); var normal = _buildNormal = surface?.Normal ?? _buildNormal;
        // Walls stand on the floor chosen in the construction mode.
        if (_drawAt is { } level) { point = level; normal = _buildNormal = Vector3.UnitZ; }
        var on = PlaceFit.On(normal, box.Size);
        PlacementTransform at; string beside = "";
        bool furniture = _armedMesh is { } own && !own.Path.Contains(@"\architecture\", StringComparison.OrdinalIgnoreCase);
        if (free) at = new(point + new Vector3(0, 0, _buildLift), new EulerAngles(_buildTurn, 0, 0).ToQuaternion(), Vector3.One);
        else
        {
            float? floor = null;
            if (on is PlaceSurface.AgainstWall or PlaceSurface.OnWall)
            {
                var before = point + Vector3.Normalize(new Vector3(normal.X, normal.Y, 0)) * (MathF.Min(box.Size.X, box.Size.Y) / 2 + .05f);
                floor = GroundBelow(before, 0, 40, new HashSet<string>(StringComparer.Ordinal) { BuildGhostId })?.Z;
            }
            at = PlaceFit.Rest(box, point, normal, _buildTurn, _buildLift, floor, Snapping.StudioSnapOn ? Snapping.TranslateStep : 0, centred: furniture);
            // Beside another object, edges together; not once turned or raised by hand.
            // Furniture lines up with what stands beside it, not with the slab it is on.
            if (on == PlaceSurface.Floor && Settings.AlignPlaced && _armedMesh is { } mesh && _buildLift == 0 && _buildTurn % 90 == 0 && LinedUp(mesh.Hash, at, BuildGhostId, standing: furniture) is { } lined) { at = lined.Transform; beside = lined.With; }
        }
        // One wall by itself is as high as those of a room.
        if (DrawsWalls && Settings.DrawHeight > 0 && Settings.DrawHeight / box.Max.Z is > .1f and var tall) at = at with { Scale = new(1, 1, tall) };
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        string where = free ? Loc.T("Free") : beside.Length > 0 ? Loc.F("Lined up with {0}", beside) : on switch
        {
            PlaceSurface.Floor => Loc.T("On the surface"), PlaceSurface.AgainstWall => Loc.T("Against the wall"), PlaceSurface.OnWall => Loc.T("On the wall"), _ => Loc.T("Under the ceiling")
        };
        if (DrawsWalls) Status = Loc.F("{0} · turn {1}° · click: place one · {2} · Z, C: turn · wheel: height · Alt: free", where, _buildTurn.ToString("0", culture), DrawHint);
        else Status = Loc.F("{0} · turn {1}° · raised {2} m · click: place · Z, C: turn · wheel: height · Shift: finely · Alt: free", where, _buildTurn.ToString("0", culture), _buildLift.ToString("0.00", culture));
        _buildOn = on;
        if (_buildWall is not null) DropBuildWall();
        _buildNext = null; UpdateStairs(at);
        if (_buildGhost is { Wall: null } same && Vector3.Distance(same.At.Position, at.Position) < .002f && MathF.Abs(Quaternion.Dot(same.At.Rotation, at.Rotation)) > .99999f && same.At.Scale == at.Scale) return true;
        _buildGhost = new(null, at, null, _buildLift); _buildMoved = true;
        return true;
    }

    // What a piece can rest on: not itself, and not grass, which it goes through.
    private bool NotBuilding(DrawnPlacement item) => !item.Id.StartsWith(BuildGhostId, StringComparison.Ordinal)
        && Document.TryGetObject(item.Id)?.Original?.Source.NodeType != "worldFoliageNode";

    // A window or a door standing in the wall under the cursor. False: no wall there for it.
    private bool UpdateInWall(Vector2 at, Vector2 viewport)
    {
        if (_buildKind is not { } kind || BuildPiece(PlacementTransform.Identity) is not { } piece) return false;
        if (PieceBox([piece], PlacementTransform.Identity) is not { } box) return false;
        // An edit, an undo: what was read of the walls may no longer hold.
        if (_buildRevision != Document.Revision) { ClearBuild(); _buildLeft = null; _gridAtOnce = true; _buildRevision = Document.Revision; }
        if (_renderer.RenderedWorldCamera is not { } frame) return _buildGhost is { Wall: not null };
        var ray = ScenePicking.ViewRay(at, viewport, frame.View, frame.Projection);
        if (WallUnder(new(ray.Origin + frame.Origin, ray.Direction), box) is not { } found) return false;
        var (wall, point, normal) = found;

        bool door = kind == WallPieceKind.Door; const float gap = WallFit.Gap;
        var size = box.Size; float width = MathF.Max(size.X, size.Y), thin = MathF.Min(size.X, size.Y);
        var model = wall.At.ViewMatrix;
        // Across: in the middle of the wall's thickness. Along: whole within the wall; by steps along it while Snap is on.
        float thickness = WallFit.Thickness(wall.Base, model, point, normal);
        var along = Vector3.Cross(Vector3.UnitZ, normal);
        float place = Vector3.Dot(point, along), origin = Vector3.Dot(wall.At.Position, along);
        if (Snapping.StudioSnapOn && Snapping.TranslateStep > 0) place = origin + MathF.Round((place - origin) / Snapping.TranslateStep) * Snapping.TranslateStep;
        var (from, to) = WallFit.Extent(wall.Base, model, along);
        place = WallFit.Within(place, width + 2 * gap, from, to);
        // A working door's leaf slides into the wall: in a wall too thin to hide it (often a single sheet),
        // the casing comes level with the face and the leaf runs behind it.
        float behind = door && piece.Element is not null && thickness < thin ? thin / 2 - .01f : thickness / 2;
        var centre = point + along * (place - Vector3.Dot(point, along)) - normal * behind;
        float floor = FloorBefore(wall, centre + normal * behind, point.Z, normal, along, width, thin) ?? point.Z;
        // A working door's origin is on the floor, its threshold a little under it, as the game places them.
        float sunk = door && piece.Element is not null && box.Min.Z is < 0 and > -.1f ? box.Min.Z : 0;
        var stands = WallFit.Stand(box, Vector3.One, centre, floor + _buildHeight + sunk, normal, _buildFlip);
        var opening = OpeningFor(box, Vector3.One, gap, door && _buildHeight == 0, MathF.Max(CutDepth, MathF.Max(thickness, thin) + .2f), CutJambs);
        var cut = OpeningLink.Of(BuildGhostId, stands, opening, stands).Cut(stands, wall.At, CutJambs) with { Link = null };
        if (_buildGhost is { } same && same.Wall == wall.Id && Vector3.Distance(same.At.Position, stands.Position) < .002f && MathF.Abs(Quaternion.Dot(same.At.Rotation, stands.Rotation)) > .99999f && same.Height == _buildHeight) return true;
        _buildGhost = new(wall.Id, stands, cut, _buildHeight); _buildMoved = true; _noFit = ""; FindTaken(wall.Id, cut);
        // Another wall: the one left closes at once.
        if (_buildWall?.Id != wall.Id) { DropBuildWall(); _buildNext = wall; } else _buildNext = null;
        string height = _buildHeight.ToString("0.00", System.Globalization.CultureInfo.CurrentCulture);
        Status = door ? Loc.F("Door {0} m from the floor · click: place · wheel: height · R: turn round · T: window or door · Alt: free", height)
            : Loc.F("Window {0} m from the floor · click: place · wheel: height · R: turn round · T: window or door · Alt: free", height);
        return true;
    }

    // The wall a ray (view axes) meets: its geometry, the point and the upright normal facing the viewer.
    private (BuildWall Wall, Vector3 Point, Vector3 Normal)? WallUnder(Ray3 ray, Bounds3 box)
    {
        float reach = _renderer.DrawDistance > 0 ? MathF.Min(400, _renderer.DrawDistance) : 400;
        // The wall shown with its hole is looked at as it is without it.
        if (_buildLeft is { } left && _now > left.Until) _buildLeft = null;
        var current = _buildWall ?? _buildLeft?.Wall;
        (float Distance, Vector3 Normal)? own = current is null ? null : WallFit.Hit(current.Base, current.At.ViewMatrix, ray, reach);
        // Of a wall the construction view lowers, only the stub is there.
        if (own is { } above && _cut is { } storey && storey.Hidden.Any(w => w.Id == current!.Id) && (ray.Origin + ray.Direction * above.Distance).Y > storey.Level + ConstructionCut.StubHeight) own = null;
        var ignore = new HashSet<string>(StringComparer.Ordinal) { BuildGhostId };
        if (current is not null) ignore.Add(current.Id);
        float first = float.PositiveInfinity;
        for (int i = 0; i < 10; i++)
        {
            var hit = Grid.RaycastHit(ray, reach, ignoreIds: ignore, frontOnly: PickFronts, cut: _cut);
            if (own is { } o && (hit is null || o.Distance <= hit.Value.Distance))
                return o.Distance <= first + BeforeWall && Upright(o.Normal) is { } n ? (current!, Coordinates.ViewToGame(ray.Origin + ray.Direction * o.Distance), n) : null;
            if (hit is not { } h || h.Distance > first + BeforeWall) return null;
            if (IsStandIn(h.Id)) { ignore.Add(h.Id); continue; }
            first = MathF.Min(first, h.Distance);
            if (WallOf(h.Id, box) is { } wall && WallFit.Hit(wall.Base, wall.At.ViewMatrix, ray, reach) is { } face && Upright(face.Normal) is { } normal)
                return (wall, Coordinates.ViewToGame(ray.Origin + ray.Direction * face.Distance), normal);
            ignore.Add(h.Id);
        }
        return null;
    }

    private static Vector3? Upright(Vector3 normal) => MathF.Abs(normal.Z) > .35f ? null : Vector3.Normalize(new Vector3(normal.X, normal.Y, 0));

    // An object as a wall for a piece: a mesh the project can open, large enough to hold it, once read.
    private BuildWall? WallOf(string id, Bounds3 piece)
    {
        if (_buildNext is { } next && next.Id == id) return next;
        if (_buildLeft is { } left && left.Wall.Id == id) return left.Wall;
        if (Document.TryGetObject(id) is not { Mesh: { } mesh, Deleted: false } item || !Document.CanEditMesh(id, out _) || RemoteLockOwner?.Invoke(id) is not null || IsLocked(id)) return null;
        if (GameBounds(item) is not { } bounds) return null;
        float across = new Vector2(bounds.Size.X, bounds.Size.Y).Length(), wide = MathF.Max(piece.Size.X, piece.Size.Y);
        if (bounds.Size.Z < piece.Size.Z * .95f || across < wide * .95f)
        {
            if (BuildCatalog.RunLength(mesh.Path) is not null) _noFit = Loc.F("It does not fit: the wall is {0} × {1} m, the piece {2} × {3} m", Short(across), Short(bounds.Size.Z), Short(wide), Short(piece.Size.Z));
            return null;
        }
        var reading = EditSource(mesh.Hash);
        KeepBuildSource(mesh.Hash);
        if (!reading.IsCompleted || reading.IsCompletedSuccessfully && MeshEditPending(id)) _buildReading = true;
        if (!reading.IsCompletedSuccessfully || MeshEditPending(id)) return null;
        return new() { Id = id, Base = EditedCommitted(id) ?? reading.Result.Mesh, Source = reading.Result, At = item.Transform, Appearance = mesh.Appearance };
    }

    // The cursor may pass over many walls: only the last ones read stay in memory (an edited mesh keeps its own source).
    private void KeepBuildSource(ulong hash)
    {
        if (_buildSources.Count > 0 && _buildSources[^1] == hash) return;
        _buildSources.Remove(hash); _buildSources.Add(hash);
        while (_buildSources.Count > 12) { _editSources.Remove(_buildSources[0]); _buildSources.RemoveAt(0); }
    }

    // The floor before the wall, below the cursor's height: the middle one of a few places, so that a
    // table or a step under the window does not count. The wall's own foot when no floor is near it.
    private float? FloorBefore(BuildWall wall, Vector3 face, float height, Vector3 normal, Vector3 along, float width, float thin)
    {
        var ignore = new HashSet<string>(StringComparer.Ordinal) { BuildGhostId, wall.Id };
        var found = new List<float>();
        float near = thin / 2 + .3f;
        foreach (var (side, away) in new[] { (0f, near), (-width / 2, near + .3f), (width / 2, near + .3f), (0f, near + .6f), (0f, near + 1) })
        {
            var from = face + along * side + normal * away;
            if (GroundBelow(new(from.X, from.Y, height), .05f, 40, ignore) is { } ground) found.Add(ground.Z);
        }
        float? foot = Document.TryGetObject(wall.Id) is { } item && GameBounds(item) is { } bounds ? bounds.Min.Z : null;
        if (found.Count == 0) return foot;
        found.Sort(); float floor = found[found.Count / 2];
        // Ground far under the wall (a floor not built yet, a wall over the street) is not its floor.
        return foot is { } f && f > floor + .3f ? f : floor;
    }

    // The click: the piece and its opening, one undo step.
    public string? PlaceBuild()
    {
        if (DrawsWalls && Drawn == DrawShape.Chain) return _chainAt is { } click ? ClickChain(click.Pixel, click.Viewport).FirstOrDefault() : null;
        if (_draw is { Around: true }) return EndDraw().FirstOrDefault();
        if (_buildGhost is not { } ghost || BuildPiece(ghost.At) is not { } piece) return null;
        if (ghost.Wall is null || ghost.Cut is null) return PlaceResting(ghost.At);
        if (_buildKind is not { } kind || RefuseRemoteLocked([ghost.Wall])) return null;
        AuthoredPlacement? mesh = null; AuthoredElement? element = null; AuthoredCollision? collision = null; string name;
        if (_armedMesh is { } resource)
        {
            name = CustomMeshes.ByHash(resource.Hash)?.Name ?? Path.GetFileNameWithoutExtension(resource.Path);
            mesh = new(EditorDocument.NewObjectId(), name, piece.Mesh!, ghost.At);
            // The collision every placed mesh gets, in the same step. Not on a door: it would close the way through.
            if (kind == WallPieceKind.Window && DefaultCollision.Enabled && PieceBox([piece], ghost.At) is { } box)
                collision = new(AuthoredCollision.NewId(), name + " collision", ghost.At, [CollisionShape.Box(Vector3.Max(box.Size / 2, new(.02f)), box.Center)]);
        }
        else
        {
            var stamp = Resolved(BuildStamp!); name = stamp.Name;
            element = new(AuthoredElement.NewId(), UniqueName(stamp.Name), stamp.Properties, ghost.At);
        }
        string? id = null;
        // The lining on the wall, the next room's wall against it: they open too.
        var link = OpeningLink.Of(BuildGhostId, ghost.At, ghost.Cut, Document.GetObject(ghost.Wall).Transform); var cut = ghost.Cut;
        var layers = WallAt(new CutBoxOp(link.Center, link.Rotation, link.HalfSize, CutJambs), ghost.At, new HashSet<string>(StringComparer.Ordinal) { BuildGhostId }, only: ghost.Wall);
        if (layers.Count > 0) { cut = layers[0].Cut; layers.RemoveAt(0); }
        if (RefuseRemoteLocked(layers.Select(l => l.Wall))) return null;
        if (!Apply(() => id = Document.PlaceInWall(ghost.Wall, mesh, null, ghost.At, cut, kind == WallPieceKind.Door ? "Place door" : "Place window", element: element, collision: collision, beside: layers).Piece)) return null;
        ClearBuild();
        Select(id, recordHistory: false); _nextPlan = 0;
        if (element is not null) ElementVersion++;
        Status = Loc.F("{0} placed in the wall: its opening follows it. Click again for another, Esc to stop.", name) + StillClosed(id!);
        return id;
    }

    // The click on a piece that rests on something: added as any other, where it is shown.
    private string? PlaceResting(PlacementTransform at)
    {
        if (PlaceStairs(at, out var stairs)) return stairs;
        string? id = null; string name;
        if (_armedMesh is { } resource)
        {
            name = CustomMeshes.ByHash(resource.Hash)?.Name ?? Path.GetFileNameWithoutExtension(resource.Path);
            if (!Apply(() => id = Document.Add(Worn(resource.Hash, resource.Path, _armedLook), at, CustomMeshes.ByHash(resource.Hash)?.Name))) return null;
        }
        else
        {
            if (BuildStamp is not { } armed) return null;
            var stamp = Resolved(armed); name = stamp.Name;
            if (!Apply(() => id = Document.AddElement(new AuthoredElement(AuthoredElement.NewId(), UniqueName(stamp.Name), stamp.Properties, at)))) return null;
            ElementVersion++;
        }
        ClearBuild();
        Select(id, recordHistory: false); _nextPlan = 0;
        if (_armedMesh is not null) DefaultCollision.Placed(this);
        Status = Loc.F("{0} placed. Click again for another, Esc to stop.", name);
        return id;
    }

    // --- Preview ------------------------------------------------------------------------------------------

    private void ClearBuild()
    {
        if (_buildGhost is null && _buildWall is null && _buildNext is null) return;
        if (_buildNext is { } waiting) { waiting.Work = null; _buildLeft = (waiting, _now + 1.5); }
        _buildGhost = null; _buildNext = null; _buildMoved = true;
        DropBuildWall();
    }

    private void DropBuildWall()
    {
        if (_buildWall is not { } wall) return;
        _buildWall = null; _sceneDirty = true;
        ForgetBuildAsset(wall.Key);
        // Whole again, for when the cursor comes back to it.
        wall.Key = 0; wall.Asset = null; wall.Shown = null; wall.Work = null;
        _buildLeft = (wall, _now + 1.5);
    }

    private void ForgetBuildAsset(ulong key)
    {
        if (key == 0 || !_assets.Remove(key)) return;
        _editedMaterials?.Remove(key); _renderer.UpdateWorld(_assets, [key], []);
    }

    // Every frame: the hole follows the piece. It is cut on another thread, the last place asked for
    // each time; until a new wall's first hole is ready that wall is drawn as it is.
    private void UpdateBuildWall()
    {
        if (_buildGhost is not null && !BuildArmed) ClearBuild();
        if ((_draw ?? (object?)_chain) is not null && !DrawsWalls) { DropChain(); CancelDraw(); }
        // The look of the wall it started at was not loaded yet.
        if (_draw is { Around: false, Plan: null }) PlanDraw();
        if (PullArmed && BuildArmed) SetPullArmed(false);
        if (FloorArmed && BuildArmed) SetFloorArmed(false);
        if (_buildGhost is not { Cut: { } hole } ghost || (_buildNext ?? _buildWall) is not { } wall || wall.Id != ghost.Wall) return;
        if (wall.Work is { } work)
        {
            if (!work.Task.IsCompleted) return;
            wall.Work = null;
            if (work.Task.IsCompletedSuccessfully) ShowBuildWall(wall, work.Cut, work.Task.Result.Mesh, work.Task.Result.Asset);
            else wall.Shown = work.Cut;   // refused: the click says why
        }
        // A wall in project materials keeps its look: only the opening's outline shows.
        if (wall.Shown == hole || _dressedKeys.ContainsKey(wall.Id)) return;
        var cut = hole; string print = $"build:{++_buildGeneration}", path = wall.Source.Path; var mesh = wall.Base;
        wall.Work = (cut, Task.Run(() => { var open = MeshEditor.Apply(mesh, [cut]); return (open, open.ToAsset(path, print)); }));
    }

    private void ShowBuildWall(BuildWall wall, CutBoxOp cut, EditableMesh mesh, MeshAsset asset)
    {
        if (Document.TryGetObject(wall.Id)?.Mesh is not { } own) return;
        if (_buildWall != wall) { DropBuildWall(); _buildWall = wall; _buildNext = null; _sceneDirty = true; }
        ulong before = wall.Key, key = EditedKey("~build:0") == before ? EditedKey("~build:1") : EditedKey("~build:0");
        asset = WithCustomLook(own.Hash, wall.Source, mesh, asset);
        wall.Key = key; wall.Asset = asset; wall.Shown = cut;
        _assets[key] = asset;
        RegisterEditedSurface(new() { Key = key, Source = wall.Source, SourceHash = own.Hash }, mesh, asset);
        _renderer.UpdateWorld(_assets, [], [key]);
        _buildMoved = true;
        if (before != key) ForgetBuildAsset(before);
    }

    // After the drawable table is rebuilt from the streamer, the wall being opened goes back in it.
    private bool AddBuildAssets()
    {
        if (_buildWall is not { Key: not 0, Asset: { } asset } wall || _assets.ContainsKey(wall.Key)) return false;
        _assets[wall.Key] = asset;
        return true;
    }

    private void AddBuildInstances(List<RenderPlacement> instances)
    {
        AddDrawInstances(instances); AddPullInstances(instances);
        if (_buildWall is { Key: not 0 } wall) instances.Add(SpaceMode.Placement(wall.Id, wall.Key, wall.At.ViewMatrix, false, appearance: wall.Appearance));
        if (_buildGhost is not { } ghost || BuildPiece(ghost.At) is not { } piece) return;
        AddInstance(instances, piece.Id, piece.Mesh, ghost.At, true, parts: piece.Element is { } element ? ElementParts(element) : default);
    }

    // The opening's edges, at once and through what hides them.
    private void BuildOpeningOverlay()
    {
        if (_buildGhost is not { Wall: { } into, Cut: { } hole } || Document.TryGetObject(into) is not { } wall) return;
        var frame = Matrix4x4.CreateFromQuaternion(hole.Rotation) * Matrix4x4.CreateTranslation(hole.Center) * wall.Transform.ViewMatrix;
        D3DRenderer.AddBox(_renderer.OverlayLines, new(-hole.HalfSize, hole.HalfSize), frame, new(.35f, .85f, 1, .8f));
    }
}
