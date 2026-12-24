// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using NCWE.Core;
using NCWE.Core.MeshEditing;
using NCWE.Render;

namespace NCWE.Studio.Session;

// A stair of the project opens the floor over it: every tile of floor and ceiling it goes through, as far
// as someone walking up needs (StairFit). The openings are linked to the stair as a window's are to it.
internal sealed partial class StudioSession
{
    // Reach: the opening as shown, its underside and its upper side.
    private sealed record StairOpening(List<(string Wall, CutBoxOp Cut)> Tiles, RoomPlan.Rect Rect, float From, float To);
    private readonly Dictionary<ulong, StairFit?> _stairFits = [];
    // The stair on the cursor, and what it would open. Null fit: it does not go up.
    private (StairFit? Fit, StairOpening? Opening)? _stairs;

    // Null: not a stair; its fit null: a piece of one that does not go up. False: still loading.
    private bool TryStair(string? path, ulong hash, out StairFit? fit)
    {
        fit = null;
        if (path is null || BuildCatalog.PartOf(path) != BuildCatalog.Part.Stairs) return false;
        if (_stairFits.TryGetValue(hash, out fit)) return true;
        if (!_assets.TryGetValue(hash, out var asset)) return false;
        _stairFits[hash] = fit = StairFit.Of(asset);
        return true;
    }

    // What a stair standing here has to open: flat pieces of the project between a little over its first step and
    // a little over its last one. Null: nothing is over it.
    private StairOpening? FloorsOver(StairFit fit, PlacementTransform at, string? own = null)
    {
        if (Vector3.Transform(Vector3.UnitZ, at.Rotation).Z < .999f || at.Scale is not { X: > 0, Y: > 0, Z: > 0 }) return null;
        float bottom = at.Position.Z + fit.Bottom * at.Scale.Z, top = at.Position.Z + fit.Top * at.Scale.Z;
        var over = new List<(AuthoredPlacement Item, RoomPlan.Rect Rect, float From, float To)>();
        foreach (var item in Document.Project.Changes.Added.Values)
        {
            if (item.Id == own || Vector3.Distance(item.Transform.Position, at.Position) > 60 || !IsShown(item.Id) || IsLocked(item.Id) || Slab(item) is not { } slab || BuildCatalog.PartOf(item.Mesh.Path) == BuildCatalog.Part.Stairs) continue;
            float from = item.Transform.Position.Z + slab.Box.Min.Z * item.Transform.Scale.Z;
            if (from < bottom + StairFit.LeastRise || from > top + .6f) continue;
            var rect = new RoomPlan.Rect(slab.Box.Min.X, slab.Box.Min.Y, slab.Box.Max.X, slab.Box.Max.Y);
            if (StairFit.Overlap(fit.Footprint, at, rect, item.Transform)) over.Add((item, rect, from, slab.Top));
        }
        if (over.Count == 0) return null;
        float low = over.Min(o => o.From);
        if (fit.Opening((low - at.Position.Z) / at.Scale.Z) is not { } open) return null;
        // A hand's breadth beside it: whoever walks up does not scrape the edge.
        open = new(open.X0 - .05f / at.Scale.X, open.Y0 - .05f / at.Scale.Y, open.X1 + .05f / at.Scale.X, open.Y1 + .05f / at.Scale.Y);
        over.RemoveAll(o => !StairFit.Overlap(open, at, o.Rect, o.Item.Transform)); if (over.Count == 0) return null;
        float high = over.Max(o => o.To), a = (low - .1f - at.Position.Z) / at.Scale.Z, b = (high + .1f - at.Position.Z) / at.Scale.Z;
        // In the stair's mesh space, which is the view's: up is Y.
        var cut = new CutBoxOp(Coordinates.GameToView(new Vector3((open.X0 + open.X1) / 2, (open.Y0 + open.Y1) / 2, (a + b) / 2)), Quaternion.Identity, Vector3.Abs(Coordinates.GameToView(new Vector3((open.X1 - open.X0) / 2, (open.Y1 - open.Y0) / 2, (b - a) / 2))), CutJambs);
        return new([.. over.Select(o => (o.Item.Id, OpeningLink.Of("stair", at, cut, at).Cut(at, o.Item.Transform, CutJambs) with { Link = null }))], open, low, high);
    }

    private void UpdateStairs(PlacementTransform at)
    {
        _stairs = null;
        if (_armedMesh is not { } mesh || !TryStair(mesh.Path, mesh.Hash, out var fit)) return;
        _stairs = (fit, fit is null ? null : FloorsOver(fit, at));
        if (fit is null) return;
        Status += " · " + (_stairs.Value.Opening is { } o ? Loc.F("opens the floor above (tiles: {0})", o.Tiles.Count) : Loc.F("rises {0} m, no floor of the project above", Short((fit.Top - fit.Bottom) * at.Scale.Z)));
    }

