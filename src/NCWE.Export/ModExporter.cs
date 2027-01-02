// SPDX-License-Identifier: GPL-3.0-only
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using NCWE.Core;
using NCWE.Formats;
using NCWE.Formats.Traffic;

namespace NCWE.Export;

public sealed record PackageFile(string RelativePath, string Sha256, long Bytes);
public sealed record ExportManifest(int SchemaVersion, Guid ProjectId, string ProjectName, DateTimeOffset CreatedUtc,
    string GameFileVersion, string GameProductVersion, string ArchiveProfile, string TargetArchiveXlVersion,
    string? InstalledArchiveXlVersion, ResourceIdentity[] SourceBaselines, ExportMeshInfo[] MeshDependencies,
    int Transformed, int Deleted, int Added, PackageFile[] Files, PackedWorld? GeneratedWorld,
    bool VerifiedInGame, string[] Limitations, int Roads = 0, int RoadSegments = 0, int ReplacedRoadPieces = 0, int Elements = 0, int ReplacedElements = 0, int Junctions = 0);
public sealed record ExportResult(string Directory, string ManifestPath, ExportManifest Manifest);

public static class ModExporter
{
    // A road segment's collision actors (64 shapes at most each), at the segment's origin, with
    // identities stable across exports.
    internal static IEnumerable<AuthoredCollision> RoadCollisionActors(RoadDefinition road, int segment, System.Numerics.Vector3 origin, System.Collections.Immutable.ImmutableArray<CollisionShape> shapes)
    {
        string id = road.Id.StartsWith("r:", StringComparison.Ordinal) ? road.Id[2..] : road.Id;
        int n = 0;
        foreach (var chunk in shapes.Chunk(64))
            yield return new AuthoredCollision($"c:road-{id}-{segment:D4}-{n++:D2}", $"{road.Name} {segment + 1} collision", PlacementTransform.Identity with { Position = origin }, [.. chunk]);
    }

    // The stages an export goes through, with their usual share of the time (ExportTracker): the
    // keys ExportAsync begins, the titles a window shows (translated there).
    public static ExportTracker Plan(ProjectData project, GameArchiveIndex index, IProgress<ExportProgress>? stages, IProgress<string>? text)
    {
        var added = project.Changes.Added.Values.Select(a => a.Mesh.Hash).Distinct().ToArray();
        int custom = added.Count(index.IsCustom), roads = project.Changes.Roads.Count, cells = project.Changes.Terrain?.Count ?? 0;
        int shaping = project.Changes.Roads.Values.Count(r => r.Ground is not null), elevators = project.Changes.Elevators?.Count ?? 0;
        int elements = project.Changes.Elements.Values.Count(e => e.Properties.Kind is not (ElementKind.CustomSound or ElementKind.PlantClearing));
        int clearings = project.Changes.Elements.Values.Count(e => e.Properties.Kind == ElementKind.PlantClearing);
        int navigation = project.Changes.NavTiles?.Count ?? 0;
        bool anything = project.Changes.Added.Count + roads + elements + clearings + project.Changes.Collisions.Count + elevators + cells + (project.Changes.Traffic?.Count ?? 0) + project.Changes.CrowdProfiles.Count + navigation > 0;
        return new ExportTracker(stages, text)
            .Plan("sources", "Checking the edited game sectors", .3 * project.Sources.Count)
            .Plan("junctions", "Building the road junctions", project.Changes.Roads.Values.Any(r => r.Joins) ? 10 : 0)
            .Plan("terrain", "Shaping the terrain", cells + shaping > 0 ? 3 + 1.5 * (cells + shaping) : clearings > 0 ? 2 : 0)
            .Plan("navigation", "Writing the navigation", navigation > 0 ? 2 + .3 * navigation : 0)
            .Plan("roads", "Bending the roads", .6 * roads)
            .Plan("elements", "Preparing lights, effects and other elements", .05 * elements)
            .Plan("elevators", "Building the elevators", .6 * elevators)
            .Plan("zones", "Building the gameplay zones", .2 * project.Changes.Elements.Values.Count(e => e.Properties.Kind == ElementKind.Zone))
            .Plan("meshes", "Checking the added meshes", .15 * (added.Length - custom))
            .Plan("custom", "Cooking the custom meshes", 4 * custom)
            .Plan("decals", "Cooking your decals", .6 * DecalsUsed(project).Count)
            .Plan("vfx", "Cooking your effects", 1.5 * VfxUsed(project).Count)
            .Plan("meshedit", "Cooking the edited meshes", 3 * project.Changes.Added.Values.Count(a => a.MeshEdit is not null))
            .Plan("materials", "Writing the materials and the meshes wearing them", project.Changes.Added.Values.Count(a => !a.Materials.IsDefaultOrEmpty) * .5 + (project.Changes.Materials?.Count ?? 0) * .5)
            .Plan("traffic", "Writing the traffic lanes", (project.Changes.Traffic?.Count ?? 0) > 0 ? 8 : 0)
            .Plan("archive", "Writing and checking the archive", anything ? 3 + .01 * (project.Changes.Added.Count + elements + 5 * roads) : 0)
            .Plan("finish", "Writing the manifest", .5);
    }

