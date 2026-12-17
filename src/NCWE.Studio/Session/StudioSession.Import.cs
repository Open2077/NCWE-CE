// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using System.Numerics;
using NCWE.Core;
using NCWE.Core.Import;
using NCWE.Formats.Import;

namespace NCWE.Studio.Session;

// Import of other tools' files (File > Import): a World Builder group, project or export, an AMM
// preset, an ArchiveXL mod (its archive, its .xl file, its folder or its .zip), a sector file.
// What they add becomes project objects in a folder named after the import; what an ArchiveXL
// file changes of the game's sectors becomes the same deletions and moves in the project. One
// undo step. Objects whose mesh, entity or material the game's archives do not hold are left out
// and listed: the project stays exportable.
internal sealed partial class StudioSession
{
    public bool Importing { get; private set; }
    public ImportReport? LastImport { get; private set; }

    public async Task<ImportReport?> ImportWorldAsync(string path, bool select = true)
    {
        if (Index is not { } index) { Error = Loc.T("Open the game first."); return null; }
        if (Importing) { Error = Loc.T("An import is already running."); return null; }
        Importing = true; Error = "";
        Status = Loc.F("Reading {0}…", Path.GetFileName(Path.TrimEndingDirectorySeparator(path)));
        try
        {
            var import = await Task.Run(() => WorldImportFiles.Read(index, path));
            return await ApplyImportAsync(import, select);
        }
        // Another tool's file, perhaps edited by hand: whatever is wrong with it is said, never thrown further.
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException
            or FormatException or ArgumentException or KeyNotFoundException or InvalidCastException or OverflowException or IndexOutOfRangeException)
        {
            Error = Loc.F("Import failed: {0}", ex.Message);
            return null;
        }
        finally { Importing = false; }
    }

    public async Task<ImportReport?> ApplyImportAsync(WorldImport import, bool select = true)
    {
        var index = Index ?? throw new InvalidOperationException("Open the game first.");
        var objects = new List<AuthoredPlacement>(); var elements = new List<AuthoredElement>(); var collisions = new List<AuthoredCollision>();
        var folders = new Dictionary<string, ImmutableArray<string>>(StringComparer.Ordinal); var hidden = new HashSet<string>(StringComparer.Ordinal);
        var missing = new SortedDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var skipped = new SortedDictionary<string, int>(import.Skipped, StringComparer.Ordinal);
        var notes = new List<string>(import.Notes);
        int meshes = 0, entities = 0, lights = 0, decals = 0, effects = 0, occluders = 0;
        var elementNames = Elements.Values.Select(e => e.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var collisionNames = Document.Project.Changes.Collisions.Values.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        static string Unique(string name, HashSet<string> used)
        {
            name = string.IsNullOrWhiteSpace(name) ? "Object" : name.Trim();
            if (name.Length > 180) name = name[..180];
            string result = name;
            for (int i = 2; !used.Add(result); i++) result = $"{name} {i}";
            return result;
        }
        // The resource as the game's archives name it (null: they do not hold it).
        string? Held(string path) => path.Length == 0 ? null : index.Find(CustomMeshInfo.Fnv1a64(path.Replace('/', '\\').ToLowerInvariant()))?.Path ?? index.Find(CustomMeshInfo.Fnv1a64(path))?.Path;
        void Leave(string resource) => missing[resource.Length == 0 ? "(no resource)" : resource] = missing.GetValueOrDefault(resource.Length == 0 ? "(no resource)" : resource) + 1;
        void Place(string id, ImportedObject from) { folders[id] = from.Folder.IsDefault ? [] : from.Folder; if (from.Hidden) hidden.Add(id); }
        bool Element(ImportedObject from, ElementProperties properties)
        {
            var element = new AuthoredElement(AuthoredElement.NewId(), Unique(from.Name, elementNames), properties, from.Transform) { NodeReference = from.NodeReference };
            try { element = element.Validated(); }
            catch (InvalidDataException ex) { skipped["objects with values the editor refuses"] = skipped.GetValueOrDefault("objects with values the editor refuses") + 1; if (!notes.Contains(ex.Message)) notes.Add(ex.Message); return false; }
            elements.Add(element); Place(element.Id, from);
            return true;
        }
        foreach (var item in import.Objects)
        {
            PlacementTransform at;
            try { at = item.Transform.Validated(); }
            catch (InvalidDataException) { skipped["objects with an invalid position"] = skipped.GetValueOrDefault("objects with an invalid position") + 1; continue; }
            var from = item with { Transform = at };
            switch (item.Kind)
            {
                case ImportedKind.Mesh:
                    if (Held(item.Resource) is not { } mesh) { Leave(item.Resource); break; }
                    var added = new AuthoredPlacement(EditorDocument.NewObjectId(), string.IsNullOrWhiteSpace(item.Name) ? Path.GetFileNameWithoutExtension(mesh) : item.Name,
                        new MeshReference(CustomMeshInfo.Fnv1a64(mesh), mesh, string.IsNullOrEmpty(item.Appearance) ? "default" : item.Appearance), at) { Occluder = item.Occluder, NodeReference = item.NodeReference };
                    objects.Add(added); Place(added.Id, from); meshes++;
                    break;
                case ImportedKind.Entity:
                    if (Held(item.Resource) is not { } template) { Leave(item.Resource); break; }
                    if (Element(from, item.Properties is { Kind: ElementKind.Door } door ? door with { Resource = template } : new ElementProperties(ElementKind.Entity) { Resource = template, Appearance = item.Appearance is "default" or "" ? "" : item.Appearance })) entities++;
                    break;
                case ImportedKind.Light:
                    if (Element(from, item.Properties ?? ElementProperties.Preset(ElementKind.Light))) lights++;
                    break;
                case ImportedKind.Decal:
                    if (Held(item.Resource) is not { } material) { Leave(item.Resource); break; }
                    if (Element(from, (item.Properties ?? new ElementProperties(ElementKind.Decal)) with { Resource = material })) decals++;
                    break;
                case ImportedKind.Particle or ImportedKind.Effect:
                    if (Held(item.Resource) is not { } effect) { Leave(item.Resource); break; }
                    if (Element(from, new ElementProperties(item.Kind == ImportedKind.Particle ? ElementKind.Particle : ElementKind.Effect) { Resource = effect })) effects++;
                    break;
                case ImportedKind.Occluder:
                    if (Held(item.Resource) is not { } occluder) { Leave(item.Resource); break; }
                    if (Element(from, new ElementProperties(ElementKind.Occluder) { Resource = occluder, OccluderType = item.Occluder?.Type ?? "Default", AutohideScale = item.Occluder?.AutohideScale ?? 255 })) occluders++;
                    break;
                case ImportedKind.Collision:
                    // A flat shape (a plane of no thickness) gets the least size the editor takes; a mesh shape needs its cooked mesh.
                    var shapes = item.Shapes.Where(s => !s.IsMesh || (s.MeshHash != 0 && item.CookedSector != 0)).Select(s => s.Kind switch
                    {
                        CollisionShapeKind.Box => s with { Size = Vector3.Max(s.Size, new(.005f)) },
                        CollisionShapeKind.Sphere or CollisionShapeKind.Capsule => s with { Size = new(MathF.Max(s.Size.X, .005f), MathF.Max(s.Size.Y, 0), 0) },
                        _ => s
                    }).Take(64).ToImmutableArray();
                    if (shapes.Length < item.Shapes.Length) skipped["collision shapes whose cooked mesh is not the game's"] = skipped.GetValueOrDefault("collision shapes whose cooked mesh is not the game's") + item.Shapes.Length - shapes.Length;
                    if (shapes.IsEmpty) break;
                    var collision = new AuthoredCollision(AuthoredCollision.NewId(), Unique(item.Name, collisionNames), at, shapes) { CookedSector = item.CookedSector };
                    try { collision = collision.Validated(); }
                    catch (InvalidDataException ex) { string why = "collisions the editor refuses: " + ex.Message; skipped[why] = skipped.GetValueOrDefault(why) + 1; break; }
                    collisions.Add(collision); Place(collision.Id, from);
                    break;
            }
        }

        // What the file changes of the game's sectors: the same edits on the same nodes.
        var edits = new List<PlacementEdit>(); int deleted = 0, moved = 0, left = 0;
        if (import.Edits.Count != 0)
        {
            Status = Loc.T("Finding the game nodes the file changes…");
            var byPath = index.Sectors.GroupBy(s => s.Path, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Hash, StringComparer.OrdinalIgnoreCase);
            var refused = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var group in import.Edits.GroupBy(e => e.SectorPath.Replace('/', '\\'), StringComparer.OrdinalIgnoreCase))
            {
                if (!byPath.TryGetValue(group.Key, out ulong hash))
                {
                    left += group.Count();
                    notes.Add(Loc.F("The game has no sector {0}: its {1} change(s) are left out.", Path.GetFileName(group.Key), group.Count()));
                    continue;
                }
                var sector = await index.LoadSectorAsync(hash);
                foreach (var edit in group)
                {
                    if (edit.ExpectedNodes >= 0 && edit.ExpectedNodes != sector.NodeCount)
                    {
                        left++;
                        string note = Loc.F("{0} was changed for another version of the game (it expects {1} nodes, the game has {2}): its changes are left out.", Path.GetFileName(group.Key), edit.ExpectedNodes, sector.NodeCount);
                        if (!notes.Contains(note)) notes.Add(note);
                        continue;
                    }
                    var targets = sector.Placements.Where(p => p.Source.PlacementIndex == edit.Index).ToArray();
                    var actors = sector.CollisionActors.Where(a => a.PlacementIndex == edit.Index).ToArray();
                    string type = targets.FirstOrDefault()?.Source.NodeType ?? (actors.Length != 0 ? "worldCollisionNode" : "");
                    if (type.Length == 0 || (edit.NodeType.Length != 0 && !edit.NodeType.Equals(type, StringComparison.Ordinal))) { left++; continue; }
                    int before = edits.Count;
                    if (edit.WholeNode)
                    {
                        if (NodeFamilies.IsCollision(type))
                        {
                            // A collision node goes with all its actors (the editor edits actors).
                            if (edit.Deleted) foreach (var actor in actors) edits.Add(new(sector.CollisionPlacement(actor).Source, null, true));
                        }
                        else if (targets.All(p => p.CanEdit))
                        {
                            if (edit.Deleted) foreach (var p in targets) edits.Add(new(p.Source, null, true));
                            else if (targets is [{ Source.InstanceIndex: < 0 } single])
                                edits.Add(new(single.Source, new PlacementTransform(edit.Position ?? single.Transform.Position, edit.Rotation ?? single.Transform.Rotation, edit.Scale ?? single.Transform.Scale), false));
                        }
                        else refused.Add(type);
                    }
                    else foreach (var part in edit.Parts)
                    {
                        if (NodeFamilies.IsCollision(type))
                        {
                            if (actors.FirstOrDefault(a => a.ActorIndex == part.Index) is not { } actor || (edit.ExpectedParts >= 0 && edit.ExpectedParts != actor.ActorCount)) continue;
                            var anchor = sector.CollisionPlacement(actor).Source;
                            if (part.Deleted && part.Shape >= 0) edits.Add(new(anchor) { DisabledShapes = [part.Shape] });
                            else if (part.Deleted) edits.Add(new(anchor, null, true));
                            else edits.Add(new(anchor, new PlacementTransform(part.Position ?? actor.Transform.Position, part.Rotation ?? actor.Transform.Rotation, actor.Transform.Scale), false));
                        }
                        else if (targets.FirstOrDefault(p => p.Source.InstanceIndex == part.Index) is { CanEdit: true } instance && (edit.ExpectedParts < 0 || edit.ExpectedParts == instance.Source.ExpectedInstances))
                            edits.Add(part.Deleted ? new(instance.Source, null, true)
                                : new(instance.Source, new PlacementTransform(part.Position ?? instance.Transform.Position, part.Rotation ?? instance.Transform.Rotation, part.Scale ?? instance.Transform.Scale), false));
                    }
                    if (edits.Count == before) { left++; continue; }
                    if (edits.Skip(before).Any(e => e.Deleted)) deleted++; else moved++;
                }
            }
            if (refused.Count != 0) notes.Add(Loc.F("Changes to nodes the editor does not edit are left out ({0}).", string.Join(", ", refused)));
        }

        IReadOnlyList<string> created = [];
        string title = string.IsNullOrWhiteSpace(import.Name) ? import.Format : import.Name;
        // A group saved under the import's own name: one folder of that name, not two.
        if (folders.Count != 0 && folders.Values.All(f => !f.IsDefaultOrEmpty && string.Equals(f[0], title, StringComparison.OrdinalIgnoreCase)))
            foreach (string id in folders.Keys.ToArray()) folders[id] = folders[id].RemoveAt(0);
        if (objects.Count + elements.Count + collisions.Count + edits.Count != 0
            && !Apply(() => created = Document.Import(Loc.F("Import {0}", title), title, objects, elements, collisions, edits, folders, hidden))) return null;
        Vector3? centre = null;
        var placed = objects.Select(o => o.Transform.Position).Concat(elements.Select(e => e.Transform.Position)).Concat(collisions.Select(c => c.Transform.Position)).ToArray();
        if (created.Count != 0 && placed.Length != 0)
        {
            // Where the import is: the middle of its objects and the reach that holds four fifths of them,
            // so that a sign or a marker placed far away does not send the camera between the two.
            static float Middle(IEnumerable<float> values) { var sorted = values.Order().ToArray(); return sorted[sorted.Length / 2]; }
            var middle = new Vector3(Middle(placed.Select(p => p.X)), Middle(placed.Select(p => p.Y)), Middle(placed.Select(p => p.Z)));
            var apart = placed.Select(p => Vector3.Distance(p, middle)).Order().ToArray();
            float reach = Math.Max(8, apart[Math.Min(apart.Length - 1, apart.Length * 4 / 5)]);
            centre = middle;
            if (select)
            {
                // A large import is not all selected: its folder is in the outliner.
                if (created.Count <= 400) SelectMany(created, recordHistory: false);
                FrameFromAbove([middle - new Vector3(reach), middle + new Vector3(reach)], title, 15);
            }
        }
        var report = new ImportReport(import.Format, title)
        {
            Meshes = meshes, Entities = entities, Lights = lights, Decals = decals, Effects = effects, Collisions = collisions.Count, Occluders = occluders,
            Deleted = deleted, Moved = moved, EditsLeftOut = left, MissingResources = missing.ToImmutableSortedDictionary(StringComparer.OrdinalIgnoreCase),
            Skipped = skipped.ToImmutableSortedDictionary(StringComparer.Ordinal), Notes = [.. notes], Created = [.. created], Centre = centre
        };
        LastImport = report;
        Status = report.Empty ? Loc.F("{0}: nothing to import.", title)
            : Loc.F("Imported {0}: {1} object(s) added, {2} game node(s) deleted, {3} moved, {4} left out.", title, report.Added, report.Deleted, report.Moved, report.LeftOut + report.EditsLeftOut + report.Skipped.Values.Sum());
        return report;
    }
}
