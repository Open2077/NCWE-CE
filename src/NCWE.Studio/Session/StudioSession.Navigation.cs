// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Numerics;
using System.Runtime.CompilerServices;
using NCWE.Core;
using NCWE.Core.Navigation;
using NCWE.Core.Terrain;
using NCWE.Formats;
using NCWE.Formats.Navigation;
using NCWE.Formats.Terrain;
using NCWE.Render;

namespace NCWE.Studio.Session;

// The Navigation layer: the game's navigation mesh around the camera (what people or vehicles
// walk and drive on, by kind of ground), and the project's navigation zones: boxes that rebuild
// the mesh from the collision, block it, add a floor or change its kind. A tile follows its zones:
// whenever they change, the tiles they touch are worked out again in the background and kept in
// the project (NavTiles); the export writes them in the game's navigation sectors, or in sectors
// of the project's own where the game has none.
internal sealed partial class StudioSession
{
    public bool ShowNavigation { get; set; }
    public NavAgent NavigationAgent { get; set; } = NavAgent.Human;
    public float NavigationRange { get; set; } = 60;
    public bool NavigationXray { get; set; }
    // Every triangle's edges, or the outline of the walkable ground only.
    public bool ShowNavigationTriangles { get; set; } = true;
    public long NavigationDisplayVersion { get; set; }

    // The mesh sits on a lattice 0.3 m high: drawn a little above, it does not sink in the ground.
    private const float NavigationLift = .12f;
    private const int MaximumNavigationLines = 400_000;

    // --- The game's navigation blocks ----------------------------------------------------------------

    private readonly ConcurrentDictionary<(NavAgent Agent, int X, int Y), NavBlock> _navBlocks = new();
    private readonly ConcurrentDictionary<(NavAgent, int, int), byte> _navPending = new();
    private int _navVersion;
    public ConcurrentQueue<string> NavigationErrors { get; } = new();
    public int NavigationLoading => _navPending.Count;

