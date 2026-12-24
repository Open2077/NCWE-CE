// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using System.Text.RegularExpressions;
using NCWE.Core;
using NCWE.Formats;
using NCWE.Render;

namespace NCWE.Studio.Session;

// Pulling a wall that already stands (WallPull): with the mode on, a wall of a kit is dragged along
// its normal; the walls that end at it, the floor and the ceiling follow with whole pieces, and what
// is in or on it (doors, windows, pictures) goes along. One undo step.
internal sealed partial class StudioSession
{
    // How far from the wall others are read (metres).
    private const float PullReach = 60;

    private sealed class WallDrag
    {
        public required string Id;
        public required Vector3 From;           // the point taken hold of
        public required Vector3 Normal;
        public required List<WallPull.Wall> Walls;
        // Those of its floor, with what stands on them; how high that floor is, and its walls.
        public required HashSet<string> Floor;
        public float Level, Top;
        public required List<IReadOnlyList<KitPiece>> Kits;
        public required List<WallPull.Tile> Tiles;
        public required List<IReadOnlyList<KitPiece>> TileKits;
        public WallPull.Plan? Plan;
        public Dictionary<string, PlacementTransform> Moves = [];
        public HashSet<string> Dropped = [];
        public List<(MeshReference Mesh, PlacementTransform At, string Like)> Pieces = [];
        public string? Locked;
        // What stands where the wall goes: it stays, half in it.
        public List<string> InWay = [];
        public float Want;
    }

