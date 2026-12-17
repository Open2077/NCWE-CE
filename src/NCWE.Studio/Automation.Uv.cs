// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using System.Text.Json;
using NCWE.Core.MeshEditing;
using NCWE.Studio.Session;
using NCWE.Studio.UvEditor;

namespace NCWE.Studio;

// api.uv.*: the UV editor for agents and tests. It works on the mesh being edited (or the object
// named: edit mode starts), on the faces the editor shows (the 3D selection, or every face; pass
// select as for api.meshedit.* to choose them) and on its own selection of UVs (uv_select).
// UVs: U right, V down the texture (row 0 at V = 0). Each change is one undo step.
internal sealed partial class Automation
{
    private async Task<object> Uv(StudioSession s, Viewport.ViewportController v, string op, JsonElement c)
    {
        if (op == "api.uv.close") { _window.SetUvEditorOpen(false); return new { ok = true }; }
        if (Str(c, "id") is { } named && named != s.MeshEditId && !s.BeginMeshEditing(named)) return new { ok = false, error = s.Error };
        if (s.MeshEditId is null) throw new InvalidOperationException("Edit a mesh first: api.meshedit.begin {id}, or pass id.");
        await WaitEdited(s);
        if (c.TryGetProperty("select", out var select) && select.ValueKind == JsonValueKind.Object) Select(s, select);
        if (c.TryGetProperty("channel", out var ch) && ch.ValueKind == JsonValueKind.Number) s.UvChannel = ch.GetInt32();
        if (c.TryGetProperty("sync", out var sync) && sync.ValueKind is JsonValueKind.True or JsonValueKind.False) s.UvSync = sync.GetBoolean();
        if (Str(c, "uv_mode") is { } uvMode) s.UvSelectMode = Enum.Parse<UvSelectMode>(uvMode, true);
        if (Str(c, "pivot") is { } pivot) s.UvPivot = pivot.ToLowerInvariant() switch { "median" => UvPivot.Median, "cursor" => UvPivot.Cursor, "individual" => UvPivot.Individual, _ => UvPivot.BoundingBox };
        if (c.TryGetProperty("cursor", out var cursor) && cursor.ValueKind == JsonValueKind.Array) s.UvCursor = new(cursor[0].GetSingle(), cursor[1].GetSingle());
        if (c.TryGetProperty("material", out var material) && material.ValueKind is JsonValueKind.String or JsonValueKind.Number)
        {
            var materials = s.UvMaterials();
            s.UvMaterial = material.ValueKind == JsonValueKind.Number ? (material.GetInt32() is int n && n >= 0 && n < materials.Count ? materials[n].Name : throw new ArgumentException($"material: 0 to {materials.Count - 1}, or a name"))
                : material.GetString() is "all" or "" ? null
                : materials.FirstOrDefault(m => string.Equals(m.Name, material.GetString(), StringComparison.OrdinalIgnoreCase))?.Name
                    ?? throw new ArgumentException("material: one of " + string.Join(", ", materials.Select(m => m.Name)) + ", or all");
        }
        var map = s.UvMap ?? throw new InvalidOperationException("The mesh is still loading: try again.");
        if (c.TryGetProperty("uv_select", out var uvSelect) && uvSelect.ValueKind == JsonValueKind.Object) { UvSelectBy(s, map, uvSelect); }
        int textureSize = Int(c, "texture_size", _window.UvPane.TextureSize);
        bool Run(string label, Action<UvMap, Vector2[]> tool) => s.UvRun(label, tool);
        async Task<object> Done(bool ok, string? note = null) { await WaitEdited(s); if (_window.UvPane.IsOpen) _window.UvPane.Redraw(true); var after = s.UvMap; return new { ok, error = ok ? null : s.Error.Length > 0 ? s.Error : note ?? "Nothing changed.", status = s.Status, info = after is null ? null : UvInfo(s, after, textureSize) }; }
        switch (op)
        {
            case "api.uv.open":
                _window.SetUvEditorOpen(true);
                return await Done(true);
            case "api.uv.info": return new { ok = true, info = UvInfo(s, map, textureSize) };
            case "api.uv.select": if (_window.UvPane.IsOpen) _window.UvPane.Redraw(true); return new { ok = true, info = UvInfo(s, map, textureSize) };
            case "api.uv.get":
            {
                int limit = Int(c, "limit", 200);
                var uv = map.Uv;
                return new
                {
                    ok = true, faces = map.FaceCount,
                    corners = Enumerable.Range(0, Math.Min(limit, map.FaceCount)).Select(f => new { part = map.Faces[f].Part, face = map.Faces[f].Face, island = map.Island[f],
                        uv = new[] { new[] { R(uv[f * 3].X), R(uv[f * 3].Y) }, new[] { R(uv[f * 3 + 1].X), R(uv[f * 3 + 1].Y) }, new[] { R(uv[f * 3 + 2].X), R(uv[f * 3 + 2].Y) } } }).ToArray()
                };
            }
            case "api.uv.unwrap":
            {
                var options = new UnwrapOptions
                {
                    CutAtIslands = !c.TryGetProperty("cut_at_islands", out var cut) || cut.GetBoolean(), Pack = !c.TryGetProperty("pack", out var pack) || pack.GetBoolean(),
                    Margin = OptFloat(c, "margin") ?? .005f
                };
                var faces = s.UvTargetFaces(map);
                return await Done(Run("Unwrap", (m, uv) =>
                {
                    if (faces.Count == m.FaceCount) { Array.Copy(UvUnwrap.Unwrap(m, options), uv, uv.Length); return; }
                    var sub = new UvMap(s.UvMesh!, faces.Select(f => (m.Faces[f].Part, m.Faces[f].Face)), m.Channel);
                    var result = UvUnwrap.Unwrap(sub, options);
                    for (int i = 0; i < faces.Count; i++) for (int k = 0; k < 3; k++) uv[faces[i] * 3 + k] = result[i * 3 + k];
                }));
            }
            case "api.uv.smart":
                return await Done(Run("Smart UV project", (m, uv) => UvTools.Smart(m, s.UvTargetFaces(m), uv, OptFloat(c, "angle") ?? 66, OptFloat(c, "margin") ?? .005f)));
            case "api.uv.fit": return await Done(Run("Fit to texture", (m, uv) => UvTools.FitToTile(s.UvTargetCorners(m), uv, !c.TryGetProperty("stretch", out var stretch) || !stretch.GetBoolean(), OptFloat(c, "margin") ?? 0)));
            case "api.uv.project":
            {
                string kind = (Str(c, "kind") ?? "planar").ToLowerInvariant();
                var faces = s.UvTargetFaces(map);
                float density = map.Density(faces); if (density < 1e-6f) density = 1;
                // Directions are game space, turned into the mesh's.
                Vector3? axis = OptV3(c, "axis") is { } a ? EditablePart.Unit(Vector3.TransformNormal(NCWE.Core.Coordinates.GameToView(a), Inverse(s))) : null;
                Vector3 centre = Center3(map, faces);
                switch (kind)
                {
                    case "planar": return await Done(Run("Planar projection", (m, uv) => UvTools.Planar(m, faces, uv, axis, OptFloat(c, "density") ?? density)));
                    case "cube": return await Done(Run("Cube projection", (m, uv) => UvTools.Cube(m, faces, uv, OptFloat(c, "size") ?? 1 / density)));
                    case "cylinder": return await Done(Run("Cylinder projection", (m, uv) => { UvTools.Cylinder(m, faces, uv, axis ?? Vector3.UnitY, centre, c.TryGetProperty("fit", out var fit) && fit.GetBoolean()); }));
                    case "sphere": return await Done(Run("Sphere projection", (m, uv) => UvTools.Sphere(m, faces, uv, axis ?? Vector3.UnitY, centre)));
                    case "view" or "view_fit":
                        if (s.UvMeshToClip() is not { } matrix) return new { ok = false, error = "The 3D view has not drawn yet." };
                        return await Done(Run(kind == "view" ? "Project from view" : "Project from view (fit)", (m, uv) => UvTools.FromView(m, faces, uv, matrix, kind == "view_fit")));
                    default: throw new ArgumentException("kind: planar, cube, cylinder, sphere, view or view_fit");
                }
            }
            case "api.uv.reset": return await Done(Run("Reset UVs", (m, uv) => UvTools.Reset(m, s.UvTargetFaces(m), uv)));
            case "api.uv.pack": return await Done(Run("Pack islands", (m, uv) => UvPack.Pack(m, UvTools.Islands(m, s.UvTargetFaces(m)), uv, OptFloat(c, "margin") ?? .005f, !c.TryGetProperty("rotate", out var rotate) || rotate.GetBoolean())));
            case "api.uv.average_scale": return await Done(Run("Average islands scale", (m, uv) => UvTools.AverageScale(m, UvTools.Islands(m, s.UvTargetFaces(m)), uv)));
            case "api.uv.density":
            {
                float ppm = OptFloat(c, "pixels_per_metre") ?? throw new ArgumentException("pixels_per_metre: the texel density wanted");
                return await Done(Run("Set texel density", (m, uv) => UvTools.SetDensity(m, UvTools.Islands(m, s.UvTargetFaces(m)), uv, ppm, textureSize)));
            }
            case "api.uv.transform":
            {
                var corners = Sticky(s, map);
                var offset = c.TryGetProperty("offset", out var o) && o.ValueKind == JsonValueKind.Array ? new Vector2(o[0].GetSingle(), o[1].GetSingle()) : Vector2.Zero;
                float degrees = OptFloat(c, "rotation") ?? 0;
                var scale = c.TryGetProperty("scale", out var sc) ? sc.ValueKind == JsonValueKind.Number ? new Vector2(sc.GetSingle()) : new Vector2(sc[0].GetSingle(), sc[1].GetSingle()) : Vector2.One;
                var pivotAt = c.TryGetProperty("pivot_uv", out var pv) && pv.ValueKind == JsonValueKind.Array ? new Vector2(pv[0].GetSingle(), pv[1].GetSingle()) : s.UvPivotOf(map, corners, map.Uv);
                var matrix = Matrix3x2.CreateTranslation(-pivotAt) * Matrix3x2.CreateScale(scale) * Matrix3x2.CreateRotation(degrees * MathF.PI / 180) * Matrix3x2.CreateTranslation(pivotAt + offset);
                return await Done(Run("Transform UVs", (_, uv) => UvTools.Transform(corners, uv, matrix)));
            }
            case "api.uv.align":
            {
                var to = (Str(c, "to") ?? "left").ToLowerInvariant() switch
                {
                    "right" => UvAlign.Right, "top" => UvAlign.Top, "bottom" => UvAlign.Bottom, "center_u" => UvAlign.CenterU, "center_v" => UvAlign.CenterV, _ => UvAlign.Left
                };
                var corners = Sticky(s, map);
                return await Done(Run("Align UVs", (_, uv) => UvTools.Align(corners, uv, to)));
            }
            case "api.uv.mirror":
            {
                bool u = !string.Equals(Str(c, "axis"), "v", StringComparison.OrdinalIgnoreCase);
                var corners = Sticky(s, map); var p = s.UvPivotOf(map, corners, map.Uv);
                return await Done(Run(u ? "Mirror UVs along U" : "Mirror UVs along V", (_, uv) => UvTools.Mirror(corners, uv, u, p)));
            }
            case "api.uv.weld": { var corners = Sticky(s, map); return await Done(Run("Weld UVs", (_, uv) => UvTools.Weld(corners, uv))); }
            case "api.uv.merge": { var corners = Sticky(s, map); float d = OptFloat(c, "distance") ?? .5f / textureSize; return await Done(Run("Merge UVs by distance", (_, uv) => UvTools.MergeByDistance(corners, uv, d))); }
            case "api.uv.stitch":
            {
                if (s.UvSelected.Count == 0) return new { ok = false, error = "Select the border UVs to stitch first (uv_select)." };
                var withPartners = new HashSet<int>(s.UvSelected);
                var positions = s.UvSelected.Select(x => map.PositionVertex[x]).ToHashSet();
                for (int x = 0; x < map.CornerCount; x++) if (positions.Contains(map.PositionVertex[x])) withPartners.Add(x);
                bool snap = !c.TryGetProperty("snap", out var sn) || sn.GetBoolean();
                return await Done(Run("Stitch", (m, uv) => UvTools.Stitch(m, withPartners, uv, snap)));
            }
            case "api.uv.relax": { var corners = s.UvTargetCorners(map); int it = Int(c, "iterations", 40); return await Done(Run("Minimize stretch", (m, uv) => UvTools.Relax(m, corners, uv, it))); }
            case "api.uv.snap_pixels": { var corners = Sticky(s, map); bool centers = c.TryGetProperty("centers", out var cs) && cs.GetBoolean(); return await Done(Run("Snap UVs to pixels", (_, uv) => UvTools.SnapToPixels(corners, uv, textureSize, centers))); }
            case "api.uv.seams_from_islands": return await Done(s.UvSeams(UvTools.SeamsFromIslands(map), false, "Seams from islands"));
            case "api.uv.mark_seams" or "api.uv.clear_seams":
            {
                bool clear = op == "api.uv.clear_seams";
                return await Done(s.UvSeams(UvTools.SelectedEdges(map, s.UvSelected), clear, clear ? "Clear seams" : "Mark seams"));
            }
            case "api.uv.pin" or "api.uv.unpin":
            {
                bool clear = op == "api.uv.unpin";
                return await Done(s.UvPins(s.UvSelected.Select(x => map.Position[x]), clear, clear ? "Unpin UVs" : "Pin UVs"));
            }
            case "api.uv.view":
            {
                // The editor's display (the window's pane): background, stretch, framing, texture size.
                if (!_window.UvPane.IsOpen) _window.SetUvEditorOpen(true);
                var pane = _window.UvPane;
                if (Str(c, "background") is { } background)
                {
                    if (background.Contains('\\') || background.Contains('/')) pane.SetBackgroundImage(await UvEditorPane.LoadImage(background));
                    else pane.SetBackgroundMode(Enum.Parse<UvBackground>(background, true));
                }
                if (Str(c, "stretch") is { } stretch) pane.SetStretchMode(Enum.Parse<UvStretchView>(stretch, true));
                if (c.TryGetProperty("texture_size", out var size) && size.ValueKind == JsonValueKind.Number) pane.SetTextureSize(size.GetInt32());
                if (Str(c, "frame") is { } frame) pane.FrameAll(selected: frame == "selected");
                pane.Redraw(true);
                return new { ok = true, info = UvInfo(s, map, textureSize) };
            }
            case "api.uv.capture":
            {
                // The editor's picture as a PNG (path), as drawn.
                if (!_window.UvPane.IsOpen) _window.SetUvEditorOpen(true);
                await Task.Delay(150);
                _window.UvPane.Redraw(true);
                var (pixels, w, h) = _window.UvPane.Capture();
                string path = Str(c, "path") ?? Path.Combine(Path.GetTempPath(), "ncwe-uv-editor.png");
                WritePng(path, pixels, w, h);
                return new { ok = true, path, width = w, height = h };
            }
            case "api.uv.bench":
            {
                // Tests: the editor's picture drawn n times (ms each), and the map rebuilt from scratch.
                if (!_window.UvPane.IsOpen) _window.SetUvEditorOpen(true);
                int n = Int(c, "n", 20);
                UvEditorPane.BenchBands = Int(c, "bands", 0);
                _window.UvPane.Redraw(true);
                FrameProfile.Snapshot(true);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                for (int i = 0; i < n; i++) _window.UvPane.Redraw(true);
                double redraw = watch.Elapsed.TotalMilliseconds / n; watch.Restart();
                var parts = FrameProfile.Snapshot(true);
                UvEditorPane.BenchBands = 0;
                for (int i = 0; i < n; i++) _ = s.UvMap;
                double access = watch.Elapsed.TotalMilliseconds / n; watch.Restart();
                for (int i = 0; i < n; i++) _window.UvPane.Refresh();
                double refresh = watch.Elapsed.TotalMilliseconds / n;
                return new { ok = true, redraw_ms = redraw, map_access_ms = access, refresh_ms = refresh, faces = map.FaceCount, parts };
            }
            case "api.uv.transform_modal":
            {
                // The keyboard's G, R, S as a hand does them (tests): pressed with the pointer at from
                // (pixels of the view, default its centre), the pointer moved to to, a click.
                if (!_window.UvPane.IsOpen) _window.SetUvEditorOpen(true);
                var size = _window.UvPane.ViewSize;
                Vector2 Pixel(string key, Vector2 fallback) => c.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.Array ? new(p[0].GetSingle(), p[1].GetSingle()) : fallback;
                var from = Pixel("from", size / 2); var to = Pixel("to", from + new Vector2(40, 0));
                if (!_window.UvPane.DriveTransform((Str(c, "kind") ?? "G").ToUpperInvariant()[0], from, to)) return new { ok = false, error = s.Status };
                return await Done(true);
            }
            default: throw new InvalidOperationException("Unknown UV command: " + op);
        }
    }