    // Null until read on the thread pool.
    private NavBlock? NavBlockAt(NavAgent agent, int x, int y)
    {
        if (_navBlocks.TryGetValue((agent, x, y), out var block)) return block;
        if (Index is not { } index || !_navPending.TryAdd((agent, x, y), 0)) return null;
        _ = Task.Run(() =>
        {
            NavBlock read;
            try { read = GameNavigation.Read(index, agent, x, y); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { read = new(agent, x, y, []); NavigationErrors.Enqueue($"{GameNavigation.ResourcePath(agent, x, y)}: {ex.Message}"); }
            _navBlocks[(agent, x, y)] = read;
            _navPending.TryRemove((agent, x, y), out _);
            Interlocked.Increment(ref _navVersion);
        });
        return null;
    }

    // Another game folder: its blocks are read again.
    private void ResetNavigation()
    {
        _navBlocks.Clear(); _navigationKey = default; _navShown = [];
        Interlocked.Increment(ref _navVersion);
        ResetNavigationProject();
    }

    // Another project: what was worked out for the previous one's zones is forgotten.
    private void ResetNavigationProject()
    {
        _navUnchanged.Clear(); _navForced.Clear(); SelectedNavZoneId = null; _navZonePreview = null; _hoverNavZone = null;
        _navChecked = (-1, -1, -1); NavigationError = null; NavZoneVersion++;
    }

    private static readonly ConditionalWeakTable<NavTileData, NavTile> NavDecoded = new();
    private static NavTile Decoded(NavTileData data) => NavDecoded.GetValue(data, d => d.Read());

    // --- Overlay ---------------------------------------------------------------------------------------

    private sealed record NavShown(NavTileKey Key, NavTile Tile, bool Changed);
    private sealed record NavTileShape(DebugTriangle[] Fills, DebugLine[] Outline, DebugLine[] Inner, DebugLine[] Links, int Triangles);
    private static readonly ConditionalWeakTable<NavTile, NavTileShape> NavShapes = new();

    private (int X, int Y, long Revision, int Loaded, float Range, NavAgent Agent, bool On, long Display) _navigationKey, _navigationBuildKey;
    private List<DebugLine> _navigationLines = [];
    private List<DebugTriangle> _navigationFills = [];
    private NavShown[] _navShown = [], _navBuilding = [];
    private bool _navigationDrawn;
    // The lines of the mesh the view holds right now (0 when it is not drawn).
    public int NavigationLinesDrawn => _renderer.StaticXrayLines(3);
    private Task<(List<DebugLine> Lines, List<DebugTriangle> Fills)>? _navigationBuild;
    public (int Tiles, int Triangles, int Changed) NavigationStats { get; private set; }

    public static Vector4 NavAreaColor(NavArea area) => area switch
    {
        NavArea.Regular => new(.3f, .58f, 1f, 1), NavArea.Road => new(.66f, .68f, .74f, 1), NavArea.Pavement => new(1f, .78f, .3f, 1), NavArea.Terrain => new(.45f, .8f, .38f, 1),
        NavArea.Stairs => new(.95f, .45f, .9f, 1), NavArea.Crouchable => new(.3f, .9f, .9f, 1), NavArea.Drones => new(.95f, .95f, 1f, 1),
        NavArea.Door => new(1f, .55f, .2f, 1), NavArea.Ladder => new(.7f, .5f, 1f, 1), NavArea.Jump => new(1f, .92f, .3f, 1), NavArea.Elevator => new(.3f, 1f, .8f, 1),
        _ => new(1f, .35f, .35f, 1)
    };

    public static string NavAreaName(NavArea area) => area switch
    {
        NavArea.Regular => Loc.T("Regular ground"), NavArea.Road => Loc.T("Road"), NavArea.Pavement => Loc.T("Pavement"), NavArea.Terrain => Loc.T("Terrain"), NavArea.Stairs => Loc.T("Stairs"),
        NavArea.Crouchable => Loc.T("Crouching only"), NavArea.Drones => Loc.T("Drones"), NavArea.Door => Loc.T("Door"), NavArea.Ladder => Loc.T("Ladder"), NavArea.Jump => Loc.T("Jump"),
        NavArea.Elevator => Loc.T("Elevator"), NavArea.Exploration => Loc.T("Exploration"), _ => Loc.T("Not walkable")
    };

    public static Vector4 NavZoneColor(NavZoneKind kind) => kind switch
    {
        NavZoneKind.Rebuild => new(.35f, 1f, .55f, 1), NavZoneKind.Block => new(1f, .35f, .3f, 1), NavZoneKind.Walkable => new(.35f, .7f, 1f, 1), _ => new(1f, .85f, .3f, 1)
    };

    private static NavTileShape Shape(NavTile tile) => NavShapes.GetValue(tile, t =>
    {
        var lift = new Vector3(0, 0, NavigationLift);
        var view = new Vector3[t.Vertices.Length];
        for (int i = 0; i < view.Length; i++) view[i] = Coordinates.GameToView(t.Vertices[i] + lift);
        var fills = new List<DebugTriangle>(t.GroundCount); var outline = new List<DebugLine>(); var inner = new List<DebugLine>(); var links = new List<DebugLine>();
        for (int i = 0; i < t.GroundCount; i++)
        {
            var p = t.Polys[i];
            var color = NavAreaColor(p.Area);
            // The triangles of the game's own second kind (its use is not known) read a little darker.
            if (p.Kind == NavPolyKind.Restricted) color = new(color.X * .72f, color.Y * .72f, color.Z * .72f, 1);
            fills.Add(new(view[p.A], view[p.B], view[p.C], Shaded(color, t.Vertices[p.A], t.Vertices[p.B], t.Vertices[p.C], .34f)));
            for (int corner = 0; corner < 3; corner++)
            {
                int across = p.Neighbour(corner);
                Vector3 a = view[p.Vertex(corner)], b = view[p.Vertex((corner + 1) % 3)];
                if (across == 0) outline.Add(new(a, b, new(1f, 1f, 1f, .95f)));
                else if (across >= NavTile.BorderEdge || across - 1 > i) inner.Add(new(a, b, color with { W = across >= NavTile.BorderEdge ? .5f : .3f }));
            }
        }
        for (int i = 0; i < t.Links.Length; i++)
        {
            var link = t.Links[i];
            var color = NavAreaColor(t.Polys[t.FirstLinkPoly + i].Area);
            Vector3 a = Coordinates.GameToView(link.Start + lift), b = Coordinates.GameToView(link.End + lift), up = new(0, .35f, 0);
            links.Add(new(a, b, color)); links.Add(new(a, a + up, color)); links.Add(new(b, b + up, color));
            links.Add(new(a + up, b + up, color with { W = .5f }));
        }
        return new([.. fills], [.. outline], [.. inner], [.. links], t.GroundCount);
    });

    // The tiles of a mesh around a point, as the project leaves them (blocks not read yet are asked for).
    private List<NavShown> NavigationTilesAround(Vector3 eye, float range, NavAgent agent)
    {
        var shown = new List<NavShown>();
        var baked = Document.NavTiles;
        var (x0, y0) = NavTile.At(eye.X - range, eye.Y - range); var (x1, y1) = NavTile.At(eye.X + range, eye.Y + range);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int by = NavTile.Block(y0); by <= NavTile.Block(y1); by++)
            for (int bx = NavTile.Block(x0); bx <= NavTile.Block(x1); bx++)
            {
                if (NavBlockAt(agent, bx, by) is not { } block) continue;
                foreach (var tile in block.Tiles)
                {
                    if (tile.Key.X < x0 || tile.Key.X > x1 || tile.Key.Y < y0 || tile.Key.Y > y1) continue;
                    string key = tile.Key.ToString();
                    seen.Add(key);
                    if (baked.TryGetValue(key, out var data)) shown.Add(new(tile.Key, Decoded(data), true)); else shown.Add(new(tile.Key, tile.Tile, false));
                }
            }
        // Tiles the project makes where the game has none.
        foreach (var (key, data) in baked)
        {
            if (seen.Contains(key)) continue;
            var place = NavTileKey.Parse(key);
            if (place.Agent == agent && place.X >= x0 && place.X <= x1 && place.Y >= y0 && place.Y <= y1) shown.Add(new(place, Decoded(data), true));
        }
        return shown;
    }

    private void BuildNavigationOverlay()
    {
        bool on = ShowNavigation || Layer == EditLayer.Navigation;
        if (!on)
        {
            // What is drawn has its own flag: changing layer forgets the key (so that the next layer
            // draws afresh), and going by the key left the mesh on the ground in the other layers.
            if (_navigationDrawn || _navigationKey != default)
            {
                _navigationDrawn = false; _navigationKey = default; _navShown = [];
                _renderer.SetStaticXray(3, null, 0); _renderer.SetStaticFill(3, null, 0); NavigationStats = default;
            }
            return;
        }
        var eye = Coordinates.ViewToGame(Camera.Eye);
        var key = ((int)MathF.Floor(eye.X / 8), (int)MathF.Floor(eye.Y / 8), Document.Revision, Volatile.Read(ref _navVersion), NavigationRange, NavigationAgent, on, NavigationDisplayVersion);
        if (_navigationBuild is { IsCompleted: true } done)
        {
            _navigationBuild = null;
            if (done.IsCompletedSuccessfully)
            {
                (_navigationLines, _navigationFills) = done.Result;
                _navigationKey = _navigationBuildKey; _navShown = _navBuilding;
                _renderer.SetStaticXray(3, _navigationLines, ++_xrayVersion, dimmed: NavigationXray);
                _renderer.SetStaticFill(3, _navigationFills, ++_fillVersion);
                _navigationDrawn = true;
                NavigationStats = (_navShown.Length, _navShown.Sum(s => s.Tile.GroundCount), _navShown.Count(s => s.Changed));
            }
        }
        if (key != _navigationKey && _navigationBuild is null)
        {
            var tiles = NavigationTilesAround(eye, NavigationRange, NavigationAgent).ToArray();
            bool triangles = ShowNavigationTriangles; float range = NavigationRange;
            _navigationBuildKey = key; _navBuilding = tiles;
            _navigationBuild = Task.Run(() => NavigationGeometry(tiles, eye, range, triangles));
        }
        DrawNavZones(eye);
    }

