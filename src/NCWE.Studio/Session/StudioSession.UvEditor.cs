// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using System.Numerics;
using NCWE.Core;
using NCWE.Core.MeshEditing;
using NCWE.Formats;
using NCWE.Formats.CustomMeshes;

namespace NCWE.Studio.Session;

public enum UvSelectMode { Vertex, Edge, Face, Island }
public enum UvPivot { BoundingBox, Median, Cursor, Individual }

// The UV editor (UvEditor/UvEditorPane) of the mesh being edited: the faces it shows (those
// selected in the 3D view, or every face; every face with Sync, where the two selections are one),
// their UV map (UvMap, made again when the mesh, the faces or the UV set change), its own
// selection of corners, its 2D cursor, and its tools' results stored as one undo step each
// (UvCornersOp). While a UV drag lasts its result is drawn on the mesh in the 3D view.
internal sealed partial class StudioSession
{
    public bool UvEditorOpen { get; set; }
    public int UvChannel { get => _uvChannel; set { if (_uvChannel == value) return; _uvChannel = value is 1 ? 1 : 0; UvSelected.Clear(); UvVersion++; } }
    private int _uvChannel;
    public bool UvSync { get => _uvSync; set { if (_uvSync == value) return; _uvSync = value; UvVersion++; } }
    private bool _uvSync;
    public UvSelectMode UvSelectMode { get; set; } = UvSelectMode.Vertex;
    public UvPivot UvPivot { get; set; } = UvPivot.BoundingBox;
    public Vector2 UvCursor { get; set; } = new(.5f, .5f);
    // Selected corners of the map (face index in the map * 3 + k).
    public HashSet<int> UvSelected { get; } = [];
    public long UvVersion { get; private set; }
    public void UvTouch() => UvVersion++;

    private (EditableMesh Mesh, ImmutableArray<PartIndices> Faces, int Channel, UvMap Map)? _uvMap;

    // The faces the UV editor shows: the 3D selection's (or every face), of the material chosen
    // (all of that material's when the selection has none of it).
    // Read many times per frame (the pane, the map, the tools): computed again only when the mesh, the
    // 3D selection, the sync or the material changes.
    private (EditableMesh Mesh, ImmutableArray<PartIndices> Selected, MeshSelectMode Mode, bool Sync, string? Material, ImmutableArray<PartIndices> Faces)? _uvShown;
    public ImmutableArray<PartIndices> UvShownFaces
    {
        get
        {
            if (UvMesh is not { } mesh) return [];
            if (_uvShown is { } known && ReferenceEquals(known.Mesh, mesh) && known.Selected == MeshSelected && known.Mode == MeshSelectMode && known.Sync == UvSync && known.Material == UvMaterial)
                return known.Faces;
            var shown = ShownFaces(mesh);
            _uvShown = (mesh, MeshSelected, MeshSelectMode, UvSync, UvMaterial, shown);
            return shown;
        }
    }

    private ImmutableArray<PartIndices> ShownFaces(EditableMesh mesh)
    {
        var faces = UvSync ? [] : MeshSelectedFaces;
        if (UvMaterial is not { } material || UvMaterials().FirstOrDefault(m => m.Name == material) is not { Parts: var parts })
            return faces.IsDefaultOrEmpty ? MeshSelection.Group(MeshSelection.AllFaces(mesh)) : faces;
        var mine = faces.IsDefaultOrEmpty ? [] : faces.Where(f => parts.Contains(f.Part)).ToImmutableArray();
        return mine.IsEmpty ? MeshSelection.Group(MeshSelection.AllFaces(mesh).Where(f => parts.Contains(f.Part))) : mine;
    }

    // The material shown (its slot name, as UvMaterials names it); null: every material.
    public string? UvMaterial { get => _uvMaterial; set { if (_uvMaterial == value) return; _uvMaterial = value; UvSelected.Clear(); UvVersion++; } }
    private string? _uvMaterial;