    // The custom decals (their material paths) the project's decal elements use.
    internal static IReadOnlyList<string> DecalsUsed(ProjectData project) => project.Changes.Elements.Values
        .Where(e => e.Properties.Kind == ElementKind.Decal && CustomDecalPaths.IsCustom(e.Properties.Resource))
        .Select(e => e.Properties.Resource.ToLowerInvariant()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    // The effects of the user's VFX library (their effect or particle paths) the project's effect elements play.
    internal static IReadOnlyList<string> VfxUsed(ProjectData project) => project.Changes.Elements.Values
        .Where(e => e.Properties.Kind is ElementKind.Effect or ElementKind.Particle && NCWE.Core.Fx.VfxPaths.IsCustom(e.Properties.Resource))
        .Select(e => NCWE.Core.Fx.VfxPaths.IdOf(e.Properties.Resource)!).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    // libraryEffects: ids of VFX library effects cooked into the archive although no element plays
    // them (effects that a game mode plays and moves itself, e.g. Open77 projectiles).
    public static async Task<ExportResult> ExportAsync(ProjectData project, GameArchiveIndex index, string outputDirectory,
        IProgress<string>? progress = null, CancellationToken cancellation = default, ExportTracker? tracker = null,
        IReadOnlyCollection<string>? libraryEffects = null)
    {
        EditorDocument.ValidateProject(project);
        bool hasNif = project.Changes.Elements.Values.Any(e => e.Properties.Kind == ElementKind.NativeInteraction);
        if (hasNif) _ = NifProjectFormat.Export(project); // Refuse missing prop links before cooking the world.
        string root = Path.GetFullPath(outputDirectory);
        if (IsWithin(root, index.GameDirectory)) throw new InvalidOperationException("Choose an export folder outside the game installation.");
        tracker ??= Plan(project, index, null, progress);
        progress = tracker.Text;
        var current = new Dictionary<ulong, SectorSnapshot>();
        tracker.Begin("sources", project.Sources.Count);
        foreach (var source in project.Sources.Values.OrderBy(s => s.Hash))
        {
            tracker.Item(Path.GetFileNameWithoutExtension(source.Path), "Validating source: " + source.Path);
            current.Add(source.Hash, await index.LoadSectorAsync(source.Hash, cancellation));
        }
        // Custom sounds have no game node: only an Open77 export carries them (Open77ResourceExporter).
        // Plant clearings have none either: they take plants out of the game's plant nodes (below).
        var gameElements = project.Changes.Elements.Values.Where(e => e.Properties.Kind is not (ElementKind.CustomSound or ElementKind.NativeInteraction or ElementKind.PlantClearing)).OrderBy(e => e.Id, StringComparer.Ordinal).ToArray();
        var elevators = (project.Changes.Elevators ?? System.Collections.Immutable.ImmutableDictionary<string, ElevatorDefinition>.Empty).Values.OrderBy(e => e.Id, StringComparer.Ordinal).ToArray();
        // Terrain: each edited cell's mesh replaces the game's (same path); its collision height
        // field is deleted from its sector and a copy with the edits goes into the project's sectors.
        NCWE.Formats.Terrain.TerrainExport? terrain = null;
        // Junctions where roads cross or meet: the roads leave gaps there, filled by generated meshes.
        tracker.Begin("junctions");
        var junctions = await JunctionExport.BuildAsync(project, index, tracker, cancellation);
        // Roads shaping the ground (RoadGround): their earthworks join the terrain's edits, then
        // their junctions' (applied after them).
        var shapes = new List<NCWE.Core.Terrain.TerrainShape>();
        foreach (var road in project.Changes.Roads.Values.Where(r => r.Ground is not null && !r.IsCable).OrderBy(r => r.Id, StringComparer.Ordinal))
        {
            var resource = index.Find(road.Template.Hash) ?? throw new FileNotFoundException("Road type is not present in this archive profile: " + road.Template.Path);
            var template = await index.ReadMeshConcurrentAsync(resource.Hash, cancellation);
            if (RoadGround.Of(road, RoadBending.HalfWidth(template, RoadBending.AxisOf(resource.Path))) is { } shape) shapes.Add(shape);
        }
        shapes.AddRange(RoadJunctions.Grounds(junctions.Plan, project.Changes.Roads));
        var cells = project.Changes.Terrain ?? System.Collections.Immutable.ImmutableDictionary<string, NCWE.Core.Terrain.TerrainCellData>.Empty;
        var clearings = PlantClearings.Boxes(project);
        if (cells.Count > 0 || shapes.Count > 0)
        {
            // Its parts report each cell (mesh, collision), the distant terrain and the plants.
            int touched = cells.Keys.Concat(shapes.SelectMany(s => s.Line).Select(p => NCWE.Core.Terrain.TerrainCell.At(p.X, p.Y).ToString())).Distinct().Count();
            tracker.Begin("terrain", 2 * touched + 4, estimated: true);
            progress?.Report($"Building the terrain ({cells.Count} cells, {shapes.Count} roads shaping it)...");
            terrain = await NCWE.Formats.Terrain.TerrainExporter.BuildAsync(index, project.Id, cells, tracker.Messages(), cancellation, shapes, clearings);
        }
        else if (clearings.Length > 0)
        {
            tracker.Begin("terrain", 1, estimated: true);
            progress?.Report($"Clearing the game's plants ({clearings.Length} plant clearings)...");
            terrain = await NCWE.Formats.Terrain.TerrainExporter.PlantsAsync(index, project.Id, clearings, cancellation);
            // Nothing found to clear: no change to write.
            if (terrain.Deletions.Count == 0) terrain = null;
        }
        // Navigation: the game's navigation sectors with the tiles the project's zones change, at
        // their own depot paths, and sectors of the project's own where the game has none.
        NCWE.Formats.Navigation.NavigationExport? navigation = null;
        if (project.Changes.NavTiles is { Count: > 0 } navTiles)
        {
            tracker.Begin("navigation");
            progress?.Report($"Writing the navigation ({navTiles.Count} tiles)...");
            navigation = await Task.Run(() => NCWE.Formats.Navigation.NavigationExporter.Build(index, project.Id, navTiles, cancellation), cancellation);
            foreach (string skipped in navigation.Skipped) progress?.Report("Navigation: " + skipped);
        }
        int terrainNodes = terrain?.Nodes.Count ?? 0;
        string? block = project.Changes.Added.Count == 0 && project.Changes.Roads.Count == 0 && gameElements.Length == 0 && project.Changes.Collisions.Count == 0 && elevators.Length == 0 && terrainNodes == 0 && navigation is not { Sectors.Count: > 0 } ? null : WorldResourceWriter.BlockPath(project.Id);
        // Elevators and security areas: the device graph and the devices' states are merged into the world's.
        string? texts = elevators.Length == 0 ? null : ElevatorNodes.TextsPath(project.Id);
        bool securityAreas = gameElements.Any(e => e.Properties.Zone is { Kind: ZoneKind.Security });
        var patches = elevators.Length == 0 && !securityAreas ? null : new Dictionary<string, string>
        {
            [ElevatorNodes.DevicesPath(project.Id)] = ElevatorNodes.WorldDevices,
            [ElevatorNodes.StatesPath(project.Id)] = ElevatorNodes.WorldStates
        };
        // Traffic-only projects have no streaming change: the archive alone carries them (so do
        // terrain cells without a collision node to replace).
        string? configuration = null;
        var configurationWarnings = new List<string>();
        // Library effects alone add files and change no sector: a plain archive, no ArchiveXL configuration.
        bool effectsOnly = libraryEffects is { Count: > 0 } && block is null && project.Changes.Modified.Count == 0 && terrain is null
            && (project.Changes.Traffic?.Count ?? 0) == 0 && (project.Changes.NavTiles?.Count ?? 0) == 0 && !hasNif;
        if (block is not null || project.Changes.Modified.Count > 0 || (terrain?.Deletions.Count ?? 0) > 0
            || (!hasNif && !effectsOnly && (project.Changes.Traffic?.Count ?? 0) == 0 && (project.Changes.NavTiles?.Count ?? 0) == 0 && terrain is null))
        {
            // Deleted nodes lower the count of the distant proxies that stood for them.
            var proxies = await ProxyCorrections.ComputeAsync(project, index, cancellation);
            configuration = ArchiveXlConfiguration.Build(project, current, block, patches, texts, terrain?.Deletions, proxies, configurationWarnings);
        }
        var meshes = new Dictionary<ulong, ExportMeshInfo>();
        var segments = new List<AuthoredRoadSegment>();
        // The game cooks no collision for bended road nodes: each segment gets its own actors.
        var collisions = project.Changes.Collisions.Values.OrderBy(c => c.Id, StringComparer.Ordinal).ToList();
        collisions.AddRange(junctions.Collisions);
        tracker.Begin("roads", project.Changes.Roads.Count);
        foreach (var road in project.Changes.Roads.Values.OrderBy(r => r.Id, StringComparer.Ordinal))
        {
            tracker.Item(road.Name, (road.IsCable ? "Hanging cable: " : "Bending road: ") + road.Name);
            var resource = index.Find(road.Template.Hash) ?? throw new FileNotFoundException("Road type is not present in this archive profile: " + road.Template.Path);
            var rig = index.ReadRoadRig(resource.Hash) ?? throw new NotSupportedException(road.IsCable
                ? $"Cable \"{road.Name}\": {Path.GetFileName(resource.Path)} is not a tube the game can hang."
                : $"Road \"{road.Name}\": {Path.GetFileName(resource.Path)} is not rigged for bending. Choose a road type with game textures.");
            // Pieces cooked for bending are skinned to their road bones.
            var template = await index.ReadMeshConcurrentAsync(resource.Hash, cancellation);
            if (road.IsCable)
            {
                // A cable: its tube stretched over each length of it, one frame per joint, written as
                // the game's cable node. It hangs clear of everything: no junction, no collision.
                if (!rig.Cable) throw new NotSupportedException($"Cable \"{road.Name}\": {Path.GetFileName(resource.Path)} is not a tube the game can hang.");
                var stretches = new List<AuthoredRoadSegment>();
                foreach (var segment in RoadBuilder.Build(road, rig.Length, rig.Bones))
                {
                    var frames = CableBending.Frames(segment.Frames);
                    var hung = CableBending.Deform(template, frames, road.Name, rig.Thickness);
                    var box = Bounds3.From(hung.Parts.SelectMany(p => p.Vertices.ToArray()).Select(v => Coordinates.ViewToGame(v.Position)));
                    stretches.Add(new($"{road.Id}:{segment.Index:D4}", $"{road.Name} {segment.Index + 1}", road.Template with { Path = resource.Path }, segment.Origin, frames, box) { Cable = true, Length = segment.Length });
                }
                // Seen as far as the game sees its own: a shipping cable streams to about 3.1 times
                // the diagonal of its box (probe --cable-survey), each stretch here as its whole cable.
                if (stretches.Count > 0)
                {
                    var whole = Bounds3.From(stretches.SelectMany(s => new[] { s.Origin + s.DeformedBox.Min, s.Origin + s.DeformedBox.Max }));
                    float reach = MathF.Max(120, MathF.PI * whole.Size.Length());
                    segments.AddRange(stretches.Select(s => s with { StreamingDistance = MathF.Min(AuthoredPlacement.MaxStreamingDistance, reach + System.Numerics.Vector3.Distance(s.Origin, whole.Center)) }));
                }
                meshes.TryAdd(road.Template.Hash, new(road.Template with { Path = resource.Path }, template.Bounds, template.SourceHash, template.SourceArchive));
                continue;
            }
            var axis = RoadBending.AxisOf(resource.Path);
            foreach (var segment in RoadBuilder.Build(road, rig.Length, rig.Bones, junctions.Plan.GapsOf(road.Id)))
            {
                var bent = RoadBending.Deform(template, segment.Frames, road.Name, axis);
                var box = Bounds3.From(bent.Parts.SelectMany(p => p.Vertices.ToArray()).Select(v => Coordinates.ViewToGame(v.Position)));
                segments.Add(new($"{road.Id}:{segment.Index:D4}", $"{road.Name} {segment.Index + 1}", road.Template with { Path = resource.Path }, segment.Origin, segment.Frames, box));
                collisions.AddRange(RoadCollisionActors(road, segment.Index, segment.Origin, RoadCollision.Shapes(bent, segment.Frames)));
            }
            meshes.TryAdd(road.Template.Hash, new(road.Template with { Path = resource.Path }, template.Bounds, template.SourceHash, template.SourceArchive));
        }
        var elements = new List<(AuthoredElement, WolvenKit.RED4.Types.worldNode?, WolvenKit.RED4.Types.entEntityTemplate?)>();
        tracker.Begin("elements", gameElements.Length);
        foreach (var element in gameElements)
        {
            tracker.Item(element.Name, "Preparing element: " + element.Name);
            if (element.Properties.Resource.Length > 0 && index.Find(WolvenKit.Common.FNV1A.FNV1A64HashAlgorithm.HashString(element.Properties.Resource.ToLowerInvariant())) is null
                && index.Vfx?.Has(element.Properties.Resource) != true)
                throw new FileNotFoundException(CustomDecalPaths.IsCustom(element.Properties.Resource)
                    ? $"Decal \"{element.Name}\": its picture is no longer in your decal bank. Give it another decal, or delete it."
                    : NCWE.Core.Fx.VfxPaths.IsCustom(element.Properties.Resource)
                    ? $"Effect \"{element.Name}\": it is no longer in your VFX library. Give it another effect, or delete it."
                    : $"Element \"{element.Name}\": {element.Properties.Resource} is not in this archive profile.");
            elements.Add((element, element.Template is { } template ? index.ReadTemplateNode(template) : null,
                element.Properties.Kind == ElementKind.Door ? index.ReadEntityTemplate(WolvenKit.Common.FNV1A.FNV1A64HashAlgorithm.HashString(element.Properties.Resource)) : null));
        }
        // Elevators: lift, floor markers, call panels, landing doors, shaft collision, device patches.
        var elevatorExports = new List<ElevatorExport>();
        tracker.Begin("elevators", elevators.Length);
        foreach (var elevator in elevators)
        {
            tracker.Item(elevator.Name, "Building elevator: " + elevator.Name);
            elevatorExports.Add(ElevatorNodes.Build(project.Id, elevator, path => index.ReadEntityTemplate(WolvenKit.Common.FNV1A.FNV1A64HashAlgorithm.HashString(path))));
        }
        collisions.AddRange(elevatorExports.Select(x => x.Shaft).OfType<AuthoredCollision>());
        // Gameplay zones: an area node each; a security area is a device (its own security system
        // with it, or the place of the game area it stands for in the world's device graph).
        var zoneExports = new List<ZoneExport>();
        var zoneElements = elements.Where(e => e.Item1.Properties.Kind == ElementKind.Zone).ToArray();
        tracker.Begin("zones", zoneElements.Length);
        if (zoneElements.Length > 0)
        {
            Dictionary<ulong, DeviceEntry>? graph = null;
            DeviceEntry? Device(ulong hash)
            {
                if (graph is null)
                {
                    using var devices = index.ReadFile(ElevatorNodes.WorldDevices) ?? throw new FileNotFoundException("The world's device graph is missing: " + ElevatorNodes.WorldDevices);
                    graph = ZoneNodes.Graph((WolvenKit.RED4.Types.gameDeviceResource)devices.RootChunk);
                }
                return graph.GetValueOrDefault(hash);
            }
            foreach (var (element, template, _) in zoneElements)
            {
                tracker.Item(element.Name, "Building zone: " + element.Name);
                // The game node a zone replaces: its global reference (the device's identity). A plain
                // copy (a duplicate: the game's node stays) replaces nothing.
                bool replaces = element.Template is { } copied && !element.Replaces.IsDefaultOrEmpty && element.Replaces.Contains(copied.ObjectId);
                ulong replaced = replaces && current.TryGetValue(element.Template!.Sector.Hash, out var sector)
                    ? sector.Placements.FirstOrDefault(p => p.Source.PlacementIndex == element.Template.PlacementIndex && p.Source.NodeIndex == element.Template.NodeIndex)?.QuestPrefabRef ?? 0 : 0;
                zoneExports.Add(ZoneNodes.Build(project.Id, element, template, replaced, path => index.ReadEntityTemplate(WolvenKit.Common.FNV1A.FNV1A64HashAlgorithm.HashString(path)), Device,
                    replaced != 0 ? index.ReadNodeReference(element.Template!) : null));
            }
            var replacements = zoneExports.Where(z => z.Replaces is not null).GroupBy(z => z.Replaces!.Value.Old).ToDictionary(g => g.Key, g => g.First().Replaces!.Value.New);
            if (replacements.Count > 0) zoneExports.Add(new([], [.. ZoneNodes.Rewire(replacements, Device)], []));
        }
        var population = await Task.Run(() => PopulationRegistryExport.Build(index, project, current,
            elements.Where(e => e.Item2 is not null).ToDictionary(e => e.Item1.Id, e => e.Item2!)), cancellation);
        var prepared = elevatorExports.SelectMany(x => x.Nodes).Concat(zoneExports.SelectMany(z => z.Nodes)).Concat(population.Nodes).Concat(terrain?.Nodes ?? []).Concat(junctions.Nodes).ToArray();
        var zoneDevices = zoneExports.SelectMany(z => z.Devices).ToArray();
        var deviceResources = elevatorExports.Count == 0 && zoneDevices.Length == 0 ? [] : new List<GeneratedResource>
        {
            new(ElevatorNodes.DevicesPath(project.Id), ElevatorNodes.DeviceResource(elevatorExports.SelectMany(x => x.Devices).Concat(zoneDevices))),
            new(ElevatorNodes.StatesPath(project.Id), ElevatorNodes.StateResource(elevatorExports.SelectMany(x => x.States).Concat(zoneExports.SelectMany(z => z.States))))
        }.Concat(elevatorExports.Count == 0 ? [] : [new GeneratedResource(ElevatorNodes.TextsPath(project.Id), ElevatorNodes.TextResource(elevatorExports.SelectMany(x => x.Texts)))]).ToArray();
        // Meshes that copy a game node (occlusion settings changed) are written from it, read fresh.
        var objectTemplates = new Dictionary<string, WolvenKit.RED4.Types.worldNode>(StringComparer.Ordinal);
        foreach (var item in project.Changes.Added.Values.Where(a => a.Template is not null)) objectTemplates[item.Id] = index.ReadTemplateNode(item.Template!);
        tracker.Begin("meshes", project.Changes.Added.Values.Select(a => a.Mesh.Hash).Where(h => !meshes.ContainsKey(h) && !index.IsCustom(h)).Distinct().Count());
        foreach (var item in project.Changes.Added.Values.OrderBy(o => o.Id, StringComparer.Ordinal))
        {
            if (meshes.ContainsKey(item.Mesh.Hash)) continue;
            if (!index.IsCustom(item.Mesh.Hash)) tracker.Item(Path.GetFileNameWithoutExtension(item.Mesh.Path), "Validating added mesh: " + item.Mesh.Path);
            var resource = index.Find(item.Mesh.Hash) ?? throw new FileNotFoundException("Added mesh is not present in this archive profile: " + item.Mesh.Path);
            // Skinned meshes too: the game's own sectors place them as static geometry, in their bind pose.
            var asset = await index.LoadMeshAsync(resource.Hash, cancellation, allowSkinned: true);
            meshes.Add(item.Mesh.Hash, new(item.Mesh with { Path = resource.Path }, asset.Bounds, asset.SourceHash, asset.SourceArchive));
        }
        // Custom meshes: their game resources (mesh, textures) go into the archive beside the sectors.
        var customFiles = new List<NCWE.Formats.CustomMeshes.CookedFile>();
        var customHashes = project.Changes.Added.Values.Select(a => a.Mesh.Hash).Distinct().Order().Where(index.IsCustom).ToArray();
        tracker.Begin("custom", customHashes.Length);
        foreach (var hash in customHashes)
        {
            string? path = index.Find(hash)?.Path;
            tracker.Item(project.Changes.Added.Values.FirstOrDefault(a => a.Mesh.Hash == hash)?.Name ?? Path.GetFileNameWithoutExtension(path ?? hash.ToString()),
                "Building custom mesh: " + (path ?? hash.ToString()));
            customFiles.AddRange(await Task.Run(() => index.Custom!.Cook(hash, index, progress, cancellation), cancellation));
        }
        // Custom decals: each one's material instance and texture, once.
        var decalPaths = DecalsUsed(project);
        tracker.Begin("decals", decalPaths.Count);
        foreach (var path in decalPaths)
        {
            tracker.Item(Path.GetFileNameWithoutExtension(path), "Cooking decal: " + path);
            var decals = index.Decals ?? throw new FileNotFoundException("The decal bank is not available: " + path);
            customFiles.AddRange(await Task.Run(() => decals.Cook(path, cancellation), cancellation));
        }
        // Effects of the VFX library: each one's .effect, .particle (with its cooked emitters) and pictures, once.
        var vfxIds = VfxUsed(project).Concat(libraryEffects ?? []).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        tracker.Begin("vfx", vfxIds.Length);
        var vfxTextures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in vfxIds)
        {
            tracker.Item(id, "Cooking effect: " + id);
            var vfx = index.Vfx ?? throw new FileNotFoundException("The VFX library is not available: " + id);
            var notes = new List<string>();
            var files = await Task.Run(() => vfx.Cook(NCWE.Core.Fx.VfxPaths.Effect(id), notes), cancellation);
            // Pictures shared by several effects are packed once.
            customFiles.AddRange(files.Where(f => !f.Path.EndsWith(".xbm", StringComparison.OrdinalIgnoreCase) || vfxTextures.Add(f.Path)));
            foreach (var note in notes) progress?.Report($"Effect {id}: {note}");
        }
        var exported = project.Changes.Added.Values.ToArray();
        // Meshes edited in place: the game's file with the edited geometry (its materials and slots
        // kept) at ncwe\meshedit\<project>\...; the copy's node draws it. The same edit of the same
        // mesh is cooked once.
        var editedFiles = new Dictionary<string, (MeshReference Reference, byte[] Bytes)>(StringComparer.OrdinalIgnoreCase);
        tracker.Begin("meshedit", exported.Count(a => a.MeshEdit is not null));
        for (int k = 0; k < exported.Length; k++)
        {
            var item = exported[k];
            if (item.MeshEdit is not { } edit) continue;
            tracker.Item(item.Name, "Cooking edited mesh: " + item.Name);
            string sourcePath = index.Find(item.Mesh.Hash)?.Path ?? throw new FileNotFoundException("Edited mesh is not present in this archive profile: " + item.Mesh.Path);
            string path = NCWE.Core.MeshEditing.MeshEdits.ExportPath(project.Id, edit, sourcePath);
            if (!editedFiles.TryGetValue(path, out var cooked))
            {
                var source = await Task.Run(() => index.ReadEditableMesh(item.Mesh.Hash, cancellation: cancellation), cancellation);
                if (edit.SourceFingerprint is { Length: > 0 } fingerprint && !string.Equals(fingerprint, source.Fingerprint, StringComparison.OrdinalIgnoreCase))
                    progress?.Report($"\"{item.Name}\": the game's mesh changed since it was edited (a game update): check the edit in the editor.");
                var result = NCWE.Core.MeshEditing.MeshEditor.Apply(source.Mesh, NCWE.Core.MeshEditing.MeshEdits.Ops(edit));
                string identity = edit.Id + ":" + NCWE.Core.MeshEditing.MeshEdits.Signature(edit);
                var bytes = await Task.Run(() => NCWE.Formats.MeshEditing.EditedMeshCooker.Cook(index, source.Path, result, Path.Combine(Path.GetTempPath(), "ncwe-meshedit"), identity), cancellation);
                var reference = new MeshReference(CustomMeshInfo.Fnv1a64(path), path);
                cooked = (reference, bytes);
                editedFiles[path] = cooked;
                customFiles.Add(new(path, bytes));
                if (!meshes.TryGetValue(item.Mesh.Hash, out var original)) throw new InvalidDataException("Mesh was not resolved: " + item.Mesh.Path);
                meshes[reference.Hash] = original with { Reference = reference, ViewBounds = result.Bounds };
            }
            exported[k] = item with { Mesh = cooked.Reference with { Appearance = item.Mesh.Appearance } };
        }
        // Project materials: each one worn becomes a .mi (with its own textures), each mesh wearing
        // some a variant of its file whose slots refer to them; the original stays the dependency.
        var wearing = exported.Where(a => !a.Materials.IsDefaultOrEmpty).ToArray();
        var worn = wearing.SelectMany(a => a.Materials).Select(s => s.Material).Distinct(StringComparer.Ordinal).Select(id => project.Changes.Materials[id]).ToArray();
        tracker.Begin("materials", worn.Length + wearing.Length);
        foreach (var material in worn)
        {
            tracker.Item(material.Name, "Writing material: " + material.Name);
            customFiles.AddRange(await Task.Run(() => NCWE.Formats.CustomMeshes.ProjectMaterialCooker.Cook(project.Id, material, index.MaterialStore, cancellation), cancellation));
        }
        var variants = new Dictionary<string, MeshReference>(StringComparer.OrdinalIgnoreCase);
        for (int k = 0; k < exported.Length; k++)
        {
            var item = exported[k];
            if (item.Materials.IsDefaultOrEmpty) continue;
            tracker.Item(item.Name, "Dressing mesh: " + item.Name);
            string path = MaterialPaths.Variant(project.Id, item.Mesh, item.Materials);
            if (!variants.TryGetValue(path, out var variant))
            {
                var slots = item.Materials.ToDictionary(s => s.Slot, s => MaterialPaths.Instance(project.Id, project.Changes.Materials[s.Material]), StringComparer.Ordinal);
                var baseMesh = item.Mesh;
                byte[] bytes = index.IsCustom(baseMesh.Hash) || NCWE.Core.MeshEditing.MeshEdits.IsEditedPath(baseMesh.Path)
                    ? MaterialVariants.Write(customFiles.FirstOrDefault(f => string.Equals(f.Path, baseMesh.Path, StringComparison.OrdinalIgnoreCase))?.Bytes
                        ?? throw new InvalidDataException("The custom or edited mesh of \"" + item.Name + "\" was not cooked."), slots)
                    : await Task.Run(() => index.MeshVariant(baseMesh.Hash, slots), cancellation);
                customFiles.Add(new(path, bytes));
                variant = new MeshReference(CustomMeshInfo.Fnv1a64(path), path);
                variants[path] = variant;
                if (!meshes.TryGetValue(baseMesh.Hash, out var source)) throw new InvalidDataException("Mesh was not resolved: " + baseMesh.Path);
                meshes[variant.Hash] = source with { Reference = variant };
            }
            exported[k] = item with { Mesh = variant with { Appearance = item.Mesh.Appearance } };
        }
        if (terrain is not null) customFiles.AddRange(terrain.Files);
        customFiles.AddRange(junctions.Files);
        // Traffic lanes: the game's traffic files with the project's lanes, at their own depot paths.
        TrafficExportSummary? traffic = null;
        customFiles.AddRange(population.Files);
        if (project.Changes.Traffic is { Count: > 0 } lanes)
        {
            tracker.Begin("traffic");
            progress?.Report($"Writing traffic lanes ({lanes.Count} changed)...");
            var resolvedLanes = CrowdProfiles.ResolveRoutes(lanes, population.CrowdIndices);
            var (trafficFiles, summary) = await Task.Run(() => TrafficExporter.Build(index, resolvedLanes), cancellation);
            customFiles.AddRange(trafficFiles); traffic = summary;
        }
        if (navigation is not null) customFiles.AddRange(navigation.Files);
        cancellation.ThrowIfCancellationRequested();
        // Each export is a new package. Failed generations stay marked partial and
        // cannot be installed (a cancelled one is removed); publishing is one same-volume
        // directory rename.
        Directory.CreateDirectory(root);
        string name = $"ncwe-{project.Id:N}-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..8]}";
        string working = Path.Combine(root, name + ".partial"), destination = Path.Combine(root, name);
        try { return await Write(); }
        catch (OperationCanceledException)
        {
            try { if (Directory.Exists(working)) Directory.Delete(working, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }

        async Task<ExportResult> Write()
        {
            string modDirectory = Path.Combine(working, "archive", "pc", "mod"); Directory.CreateDirectory(modDirectory);
            string modName = $"ncwe_{project.Id:N}";
            PackedWorld? packed = null;
            tracker.Begin("archive");
            if (block is not null)
            {
                progress?.Report("Writing and checking custom sectors and archive...");
                packed = await index.PackAuthoredWorldAsync(project.Id, exported, meshes,
                    Path.Combine(working, "generated"), Path.Combine(modDirectory, modName + ".archive"), cancellation, segments, elements,
                    collisions.ToArray(), objectTemplates, customFiles, prepared, deviceResources, navigation?.Sectors);
            }
            else if (customFiles.Count > 0)
            {
                progress?.Report("Writing and checking the archive...");
                packed = await index.PackFilesAsync(customFiles, Path.Combine(working, "generated"), Path.Combine(modDirectory, modName + ".archive"), cancellation);
            }
            tracker.Begin("finish");
            if (configuration is not null) File.WriteAllText(Path.Combine(modDirectory, modName + ".archive.xl"), configuration);
            ProjectStorage.WriteAtomic(Path.Combine(working, "project.ncwe.json"), project);
            var game = FileVersionInfo.GetVersionInfo(Path.Combine(index.GameDirectory, "bin", "x64", "Cyberpunk2077.exe"));
            string xl = Path.Combine(index.GameDirectory, "red4ext", "plugins", "ArchiveXL", "ArchiveXL.dll");
            string? nifFile = NifExporter.WritePackage(project, working);
            var files = Directory.EnumerateFiles(modDirectory).Concat(nifFile is null ? [] : new[] { nifFile }).Order(StringComparer.Ordinal).Select(path =>
                new PackageFile(Path.GetRelativePath(working, path).Replace('\\', '/'), HashFile(path), new FileInfo(path).Length)).ToArray();
            var manifest = new ExportManifest(1, project.Id, project.Name, DateTimeOffset.UtcNow, game.FileVersion ?? "unknown", game.ProductVersion ?? "unknown",
                project.ArchiveProfile, ArchiveXlConfiguration.TargetVersion, File.Exists(xl) ? FileVersionInfo.GetVersionInfo(xl).FileVersion : null,
                project.Sources.Values.OrderBy(s => s.Hash).ToArray(),
                meshes.Values.Where(m => !MaterialPaths.IsMaterialPath(m.Reference.Path) && !NCWE.Core.MeshEditing.MeshEdits.IsEditedPath(m.Reference.Path)).OrderBy(m => m.Reference.Hash).ToArray(),
                project.Changes.Modified.Values.Count(e => !e.Deleted && e.Transform is not null), project.Changes.Modified.Values.Count(e => e.Deleted),
                project.Changes.Added.Count, files, packed, false,
                [hasNif ? "NIF interactions require Native Interactions Framework and its dependencies (CET, RED4ext, redscript, Codeware and ArchiveXL). Install the included bin/x64/plugins/cyber_engine_tweaks/mods/nativeInteractions/projects JSON as well as archive/pc/mod. Prop NodeRefs resolve after native export and game restart. Runtime interaction playback has not been verified by this export." : "No Native Interactions Framework project.",
                 "Only static visual meshes and the supported instanced mesh subset are patched. Collision, navigation, entities, quests and distant proxy representations are separate.",
                 "Archive profile: vanilla content. Expansion and mod overrides are excluded.",
                 "Revalidate this project against the current installation after a game update. ArchiveXL does not check NCWE source fingerprints.",
                 "Cyberpunk 2.5 sectors (version 68) cook their static meshes, decals, roads, cables and collision into one node per kind: an edit of a game object addresses its own placement in it. It needs the Open77 build of ArchiveXL " + ArchiveXlConfiguration.TargetVersion + " (" + ArchiveXlConfiguration.ReleasesUrl + "): the official one crashes on a deleted cooked placement and cannot edit cooked collision actors. A game collision shape is switched off only where its collision lists a No Collision preset.",
                 .. configurationWarnings,
                 "CR2W and archive round trips passed; in-game appearance, streaming, travel and restart acceptance remain separate runtime checks.",
                 "Lights, particles, effects, sounds and decals are new nodes in the authored sectors; an edited game element is a copy of its node (all other properties kept) that replaces it.",
                 "Roads are bended road pieces (worldBendedMeshNode) with the game's own materials; the game road pieces they replace are removed. Where roads cross or one ends on another, they stop at a junction: a generated mesh (the game's asphalt, sidewalk and curb materials) with box collision. Traffic, navigation and road markings across junctions are not regenerated. Cables are the game's cable nodes (worldCableMeshNode), their tube hung along the curve in stretches of its length: no collision, no junctions, the game cables they replace removed.",
                 "Custom sounds are played by Open77 only: they are not in this archive (an Open77 export adds them to its resource).",
                 decalPaths.Count == 0 ? "No custom decal." : $"Custom decals ({decalPaths.Count}): each is a material instance of the game's decal template (base\\materials\\decal.remt, or decal_emissive_color.mt for glowing ones) with its own texture, at ncwe\\decals\\.",
                 "Project materials are material instances (.mi) of this archive; a mesh wearing one is a copy of its mesh file (a variant) whose slots refer to it: the game's own meshes and materials are not changed.",
                 editedFiles.Count == 0 ? "No mesh is edited in place." : $"Meshes edited in place ({editedFiles.Count}): each is a copy of the game's mesh file with the edited geometry (one level of detail, its materials and slots kept) at ncwe\\meshedit\\; the node drawing it is a copy of the game's node that replaces it. The game's cooked collision of that node stays (openings cut in a mesh are not opened in its collision: remove or replace it in the editor). In-game check pending.",
                 elevators.Length == 0 ? "No elevator." : $"Elevators ({elevators.Length}): a lift (LiftDevice) per elevator, a call panel and a landing door per floor, floor markers and invisible shaft walls; their device graph and the lift's and call panels' states are merged into the world's .devices and .psrep (ArchiveXL resource patches, 1.20 or later); floor names are localization entries (every language). In-game check pending.",
                 terrain is null ? "The terrain is the game's." : terrain.Summary.Cells == 0 ? $"Plant clearings: {terrain.Summary.PlantsRemoved} game plants are left out ({terrain.Summary.PlantNodes} plant nodes replaced: deleted from their sector, a copy without those plants added). The terrain is the game's." : $"Terrain: {terrain.Summary.Cells} cells edited ({terrain.Summary.SculptedCells} sculpted, {terrain.Summary.PaintedCells} painted, {terrain.Summary.CutCells} cut open). Each edited cell's mesh replaces the game's own file (another mod replacing the same cells conflicts); {terrain.Summary.Collisions} collision height fields are replaced (deleted from their sector, an edited copy added){(terrain.Summary.CellsWithoutCollision > 0 ? $", {terrain.Summary.CellsWithoutCollision} cells had none to replace" : "")}; {terrain.Summary.Proxies} distant terrain meshes (seen beyond ~360 m) follow the heights and paint (holes stay closed there); {terrain.Summary.PlantsMoved} plants follow the ground and {terrain.Summary.PlantsRemoved} are removed (in holes or cleared) ({terrain.Summary.PlantNodes} plant nodes replaced). Objects on the ground follow it when you sculpt (they are edits of the project). Navigation (NPC and vehicle paths) is not regenerated.",
                 traffic is null ? "Traffic lanes are the game's." : $"Traffic lanes: {traffic.Edited} edited, {traffic.Deleted} disabled, {traffic.Created} drawn ({traffic.Total} in all). The archive replaces the game's traffic files (all.traffic_persistent, all.lane_polygons, all.lane_connections, all.spatial_representation): another mod replacing them conflicts. Traffic collisions are not regenerated.",
                 NavigationNote(navigation)],
                project.Changes.Roads.Count, segments.Count, project.Changes.Roads.Values.Sum(r => r.Replaces.Length),
                gameElements.Length, gameElements.Sum(e => e.Replaces.Length), junctions.Plan.Junctions.Length);
            File.WriteAllText(Path.Combine(working, "manifest.json"), JsonSerializer.Serialize(manifest, ProjectStorage.JsonOptions));
            File.WriteAllText(Path.Combine(working, "README.txt"), $"NCWE project: {project.Name}\nTarget: Cyberpunk 2077 {game.ProductVersion} / ArchiveXL {ArchiveXlConfiguration.TargetVersion} or later\n\n" +
                "Copy the exported archive and bin folders, when present, into the game directory. Keep the manifest and project for revalidation.\n" +
                "Never replace another mod's files. Remove only the files listed in manifest.json to uninstall this export.\n\n" + string.Join("\n", manifest.Limitations));
            cancellation.ThrowIfCancellationRequested();
            Directory.Move(working, destination);
            tracker.Next("Export ready: " + destination);
            return new(destination, Path.Combine(destination, "manifest.json"), manifest);
        }
    }

    private static string NavigationNote(NCWE.Formats.Navigation.NavigationExport? navigation)
    {
        if (navigation is null) return "Navigation (where characters and vehicles find their way) is the game's: nothing is rebuilt around what the project adds, moves or removes.";
        int own = navigation.Sectors.Count, game = navigation.Files.Count - own;
        string changed = own > 0 && game == 0 ? "" : $" {navigation.Tiles + navigation.Added} tiles of the game's navigation mesh follow the project's navigation zones ({navigation.Added} new, {navigation.Removed} emptied), in {game} navigation sectors written whole at their own depot paths (another mod replacing the same sectors conflicts). Outside the zones the mesh is the game's.";
        string added = own == 0 ? "" : $" {navigation.Sectors.Sum(s => s.Tiles)} tiles lie where the game has no navigation: this archive has navigation sectors of its own for them ({own}; another mod with navigation at the same place conflicts).";
        return $"Navigation:{changed}{added} Links between two places (doors, ladders, jumps) are the game's own.{(navigation.Skipped.Count == 0 ? "" : " Left out: " + string.Join("; ", navigation.Skipped) + ".")}";
    }

    public static string HashFile(string path)
    { using var stream = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(stream)); }
    internal static bool IsWithin(string path, string parent)
    {
        string relative = Path.GetRelativePath(Path.GetFullPath(parent), Path.GetFullPath(path));
        return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !Path.IsPathRooted(relative);
    }
}
