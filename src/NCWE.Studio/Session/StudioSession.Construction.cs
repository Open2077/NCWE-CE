// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using NCWE.Core;
using NCWE.Render;

namespace NCWE.Studio.Session;

// The construction view: the floor being worked on, open from above, its walls whole or lowered to a stub
// (ConstructionCut). It follows the camera; the project and the export never see it. The construction
// mode (B) is that view with the camera set over it and its tools at hand (MainWindow.Construction).
internal sealed partial class StudioSession
{
    // How far around the place looked at the world is cut (metres), and how far that place may be.
    private const float CutRadius = 45, CutReach = 70;

    private ConstructionCut? _cut;
    private (float Level, float Top)? _floor;
    private float _cutLift;
    private Guid _cutProject;
    private ConstructionCut.Wall[] _cutWalls = [];
    private (PlacementGrid Grid, Vector3 Around)? _cutWallsOf;
    private (Vector3 Eye, Vector3 Forward, WallView Walls, float Top)? _cutKey;
    // What stands beside each wall of the floor, and the walls lowered: read again only when the
    // walls, the floor, the view or the eighth of a turn looked from change.
    private (ConstructionCut.Wall[] Walls, float Level)? _sidesOf;
    private IReadOnlyList<ConstructionCut.Side> _sides = [];
    private (IReadOnlyList<ConstructionCut.Side> Sides, WallView View, int Sector)? _loweredOf;
    private IReadOnlyList<ConstructionCut.Wall> _lowered = [];
    // Where the camera was when the mode was entered: given back on leaving.
    private (Vector3 Eye, float Yaw, float Pitch)? _cameraBefore;

    public bool Constructing => _floor is not null;
    // While a higher room is drawn, the view reaches its top.
    public (float Level, float Top)? WorkFloor => _floor is { } s ? (s.Level, MathF.Max(s.Top, _draw is { Plan: not null } draw ? draw.Top : s.Top) + _cutLift) : null;
    public IReadOnlyList<ConstructionCut.Wall> CutWalls => _cut?.Hidden ?? [];
    // An icon or a light over the cut is out of sight too.
    private bool CutAway(Vector3 game) => _cut is { } cut && Coordinates.GameToView(game) is var at && at.Y > cut.Top && new Vector2(at.X - cut.Focus.X, at.Z - cut.Focus.Z).Length() < cut.Radius;

    // The mode: the floor under what is selected or looked at, seen from 60 degrees above.
    public void ToggleConstruction()
    {
        if (Constructing) { ExitConstruction(); return; }
        var before = (Camera.Eye, Camera.Yaw, Camera.Pitch);
        var at = Coordinates.GameToView(Selected is { } selected ? selected.Transform.Position : PointAhead(60));
        EnterConstruction();
        if (WorkFloor is not { } floor) return;
        _cameraBefore = before;
        // Looked at from outside, a house shows its rooms, not the ground beside it.
        var beside = ConstructionCut.Sides(_cutWalls, floor.Level).Where(s => !s.Between).OrderBy(s => Vector3.DistanceSquared(s.Wall.Center with { Y = at.Y }, at)).FirstOrDefault();
        if (beside.Outer is { } outer && Vector3.Distance(beside.Wall.Center with { Y = at.Y }, at) < 12 && Vector3.Dot(at - beside.Wall.Center, outer) > -1) at = beside.Wall.Center - outer * 2.5f;
        Camera.Pitch = MathF.PI / 3;
        Camera.SetEye(at with { Y = floor.Level } - Camera.Forward * (floor.Top - floor.Level + 12));
        _nextPlan = 0;
    }

    // height (game Z): the floor there; without it, the one under what is selected or looked at.
    public void EnterConstruction(float? height = null)
    {
        var at = Selected is { } selected ? selected.Transform.Position + new Vector3(0, 0, .5f) : PointAhead();
        if (height is { } given) { SetFloor(Coordinates.ViewToGame(Camera.Eye + Camera.Forward * 10) with { Z = given }); return; }
        _cutWallsOf = null; RefreshCutWalls(Coordinates.GameToView(at));
        SetFloor(at with { Z = ConstructionCut.FloorAt(_cutWalls, Coordinates.GameToView(at)) });
    }

    public void ExitConstruction()
    {
        if (_floor is null) return;
        if (_cameraBefore is { } before && _cutProject == Document.Project.Id) { Camera.Yaw = before.Yaw; Camera.Pitch = before.Pitch; Camera.SetEye(before.Eye); _nextPlan = 0; }
        _cameraBefore = null; _sidesOf = null; _sides = []; _loweredOf = null; _lowered = [];
        FloorArmed = false; _floorHover = null; ShowsRoof = false; _floor = null; _cut = null; _cutKey = null; _cutWallsOf = null; _cutWalls = []; _cutLift = 0; _renderer.Cut = null;
        ElementVersion++; Status = Loc.T("Construction mode ended.");
    }