    // The click with a stair that has a floor over it. False: nothing to open, it is placed as anything else.
    private bool PlaceStairs(PlacementTransform at, out string? id)
    {
        id = null;
        if (_armedMesh is not { } resource || !TryStair(resource.Path, resource.Hash, out var fit) || fit is null) return false;
        string name = CustomMeshes.ByHash(resource.Hash)?.Name ?? Path.GetFileNameWithoutExtension(resource.Path); string? made = null;
        var item = new AuthoredPlacement(EditorDocument.NewObjectId(), name, Worn(resource.Hash, resource.Path, _armedLook), at);
        // A box round a stair would stand in the way of whoever walks up: a slope along its steps instead.
        var collision = DefaultCollision.Enabled && fit.Slope() is { } slope ? new AuthoredCollision(AuthoredCollision.NewId(), name + " collision", at, [slope]) { AttachedTo = item.Id } : null;
        var over = FloorsOver(fit, at);
        if (over is not null && RefuseRemoteLocked(over.Tiles.Select(t => t.Wall))) return true;
        if (!Apply(() =>
        {
            if (over is null) made = Document.AddBatch([item], [], collision is null ? [] : [collision], Loc.T("Place stairs"), name)[0];
            else made = Document.PlaceInWall(over.Tiles[0].Wall, item, null, at, over.Tiles[0].Cut, Loc.T("Place stairs"), collision: collision, beside: over.Tiles[1..]).Piece;
        })) return true;
        id = made; ClearBuild(); Select(id, recordHistory: false); _nextPlan = 0;
        Status = over is null ? Loc.F("{0} placed. Click again for another, Esc to stop.", name) : Loc.F("{0} placed: the floor above is open (tiles: {1}), and the opening follows it.", name, over.Tiles.Count);
        return true;
    }

    // One stair of the project among what is selected or moves, where it would stand.
    private (string Id, StairFit Fit, PlacementTransform At)? StairAt(string id, PlacementTransform? to = null) =>
        Document.Project.Changes.Added.TryGetValue(id, out var item) && TryStair(item.Mesh.Path, item.Mesh.Hash, out var fit) && fit is not null ? (id, fit, to ?? item.Transform) : null;

    // "Open here" on a stair that stands already.
    public bool OpenFloorForStair(string id)
    {
        if (StairAt(id) is not { } stair) { Error = Loc.T("This piece does not go up: choose a flight of stairs."); return false; }
        if (FloorsOver(stair.Fit, stair.At, id) is not { } over) { Error = Loc.T("No floor of the project is over this stair."); return false; }
        if (RefuseRemoteLocked(over.Tiles.Select(t => t.Wall))) return false;
        if (!Apply(() => Document.PlaceInWall(over.Tiles[0].Wall, null, id, stair.At, over.Tiles[0].Cut, Loc.T("Open the floor"), beside: over.Tiles[1..]))) return false;
        Status = Loc.F("The floor above is open (tiles: {0}): the opening follows the stair.", over.Tiles.Count); return true;
    }

    // A stair that has its opening, moved by itself: other tiles open, those it left close.
    private bool MoveStair(IReadOnlyDictionary<string, PlacementTransform> moves)
    {
        if (moves.Count > 200) return false;
        var linked = Document.OpeningsOf(moves.Keys); if (linked.Count == 0 || linked.Any(l => l.Piece != linked[0].Piece || moves.ContainsKey(l.Wall))) return false;
        if (StairAt(linked[0].Piece, moves[linked[0].Piece]) is not { } stair) return false;
        if (FloorsOver(stair.Fit, stair.At, stair.Id) is not { } over || over.Tiles.Any(t => RemoteLockOwner?.Invoke(t.Wall) is not null)) { Document.TransformMany(moves); return true; }
        Document.PlaceInWall(over.Tiles[0].Wall, null, stair.Id, stair.At, over.Tiles[0].Cut, Loc.T("Move the stairs"), moves, beside: over.Tiles[1..]);
        return true;
    }

    // The way up the stair on the cursor needs: the opening in the floor above, and the space over its last steps.
    private void StairOverlay()
    {
        if (_stairs is not { Fit: { } fit } now || _buildGhost is not { Wall: null } ghost) return;
        void Box(RoomPlan.Rect r, float from, float to, Vector4 colour)
        {
            var middle = Coordinates.GameToView(new Vector3((r.X0 + r.X1) / 2, (r.Y0 + r.Y1) / 2, ((from + to) / 2 - ghost.At.Position.Z) / ghost.At.Scale.Z)); var half = Vector3.Abs(Coordinates.GameToView(new Vector3((r.X1 - r.X0) / 2, (r.Y1 - r.Y0) / 2, (to - from) / 2 / ghost.At.Scale.Z)));
            D3DRenderer.AddBox(_renderer.OverlayLines, new(middle - half, middle + half), ghost.At.ViewMatrix, colour);
        }
        float top = ghost.At.Position.Z + fit.Top * ghost.At.Scale.Z;
        if (now.Opening is { } o) Box(o.Rect, o.From, o.To, new(.35f, .85f, 1, 1));
        Box(now.Opening?.Rect ?? fit.Opening(fit.Top) ?? fit.Footprint, now.Opening?.To ?? top, top + StairFit.Headroom, new(.35f, .85f, 1, .35f));
    }
}