    // The edited mesh's materials: per slot the object's appearance wears, its parts and faces (a
    // part without a known slot is "Part N").
    public sealed record UvMaterialEntry(string Name, int[] Parts, int Faces);
    private (EditableMesh Mesh, MeshReference? Reference, EditableSource? Source, IReadOnlyList<UvMaterialEntry> Entries)? _uvMaterials;
    public IReadOnlyList<UvMaterialEntry> UvMaterials()
    {
        if (UvMesh is not { } mesh || MeshEditId is not { } id || Document.TryGetObject(id) is not { } item) return [];
        var source = EditedSource(id);
        if (_uvMaterials is { } known && ReferenceEquals(known.Mesh, mesh) && known.Reference == item.Mesh && ReferenceEquals(known.Source, source)) return known.Entries;
        var entries = MaterialsOf(mesh, item, source);
        _uvMaterials = (mesh, item.Mesh, source, entries);
        return entries;
    }

    private IReadOnlyList<UvMaterialEntry> MaterialsOf(EditableMesh mesh, ScenePlacement item, EditableSource? source)
    {
        var slots = item.Mesh is { } reference ? Index?.PartSlots(reference.Hash) : null;
        string appearance = item.Mesh?.Appearance ?? "default";
        string[]? names = slots is null ? null : slots.TryGetValue(appearance, out var worn) ? worn : slots.TryGetValue("default", out var fallback) ? fallback : slots.Values.FirstOrDefault();
        var entries = new List<(string Name, int Part, int Faces)>();
        for (int p = 0; p < mesh.Parts.Count; p++)
        {
            if (mesh.Parts[p].TriangleCount == 0) continue;
            int chunk = mesh.Parts[p].Chunk;
            int at = source is not null && chunk >= 0 && chunk < source.SurfaceParts.Length ? source.SurfaceParts[chunk] : -1;
            string name = names is not null && at >= 0 && at < names.Length && names[at] is { Length: > 0 } slot ? slot : Loc.F("Part {0}", p);
            entries.Add((name, p, mesh.Parts[p].TriangleCount));
        }
        return [.. entries.GroupBy(e => e.Name).Select(g => new UvMaterialEntry(g.Key, [.. g.Select(e => e.Part)], g.Sum(e => e.Faces)))];
    }

    // The map of the shown faces (null when no mesh is edited).
    public UvMap? UvMap
    {
        get
        {
            // A tool run right after another (before the next frame) works on its result.
            if (MeshEditStale) UpdateMeshEdits();
            if (UvMesh is not { } mesh) { _uvMap = null; return null; }
            var faces = UvShownFaces;
            if (_uvMap is { } cached && ReferenceEquals(cached.Mesh, mesh) && cached.Channel == UvChannel
                && (cached.Faces == faces || cached.Faces.SequenceEqual(faces, (a, b) => a.Part == b.Part && a.Indices.SequenceEqual(b.Indices))))
                return cached.Map;
            long building = System.Diagnostics.Stopwatch.GetTimestamp();
            var map = new UvMap(mesh, MeshSelection.Flatten(faces), UvChannel);
            FrameProfile.Record("uv.map", System.Diagnostics.Stopwatch.GetElapsedTime(building).TotalMilliseconds);
            // The selection follows when the faces are the same (an operation that kept them).
            bool same = _uvMap is { } before && before.Map.Faces.AsSpan().SequenceEqual(map.Faces) && before.Channel == UvChannel;
            if (!same) UvSelected.Clear();
            else UvSelected.RemoveWhere(c => c >= map.CornerCount);
            _uvMap = (mesh, faces, UvChannel, map);
            UvVersion++;
            return map;
        }
    }

    // The mesh the UVs are read from: the stored operations' result. Never the drag preview of the
    // 3D view: a map of the preview would take the dragged UVs for the stored ones (the commit then
    // saw nothing to store and the UVs went back).
    public EditableMesh? UvMesh => MeshEditId is { } id ? EditedCommitted(id) : null;

    // The UVs drawn: the drag in progress, else the map's own. The 3D view follows at the commit: a
    // UV drag re-splits vertices on every move, and uploading the whole mesh again each time kept it
    // from ever showing.
    public Vector2[]? UvPreview { get; private set; }

    public void UvShowPreview(Vector2[]? uv, string label = "")
    {
        UvPreview = uv; UvVersion++;
        if (_meshEditPreview is { Op: UvCornersOp }) { _meshEditPreview = null; _editPreviewChanged = true; }
    }