    private static List<int> Sticky(StudioSession s, UvMap map) => [.. map.Sticky(s.UvTargetCorners(map))];

    private static Vector3 Center3(UvMap map, IEnumerable<int> faces)
    {
        Vector3 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
        foreach (int c in UvTools.Corners(faces)) { min = Vector3.Min(min, map.Position[c]); max = Vector3.Max(max, map.Position[c]); }
        return float.IsFinite(min.X) ? (min + max) / 2 : Vector3.Zero;
    }

    private static void UvSelectBy(StudioSession s, UvMap map, JsonElement select)
    {
        string by = (Str(select, "by") ?? "all").ToLowerInvariant();
        bool add = select.TryGetProperty("additive", out var a) && a.GetBoolean(), sub = select.TryGetProperty("subtract", out var b) && b.GetBoolean();
        IEnumerable<int> corners = by switch
        {
            "all" => Enumerable.Range(0, map.CornerCount),
            "none" => [],
            "flipped" => UvTools.Corners(UvTools.Flipped(map)),
            "overlapping" => UvTools.Corners(UvTools.Overlapping(map)),
            "pinned" => Enumerable.Range(0, map.CornerCount).Where(map.IsPinned),
            "island" => UvTools.Corners(map.IslandFaces(UvMap.FacesOfCorners(s.UvSelected))),
            "box" => Box(),
            "items" => UvTools.Corners(Items()),
            _ => throw new ArgumentException("uv_select by: all, none, invert, flipped, overlapping, pinned, island, box (min, max [u, v]), items ([[part, face]...])")
        };
        if (by == "invert") { s.UvSelectInvert(map); return; }
        s.UvSelect(corners, add, sub);
        IEnumerable<int> Box()
        {
            var min = select.GetProperty("min"); var max = select.GetProperty("max");
            var lo = new Vector2(min[0].GetSingle(), min[1].GetSingle()); var hi = new Vector2(max[0].GetSingle(), max[1].GetSingle());
            return map.Sticky(Enumerable.Range(0, map.CornerCount).Where(c => map.Uv[c].X >= lo.X && map.Uv[c].Y >= lo.Y && map.Uv[c].X <= hi.X && map.Uv[c].Y <= hi.Y));
        }
        IEnumerable<int> Items()
        {
            var wanted = select.GetProperty("items").EnumerateArray().Select(i => (i[0].GetInt32(), i[1].GetInt32())).ToHashSet();
            return Enumerable.Range(0, map.FaceCount).Where(f => wanted.Contains((map.Faces[f].Part, map.Faces[f].Face)));
        }
    }