    private static (List<DebugLine> Lines, List<DebugTriangle> Fills) NavigationGeometry(NavShown[] tiles, Vector3 eye, float range, bool triangles)
    {
        var lines = new List<DebugLine>(); var fills = new List<DebugTriangle>();
        // Nearest tiles first: a budget of lines drops the far ones' triangle edges, then their outlines.
        foreach (var shown in tiles.OrderBy(t => Vector2.DistanceSquared(new(eye.X, eye.Y), new(t.Tile.Minimum.X + NavTile.Size / 2, t.Tile.Minimum.Y + NavTile.Size / 2))))
        {
            var tile = shown.Tile;
            float dx = MathF.Max(MathF.Max(tile.Minimum.X - eye.X, eye.X - tile.Maximum.X), 0), dy = MathF.Max(MathF.Max(tile.Minimum.Y - eye.Y, eye.Y - tile.Maximum.Y), 0);
            if (dx * dx + dy * dy > range * range) continue;
            var shape = Shape(tile);
            fills.AddRange(shape.Fills);
            if (lines.Count + shape.Outline.Length < MaximumNavigationLines) lines.AddRange(shape.Outline);
            lines.AddRange(shape.Links);
            if (triangles && lines.Count + shape.Inner.Length < MaximumNavigationLines * 3 / 4) lines.AddRange(shape.Inner);
            if (shown.Changed)
            {
                // A tile the project changes: its square, at the height of what it holds.
                float up = tile.Vertices.Length > 0 ? tile.Vertices.Average(v => v.Z) + NavigationLift : eye.Z;
                var corners = new[] { new Vector3(tile.Minimum.X, tile.Minimum.Y, up), new Vector3(tile.Maximum.X, tile.Minimum.Y, up), new Vector3(tile.Maximum.X, tile.Maximum.Y, up), new Vector3(tile.Minimum.X, tile.Maximum.Y, up) };
                for (int i = 0; i < 4; i++) lines.Add(new(Coordinates.GameToView(corners[i]), Coordinates.GameToView(corners[(i + 1) % 4]), new(1f, .6f, .15f, .9f)));
            }
        }
        return (lines, fills);
    }

    // --- Zones -----------------------------------------------------------------------------------------

    public string? SelectedNavZoneId { get; private set; }
    public NavZone? SelectedNavZone => SelectedNavZoneId is { } id ? _navZonePreview is { } preview && preview.Id == id ? preview : Document.NavZones.GetValueOrDefault(id) : null;
    public long NavZoneVersion { get; private set; }
    private NavZone? _navZonePreview;
    private string? _hoverNavZone;

    public void SelectNavZone(string? id)
    {
        if (id is not null && !Document.NavZones.ContainsKey(id)) id = null;
        if (SelectedNavZoneId == id) return;
        SelectedNavZoneId = id; _navZonePreview = null; NavZoneVersion++;
    }

    private static Vector3[] ZoneCorners(NavZone zone)
    {
        var corners = new Vector3[8];
        for (int i = 0; i < 8; i++)
            corners[i] = zone.ToWorld(new((i & 1) == 0 ? -zone.Size.X / 2 : zone.Size.X / 2, (i & 2) == 0 ? -zone.Size.Y / 2 : zone.Size.Y / 2, (i & 4) == 0 ? -zone.Size.Z / 2 : zone.Size.Z / 2));
        return corners;
    }

    private static readonly int[] BoxEdges = [0, 1, 2, 3, 4, 5, 6, 7, 0, 2, 1, 3, 4, 6, 5, 7, 0, 4, 1, 5, 2, 6, 3, 7];
    private static readonly int[] BoxFaces = [0, 1, 3, 0, 3, 2, 4, 6, 7, 4, 7, 5, 0, 4, 5, 0, 5, 1, 2, 3, 7, 2, 7, 6, 0, 2, 6, 0, 6, 4, 1, 5, 7, 1, 7, 3];

    private void DrawNavZones(Vector3 eye)
    {
        if (SelectedNavZoneId is { } selected && !Document.NavZones.ContainsKey(selected)) SelectNavZone(null);
        float reach = (NavigationRange + 200) * (NavigationRange + 200);
        foreach (var stored in Document.NavZones.Values)
        {
            var zone = _navZonePreview is { } preview && preview.Id == stored.Id ? preview : stored;
            if (Vector3.DistanceSquared(zone.Position, eye) > reach) continue;
            bool isSelected = zone.Id == SelectedNavZoneId, hover = zone.Id == _hoverNavZone;
            var color = NavZoneColor(zone.Kind);
            var corners = ZoneCorners(zone);
            var view = corners.Select(Coordinates.GameToView).ToArray();
            var lineColor = isSelected ? SelectedCollision : hover ? HoverOutline : color;
            var lines = isSelected || hover ? _renderer.OverlayLines : _renderer.XrayLines;
            for (int i = 0; i + 1 < BoxEdges.Length; i += 2) lines.Add(new(view[BoxEdges[i]], view[BoxEdges[i + 1]], lineColor));
            // From inside the box its faces would tint the whole view.
            if (zone.Contains(eye)) continue;
            float alpha = isSelected ? .22f : hover ? .18f : .1f;
            for (int i = 0; i + 2 < BoxFaces.Length; i += 3)
                _renderer.OverlayFills.Add(new(view[BoxFaces[i]], view[BoxFaces[i + 1]], view[BoxFaces[i + 2]], Shaded(color, corners[BoxFaces[i]], corners[BoxFaces[i + 1]], corners[BoxFaces[i + 2]], alpha)));
        }
    }