    // Stores new UVs (one undo step); false when nothing changed or the edit failed.
    public bool UvCommit(Vector2[] uv, string label)
    {
        UvPreview = null;
        if (_meshEditPreview is not null) { _meshEditPreview = null; _editPreviewChanged = true; }
        if (UvMap is not { } map) { Error = Loc.T("Edit a mesh first."); return false; }
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        if (map.ToOp(uv, label) is not { } op) { UvVersion++; return false; }
        FrameProfile.Record("uv.toop", System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds); started = System.Diagnostics.Stopwatch.GetTimestamp();
        bool done = MeshEditDo(op, label);
        FrameProfile.Record("uv.do", System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        UvVersion++;
        return done;
    }

    // A tool run on the map: it changes a copy of the UVs, which is stored when it changed.
    public bool UvRun(string label, Action<UvMap, Vector2[]> tool)
    {
        if (UvMap is not { } map) { Error = Loc.T("Edit a mesh first."); return false; }
        var uv = (Vector2[])map.Uv.Clone();
        try { tool(map, uv); }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or InvalidDataException) { Error = ex.Message; return false; }
        if (uv.Any(v => !float.IsFinite(v.X) || !float.IsFinite(v.Y))) { Error = Loc.T("The tool gave no usable UVs here."); return false; }
        bool done = UvCommit(uv, label);
        if (done) Status = Loc.F("{0}: done (Ctrl+Z undoes it).", Loc.T(label));
        return done;
    }

    // The corners a tool works on: the selection, or with none every corner shown.
    public List<int> UvTargetCorners(UvMap map) => UvSelected.Count > 0 ? [.. UvSelected.Order()] : [.. Enumerable.Range(0, map.CornerCount)];
    // The faces a tool works on: those with a selected corner (in face and island modes: those
    // whose three corners are selected), or every face.
    public List<int> UvTargetFaces(UvMap map)
    {
        if (UvSelected.Count == 0) return [.. Enumerable.Range(0, map.FaceCount)];
        bool whole = UvSelectMode is UvSelectMode.Face or UvSelectMode.Island;
        return [.. Enumerable.Range(0, map.FaceCount).Where(f => whole
            ? UvSelected.Contains(f * 3) && UvSelected.Contains(f * 3 + 1) && UvSelected.Contains(f * 3 + 2)
            : UvSelected.Contains(f * 3) || UvSelected.Contains(f * 3 + 1) || UvSelected.Contains(f * 3 + 2))];
    }

    // The pivot of a transform of the corners.
    public Vector2 UvPivotOf(UvMap map, IReadOnlyCollection<int> corners, Vector2[] uv) => UvPivot switch
    {
        UvPivot.Cursor => UvCursor,
        UvPivot.Median when corners.Count > 0 => corners.Aggregate(Vector2.Zero, (s, c) => s + uv[c]) / corners.Count,
        _ => UvTools.Center(corners.Count > 0 ? corners : Enumerable.Range(0, map.CornerCount), uv)
    };

    // --- Selection ---------------------------------------------------------------------------------------

    public void UvSelect(IEnumerable<int> corners, bool additive = false, bool subtract = false)
    {
        if (!additive && !subtract) UvSelected.Clear();
        foreach (int c in corners) { if (subtract) UvSelected.Remove(c); else UvSelected.Add(c); }
        UvVersion++;
        UvSyncTo3D();
    }

    public void UvSelectAll(UvMap map) { UvSelected.Clear(); for (int c = 0; c < map.CornerCount; c++) UvSelected.Add(c); UvVersion++; UvSyncTo3D(); }
    public void UvSelectNone() { UvSelected.Clear(); UvVersion++; UvSyncTo3D(); }
    public void UvSelectInvert(UvMap map)
    {
        var inverted = Enumerable.Range(0, map.CornerCount).Where(c => !UvSelected.Contains(c)).ToList();
        UvSelected.Clear(); foreach (int c in inverted) UvSelected.Add(c);
        // Whole UV vertices stay whole.
        foreach (int c in map.Sticky(inverted)) UvSelected.Add(c);
        UvVersion++; UvSyncTo3D();
    }