    // The floor to work on: rooms are drawn at its height, and the walls around that place say where the view is cut.
    public void SetFloor(Vector3 at)
    {
        _cutWallsOf = null; RefreshCutWalls(Coordinates.GameToView(at)); _cutLift = 0; _cutProject = Document.Project.Id;
        _floor = (at.Z, ConstructionCut.TopOf(at.Z, _cutWalls, Coordinates.GameToView(at))); _cutKey = null; _cutWallsOf = null; ElementVersion++; DescribeFloor();
    }

    // The next click says where the floor is.
    public bool FloorArmed { get; private set; }
    private Vector3? _floorHover;
    public void SetFloorArmed(bool on)
    {
        if (FloorArmed == on) return;
        if (on) SetPullArmed(false);
        FloorArmed = on; _floorHover = null; ElementVersion++;
        if (on) Status = Loc.T("Click the floor to build on: ground, a slab, a landing. Esc: cancel."); else if (Constructing) DescribeFloor();
    }

    public void UpdateFloorHover(Vector2? pixel, Vector2 viewport)
    {
        _floorHover = pixel is { } at ? FloorPoint(at, viewport) : null;
        if (_floorHover is { } on) Status = Loc.F("Floor at {0} m · click: build here · Esc: cancel", Metres(on.Z));
    }

    public void ClickFloor(Vector2 pixel, Vector2 viewport)
    {
        if (FloorPoint(pixel, viewport) is not { } at) return;
        FloorArmed = false; _floorHover = null; SetFloor(at);
    }

    // What is under the cursor to stand on; before a wall, its foot.
    private Vector3? FloorPoint(Vector2 pixel, Vector2 viewport)
    {
        if (SurfaceUnder(pixel, viewport, NotBuilding) is not { } surface) return null;
        if (surface.Normal.Z >= .35f) return surface.Point;
        return GroundBelow(surface.Point + surface.Normal * .05f, 0, 40, new HashSet<string>(StringComparer.Ordinal) { BuildGhostId }) is { } ground ? surface.Point with { Z = ground.Z } : null;
    }

    private static string Metres(float value) => value.ToString("0.00", System.Globalization.CultureInfo.CurrentCulture);

    // PageUp, PageDown: the height of the cut, for a ceiling lower or higher than the walls say.
    public void LiftCut(float by)
    {
        if (_floor is not { } now) return;
        _cutLift = Math.Clamp(_cutLift + by, now.Level + .5f - now.Top, 20); _cutKey = null; DescribeFloor();
    }

    // The ceiling and all over it, shown or left out of the view.
    public bool ShowsRoof { get; private set; }
    public void SetRoof(bool shown) { if (ShowsRoof == shown) return; ShowsRoof = shown; _cutKey = null; ElementVersion++; if (Constructing) DescribeFloor(); }

    // Home, End: whole walls, those in front lowered, all lowered. It stops at either end.
    public void StepWalls(int by) => SetWalls((WallView)Math.Clamp((int)Settings.ConstructionWalls + by, (int)WallView.Full, (int)WallView.Low));
    // Alt+B: the next one, round and round.
    public void NextWalls() => SetWalls((WallView)(((int)Settings.ConstructionWalls + 1) % 3));
    public void SetWalls(WallView view)
    {
        if (Settings.ConstructionWalls != view) { Settings.ConstructionWalls = view; Settings.Save(); _cutKey = null; }
        if (Constructing) DescribeFloor();
    }

    private void DescribeFloor()
    {
        if (WorkFloor is null) return;
        string walls = Settings.ConstructionWalls switch { WallView.Full => Loc.T("whole walls"), WallView.Front => Loc.T("walls in front lowered"), _ => Loc.T("all walls lowered") };
        Status = Loc.F("Construction · {0} · {1} (Home, End) · {2}: leave", FloorText, walls, Settings.KeyFor("Construction"));
    }

    public string FloorText => WorkFloor is not { } s ? "" : ShowsRoof ? Loc.F("floor at {0} m", Metres(s.Level)) : Loc.F("floor at {0} m, cut at {1} m", Metres(s.Level), Metres(s.Top));