    public string? PickNavZone(Vector2 pixel, Vector2 viewport)
    {
        if (GameRay(pixel, viewport) is not var (origin, direction)) return null;
        string? best = null; float nearest = float.PositiveInfinity;
        foreach (var zone in Document.NavZones.Values)
        {
            var o = zone.ToLocal(origin); var d = zone.ToLocal(origin + direction) - o;
            if (RayBox(o, d, zone.Size / 2) is { } t && t < nearest) { nearest = t; best = zone.Id; }
        }
        return best;
    }

    // What the cursor is over in the Navigation layer: a zone, else the ground's kind.
    private void UpdateNavigationHover(Vector2? pixel, Vector2 viewport)
    {
        _hoverNavZone = null; HoverLabel = null;
        if (pixel is not { } p || GameRay(p, viewport) is not var (origin, direction)) return;
        if (PickNavZone(p, viewport) is { } id && Document.NavZones.TryGetValue(id, out var zone))
        {
            _hoverNavZone = id;
            HoverLabel = $"{zone.Name} · {NavZoneKindName(zone.Kind)}";
            return;
        }
        if (NavigationHit(origin, direction) is { } hit)
            HoverLabel = Loc.F("{0} · {1} · tile {2}; {3}{4}", NavAreaName(hit.Area), NavigationAgent == NavAgent.Vehicle ? Loc.T("vehicles") : Loc.T("people"), hit.Key.X, hit.Key.Y, hit.Changed ? Loc.T(" · changed by the project") : "");
    }

    public static string NavZoneKindName(NavZoneKind kind) => kind switch
    {
        NavZoneKind.Rebuild => Loc.T("Rebuild from collision"), NavZoneKind.Block => Loc.T("No navigation"), NavZoneKind.Walkable => Loc.T("Walkable floor"), _ => Loc.T("Kind of ground")
    };

    // The shown navigation triangle a ray hits first.
    public (NavTileKey Key, NavArea Area, Vector3 Point, bool Changed)? NavigationHit(Vector3 origin, Vector3 direction)
    {
        (NavTileKey, NavArea, Vector3, bool)? best = null; float nearest = float.PositiveInfinity;
        foreach (var shown in _navShown)
        {
            var tile = shown.Tile;
            if (RayBox(origin - (tile.Minimum + tile.Maximum) / 2, direction, (tile.Maximum - tile.Minimum) / 2 + new Vector3(.5f)) is null && !Inside(origin, tile)) continue;
            for (int i = 0; i < tile.GroundCount; i++)
            {
                var poly = tile.Polys[i];
                var a = tile.Vertices[poly.A]; var e1 = tile.Vertices[poly.B] - a; var e2 = tile.Vertices[poly.C] - a;
                var h = Vector3.Cross(direction, e2); float det = Vector3.Dot(e1, h);
                if (MathF.Abs(det) < 1e-9f) continue;
                var s = origin - a; float u = Vector3.Dot(s, h) / det; if (u < 0 || u > 1) continue;
                var q = Vector3.Cross(s, e1); float w = Vector3.Dot(direction, q) / det; if (w < 0 || u + w > 1) continue;
                float t = Vector3.Dot(e2, q) / det;
                if (t > 0 && t < nearest) { nearest = t; best = (shown.Key, poly.Area, origin + direction * t, shown.Changed); }
            }
        }
        return best;
        static bool Inside(Vector3 p, NavTile tile) => p.X >= tile.Minimum.X && p.X <= tile.Maximum.X && p.Y >= tile.Minimum.Y && p.Y <= tile.Maximum.Y;
    }

    // A zone on the surface under a point: Rebuild and Area boxes reach below it (the mesh they act
    // on is there), a walkable floor is the box's own.
    public string? AddNavZoneAt(NavZoneKind kind, Vector3 gamePosition)
    {
        var zone = NewNavZoneAt(kind, gamePosition);
        string? id = null;
        if (Apply(() => id = Document.AddNavZone(zone))) { SelectNavZone(id); Status = Loc.F("{0} added: move, turn and resize the box with the gizmo (2 / 3 / 4); the navigation follows.", zone.Name); }
        return id;
    }