    // With Sync, the faces whose corners are all selected are the 3D view's face selection.
    private void UvSyncTo3D()
    {
        if (!UvSync || _uvMap is not { } cached) return;
        var map = cached.Map;
        var faces = Enumerable.Range(0, map.FaceCount).Where(f => UvSelected.Contains(f * 3) && UvSelected.Contains(f * 3 + 1) && UvSelected.Contains(f * 3 + 2));
        if (MeshSelectMode != MeshSelectMode.Face) MeshSelectMode = MeshSelectMode.Face;
        MeshSelected = map.MeshFaces(faces); MeshEditVersion++;
    }

    // --- The 3D side -------------------------------------------------------------------------------------

    // From the edited mesh's space to the 3D view's clip space (Project from view).
    public Matrix4x4? UvMeshToClip()
    {
        if (EditFrame() is not { } edit || _renderer.RenderedWorldCamera is not { } frame) return null;
        return edit.Model * Matrix4x4.CreateTranslation(-frame.Origin) * frame.ViewProjection;
    }

    // The edited mesh's own textures, as the 3D view shows them (per part of the edited mesh; null
    // while they are read, or for a part without one). A multilayered material (most of the city's)
    // has no one picture: its mask is shown, each layer in its colour, as it lies on UV0.
    private (ulong Hash, string Appearance, Task<(MeshAsset? Mesh, MeshSurface? Surface)> Task)? _uvSurfaces;
    private readonly Dictionary<(ulong Mask, int Layers), Task<SurfaceTexture?>> _uvMasks = [];
    private readonly Dictionary<string, Task<SurfaceTexture?>> _uvOwnPictures = [];

