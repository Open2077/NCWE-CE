// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using NCWE.Core;
using NCWE.Core.Import;
using WolvenKit.Common.FNV1A;
using WolvenKit.RED4.Archive;
using WolvenKit.RED4.Archive.CR2W;
using WolvenKit.RED4.Archive.IO;
using WolvenKit.RED4.CR2W;
using WolvenKit.RED4.Types;
using YamlDotNet.RepresentationModel;
using Archive = WolvenKit.RED4.Archive.Archive;

namespace NCWE.Formats.Import;

// Turns a file or a folder of another tool into a WorldImport:
// - .json: a World Builder group, project or export, or an AMM preset (WorldBuilderReader);
// - .xl / .yaml / .yml: an ArchiveXL file (its changes to the game's sectors), with the sectors of
//   the .archive of the same name beside it;
// - .archive: the sectors a mod adds, with the changes of the .xl files of the same name beside it;
// - .streamingsector: one sector file (a WolvenKit project's);
// - .zip or a folder: every archive, ArchiveXL file and loose sector in it (a mod as it is
//   shipped, or a WolvenKit project).
public static class WorldImportFiles
{
    public static readonly ImmutableArray<string> Extensions = [".json", ".xl", ".yaml", ".yml", ".archive", ".zip", ".streamingsector"];
    private const long MaximumSector = 96L << 20;
    private const int MaximumFiles = 4000;

    // A collision shape names its preset and its material by hash: the names World Builder offers
    // (every preset of the game, its materials) are taught to the reader, so that a mod's shapes
    // come with theirs.
    static WorldImportFiles()
    {
        foreach (string name in WorldBuilderReader.Presets.Concat(WorldBuilderReader.Materials)) WolvenKit.RED4.Types.Pools.CNamePool.AddOrGetHash(name);
    }