    // The zone a kind starts as on a surface point (not added yet).
    public NavZone NewNavZoneAt(NavZoneKind kind, Vector3 gamePosition)
    {
        var size = kind switch { NavZoneKind.Rebuild => new Vector3(12, 12, 6), NavZoneKind.Block => new Vector3(4, 4, 3), NavZoneKind.Walkable => new Vector3(4, 4, 2.4f), _ => new Vector3(6, 6, 3) };
        float sink = kind == NavZoneKind.Walkable ? 0 : .9f;
        string name = kind switch { NavZoneKind.Rebuild => Loc.T("Rebuilt navigation"), NavZoneKind.Block => Loc.T("Blocked navigation"), NavZoneKind.Walkable => Loc.T("Walkable floor"), _ => Loc.T("Kind of ground") };
        var used = Document.NavZones.Values.Select(z => z.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string unique = name;
        for (int i = 2; used.Contains(unique); i++) unique = $"{name} {i}";
        return new NavZone(NavZone.NewId(), unique, kind, gamePosition + new Vector3(0, 0, size.Z / 2 - sink), size, 0) { Area = kind == NavZoneKind.Area ? NavArea.Pavement : NavArea.Regular };
    }

    public string? AddNavZone(NavZone zone)
    {
        string? id = null;
        if (Apply(() => id = Document.AddNavZone(zone))) SelectNavZone(id);
        return id;
    }

    public bool UpdateNavZone(NavZone zone, string? name = null)
    {
        name ??= Loc.T("Edit navigation zone");
        try { zone = zone.Validated(); }
        catch (InvalidDataException ex) { Error = ex.Message; return false; }
        bool done = Apply(() => Document.UpdateNavZone(zone, name));
        if (done) NavZoneVersion++;
        return done;
    }

    public bool DeleteNavZones(IEnumerable<string> ids)
    {
        var list = ids.Where(Document.NavZones.ContainsKey).ToArray();
        if (list.Length == 0) return false;
        bool done = Apply(() => Document.RemoveNavZones(list, list.Length == 1 ? Loc.T("Delete navigation zone") : Loc.T("Delete navigation zones")));
        if (done) { if (SelectedNavZoneId is { } id && list.Contains(id)) SelectNavZone(null); NavZoneVersion++; Status = Loc.T("Navigation zone deleted: the game's navigation is back where nothing else changes it."); }
        return done;
    }

    public void FrameNavZone(string id)
    {
        if (!Document.NavZones.TryGetValue(id, out var zone)) return;
        Camera.Frame(Bounds3.From(ZoneCorners(zone).Select(Coordinates.GameToView)));
        _nextPlan = 0;
    }

    // A rebuild zone around each place where the project changed what agents stand on or bump
    // into: its collisions, the game collision it moved or deleted, its roads, the ground it
    // sculpted or cut. Places already inside a rebuild zone are left alone.
    public int AddNavZonesForChanges()
    {
        var changes = Document.Project.Changes;
        var boxes = new List<(Vector3 Low, Vector3 High)>();
        void Around(PlacementTransform actor, ImmutableArray<CollisionShape> shapes, ulong cookedSector)
        {
            var matrix = actor.GameMatrix;
            Vector3 low = new(float.MaxValue), high = new(float.MinValue);
            foreach (var shape in shapes)
            {
                var model = Matrix4x4.CreateFromQuaternion(shape.Rotation) * Matrix4x4.CreateTranslation(shape.Position) * matrix;
                Vector3 centre = Vector3.Zero, half = shape.HalfExtents;
                if (shape.IsMesh)
                {
                    if (Index?.CollisionMesh(cookedSector, shape.MeshHash) is not { Vertices.Length: > 0 } mesh) { half = new(2); }
                    else
                    {
                        Vector3 meshLow = mesh.Vertices[0], meshHigh = mesh.Vertices[0];
                        foreach (var v in mesh.Vertices) { meshLow = Vector3.Min(meshLow, v); meshHigh = Vector3.Max(meshHigh, v); }
                        centre = (meshLow + meshHigh) / 2; half = (meshHigh - meshLow) / 2;
                    }
                }
                for (int i = 0; i < 8; i++)
                {
                    var p = Vector3.Transform(centre + new Vector3((i & 1) == 0 ? -half.X : half.X, (i & 2) == 0 ? -half.Y : half.Y, (i & 4) == 0 ? -half.Z : half.Z), model);
                    low = Vector3.Min(low, p); high = Vector3.Max(high, p);
                }
            }
            if (low.X > high.X) return;
            // Down to the ground it stands over (a raised floor: the ground under it is to be made again too).
            foreach (var (x, y) in new[] { (low.X, low.Y), (high.X, low.Y), (low.X, high.Y), (high.X, high.Y), ((low.X + high.X) / 2, (low.Y + high.Y) / 2) })
                if (Terrain?.HeightAt(new(x, y)) is { } ground && ground < low.Z && low.Z - ground < 30) low.Z = ground;
            boxes.Add((low, high));
        }
        foreach (var collision in changes.Collisions.Values) Around(collision.Transform, collision.Shapes, collision.CookedSector);
        foreach (var (id, edit) in changes.Modified)
        {
            if (!NodeFamilies.IsCollision(edit.Source.NodeType) || Document.TryGetObject(id) is not { Original: { Collision: { } record } original }) continue;
            Around(original.Transform, record.Shapes, record.CookedSector);
            if (!edit.Deleted && edit.Transform is { } moved) Around(moved, record.Shapes, record.CookedSector);
        }
        foreach (var road in _roadMeshes.Values)
            if (!road.Road.IsCable)
                foreach (var (_, mesh, origin, frames) in road.Segments) Around(PlacementTransform.Identity with { Position = origin }, RoadShapes(mesh, frames), 0);
        foreach (var data in changes.Terrain.Values)
        {
            TerrainCellEdit edit;
            try { edit = data.Read(); } catch (Exception ex) when (ex is FormatException or InvalidDataException or EndOfStreamException) { continue; }
            var corner = edit.Cell.Minimum;
            Vector3 low = new(float.MaxValue), high = new(float.MinValue);
            void Sample(float x, float y)
            {
                float up = Terrain?.HeightAt(new(x, y)) ?? Coordinates.ViewToGame(Camera.Eye).Z;
                low = Vector3.Min(low, new(x, y, up)); high = Vector3.Max(high, new(x, y, up));
            }
            if (edit.Height is { } heights)
                for (int j = 0; j < TerrainBase.Samples; j++)
                    for (int i = 0; i < TerrainBase.Samples; i++)
                        if (MathF.Abs(heights[TerrainBase.Index(i, j)]) > .05f) Sample(corner.X + i * TerrainBase.Step, corner.Y + j * TerrainBase.Step);
            if (edit.Holes is { } holes)
                for (int j = 0; j < TerrainBase.Quads; j++)
                    for (int i = 0; i < TerrainBase.Quads; i++)
                        if (holes[j * TerrainBase.Quads + i]) { Sample(corner.X + i, corner.Y + j); Sample(corner.X + i + 1, corner.Y + j + 1); }
            if (low.X <= high.X) boxes.Add((low, high));
        }
        // Room around each place (a vehicle's width, an agent's height), then those that meet become one.
        for (int i = 0; i < boxes.Count; i++) boxes[i] = (boxes[i].Low - new Vector3(2.5f, 2.5f, 1.2f), boxes[i].High + new Vector3(2.5f, 2.5f, 2.5f));
        for (bool merged = true; merged;)
        {
            merged = false;
            for (int i = 0; i < boxes.Count && !merged; i++)
                for (int j = i + 1; j < boxes.Count; j++)
                {
                    var (a, b) = (boxes[i], boxes[j]);
                    if (a.Low.X > b.High.X || b.Low.X > a.High.X || a.Low.Y > b.High.Y || b.Low.Y > a.High.Y || a.Low.Z > b.High.Z || b.Low.Z > a.High.Z) continue;
                    boxes[i] = (Vector3.Min(a.Low, b.Low), Vector3.Max(a.High, b.High)); boxes.RemoveAt(j); merged = true; break;
                }
        }
        var rebuilt = Document.NavZones.Values.Where(z => z.Kind == NavZoneKind.Rebuild && z.Agents == NavAgents.Both).ToArray();
        bool Covered((Vector3 Low, Vector3 High) box) => rebuilt.Any(z => Enumerable.Range(0, 8).All(i =>
            z.Contains(new((i & 1) == 0 ? box.Low.X + 2 : box.High.X - 2, (i & 2) == 0 ? box.Low.Y + 2 : box.High.Y - 2, (i & 4) == 0 ? box.Low.Z + 1 : box.High.Z - 2))));
        var zones = new List<NavZone>(); int number = Document.NavZones.Count;
        foreach (var box in boxes.Where(b => !Covered(b)).Take(128))
            zones.Add(new NavZone(NavZone.NewId(), Loc.F("Rebuilt navigation {0}", ++number), NavZoneKind.Rebuild, (box.Low + box.High) / 2, box.High - box.Low, 0));
        if (zones.Count == 0)
        {
            Status = boxes.Count == 0 ? Loc.T("Nothing in this project changes what characters stand on or bump into: no zone is needed.") : Loc.T("Every changed place is already inside a rebuild zone.");
            return 0;
        }
        IReadOnlyList<string> ids = [];
        if (Apply(() => ids = Document.AddNavZones(zones, Loc.T("Add navigation zones"))))
        {
            NavZoneVersion++;
            Status = Loc.F("{0} rebuild zone{1} added around what the project changed; their navigation is being worked out.", ids.Count, ids.Count == 1 ? "" : "s");
        }
        return ids.Count;
    }

    // --- Gizmo on the selected zone (move, turn about the vertical, resize) -----------------------------

    public Matrix4x4? NavZoneGizmo()
        => SelectedNavZone is { } zone ? new PlacementTransform(zone.Position, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, zone.Yaw * MathF.PI / 180), zone.Size).ViewMatrix : null;