    private static readonly Regex TilePiece = new(@"^(?<stem>.*_(?<kind>floor|ceiling))_l(?<l>\d+)(_w(?<w>\d+))?(?<look>(_[a-z]{1,2})?)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private readonly Dictionary<string, WallKit?> _wallKits = new(StringComparer.OrdinalIgnoreCase);
    // The user's own pieces changed: what they are part of is read again.
    public void ForgetKits() { _wallKits.Clear(); _tileKits.Clear(); _kitPath = null; _nextPlan = 0; }
    // A mesh of the game, or one the user imported.
    public ArchiveResource? Resource(string path)
    {
        ulong hash = WolvenKit.Common.FNV1A.FNV1A64HashAlgorithm.HashString(path);
        return Index?.Find(hash) ?? (CustomMeshes.ByHash(hash) is { } own ? new(own.Hash, own.MeshPath, "custom", own.Vertices) : null);
    }
    private readonly Dictionary<string, IReadOnlyList<KitPiece>> _tileKits = new(StringComparer.OrdinalIgnoreCase);
    private string? _pullHover;
    private WallDrag? _pull;

    public bool PullArmed { get; private set; }
    public bool Pulling => _pull is not null;
    // For the test pipe and the automation.
    public (float Distance, int Moved, int Dropped, int Added)? PullState => _pull is { Plan: { } plan } p ? (plan.Distance, p.Moves.Count, p.Dropped.Count, p.Pieces.Count) : null;

    public void SetPullArmed(bool on)
    {
        if (PullArmed == on) return;
        CancelPull(); PullArmed = on; _pullHover = null; _nextPlan = 0;
        if (on) { SetFloorArmed(false); Select(null, recordHistory: false); }
        Status = on ? Loc.T("Pull walls: drag a wall of a kit; the walls beside it, the floor and the ceiling follow. Esc: done.") : Loc.T("Pulling walls ended.");
    }

    // A wall piece as its kit names it: a straight upright run, whatever its scale, whose mesh is loaded.
    private (KitPiece Piece, RoomPlan.Wall Wall)? StraightWall(AuthoredPlacement item)
    {
        if (WallPull.Check(item.Mesh.Path, item.Transform) != WallPull.Refusal.None || BuildCatalog.RunLength(item.Mesh.Path) is not { } length) return null;
        return WallsOf([new(item.Mesh, length, 0)]) is [var one] ? one : null;
    }

    // The kit of a wall, by its family (the name without its length).
    private WallKit? KitFor(string path)
    {
        string family = LengthToken.Replace(path, "_l#");
        if (!_wallKits.TryGetValue(family, out var kit)) _wallKits[family] = kit = KitOf(path);
        return kit;
    }

    // A floor or ceiling tile and its size in metres: from the catalog, or as its name says.
    private static (bool Floor, float Length, float Width)? TileSize(string path)
    {
        if (BuildCatalog.Of(path) is { Piece: { Kind: not BuildCatalog.Kind.Wall } tile }) return (tile.Kind == BuildCatalog.Kind.Floor, tile.Length, tile.Width);
        if (TilePiece.Match(Path.GetFileNameWithoutExtension(path)) is not { Success: true } name) return null;
        float length = int.Parse(name.Groups["l"].Value) / 100f;
        return (name.Groups["kind"].Value.Equals("floor", StringComparison.OrdinalIgnoreCase), length, name.Groups["w"].Success ? int.Parse(name.Groups["w"].Value) / 100f : length);
    }

    private IReadOnlyList<KitPiece> TileKitFor(string path)
    {
        if (Index is not null && BuildCatalog.Of(path) is { Style: { Kind: not BuildCatalog.Kind.Wall } look2 })
        {
            if (!_tileKits.TryGetValue(look2.Key, out var known))
                _tileKits[look2.Key] = known = [.. look2.Pieces.Select(p => (Piece: p, Mesh: Resource(p.Path))).Where(p => p.Mesh is not null)
                    .Select(p => new KitPiece(new(p.Mesh!.Hash, p.Mesh.Path), (int)p.Piece.Length, (int)p.Piece.Width))];
            return known;
        }
        string name = Path.GetFileNameWithoutExtension(path), folder = path[..(path.LastIndexOf('\\') + 1)];
        if (TilePiece.Match(name) is not { Success: true } tile || Index is not { } index) return [];
        string stem = tile.Groups["stem"].Value, look = tile.Groups["look"].Value, key = folder + stem + "|" + look;
        if (_tileKits.TryGetValue(key, out var kit)) return kit;
        return _tileKits[key] = TilesOf(index.Meshes.Where(m => m.Path.StartsWith(folder, StringComparison.OrdinalIgnoreCase) && m.Path.LastIndexOf('\\') == folder.Length - 1)
            .Select(m => (Path.GetFileNameWithoutExtension(m.Path), new MeshReference(m.Hash, m.Path)))
            .Where(m => TilePiece.Match(m.Item1) is { Success: true } t && string.Equals(t.Groups["look"].Value, look, StringComparison.OrdinalIgnoreCase)), stem);
    }

    // The meshes a pull of the wall under the cursor may need, for the streamer.
    private IEnumerable<ScenePlacement> PullMeshes()
    {
        if ((_pull?.Id ?? _pullHover ?? (Picked is { Kind: not StructureKind.Opening } taken ? taken.Walls[0] : null)) is not { } id || !Document.Project.Changes.Added.TryGetValue(id, out var wall)) return [];
        var at = PlacementTransform.Identity with { Position = wall.Transform.Position };
        var near = Document.Project.Changes.Added.Values.Where(a => Vector3.Distance(a.Transform.Position, at.Position) < PullReach).Select(a => a.Mesh.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return near.Where(p => BuildCatalog.RunLength(p) is not null).SelectMany(p => KitFor(p)?.Walls ?? []).Concat(near.SelectMany(TileKitFor)).DistinctBy(p => p.Mesh.Hash)
            .Select((piece, i) => new ScenePlacement($"{BuildGhostId}pull{i}", "", piece.Mesh, at, null, false, false, null)).ToArray();
    }

    // The wall a pull would take: the one under the cursor, or the one the door or window there is in.
    private (string Id, Vector3 Point)? PullTarget(Vector2 pixel, Vector2 viewport)
    {
        if (_renderer.RenderedWorldCamera is not { } frame) return null;
        var ray = ScenePicking.ViewRay(pixel, viewport, frame.View, frame.Projection);
        if (NearestDrawn(ray, frame) is not { } hit) return null;
        string id = Document.WallOf(hit.Item.Id) ?? hit.Item.Id;
        return Document.Project.Changes.Added.TryGetValue(id, out var item) && StraightWall(item) is not null ? (id, Coordinates.ViewToGame(ray.Origin + frame.Origin + ray.Direction * hit.Distance)) : null;
    }

    public void UpdatePullHover(Vector2? pixel, Vector2 viewport)
    {
        if (Pulling) return;
        var id = pixel is { } at ? PullTarget(at, viewport)?.Id : null;
        if (id == _pullHover) return;
        _pullHover = id; if (id is not null) _nextPlan = 0;
    }

    // The button went down on a wall and the cursor moves.
    public bool BeginPull(Vector2 pixel, Vector2 viewport)
    {
        if (!PullArmed) return false;
        if (PullTarget(pixel, viewport) is not { } target) { Status = Loc.T("Take hold of a straight wall of the project made of a building kit's pieces."); return false; }
        return BeginPull(target.Id, target.Point);
    }

    private bool BeginPull(string id, Vector3 from)
    {
        CancelPull();
        if (!Document.Project.Changes.Added.TryGetValue(id, out var pulled) || StraightWall(pulled) is null) return false;
        var walls = new List<WallPull.Wall>(); var kits = new List<IReadOnlyList<KitPiece>>(); var kitOf = new Dictionary<WallKit, int>(ReferenceEqualityComparer.Instance);
        var tiles = new List<WallPull.Tile>(); var tileKits = new List<IReadOnlyList<KitPiece>>();
        foreach (var item in Document.Project.Changes.Added.Values)
        {
            if (Vector3.Distance(item.Transform.Position, pulled.Transform.Position) > PullReach || !IsShown(item.Id)) continue;
            if (StraightWall(item) is { Wall: var wall })
            {
                int kit = -1;
                if (KitFor(item.Mesh.Path) is { } own && !kitOf.TryGetValue(own, out kit)) { kitOf[own] = kit = kits.Count; kits.Add([.. WallsOf(own.Walls).Select(w => w.Piece)]); }
                if (kit < 0) { kit = kits.Count; kits.Add([]); }
                var box = MeshBox(item.Mesh)!.Value;
                walls.Add(new(item.Id, item.Transform, wall.Length, wall.Start, box.Min.Y, box.Max.Y, kit, MathF.Abs(item.Transform.Scale.X - 1) > .002f || item.MeshEdit is { Ops.IsDefaultOrEmpty: false } || item.Template is not null || IsLocked(item.Id), item.Transform.Position.Z + TallOf(item)));
            }
            else if (TileSize(item.Mesh.Path) is var (_, length, width) && MeshBox(item.Mesh) is { } tile && item.MeshEdit is not { Ops.IsDefaultOrEmpty: false } && !IsLocked(item.Id) && TileKitFor(item.Mesh.Path) is { Count: > 0 } set)
            {
                int kit = tileKits.IndexOf(set); if (kit < 0) { kit = tileKits.Count; tileKits.Add(set); }
                if (MathF.Abs(tile.Size.X - length) < .1f && MathF.Abs(tile.Size.Y - width) < .1f) tiles.Add(new(item.Id, item.Transform, length, width, KitStart(tile.Min.X, length), KitStart(tile.Min.Y, width), kit));
            }
        }
        var beneath = Beneath(pulled.Transform.Position); float level = WallStack.LevelOf(walls, id, beneath); var standing = WallStack.Standing(walls, level, beneath);
        _pull = new() { Id = id, From = from, Floor = standing.Select(w => w.Id).ToHashSet(StringComparer.Ordinal), Level = level, Normal = Vector3.Transform(Vector3.UnitY, pulled.Transform.Rotation), Walls = walls, Kits = kits, Tiles = tiles, TileKits = tileKits };
        _nextPlan = 0; PlanPull(0);
        return true;
    }

    public void UpdatePull(Vector2 pixel, Vector2 viewport)
    {
        if (_pull is not { } pull || _renderer.RenderedWorldCamera is not { } frame) return;
        // The point of the line through the hold, along the normal, nearest to the cursor's ray.
        var ray = ScenePicking.ViewRay(pixel, viewport, frame.View, frame.Projection);
        var direction = Coordinates.ViewToGame(ray.Direction); var from = pull.From - Coordinates.ViewToGame(ray.Origin + frame.Origin);
        float along = Vector3.Dot(pull.Normal, direction), bend = 1 - along * along;
        // Looking straight along the pull: it cannot be told.
        if (bend < .002f) return;
        PlanPull((along * Vector3.Dot(from, direction) - Vector3.Dot(from, pull.Normal)) / bend);
    }

    private void PlanPull(float want)
    {
        if (_pull is not { } pull) return;
        pull.Want = want;
        var sizes = pull.Kits.Select(k => WallsOf(k)).ToArray();
        var plan = WallPull.Pull(pull.Walls, pull.Id, want, [.. sizes.Select(k => (IReadOnlyList<WallPull.Size>)[.. k.Select(s => new WallPull.Size(s.Wall.Length, s.Wall.Start))])], pull.Floor);
        if (plan is null) return;
        pull.Top = pull.Walls.Where(w => plan.Side.Contains(w.Id)).Max(w => w.Top);
        if (pull.Plan is { } shown && shown.Distance == plan.Distance) { DescribePull(want); return; }
        pull.Plan = plan; pull.Dropped = [.. plan.Dropped]; pull.Pieces = [.. plan.Added.Select(p => (sizes[p.Kit][p.Size].Piece.Mesh, p.At, p.Like))]; pull.Moves = [];
        if (plan.Distance != 0)
        {
            foreach (string id in plan.Side.Concat(Carried(pull, plan)))
                if (Document.TryGetObject(id) is { } item) pull.Moves[id] = item.Transform with { Position = item.Transform.Position + plan.Move };
            PullTiles(pull, plan);
        }
        pull.InWay = InTheWay(pull, plan);
        pull.Locked = pull.Moves.Keys.FirstOrDefault(IsLocked);
        _sceneDirty = true; DescribePull(want);
    }

    private void PullTiles(WallDrag pull, WallPull.Plan plan)
    {
        float floor = pull.Level, top = pull.Top;
        foreach (var level in pull.Tiles.GroupBy(t => MathF.Round(t.At.Position.Z * 20)))
        {
            float z = level.First().At.Position.Z;
            // The floor and the ceiling of these walls, not what is over them.
            bool Ours(WallPull.Tile t) => TileSize(Document.Project.Changes.Added[t.Id].Mesh.Path) is (true, _, _)
                ? MathF.Abs(z - floor) < .3f : z > floor + 1.8f && z < top + .6f;
            foreach (var kind in level.Where(Ours).GroupBy(t => TileSize(Document.Project.Changes.Added[t.Id].Mesh.Path)?.Floor))
            {
                var (dropped, laid) = WallPull.Tiles(plan, [.. kind]);
                var pieces = new List<(MeshReference, PlacementTransform, string)>(); bool whole = true;
                foreach (var lay in laid)
                {
                    var set = pull.TileKits[lay.Kit].Select(t => (Tile: t, Box: MeshBox(t.Mesh))).Where(t => t.Box is not null).ToArray();
                    var filled = RoomPlan.Fill(new([], lay.Width, lay.Depth, lay.Corner, plan.Frame.T, plan.Frame.N),
                        [.. set.Select(t => new RoomPlan.Tile(t.Tile.Length, t.Tile.Width, KitStart(t.Box!.Value.Min.X, t.Tile.Length), KitStart(t.Box!.Value.Min.Y, t.Tile.Width)))], lay.Corner.Z, float.PositiveInfinity);
                    whole &= filled.Count > 0; pieces.AddRange(filled.Select(p => (set[p.Index].Tile.Mesh, p.At, lay.Like)));
                }
                // Tiles that cannot be laid again stay as they are.
                if (!whole) continue;
                pull.Dropped.UnionWith(dropped); pull.Pieces.AddRange(pieces);
            }
        }
    }

    // What is in or on the walls that move: doors, windows, pictures, lamps.
    private IEnumerable<string> Carried(WallDrag pull, WallPull.Plan plan)
    {
        var side = plan.Side.ToHashSet(StringComparer.Ordinal); var carried = new HashSet<string>(plan.Side.SelectMany(Document.OpeningPieces), StringComparer.Ordinal);
        var walls = plan.Side.Select(id => Document.Project.Changes.Added[id]).Where(w => _assets.ContainsKey(w.Mesh.Hash))
            .Select(w => ConstructionCut.AsWall(w.Id, _assets[w.Mesh.Hash].Bounds, w.Transform.ViewMatrix)).OfType<ConstructionCut.Wall>().ToArray();
        if (walls.Length == 0) return carried;
        // Only what the walls hide: no cut, no ceiling.
        var on = new ConstructionCut(walls[0].Center, PullReach, 1e6f, 1e6f, walls); var built = pull.Walls.Select(w => w.Id).Concat(pull.Tiles.Select(t => t.Id)).ToHashSet(StringComparer.Ordinal);
        foreach (var item in Document.Project.Changes.Added.Values)
            if (!built.Contains(item.Id) && IsShown(item.Id) && _assets.TryGetValue(item.Mesh.Hash, out var asset) && on.Hides(InstanceBounds.From(asset.Bounds, item.Transform.ViewMatrix))) carried.Add(item.Id);
        foreach (var element in Document.Project.Changes.Elements.Values)
            if (IsShown(element.Id) && on.Hides(new(Coordinates.GameToView(element.Transform.Position + new Vector3(0, 0, .3f)), new(.05f, .15f, .05f)))) carried.Add(element.Id);
        carried.ExceptWith(side);
        return carried;
    }

    private List<string> InTheWay(WallDrag pull, WallPull.Plan plan)
    {
        var found = new List<string>(); if (plan.Distance == 0) return found;
        float near = plan.Near + MathF.Min(plan.Distance, 0), far = plan.Far + MathF.Max(plan.Distance, 0), floor = pull.Level;
        var built = pull.Walls.Select(w => w.Id).Concat(pull.Tiles.Select(t => t.Id)).ToHashSet(StringComparer.Ordinal);
        foreach (var item in Document.Project.Changes.Added.Values)
        {
            if (built.Contains(item.Id) || pull.Moves.ContainsKey(item.Id) || !IsShown(item.Id) || Document.WallOf(item.Id) is not null || !_assets.TryGetValue(item.Mesh.Hash, out var asset)) continue;
            var centre = Coordinates.ViewToGame(InstanceBounds.From(asset.Bounds, item.Transform.ViewMatrix).Center); var at = plan.Frame.Of(centre);
            if (at.X > plan.Left && at.X < plan.Right && at.Y > near && at.Y < far && centre.Z > floor + .02f && centre.Z < floor + 4) found.Add(item.Id);
        }
        return found;
    }

    private void DescribePull(float want)
    {
        if (_pull is not { Plan: { } plan } pull) return;
        string distance = MathF.Abs(plan.Distance).ToString("0.##", System.Globalization.CultureInfo.CurrentCulture);
        Status = pull.Locked is { } locked ? LockedMessage(locked)
            : plan.Distance != 0 && pull.InWay.Count > 0 ? Loc.F("Wall pulled {0} m · {1} objects are in its way and stay where they are", distance, pull.InWay.Count)
            : plan.Distance != 0 ? Loc.F("Wall pulled {0} m · let go: build · Esc: cancel", distance)
            : MathF.Abs(want) > .6f ? Loc.T("The wall cannot go that way: a door, another wall or a piece the kit does not have holds it.") : Loc.T("Drag the wall. Esc: cancel.");
    }

    public void CancelPull() { if (_pull is null) return; _pull = null; _sceneDirty = true; }

    // The button is let go: the walls as shown, one undo step. Returns the distance, 0 when nothing changed.
    public float EndPull()
    {
        if (_pull is not { Plan: { Distance: not 0 } plan } pull) { CancelPull(); return 0; }
        CancelPull();
        if (pull.Locked is { } locked) { Error = LockedMessage(locked); return 0; }
        if (RefuseRemoteLocked(pull.Moves.Keys.Concat(pull.Dropped))) return 0;
        var before = Document.Project.Changes; var boxed = before.Collisions.Values.Select(c => c.AttachedTo).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var added = new List<(AuthoredPlacement, string)>(); var collisions = new List<AuthoredCollision>();
        foreach (var (mesh, at, like) in pull.Pieces)
        {
            // As the piece it goes on from: its materials, look and settings, without what belongs to that one alone.
            var item = before.Added[like] with { Id = EditorDocument.NewObjectId(), Name = Path.GetFileNameWithoutExtension(mesh.Path), Transform = at, MeshEdit = null, Template = null, Replaces = [], NodeReference = "" };
            item = item with { Mesh = mesh with { Appearance = before.Added[like].Mesh.Appearance } };
            added.Add((item, like));
            if (boxed.Contains(like) && MeshBox(mesh) is { } box)
                collisions.Add(new(AuthoredCollision.NewId(), item.Name + " collision", at, [CollisionShape.Box(Vector3.Max(box.Size / 2, new(.02f)), box.Center)]) { AttachedTo = item.Id });
        }
        if (!Apply(() => Document.Reshape(pull.Moves, pull.Dropped, added, collisions, Loc.T("Pull a wall")))) return 0;
        _nextPlan = 0;
        Status = Loc.F("Wall pulled {0} m.", MathF.Abs(plan.Distance).ToString("0.##", System.Globalization.CultureInfo.CurrentCulture));
        return plan.Distance;
    }

    // From a script: the sizes of the kits are loaded first. Null: not a wall that can be pulled.
    public async Task<float?> PullWall(string id, float distance)
    {
        if (!Document.Project.Changes.Added.TryGetValue(id, out var item)) return null;
        string? hover = _pullHover; _pullHover = id; _nextPlan = 0;
        try
        {
            for (int i = 0; i < 60 && (StraightWall(item) is null || PullMeshes().Any(m => MeshBox(m.Mesh!) is null)); i++) { _nextPlan = 0; await Task.Delay(150); }
            if (!BeginPull(id, item.Transform.Position)) return null;
            PlanPull(distance);
            return EndPull();
        }
        finally { _pullHover = hover; }
    }

    // Drawn where it goes instead of where it is.
    private bool PulledAway(string id) => _pull is { Plan.Distance: not 0 } pull && (pull.Moves.ContainsKey(id) || pull.Dropped.Contains(id));

    private void AddPullInstances(List<RenderPlacement> instances)
    {
        if (_pull is not { Plan.Distance: not 0 } pull) return;
        foreach (var (id, at) in pull.Moves)
            if (Document.TryGetObject(id) is { } item && (item.Mesh is not null || item.Element is not null))
            {
                var parts = item.Element is { } element ? ElementParts(element) : default;
                if (item.Mesh is not null || !parts.IsDefaultOrEmpty) AddInstance(instances, id, item.Mesh, at, true, parts: parts);
            }
        for (int i = 0; i < pull.Pieces.Count; i++) AddInstance(instances, $"{BuildGhostId}{i}", pull.Pieces[i].Mesh, pull.Pieces[i].At, true);
    }

    // The wall a drag would take, and the way it goes.
    private void PullOverlay()
    {
        if (!PullArmed && _pull is null || (_pull?.Id ?? _pullHover) is not { } id || !Document.Project.Changes.Added.TryGetValue(id, out var wall) || !_assets.TryGetValue(wall.Mesh.Hash, out var asset)) return;
        var colour = new Vector4(.35f, .85f, 1, .9f); var at = _pull?.Moves.TryGetValue(id, out var moved) == true ? moved : wall.Transform;
        D3DRenderer.AddBox(_renderer.OverlayLines, asset.Bounds, at.ViewMatrix, colour);
        foreach (string stays in _pull?.InWay ?? [])
            if (Document.TryGetObject(stays) is { Mesh: { } mesh } other && _assets.TryGetValue(mesh.Hash, out var shape)) D3DRenderer.AddBox(_renderer.OverlayLines, shape.Bounds, other.Transform.ViewMatrix, new(1, .3f, .25f, 1));
        var centre = Vector3.Transform(asset.Bounds.Center, at.ViewMatrix); var n = Vector3.Normalize(Vector3.TransformNormal(Coordinates.GameToView(Vector3.UnitY), at.ViewMatrix)); var up = Vector3.UnitY * .15f;
        foreach (float way in new[] { 1f, -1 })
        {
            var tip = centre + n * way;
            _renderer.OverlayLines.Add(new(centre, tip, colour)); _renderer.OverlayLines.Add(new(tip, tip - n * way * .25f + up, colour)); _renderer.OverlayLines.Add(new(tip, tip - n * way * .25f - up, colour));
        }
    }
}