    public static WorldImport Read(GameArchiveIndex index, string path, CancellationToken cancellation = default)
    {
        path = Path.GetFullPath(path);
        if (Directory.Exists(path))
        {
            var import = new WorldImport(IsWolvenKitProject(path) ? "WolvenKit project" : "mod folder", Path.GetFileName(Path.TrimEndingDirectorySeparator(path)));
            ReadFolder(index, path, import, cancellation);
            return import;
        }
        if (!File.Exists(path)) throw new FileNotFoundException("The file to import does not exist.", path);
        string name = Path.GetFileNameWithoutExtension(path);
        switch (Path.GetExtension(path).ToLowerInvariant())
        {
            case ".json":
            {
                var root = ParseJson(File.ReadAllText(path)) ?? throw new InvalidDataException("The file is empty.");
                if (WorldBuilderReader.Detect(root) == WorldBuilderReader.FileKind.Unknown && root["streaming"] is JsonObject)
                {
                    var changes = new WorldImport("ArchiveXL file", name);
                    ArchiveXlReader.Read(root, changes);
                    return changes;
                }
                string folder = Path.GetDirectoryName(path)!;
                return WorldBuilderReader.Read(root, Path.GetFileName(path), group =>
                {
                    // A project lies in data/exportTemplates, its groups in data/objects; a copy of both in one folder works too.
                    string file = SafeName(group) + ".json";
                    foreach (string candidate in new[] { Path.Combine(folder, "..", "objects", file), Path.Combine(folder, file), Path.Combine(folder, "objects", file) })
                        if (File.Exists(candidate)) return ParseJson(File.ReadAllText(candidate));
                    return null;
                });
            }
            case ".xl" or ".yaml" or ".yml":
            {
                var import = new WorldImport("ArchiveXL mod", StripArchiveSuffix(name));
                var blocks = ArchiveXlReader.Read(ParseXl(File.ReadAllText(path)), import);
                var beside = Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*.archive")
                    .Where(a => Path.GetFileNameWithoutExtension(a).Equals(StripArchiveSuffix(name), StringComparison.OrdinalIgnoreCase)).ToArray();
                foreach (string archive in beside) ReadArchive(index, archive, import, cancellation);
                if (blocks.Count != 0 && beside.Length == 0) import.Note("The file adds sectors of its own; they are in an .archive that is not beside it under the same name (import that archive, or the mod's folder).");
                return import;
            }
            case ".archive":
            {
                var import = new WorldImport("ArchiveXL mod", name);
                ReadArchive(index, path, import, cancellation);
                foreach (string xl in Directory.EnumerateFiles(Path.GetDirectoryName(path)!)
                    .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".xl" or ".yaml" or ".yml" && StripArchiveSuffix(Path.GetFileNameWithoutExtension(f)).Equals(name, StringComparison.OrdinalIgnoreCase)))
                    ArchiveXlReader.Read(ParseXl(File.ReadAllText(xl)), import);
                return import;
            }
            case ".streamingsector":
            {
                var import = new WorldImport("sector file", name);
                ReadLooseSector(index, path, import);
                return import;
            }
            case ".zip":
            {
                var import = new WorldImport("mod archive (.zip)", name);
                string scratch = Path.Combine(Path.GetTempPath(), "ncwe-import-" + Guid.NewGuid().ToString("N"));
                try
                {
                    Directory.CreateDirectory(scratch);
                    // Entries that would leave the folder are refused by the extraction itself.
                    ZipFile.ExtractToDirectory(path, scratch);
                    ReadFolder(index, scratch, import, cancellation);
                }
                finally { try { Directory.Delete(scratch, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
                return import;
            }
            default: throw new NotSupportedException("Import takes a World Builder file (.json), an ArchiveXL mod (.archive, .xl, .zip or its folder) or a sector file (.streamingsector).");
        }
    }

    private static bool IsWolvenKitProject(string folder) => Directory.Exists(Path.Combine(folder, "source", "archive")) || Directory.EnumerateFiles(folder, "*.cpmodproj").Any();

    // What a folder's files have given already. A WolvenKit project and an exported mod hold their
    // sectors twice, as loose files (the source) and packed in the archive: the loose ones are read
    // first, and what an archive packs of them is not read again.
    private sealed class Seen
    {
        public readonly HashSet<ulong> Paths = [];        // every depot path a loose sector may have
        public readonly HashSet<string> Contents = [];    // the sectors read, by content
    }

    private static void ReadFolder(GameArchiveIndex index, string folder, WorldImport import, CancellationToken cancellation)
    {
        var files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Take(MaximumFiles + 1).ToArray();
        if (files.Length > MaximumFiles) throw new InvalidDataException($"The folder holds more than {MaximumFiles} files: choose the mod's own folder.");
        Array.Sort(files, StringComparer.OrdinalIgnoreCase);
        var seen = new Seen(); int found = 0;
        foreach (string file in files.Where(f => Path.GetExtension(f).Equals(".streamingsector", StringComparison.OrdinalIgnoreCase)))
        {
            cancellation.ThrowIfCancellationRequested();
            // Its depot path is the end of its path in the folder, from one of its parents on: all of them are kept.
            string[] parts = Path.GetRelativePath(folder, file).ToLowerInvariant().Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            for (int from = 0; from < parts.Length; from++) seen.Paths.Add(FNV1A64HashAlgorithm.HashString(string.Join('\\', parts[from..])));
            ReadLooseSector(index, file, import, seen); found++;
        }
        foreach (string file in files.Where(f => Path.GetExtension(f).Equals(".archive", StringComparison.OrdinalIgnoreCase)))
        {
            cancellation.ThrowIfCancellationRequested();
            ReadArchive(index, file, import, cancellation, seen); found++;
        }
        foreach (string file in files.Where(f => Path.GetExtension(f).ToLowerInvariant() is ".xl" or ".yaml" or ".yml"))
        {
            cancellation.ThrowIfCancellationRequested();
            // A tweak or another tool's YAML is not an ArchiveXL file: only those with a streaming section count.
            if (ParseXl(File.ReadAllText(file)) is JsonObject xl && xl["streaming"] is JsonObject) { ArchiveXlReader.Read(xl, import); found++; }
        }
        if (found == 0) throw new InvalidDataException("No archive, ArchiveXL file or sector was found there.");
    }

    // --- Text ----------------------------------------------------------------------------------------------

    private static readonly JsonDocumentOptions Lenient = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    public static JsonNode? ParseJson(string text) => JsonNode.Parse(text.TrimStart('\uFEFF'), null, Lenient);

    // An ArchiveXL file: YAML, of which JSON is a subset the tools often write.
    public static JsonNode? ParseXl(string text)
    {
        text = text.TrimStart('\uFEFF');
        if (text.TrimStart().StartsWith('{'))
            try { return JsonNode.Parse(text, null, Lenient); }
            catch (JsonException) { }
        var yaml = new YamlStream();
        try { yaml.Load(new StringReader(text)); }
        catch (YamlDotNet.Core.YamlException ex) { throw new InvalidDataException("The ArchiveXL file is not valid YAML: " + ex.Message, ex); }
        return yaml.Documents.Count == 0 ? null : Convert(yaml.Documents[0].RootNode);
    }

    private static JsonNode? Convert(YamlNode node) => node switch
    {
        YamlMappingNode map => new JsonObject(map.Children.Where(p => p.Key is YamlScalarNode).GroupBy(p => ((YamlScalarNode)p.Key).Value ?? "").Select(g => KeyValuePair.Create(g.Key, Convert(g.Last().Value)))),
        YamlSequenceNode list => new JsonArray(list.Children.Select(Convert).ToArray()),
        // Kept as text: the readers take numbers and flags written as text.
        YamlScalarNode scalar => scalar.Value is null ? null : JsonValue.Create(scalar.Value),
        _ => null
    };

    private static string StripArchiveSuffix(string name) => name.EndsWith(".archive", StringComparison.OrdinalIgnoreCase) ? name[..^8] : name;
    private static string SafeName(string name) => string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));