    // What is in the middle of the view (game axes); past the reach, what is a little ahead.
    private Vector3 PointAhead(float reach = 200)
    {
        var forward = Vector3.Normalize(Camera.Forward);
        // The middle one of a few rays side by side: one alone can slip through the seam of two parts.
        var side = MathF.Abs(forward.Y) < .99f ? Vector3.Normalize(Vector3.Cross(forward, Vector3.UnitY)) : Vector3.UnitX; var up = Vector3.Cross(side, forward);
        return new[] { (0f, 0f), (.02f, .007f), (-.02f, -.007f), (.007f, -.02f), (-.007f, .02f) }.Select(o =>
        {
            var ray = new Ray3(Camera.Eye, Vector3.Normalize(forward + side * o.Item1 + up * o.Item2));
            return Coordinates.ViewToGame(ray.Origin + ray.Direction * (Grid.Raycast(ray, reach, frontOnly: PickFronts) ?? 10));
        }).OrderBy(p => p.Z).ElementAt(2);
    }

    // The walls around a place, read again when it is left or the world drawn changes.
    private void RefreshCutWalls(Vector3 around)
    {
        var grid = Grid;
        if (_cutWallsOf is { } of && ReferenceEquals(of.Grid, grid) && Vector3.Distance(of.Around, around) < 8) return;
        _cutWallsOf = (grid, around); _cutWalls = [.. grid.Walls(around, CutRadius + 10).Where(w => !IsStandIn(w.Id) && !w.Id.StartsWith(BuildGhostId, StringComparison.Ordinal))]; _cutKey = null;
    }

    // Once a frame, before it is drawn.
    private void UpdateConstruction()
    {
        if (WorkFloor is not { } floor) return;
        // Another project: its floors are elsewhere.
        if (_cutProject != Document.Project.Id) { ExitConstruction(); return; }
        var eye = Camera.Eye; var forward = Vector3.Normalize(Camera.Forward);
        // The place looked at, on the floor; ahead at that height when the view is level.
        float drop = eye.Y - floor.Level, flat = new Vector2(forward.X, forward.Z).Length();
        float reach = forward.Y < -.02f && drop > 0 ? drop / -forward.Y * flat : CutReach;
        var focus = eye + (flat < 1e-4f ? Vector3.Zero : new Vector3(forward.X, 0, forward.Z) / flat * MathF.Min(reach, CutReach)); focus.Y = floor.Level;
        RefreshCutWalls(focus);
        float top = ShowsRoof ? 1e5f : floor.Top;
        var key = (eye, forward, Settings.ConstructionWalls, top);
        if (_cutKey == key) return;
        _cutKey = key;
        if (_sidesOf is not { } of || !ReferenceEquals(of.Walls, _cutWalls) || of.Level != floor.Level) { _sidesOf = (_cutWalls, floor.Level); _sides = ConstructionCut.Sides(_cutWalls, floor.Level); }
        // Standing on the floor, the eye is among its walls: those in front of it stay.
        var view = Settings.ConstructionWalls == WallView.Front && drop < 2.2f ? WallView.Full : Settings.ConstructionWalls;
        var lowered = (_sides, view, ConstructionCut.Sector(Camera.Yaw));
        if (_loweredOf != lowered) { _loweredOf = lowered; _lowered = ConstructionCut.Lowered(_sides, view, lowered.Item3); }
        _renderer.Cut = _cut = new(focus, CutRadius, floor.Level, top, _lowered) { Keep = BuildGhostId };
    }

    // The lowered walls' outline, on top of what is left of them.
    private void ConstructionOverlay()
    {
        if (_cut is not { } cut) return;
        if (_floorHover is { } hover) FloorGrid(hover, new(.35f, .85f, 1, .75f));
        else if (_drawAt is { } at && DrawsWalls) FloorGrid(at, new(.35f, .85f, 1, .3f));
        foreach (var wall in cut.Hidden)
        {
            var a = wall.Along * wall.HalfLength; var n = wall.Normal * wall.HalfThickness; var c = wall.Center with { Y = cut.Level + ConstructionCut.StubHeight + .01f };
            Vector3[] corners = [c - a - n, c + a - n, c + a + n, c - a + n];
            for (int i = 0; i < 4; i++) _renderer.OverlayLines.Add(new(corners[i], corners[(i + 1) % 4], new Vector4(1, .72f, .35f, .55f)));
        }
    }

    // A metre grid on the floor, around a place on it.
    private void FloorGrid(Vector3 at, Vector4 colour)
    {
        const int half = 5; float x = MathF.Round(at.X), y = MathF.Round(at.Y);
        for (int i = -half; i <= half; i++)
        {
            var line = i == 0 ? colour : colour with { W = colour.W * .55f };
            _renderer.OverlayLines.Add(new(Coordinates.GameToView(new(x + i, y - half, at.Z + .01f)), Coordinates.GameToView(new(x + i, y + half, at.Z + .01f)), line));
            _renderer.OverlayLines.Add(new(Coordinates.GameToView(new(x - half, y + i, at.Z + .01f)), Coordinates.GameToView(new(x + half, y + i, at.Z + .01f)), line));
        }
    }
}