    public SurfaceTexture? UvTexture(int part, out bool loading)
    {
        loading = false;
        if (MeshEditId is not { } id || Index is not { } index || Document.TryGetObject(id) is not { } item || item.Added?.MeshEdit is not { } edit
            || EditedSource(id) is not { } source || MeshEditResult is not { } mesh || part < 0 || part >= mesh.Parts.Count) return null;
        string appearance = item.Mesh?.Appearance ?? "default";
        // The edited copy can wear a project material. The archive's baked texture belongs
        // to the original object and must not hide a diffuse picture the user just applied.
        string? slot = UvMaterials().FirstOrDefault(m => m.Parts.Contains(part))?.Name;
        var assignment = item.Added.Materials.FirstOrDefault(m => m.Slot == slot);
        if (assignment is not null && Document.Materials.TryGetValue(assignment.Material, out var projectMaterial))
        {
            var definition = projectMaterial.Material;
            string? file = definition.BaseColorTexture ?? (definition.Kind == CustomMaterialKind.Instance && !definition.Parameters.IsDefault
                ? definition.Parameters.FirstOrDefault(p => p.Name is "BaseColor" or "DiffuseTexture" or "DiffuseMap" or "Albedo")?.File : null);
            if (file is not null)
            {
                string? path = MaterialBank.TexturePath(file);
                if (path is null) return null;
                var info = new FileInfo(path);
                string key = path + ":" + info.LastWriteTimeUtc.Ticks + ":" + info.Length;
                if (!_uvOwnPictures.TryGetValue(key, out var picture))
                {
                    if (_uvOwnPictures.Count >= 32) _uvOwnPictures.Clear();
                    _uvOwnPictures[key] = picture = Task.Run(() =>
                    {
                        try
                        {
                            var image = TextureFiles.Shrink(TextureFiles.Load(path), 2048);
                            return new SurfaceTexture(path, image.Width, image.Height, image.Pixels);
                        }
                        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or NotSupportedException) { return null; }
                    });
                }
                loading = !picture.IsCompleted;
                return picture.IsCompletedSuccessfully ? picture.Result : null;
            }
            if (definition.Kind is CustomMaterialKind.Standard or CustomMaterialKind.Glass) return null;
        }
        if (_uvSurfaces is not { } s || s.Hash != edit.Source.Hash || s.Appearance != appearance)
        {
            ulong hash = edit.Source.Hash;
            _uvSurfaces = s = (hash, appearance, Task.Run(async () =>
            {
                MeshAsset? surfaced = null; MeshSurface? surface = null;
                try { surfaced = await index.ReadSurfacedMeshAsync(hash, 1024, _shutdown.Token, appearance); } catch (Exception) { }
                try { surface = await index.ReadSurfaceAsync(hash, _shutdown.Token); } catch (Exception) { }
                return (surfaced, surface);
            }));
        }
        if (!s.Task.IsCompleted) { loading = true; return null; }
        var (asset, surfaces) = s.Task.Result;
        int chunk = mesh.Parts[part].Chunk;
        int at = chunk >= 0 && chunk < source.SurfaceParts.Length ? source.SurfaceParts[chunk] : -1;
        if (at < 0) return null;
        if (surfaces?.For(appearance) is { } materials && at < materials.Length && materials[at] is { Kind: SurfaceKind.Multilayer, Mask: not 0 } layered && layered.Layers.Length > 0)
        {
            var key = (layered.Mask, layered.Layers.Length);
            if (!_uvMasks.TryGetValue(key, out var task))
                _uvMasks[key] = task = Task.Run(async () => await index.ReadMaskAsync(layered.Mask, 1024, _shutdown.Token) is { } m ? LayerPicture(m, layered.Layers) : null);
            if (!task.IsCompleted) { loading = true; return null; }
            if (task.IsCompletedSuccessfully && task.Result is { } picture) return picture;
        }
        return asset?.PartTextures is { } textures && at < textures.Count ? textures[at] : null;
    }

    // A multilayered mask as a picture: layer 0 under the others, each blended over by its mask in
    // the colour its setup gives it (made lighter when nearly black, and told apart by a hue when
    // two layers look alike).
    private static SurfaceTexture LayerPicture(MaskData mask, ImmutableArray<MaterialLayer> layers)
    {
        int n = Math.Min(layers.Length, Math.Max(1, mask.Layers)), size = mask.Width * mask.Height;
        var colors = new Vector3[n];
        for (int i = 0; i < n; i++)
        {
            var linear = Vector3.Clamp(layers[i].ColorScale, Vector3.Zero, Vector3.One);
            var c = new Vector3(MathF.Pow(linear.X, 1 / 2.2f), MathF.Pow(linear.Y, 1 / 2.2f), MathF.Pow(linear.Z, 1 / 2.2f));
            float hue = i * .61803f % 1;
            var tag = new Vector3(.5f + .5f * MathF.Cos(6.2832f * hue), .5f + .5f * MathF.Cos(6.2832f * (hue - .3333f)), .5f + .5f * MathF.Cos(6.2832f * (hue - .6667f)));
            colors[i] = Vector3.Lerp(Vector3.Max(c, new Vector3(.18f)), tag, .35f);
        }
        var rgba = new byte[size * 4];
        for (int p = 0; p < size; p++)
        {
            var c = colors[0];
            for (int i = 1; i < n && i < mask.Layers; i++) c = Vector3.Lerp(c, colors[i], mask.Pixels[i * size + p] / 255f);
            rgba[p * 4] = (byte)(c.X * 255); rgba[p * 4 + 1] = (byte)(c.Y * 255); rgba[p * 4 + 2] = (byte)(c.Z * 255); rgba[p * 4 + 3] = 255;
        }
        return new SurfaceTexture("uv-mask", mask.Width, mask.Height, rgba);
    }

    // Marks or clears seams (one undo step).
    public bool UvSeams(IReadOnlyList<UvSeam> edges, bool clear, string label)
    {
        if (edges.Count == 0) { Status = Loc.T("Select edges first: both ends of each edge."); return false; }
        bool done = MeshEditDo(new UvSeamsOp([.. edges], clear), label);
        if (done) Status = Loc.F("{0}: {1} edges.", Loc.T(label), edges.Count);
        return done;
    }

    public bool UvPins(IEnumerable<Vector3> positions, bool clear, string label)
    {
        var list = positions.Distinct().ToList();
        if (list.Count == 0) { Status = Loc.T("Select UV vertices first."); return false; }
        return MeshEditDo(new UvPinsOp([.. list], clear), label);
    }
}