    // --- Archives and sectors ------------------------------------------------------------------------------

    private static void ReadArchive(GameArchiveIndex index, string path, WorldImport import, CancellationToken cancellation, Seen? seen = null)
    {
        var code = new ArchiveReader().ReadArchive(path, new WolvenKit.Common.Services.HashService(false), out var archive);
        if (code != EFileReadErrorCodes.NoError || archive is null) { archive?.Dispose(); throw new InvalidDataException($"{Path.GetFileName(path)} is not a readable archive ({code})."); }
        using (archive)
        {
            var sectors = new List<(FileEntry Entry, byte[] Bytes)>();
            var names = new Dictionary<ulong, string>();
            int others = 0;
            foreach (var entry in archive.Files.Values.OfType<FileEntry>().OrderBy(e => e.Key))
            {
                cancellation.ThrowIfCancellationRequested();
                if (entry.Size > MaximumSector) { others++; continue; }
                using var data = new MemoryStream();
                try { entry.Extract(data); }
                catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException) { others++; continue; }
                var bytes = data.ToArray();
                switch (RootClass(bytes))
                {
                    case "worldStreamingSector": sectors.Add((entry, bytes)); break;
                    case "worldStreamingBlock":
                        // A block names its sectors: the archive itself only knows their hashes.
                        foreach (string sector in BlockSectors(bytes)) names[FNV1A64HashAlgorithm.HashString(sector)] = sector;
                        break;
                    default: others++; break;
                }
            }
            string label = Path.GetFileNameWithoutExtension(path);
            foreach (var (entry, bytes) in sectors)
            {
                cancellation.ThrowIfCancellationRequested();
                string name = names.GetValueOrDefault(entry.Key) ?? $"{label}\\{entry.Key:x16}.streamingsector";
                if (seen?.Paths.Contains(entry.Key) == true) continue;   // read from the loose file
                if (index.Find(entry.Key) is { } replaced)
                {
                    import.Skip("sectors that replace a game sector whole");
                    import.Note($"The archive replaces game sectors whole (first: {replaced.Path}): a replaced sector is not imported, only sectors a mod adds and the changes of its ArchiveXL file are.");
                    continue;
                }
                ReadSector(index, bytes, entry.Key, name, import, sectors.Count > 1 ? Path.GetFileNameWithoutExtension(name) : null, seen);
            }
            if (sectors.Count == 0 && others > 0) import.Note($"{Path.GetFileName(path)} adds no sector (it holds {others} other files: meshes, textures...).");
        }
    }

    private static void ReadLooseSector(GameArchiveIndex index, string path, WorldImport import, Seen? seen = null)
    {
        var bytes = File.ReadAllBytes(path);
        if (RootClass(bytes) != "worldStreamingSector") { import.Skip("files that are not sectors"); return; }
        string name = Path.GetFileName(path);
        // In a WolvenKit project the file lies at its depot path under source/archive.
        int marker = path.Replace('/', '\\').IndexOf(@"\source\archive\", StringComparison.OrdinalIgnoreCase);
        string depot = marker >= 0 ? path.Replace('/', '\\')[(marker + 16)..] : name;
        ulong hash = FNV1A64HashAlgorithm.HashString(depot);
        if (index.Find(hash) is { } replaced)
        {
            import.Skip("sectors that replace a game sector whole");
            import.Note($"{replaced.Path} is one of the game's sectors, replaced whole: it is not imported (only sectors a mod adds are).");
            return;
        }
        ReadSector(index, bytes, hash, depot, import, Path.GetFileNameWithoutExtension(name), seen);
    }

    // The class of a resource's first object, from its header (nothing else is read).
    private static string? RootClass(byte[] bytes)
    {
        if (bytes.Length < 160 || bytes[0] != (byte)'C' || bytes[1] != (byte)'R' || bytes[2] != (byte)'2' || bytes[3] != (byte)'W') return null;
        try
        {
            using var stream = new MemoryStream(bytes, false); using var reader = new CR2WReader(stream);
            if (reader.ReadFileInfo(out var info, null!) != EFileReadErrorCodes.NoError || info is null || info.ExportInfo.Length == 0) return null;
            int name = info.ExportInfo[0].className;
            return name < info.NameInfo.Length && info.StringDict.TryGetValue(info.NameInfo[name].offset, out string? text) ? text : null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or EndOfStreamException or ArgumentException or NullReferenceException or IndexOutOfRangeException) { return null; }
    }

    private static CR2WFile? ReadResource(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, false); using var reader = new CR2WReader(stream);
        reader.ParsingError += SectorReader.TolerateSectorParsingError;
        return reader.ReadFile(out var file) == EFileReadErrorCodes.NoError ? file : null;
    }

    private static IEnumerable<string> BlockSectors(byte[] bytes)
    {
        using var file = ReadResource(bytes);
        if (file?.RootChunk is not worldStreamingBlock block) yield break;
        foreach (var descriptor in block.Descriptors)
            if (descriptor.Data.DepotPath.GetResolvedText() is { Length: > 0 } path) yield return path;
    }

    private static void ReadSector(GameArchiveIndex index, byte[] bytes, ulong hash, string path, WorldImport import, string? folder, Seen? seen = null)
    {
        string fingerprint = System.Convert.ToHexString(SHA256.HashData(bytes));
        if (seen is not null && !seen.Contents.Add(fingerprint)) return;   // the same sector, in another of the folder's files
        using var file = ReadResource(bytes);
        if (file?.RootChunk is not worldStreamingSector sector) { import.Skip("sectors that could not be read"); return; }
        SectorSnapshot snapshot;
        try { snapshot = index.ConvertForeignSector(file, sector, hash, path, fingerprint); }
        catch (Exception ex) when (ex is NotSupportedException or InvalidDataException) { import.Skip("sectors that could not be read"); import.Note($"{Path.GetFileName(path)}: {ex.Message}"); return; }
        var part = new WorldImport(import.Format, import.Name);
        // An entity the editor cannot draw (no mesh in its appearance) still has its template and appearance in its node.
        FromSector(snapshot, part, node => node >= 0 && node < sector.Nodes.Count && sector.Nodes[node].Chunk is worldEntityNode entity
            && entity.EntityTemplate.DepotPath.GetResolvedText() is { Length: > 0 } template ? (template, entity.AppearanceName.ToString() ?? "") : null);
        import.Add(part, folder);
    }

    private static readonly HashSet<string> MeshNodes = new(StringComparer.Ordinal)
    {
        "worldMeshNode", "worldStaticMeshNode", "worldInstancedMeshNode", "worldRotatingMeshNode", "worldDynamicMeshNode", "worldClothMeshNode",
        "worldInstancedDestructibleMeshNode", "worldPhysicalDestructionNode", "worldBuildingProxyMeshNode", "worldGenericProxyMeshNode", "worldTerrainProxyMeshNode",
        "worldDestructibleEntityProxyMeshNode", "worldDecorationMeshNode", "worldFoliageNode"
    };

    // What a sector places, as things to add. Everything the editor has no object for is counted by node type.
    // entityOf: for a node of the sector, the template and appearance of the entity it places (null: not an entity).
    public static void FromSector(SectorSnapshot sector, WorldImport import, Func<int, (string Template, string Appearance)?>? entityOf = null)
    {
        if (sector.RangeStarts.Length > 1) import.Note("The mod's sectors have variants (states a quest switches): their nodes are imported as plain objects.");
        foreach (var p in sector.Placements)
        {
            string type = p.Source.NodeType;
            string name = string.IsNullOrWhiteSpace(p.Name) ? type : p.Name;
            if (p.ProxyOwner != 0 || type == "worldEntityProxyMeshNode") { import.Skip("distant stand-ins of entities"); continue; }
            if (p.Entity is { } entity)
            {
                if (type == "worldDeviceNode") import.Note("Devices are imported as plain entities: their connections to other devices are not kept.");
                import.Objects.Add(new(ImportedKind.Entity, name, p.Transform)
                {
                    Resource = entity.Template, Appearance = string.IsNullOrEmpty(entity.Appearance) ? "default" : entity.Appearance,
                    Properties = entity.Door is { } door ? new ElementProperties(ElementKind.Door) { Resource = entity.Template, Appearance = entity.Appearance, Door = door } : null
                });
                continue;
            }
            if (p.Entity is null && type is "worldEntityNode" or "worldDeviceNode" && entityOf?.Invoke(p.Source.NodeIndex) is { } placed)
            {
                if (type == "worldDeviceNode") import.Note("Devices are imported as plain entities: their connections to other devices are not kept.");
                import.Objects.Add(new(ImportedKind.Entity, name, p.Transform) { Resource = placed.Template, Appearance = placed.Appearance is { Length: > 0 } and not "None" ? placed.Appearance : "default" });
                continue;
            }
            // Its actors are taken below.
            if (type == "worldCollisionNode") continue;
            if (p.Element is { Kind: ElementKind.Occluder } occluding && p.Mesh is not null)
            {
                var kind = new MeshOccluder(MeshOccluder.Types.Contains(occluding.OccluderType) ? occluding.OccluderType : "Default", Math.Clamp(occluding.AutohideScale, 0, 255));
                foreach (var offset in p.InstanceOffsets.IsDefaultOrEmpty ? [PlacementTransform.Identity] : p.InstanceOffsets)
                    import.Objects.Add(new(ImportedKind.Occluder, name, p.InstanceOffsets.IsDefaultOrEmpty ? p.Transform : p.Transform.Apply(offset)) { Resource = p.Mesh.Path, Occluder = kind });
                continue;
            }
            if (p.Element is { } element)
            {
                switch (element.Kind)
                {
                    case ElementKind.Light: import.Objects.Add(new(ImportedKind.Light, name, p.Transform) { Properties = element }); break;
                    case ElementKind.Decal: import.Objects.Add(new(ImportedKind.Decal, name, p.Transform) { Resource = element.Resource, Properties = element }); break;
                    case ElementKind.Particle: import.Objects.Add(new(ImportedKind.Particle, name, p.Transform) { Resource = element.Resource }); break;
                    case ElementKind.Effect: import.Objects.Add(new(ImportedKind.Effect, name, p.Transform) { Resource = element.Resource }); break;
                    // Gameplay zones (areas with rules, police-free areas): counted by node type, as every node without an object here.
                    case ElementKind.Zone: import.Skip(type); break;
                    default:
                        import.Skip("sound emitters"); import.Note("Sound emitters are not imported: in Studio a game sound is placed by copying one of the game's emitters.");
                        break;
                }
                continue;
            }
            if (p.Mesh is null || p.Support == PlacementSupport.Unsupported && !MeshNodes.Contains(type)) { import.Skip(type); continue; }
            if (p.OccluderNode)
            {
                foreach (var offset in p.InstanceOffsets.IsDefaultOrEmpty ? [PlacementTransform.Identity] : p.InstanceOffsets)
                    import.Objects.Add(new(ImportedKind.Occluder, name, p.InstanceOffsets.IsDefaultOrEmpty ? p.Transform : p.Transform.Apply(offset)) { Resource = p.Mesh.Path, Occluder = p.Occluder ?? new MeshOccluder("Default") });
                continue;
            }
            if (!p.Deformation.IsDefaultOrEmpty) { import.Skip("bent meshes (road pieces, cables)"); continue; }
            if (!MeshNodes.Contains(type)) { import.Skip(type); continue; }
            if (type is not ("worldMeshNode" or "worldStaticMeshNode" or "worldInstancedMeshNode")) import.Note("Meshes of other node kinds (destructible, rotating, cloth, proxies, plants) are imported as static meshes.");
            var occluder = p.Occluder is { Type: not "Default" } own ? own : null;
            if (p.InstanceOffsets.IsDefaultOrEmpty)
                import.Objects.Add(new(ImportedKind.Mesh, name, p.Transform) { Resource = p.Mesh.Path, Appearance = p.Mesh.Appearance, Occluder = occluder });
            else
                foreach (var offset in p.InstanceOffsets)
                    import.Objects.Add(new(ImportedKind.Mesh, name, p.Transform.Apply(offset)) { Resource = p.Mesh.Path, Appearance = p.Mesh.Appearance, Occluder = occluder });
        }
        foreach (var actor in sector.CollisionActors)
        {
            if (actor.Shapes.IsDefaultOrEmpty) continue;
            // A node of one actor is one collision under the node's name; the actors of a larger node are numbered.
            string name = actor.ActorCount <= 1 ? actor.Node : $"{actor.Node} / {actor.ActorIndex}";
            import.Objects.Add(new(ImportedKind.Collision, name.Length > 0 ? name : "Collision", actor.Transform) { Shapes = actor.Shapes, CookedSector = actor.CookedSector });
        }
    }
}