    public void PreviewNavZoneGizmo(Matrix4x4 view)
    {
        if (SelectedNavZoneId is not { } id || !Document.NavZones.TryGetValue(id, out var stored)) return;
        PlacementTransform t;
        try { t = PlacementTransform.FromViewMatrix(view); }
        catch (InvalidDataException) { return; }
        var q = t.Rotation;
        float yaw = MathF.Atan2(2 * (q.W * q.Z + q.X * q.Y), 1 - 2 * (q.Y * q.Y + q.Z * q.Z)) * 180 / MathF.PI;
        try { _navZonePreview = (stored with { Position = t.Position, Size = Vector3.Abs(t.Scale), Yaw = yaw }).Validated(); }
        catch (InvalidDataException) { }
    }

    public void CommitNavZonePreview()
    {
        if (_navZonePreview is not { } preview) return;
        _navZonePreview = null;
        UpdateNavZone(preview, Loc.T("Move navigation zone"));
    }

    // --- Working the tiles out ----------------------------------------------------------------------

    private sealed record NavJob(NavTileKey Key, NavTile? Original, float MinimumUp, float MaximumUp, NavZone[] Zones, string Signature);
    private sealed record NavBakeResult(Dictionary<string, NavTileData?> Tiles, Dictionary<string, string> Unchanged, List<string> Errors, int Rebuilt, double Seconds);

    private readonly Dictionary<string, string> _navUnchanged = new(StringComparer.Ordinal);
    private readonly HashSet<string> _navForced = new(StringComparer.Ordinal);
    private Task<NavBakeResult>? _navBake;
    private (long Revision, int Loaded, int Forced) _navChecked = (-1, -1, -1);
    private int _navForceVersion;
    public bool NavigationBusy => _navBake is not null;
    // The tiles follow the zones: the game's blocks are read and nothing is left to work out.
    public bool NavigationSettled => _navBake is null && _navPending.IsEmpty && _navChecked == (Document.Revision, Volatile.Read(ref _navVersion), _navForceVersion);

    // The tiles at a place of a mesh: as the project leaves them, and as the game has them.
    public async Task<IReadOnlyList<(NavTileKey Key, NavTile Now, NavTile? Game, bool Changed)>> NavigationTilesAsync(NavAgent agent, int x, int y)
    {
        var index = Index ?? throw new InvalidOperationException("Open the game first.");
        int blockX = NavTile.Block(x), blockY = NavTile.Block(y);
        if (!_navBlocks.TryGetValue((agent, blockX, blockY), out var block))
        {
            block = await Task.Run(() => GameNavigation.Read(index, agent, blockX, blockY));
            _navBlocks[(agent, blockX, blockY)] = block;
            Interlocked.Increment(ref _navVersion);
        }
        var tiles = new List<(NavTileKey, NavTile, NavTile?, bool)>();
        var baked = Document.NavTiles;
        foreach (var tile in block.Tiles)
        {
            if (tile.Key.X != x || tile.Key.Y != y) continue;
            if (baked.TryGetValue(tile.Key.ToString(), out var data)) tiles.Add((tile.Key, Decoded(data), tile.Tile, true)); else tiles.Add((tile.Key, tile.Tile, tile.Tile, false));
        }
        var first = new NavTileKey(agent, x, y, 0);
        if (tiles.Count == 0 && baked.TryGetValue(first.ToString(), out var made)) tiles.Add((first, Decoded(made), null, true));
        return tiles;
    }
    public int NavigationWaiting { get; private set; }
    public string? NavigationError { get; private set; }
    public long NavigationBakeVersion { get; private set; }