    private static object UvInfo(StudioSession s, UvMap map, int textureSize)
    {
        var all = Enumerable.Range(0, map.FaceCount).ToList();
        var bounds = UvMap.Bounds(map.Uv);
        // The first 40 islands' bounds and sizes, in one pass over the faces.
        int shown = Math.Min(40, map.IslandCount);
        var islandMin = Enumerable.Repeat(new Vector2(float.PositiveInfinity), shown).ToArray();
        var islandMax = Enumerable.Repeat(new Vector2(float.NegativeInfinity), shown).ToArray();
        var islandFaces = new int[shown];
        for (int f = 0; f < map.FaceCount; f++)
        {
            int i = map.Island[f];
            if (i >= shown) continue;
            islandFaces[i]++;
            for (int k = 0; k < 3; k++) { islandMin[i] = Vector2.Min(islandMin[i], map.Uv[f * 3 + k]); islandMax[i] = Vector2.Max(islandMax[i], map.Uv[f * 3 + k]); }
        }
        return new
        {
            mesh = s.MeshEditId, channel = map.Channel, faces = map.FaceCount, islands = map.IslandCount, uv_vertices = map.UvVertexCount,
            bounds = new { min = new[] { R(bounds.Min.X), R(bounds.Min.Y) }, max = new[] { R(bounds.Max.X), R(bounds.Max.Y) } },
            pixels_per_metre = R(UvTools.PixelsPerMetre(map, all, map.Uv, textureSize)), texture_size = textureSize,
            flipped = UvTools.Flipped(map).Count, overlapping = UvTools.Overlapping(map).Count,
            seams = map.Seams.Count, pins = map.Pins.Count, orientation = map.Orientation,
            selected = new { corners = s.UvSelected.Count, uv_vertices = s.UvSelected.Select(c => map.UvVertex[c]).Distinct().Count(), faces = s.UvTargetFaces(map).Count(f => s.UvSelected.Contains(f * 3)) },
            material = s.UvMaterial ?? "all", materials = s.UvMaterials().Select(m => new { name = m.Name, parts = m.Parts, faces = m.Faces }).ToArray(),
            mode = s.UvSelectMode.ToString().ToLowerInvariant(), sync = s.UvSync, editor_open = s.UvEditorOpen, cursor = new[] { R(s.UvCursor.X), R(s.UvCursor.Y) },
            island_bounds = Enumerable.Range(0, shown).Select(i => new { faces = islandFaces[i], min = new[] { R(islandMin[i].X), R(islandMin[i].Y) }, max = new[] { R(islandMax[i].X), R(islandMax[i].Y) } }).ToArray()
        };
    }
}
