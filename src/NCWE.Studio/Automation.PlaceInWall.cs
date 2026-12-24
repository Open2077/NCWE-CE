// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using System.Text.Json;
using NCWE.Core;
using NCWE.Core.MeshEditing;
using NCWE.Studio.Session;

namespace NCWE.Studio;

// api.place_in_wall: puts a window or a door in a wall and opens the wall to its size, in one call.
// It measures the piece's box, finds the wall's horizontal normal at the point, reads the ground in
// front of the wall, then places (or moves) the piece facing out of the wall with its opening, in
// one undo step. The opening belongs to the piece: it follows it, and closes when it is deleted.
internal sealed partial class Automation
{
    private async Task<object> PlaceInWall(StudioSession s, Viewport.ViewportController v, JsonElement c)
    {
        var index = s.Index ?? throw new InvalidOperationException("Open the game first.");
        string wallId = Str(c, "wall") ?? throw new ArgumentException("wall: the id of the wall mesh to open");
        var point = OptV3(c, "point") ?? throw new ArgumentException("point: [x, y, z], a point of the wall (game space; z only picks the face)");
        string kind = (Str(c, "kind") ?? "window").ToLowerInvariant();
        if (kind is not ("window" or "door")) throw new ArgumentException("kind: window or door");
        bool door = kind == "door";
        if (s.Document.TryGetObject(wallId) is not { Mesh: not null }) throw new ArgumentException($"wall: no mesh object {wallId}.");

        // The piece: an object already placed (it is moved) or an asset (it is placed).
        string? existingId = Str(c, "id");
        ScenePlacement? existing = existingId is null ? null : s.Document.TryGetObject(existingId) ?? throw new ArgumentException($"id: no object {existingId}.");
        string assetPath; string appearance; Vector3 scale = Vector3.One; string name;
        if (existing is not null)
        {
            if (existing.Mesh is null) throw new ArgumentException("id: the piece must be a mesh object.");
            assetPath = existing.Mesh.Path; appearance = existing.Mesh.Appearance; scale = existing.Transform.Scale; name = existing.Name;
        }
        else
        {
            string asset = (Str(c, "asset") ?? throw new ArgumentException("asset (a .mesh path) or id (a placed object)")).Replace('/', '\\');
            var resource = index.Find(WolvenKit.Common.FNV1A.FNV1A64HashAlgorithm.HashString(asset)) ?? throw new FileNotFoundException("Not in the game archives: " + asset + " (search_assets gives valid paths).");
            assetPath = resource.Path; appearance = Str(c, "appearance") ?? "default"; name = Str(c, "name") ?? Path.GetFileNameWithoutExtension(resource.Path);
            if (Scale(c) is { } given) scale = given;
        }
        var facts = await s.AssetFactsAsync(assetPath, appearance == "default" ? "" : appearance);
        var size = (facts.Max - facts.Min) * Vector3.Abs(scale);
        if (size.Z <= 0 || Math.Max(size.X, size.Y) <= 0) throw new InvalidOperationException("The piece has no measurable box.");
        // A window or a door is a thin slab: the thin horizontal axis crosses the wall, the other is its width.
        bool thinIsY = size.Y <= size.X;
        float width = thinIsY ? size.X : size.Y, thickness = thinIsY ? size.Y : size.X, height = size.Z;
        float gap = OptFloat(c, "gap") ?? WallFit.Gap;
        float sill = door ? 0 : OptFloat(c, "sill") ?? WallFit.WindowSill;
        float depth = OptFloat(c, "depth") ?? s.CutDepth;

        // The wall's outward normal at the point: given, or the nearest near-vertical face's, towards the camera.
        Vector3 normal;
        if (OptV3(c, "normal") is { } givenNormal) normal = givenNormal;
        else
        {
            var item = s.Document.TryGetObject(wallId)!;
            var geometry = s.EditedCommitted(wallId) ?? (await s.EditSource(item.Mesh!.Hash)).Mesh;
            var model = item.Transform.ViewMatrix; Matrix4x4.Invert(model, out var inverse);
            normal = UprightNormal(geometry, model, Vector3.Transform(Coordinates.GameToView(point), inverse))
                ?? throw new InvalidOperationException("No upright wall face near the point: check the point, or pass normal.");
            if (Vector3.Dot(normal, Coordinates.ViewToGame(s.Camera.Eye) - point) < 0) normal = -normal;
        }
        normal = new Vector3(normal.X, normal.Y, 0);
        if (normal.LengthSquared() < 1e-6f) throw new ArgumentException("normal: the wall must be upright (a horizontal normal).");
        normal = Vector3.Normalize(normal);

        // The ground in front of the wall (never the lowest point of the facade).
        float ground; string groundFrom;
        if (OptFloat(c, "ground_z") is { } fixedGround) { ground = fixedGround; groundFrom = "given"; }
        else
        {
            var hit = s.GroundBelow(point + normal * (thickness / 2 + .6f), 1.5f, 40, new HashSet<string>(StringComparer.Ordinal) { wallId })
                ?? throw new InvalidOperationException("No loaded ground in front of the wall: move the camera there, or pass ground_z.");
            ground = hit.Z; groundFrom = "ground_height";
        }

        float bottom = ground + sill;

        // A point off the wall's face (its bounds reach further than the face) would leave the piece beside
        // the wall, light showing past its frame: then it goes to the middle of the wall's thickness.
        var whole = (await s.EditSource(s.Document.TryGetObject(wallId)!.Mesh!.Hash)).Mesh; var standing = s.Document.TryGetObject(wallId)!.Transform.ViewMatrix;
        var level = point with { Z = bottom + height / 2 };
        if (WallFit.Hit(whole, standing, new(Coordinates.GameToView(level + normal * .8f), Coordinates.GameToView(-normal)), 1.6f) is { } face)
        {
            float front = .8f - face.Distance, back = front - WallFit.Thickness(whole, standing, level + normal * front, normal);
            if (front < .01f - thickness / 2 || back > thickness / 2 - .01f) point += normal * ((front + back) / 2);
        }

        // The piece faces out of the wall, its box centred on the wall point, on the ground or at the window's sill.
        bool flip = c.TryGetProperty("flip", out var flipped) && flipped.ValueKind == JsonValueKind.True;
        var transform = WallFit.Stand(new Bounds3(facts.Min, facts.Max), scale, point, bottom, normal, flip, OptFloat(c, "yaw_offset") ?? 0);
        var position = transform.Position; float yaw = EulerAngles.FromQuaternion(transform.Rotation).Yaw;
        // The opening: the piece's width and height plus the gap; a door's starts on the ground.
        var opening = StudioSession.OpeningFor(new Bounds3(facts.Min, facts.Max), scale, gap, door, depth, s.CutJambs);
        var wallAt = s.Document.TryGetObject(wallId)!.Transform;
        var cut = OpeningLink.Of("piece", transform, opening, transform).Cut(transform, wallAt, s.CutJambs) with { Link = null };
        int before = s.EditedCommitted(wallId)?.TriangleCount ?? (await s.EditSource(s.Document.TryGetObject(wallId)!.Mesh!.Hash)).Mesh.TriangleCount;
        var placement = existing is not null ? null : new AuthoredPlacement(EditorDocument.NewObjectId(), name, new MeshReference(index.Find(WolvenKit.Common.FNV1A.FNV1A64HashAlgorithm.HashString(assetPath))!.Hash, assetPath, appearance), transform);
        if (s.MeshEditId is not null) s.EndMeshEditing();
        // A piece over the seam of two modules opens both, and each layer of the wall.
        var beside = s.WallAt(opening, transform, new HashSet<string>(existing is null ? [] : [existing.Id], StringComparer.Ordinal), only: wallId);
        if (beside.FindIndex(w => w.Wall == wallId) is >= 0 and var self) { cut = beside[self].Cut; beside.RemoveAt(self); }
        if (s.RemoteLocked([wallId, .. beside.Select(w => w.Wall), .. existing is null ? Array.Empty<string>() : [existing.Id]])) return new { ok = false, error = s.Error };
        (string Wall, string Piece) done = ("", "");
        if (!s.ApplyDocument(() => done = s.Document.PlaceInWall(wallId, placement, existing?.Id, transform, cut, door ? "Place door" : "Place window", beside: beside))) return new { ok = false, error = s.Error };
        s.SelectMany([done.Piece], recordHistory: false);
        // The wall as it is now drawn.
        for (int i = 0; i < 200 && s.MeshEditError(done.Wall) is null && (s.EditedCommitted(done.Wall) is null || s.MeshEditPending(done.Wall)); i++) await Task.Delay(30);
        if (s.MeshEditError(done.Wall) is { } failed) throw new InvalidOperationException(failed);
        var report = s.ReportOpening(done.Piece);
        int? after = s.MeshEditPending(done.Wall) ? null : s.EditedCommitted(done.Wall)?.TriangleCount;
        float cutHeight = height + (door ? gap : 2 * gap), cutBottom = door ? ground : bottom - gap;
        return new
        {
            ok = true, kind, id = done.Piece, wall = done.Wall, normal = A(normal), ground = R(ground), ground_from = groundFrom, sill = R(sill),
            piece = new { size = A(size), width = R(width), thickness = R(thickness), height = R(height), position = A(position), yaw = R(yaw) },
            opening = new { center = A(new Vector3(point.X, point.Y, cutBottom + cutHeight / 2)), width = R(width + 2 * gap), height = R(cutHeight), depth = R(depth), bottom = R(cutBottom) },
            faces_before = before, faces = after, beside = beside.Count, walls = report.Walls, collisions = report.Collisions, still_closed = StillClosed(report),
            warning = after == before ? "The wall's geometry did not change: the opening may have missed it (check point, normal and depth)." : ClosedWarning(report),
            note = "One undo step. The opening belongs to the piece: it follows it when it moves, and closes when it is deleted. Use the returned wall id (a game wall becomes a project copy)."
        };
    }