    // The tile keys the zones touch: each of a zone's meshes, each tile under it, each tile the
    // game keeps at that place (one where it has none). Null while a block is still being read.
    private List<(NavTileKey Key, NavBlockTile? Game, NavBlock Block)>? NavigationKeys(IEnumerable<NavZone> zones)
    {
        var keys = new Dictionary<string, (NavTileKey, NavBlockTile?, NavBlock)>(StringComparer.Ordinal);
        bool complete = true;
        foreach (var zone in zones)
            foreach (var agent in new[] { NavAgent.Human, NavAgent.Vehicle })
            {
                if (!zone.For(agent)) continue;
                foreach (var (x, y) in zone.Tiles())
                {
                    if (NavBlockAt(agent, NavTile.Block(x), NavTile.Block(y)) is not { } block) { complete = false; continue; }
                    bool any = false;
                    foreach (var tile in block.Tiles)
                        if (tile.Key.X == x && tile.Key.Y == y) { keys[tile.Key.ToString()] = (tile.Key, tile, block); any = true; }
                    if (!any) { var key = new NavTileKey(agent, x, y, 0); keys[key.ToString()] = (key, null, block); }
                }
            }
        return complete ? [.. keys.Values] : null;
    }

    // Rebuilds from the collision again, as the world is now: one zone's tiles, or every zone's.
    public int RebuildNavigation(string? zoneId = null)
    {
        var zones = zoneId is null ? Document.NavZones.Values.ToArray() : Document.NavZones.TryGetValue(zoneId, out var one) ? [one] : [];
        if (NavigationKeys(zones) is not { } keys) { Status = Loc.T("The game's navigation is still being read here: try again in a moment."); return 0; }
        foreach (var (key, _, _) in keys) { _navForced.Add(key.ToString()); _navUnchanged.Remove(key.ToString()); }
        _navForceVersion++;
        Status = keys.Count == 0 ? Loc.T("No navigation zone to rebuild: add one first.") : Loc.F("Rebuilding the navigation of {0} tile{1}...", keys.Count, keys.Count == 1 ? "" : "s");
        return keys.Count;
    }