    private static object[] StillClosed(StudioSession.OpeningReport report) => [.. report.Closed.Select(c => new { id = c.Id, name = c.Name, why = c.Why })];
    private static string? ClosedWarning(StudioSession.OpeningReport report) => report.Closed.Count == 0 ? null : $"{report.Closed.Count} object(s) of the project still close the way through: see still_closed.";

    // The horizontal normal of the upright face nearest a point (mesh space), in game space.
    private static Vector3? UprightNormal(EditableMesh mesh, Matrix4x4 model, Vector3 point)
    {
        Vector3? best = null; float nearest = float.PositiveInfinity;
        foreach (var part in mesh.Parts)
            for (int f = 0; f < part.TriangleCount; f++)
            {
                var (a, b, c) = part.Triangle(f);
                float d = Vector3.DistanceSquared(ClosestOnTriangle(point, part.Positions[a], part.Positions[b], part.Positions[c]), point);
                if (d >= nearest) continue;
                // From the corners in the world: a stretched wall turns its normals otherwise.
                var pa = Vector3.Transform(part.Positions[a], model);
                var cross = Vector3.Cross(Vector3.Transform(part.Positions[b], model) - pa, Vector3.Transform(part.Positions[c], model) - pa);
                if (cross.LengthSquared() < 1e-14f) continue;
                var normal = Coordinates.ViewToGame(Vector3.Normalize(cross));
                if (MathF.Abs(normal.Z) > .35f) continue;
                nearest = d; best = normal;
            }
        return best;
    }
}