    private void UpdateNavigation(double now)
    {
        if (_navBake is { IsCompleted: true } done)
        {
            _navBake = null;
            if (done.IsCompletedSuccessfully)
            {
                var result = done.Result;
                foreach (var (key, signature) in result.Unchanged) _navUnchanged[key] = signature;
                if (result.Tiles.Count > 0 && !Document.ReadOnly) Apply(() => Document.SetNavTiles(result.Tiles));
                NavigationError = result.Errors.Count > 0 ? result.Errors[0] : null;
                foreach (var error in result.Errors) NavigationErrors.Enqueue(error);
                if (result.Errors.Count > 0) Status = Loc.F("Navigation: {0}", result.Errors[0]);
                else if (result.Rebuilt > 0) Status = Loc.F("Navigation updated: {0} tile{1} in {2:0.0} s.", result.Rebuilt, result.Rebuilt == 1 ? "" : "s", result.Seconds);
                NavigationBakeVersion++;
            }
            else { NavigationError = done.Exception?.GetBaseException().Message; if (NavigationError is { } error) Status = Loc.F("Navigation: {0}", error); }
            _navChecked = (-1, -1, -1);
        }
        if (_navBake is not null || Index is not { } index || Document.ReadOnly) return;
        var state = (Document.Revision, Volatile.Read(ref _navVersion), _navForceVersion);
        if (state == _navChecked) return;
        var zones = Document.NavZones.Values.ToArray();
        var baked = Document.NavTiles;
        if (zones.Length == 0 && baked.Count == 0) { _navChecked = state; NavigationWaiting = 0; return; }
        if (NavigationKeys(zones) is not { } keys) return;   // blocks still loading: checked again when they arrive
        _navChecked = state;
        var jobs = new List<NavJob>(); var restore = new Dictionary<string, NavTileData?>(StringComparer.Ordinal);
        var wanted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, game, block) in keys)
        {
            string name = key.ToString();
            wanted.Add(name);
            var here = NavZones.For(zones, key.Agent, key.X, key.Y);
            string signature = NavZones.Signature(here);
            bool forced = _navForced.Contains(name);
            if (!forced && (baked.TryGetValue(name, out var data) ? data.Source == signature : _navUnchanged.GetValueOrDefault(name) == signature)) continue;
            // A new tile's lattice starts where its block's does (or under the zones, where the game has nothing).
            float low = block.Parts.IsEmpty ? MathF.Floor(here.Min(z => z.Bottom)) - 20 : block.Parts.Min(p => p.Centre.Z - p.HalfHeight);
            float high = block.Parts.IsEmpty ? MathF.Ceiling(here.Max(z => z.Top)) + 20 : block.Parts.Max(p => p.Centre.Z + p.HalfHeight);
            jobs.Add(new(key, game?.Tile, low, high, here, signature));
        }
        // Tiles no zone touches any more go back to the game's.
        foreach (string name in baked.Keys) if (!wanted.Contains(name)) restore[name] = null;
        foreach (string name in _navUnchanged.Keys.Where(k => !wanted.Contains(k)).ToArray()) _navUnchanged.Remove(name);
        _navForced.Clear();
        NavigationWaiting = jobs.Count;
        if (restore.Count > 0) Apply(() => Document.SetNavTiles(restore));
        if (jobs.Count == 0) return;
        // What the collision is gathered from, as it is now (the document's data is immutable).
        var changes = Document.Project.Changes;
        var roads = _roadMeshes.Where(r => !r.Value.Road.IsCable).SelectMany(r => r.Value.Segments.Select(s => (s.Origin, Shapes: RoadShapes(s.Mesh, s.Frames)))).ToArray();
        var shapes = Terrain?.Shapes.ToArray() ?? [];
        var source = _source; var spatial = Spatial; var cancellation = _shutdown.Token;
        _navBake = Task.Run(() => BakeNavigation(jobs, index, source, spatial, changes, roads, shapes, cancellation));
    }

    private static NavBakeResult BakeNavigation(List<NavJob> jobs, GameArchiveIndex index, CachedStreamingSource? source, SectorSpatialIndex? spatial, ChangeSet changes,
        (Vector3 Origin, ImmutableArray<CollisionShape> Shapes)[] roads, TerrainShape[] shapes, CancellationToken cancellation)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var result = new NavBakeResult(new(StringComparer.Ordinal), new(StringComparer.Ordinal), [], 0, 0);
        var mesher = new RecastMesher();
        var sectors = new Dictionary<ulong, SectorSnapshot?>();
        TerrainSculptor? sculptor = null;
        int rebuilt = 0;
        foreach (var job in jobs)
        {
            cancellation.ThrowIfCancellationRequested();
            string name = job.Key.ToString();
            try
            {
                var agent = NavAgentSettings.Of(job.Key.Agent);
                var tile = NavPatcher.Patch(new(job.Key.X, job.Key.Y, agent, job.Original, job.MinimumUp, job.MaximumUp, job.Zones), mesher, (low, high) =>
                {
                    var builder = new NavCollisionBuilder(low, high, job.Key.Agent, index.CollisionMesh);
                    GatherGameCollision(builder, low, high, source, spatial, changes, sectors, cancellation);
                    foreach (var collision in changes.Collisions.Values) builder.Add(collision.Transform, collision.Shapes, collision.CookedSector, NavArea.Regular);
                    foreach (var (origin, roadShapes) in roads) builder.Add(PlacementTransform.Identity with { Position = origin }, roadShapes, 0, NavArea.Road);
                    sculptor ??= NavigationTerrain(index, changes, shapes);
                    sculptor.Load(TerrainCell.Covering(new((low.X + high.X) / 2, (low.Y + high.Y) / 2), new Vector2(high.X - low.X, high.Y - low.Y).Length() / 2 + 1), cancellation);
                    builder.AddGround(p => sculptor.IsHole(p) ? null : sculptor.HeightAt(p));
                    return builder.Build();
                });
                if (tile is null) result.Unchanged[name] = job.Signature;
                else { result.Tiles[name] = NavTileData.From(tile, job.Signature); rebuilt++; }
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                result.Errors.Add(Loc.F("tile {0}; {1}: {2}", job.Key.X, job.Key.Y, ex.Message));
                result.Unchanged[name] = job.Signature;
            }
        }
        return result with { Rebuilt = rebuilt, Seconds = watch.Elapsed.TotalSeconds };
    }

    // The game's terrain with the project's sculpting and the ground its roads shape.
    private static TerrainSculptor NavigationTerrain(GameArchiveIndex index, ChangeSet changes, TerrainShape[] shapes)
    {
        var sculptor = new TerrainSculptor(new ArchiveTerrainSource(index));
        sculptor.SetCommitted(changes.Terrain ?? ImmutableDictionary<string, TerrainCellData>.Empty);
        if (shapes.Length > 0) sculptor.SetShapes(shapes);
        return sculptor;
    }

    // The game's collision actors that can reach into a box, with what the project did to them
    // (moved, deleted, shapes switched off), in the game's default state of its quest variants.
    private static void GatherGameCollision(NavCollisionBuilder builder, Vector3 low, Vector3 high, CachedStreamingSource? source, SectorSpatialIndex? spatial, ChangeSet changes,
        Dictionary<ulong, SectorSnapshot?> sectors, CancellationToken cancellation)
    {
        if (source is null || spatial is null) return;
        var centre = (low + high) / 2; float radius = (high - low).Length() / 2;
        foreach (var descriptor in spatial.Query(centre, radius, 4096, NeighborhoodPolicy.SupportsRuntime).Candidates)
        {
            var box = descriptor.GameBounds;
            if (box.Min.X > high.X || box.Max.X < low.X || box.Min.Y > high.Y || box.Max.Y < low.Y || box.Min.Z > high.Z || box.Max.Z < low.Z) continue;
            if (!sectors.TryGetValue(descriptor.Sector.Hash, out var sector))
            {
                try { sector = NeighborhoodPolicy.Variant(source.ReadSectorAsync(descriptor.Sector.Hash, 256L << 20, cancellation).GetAwaiter().GetResult(), descriptor, VariantSelection.Default); }
                catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException) { sector = null; }
                sectors[descriptor.Sector.Hash] = sector;
            }
            if (sector is null || sector.CollisionActors.IsDefaultOrEmpty) continue;
            foreach (var actor in sector.CollisionActors)
            {
                changes.Modified.TryGetValue(ActorId(sector, actor), out var edit);
                if (edit?.Deleted == true) continue;
                var transform = edit?.Transform ?? actor.Transform;
                // A cooked mesh's reach is only known once decoded: actors far away are not asked for theirs.
                var p = transform.Position;
                float away = MathF.Max(MathF.Max(MathF.Max(low.X - p.X, p.X - high.X), MathF.Max(low.Y - p.Y, p.Y - high.Y)), MathF.Max(low.Z - p.Z, p.Z - high.Z));
                if (away > 400) continue;
                builder.Add(transform, actor.Shapes, actor.CookedSector, NavArea.Regular, edit?.DisabledShapes ?? default);
            }
        }
    }
}
