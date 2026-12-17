// SPDX-License-Identifier: GPL-3.0-only
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using NCWE.Core.Animation;
using NCWE.Core.Animation.Locomotion;
using NCWE.Formats.CustomMeshes;
using WolvenKit.Common.Conversion;
using WolvenKit.Common.Services;
using WolvenKit.Core.Extensions;
using WolvenKit.RED4.Archive;
using WolvenKit.RED4.Archive.CR2W;
using WolvenKit.RED4.Archive.IO;
using WolvenKit.RED4.CR2W.JSON;

namespace NCWE.Formats.Animation;

public sealed record LocomotionPackageResult(string ResourceDirectory, string ResourceName, string Revision, string ArchivePath, string ArchiveSha256,
    string ZipPath, int Clips, int Assets, IReadOnlyList<string> Variants);

// An Open77 custom locomotion package (schema open77.locomotion-package/1), as Open77's client
// loads it: per clip a .anims for each body (man_base, woman_base), and the four Open77 player
// proxies (male / female, native / mirror) copied from the installed Open77Mirror.archive with
// eight custom sample slots grafted into their animation graphs and the banks mounted on their
// root animation components; packed into one archive, zipped as a preload mod, beside the
// resource's manifest, registration script, package.json and graph.locomotion.json. Ported from
// Open77's locomotion exporter (native graph compiler, package exporter), whose packages were checked in
// game, without its command line: templates are read, serialized and rebuilt in this process.
public static class LocomotionPackage
{
    private static readonly string[] Templates = ["player_proxy_ma_mobility", "player_proxy_wa_female", "player_proxy_ma_mobility_mirror", "player_proxy_wa_female_mirror"];

    public static string ArchivePath(string gameDirectory) => Path.Combine(gameDirectory, "archive", "pc", "mod", "Open77Mirror.archive");

    public static LocomotionPackageResult Export(GameArchiveIndex index, string gameDirectory, LocomotionGraph graph, IReadOnlyDictionary<string, (RigAnimation Male, RigAnimation Female)> clips,
        string outputDirectory, IProgress<string>? progress, CancellationToken ct)
    {
        var sourceArchive = ArchivePath(gameDirectory);
        if (!File.Exists(sourceArchive)) throw new FileNotFoundException("Install the Open77 client before exporting a locomotion package (Open77Mirror.archive is missing).", sourceArchive);
        if (graph.Clips.Length == 0) throw new InvalidDataException("A locomotion package needs at least one clip.");
        foreach (var c in graph.Clips)
        {
            if (!clips.TryGetValue(c.Id, out var pair)) throw new InvalidDataException("The clip " + c.Id + " has no animation.");
            if (pair.Male.Rig.Body != AnimBody.Male || pair.Female.Rig.Body != AnimBody.Female) throw new InvalidDataException("The clip " + c.Id + " needs one animation on each body.");
        }
        // The graph's durations are the clips' (Open77 checks them against package.json to 1e-6).
        graph = graph with { Clips = [.. graph.Clips.Select(c => c with { Duration = Math.Round(clips[c.Id].Male.Duration, 6), Animation = "open77__" + graph.Id + "_" + c.Id })] };
        graph.RequireValid();
        var names = graph.Clips.Select(c => "open77__" + graph.Id + "_" + c.Id).ToArray();
        if (names.Any(n => n.Length > 128)) throw new InvalidDataException("The style's id and a clip's id together exceed the game's 128-character animation name.");
        string resourceName = "open77_locomotion_" + graph.Id;
        string resource = Path.Combine(outputDirectory, resourceName);
        if (Directory.Exists(resource) || File.Exists(resource)) throw new IOException("The package folder already exists: " + resource);
        Directory.CreateDirectory(outputDirectory);

        // Banks, both bodies.
        var banks = new Dictionary<(string Clip, string Family), byte[]>();
        foreach (var clip in graph.Clips)
            foreach (var (family, animation) in new[] { ("ma", clips[clip.Id].Male), ("wa", clips[clip.Id].Female) })
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report($"Cooking {clip.Id} ({(family == "ma" ? "male" : "female")})");
                banks[(clip.Id, family)] = AnimsCooker.Cook(index, animation, "open77__" + graph.Id + "_" + clip.Id, ct).Bytes;
            }
        string graphJson = graph.ToJson();
        string sourceHash = Sha(File.ReadAllBytes(sourceArchive));
        string revision = Sha(Encoding.UTF8.GetBytes(NativeGraph.Revision + sourceHash + graphJson
            + string.Concat(banks.OrderBy(kv => kv.Key.Clip, StringComparer.Ordinal).ThenBy(kv => kv.Key.Family, StringComparer.Ordinal).Select(kv => Sha(kv.Value)))));
        string depotRoot = @"open77\locomotion\" + graph.Id + @"\" + revision[..12];
        string archiveName = "Open77Locomotion_" + graph.Id + "_" + revision[..12];
        var files = new List<CookedFile>();
        foreach (var ((clip, family), bytes) in banks) files.Add(new(depotRoot + @"\" + family + @"\" + clip + ".anims", bytes));

        // The four proxies, grafted and mounted.
        var variants = new List<object>(); var variantNames = new List<string>();
        var hashes = new HashService(false);
        OodleBootstrap.LoadFromGame(gameDirectory);
        var code = new ArchiveReader().ReadArchive(sourceArchive, hashes, out var archive);
        if (code != EFileReadErrorCodes.NoError || archive is null) throw new InvalidDataException("Open77Mirror.archive could not be read: " + code);
        using (archive)
        {
            for (int i = 0; i < Templates.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                string gender = i % 2 == 0 ? "Male" : "Female", family = i % 2 == 0 ? "ma" : "wa", mode = i < 2 ? "native" : "mirror";
                progress?.Report($"Building the {gender.ToLowerInvariant()} {mode} proxy");
                var entity = Serialize(Extract(archive, @"cyberm\entities\" + Templates[i] + ".ent"));
                var graphPath = NativeGraph.GraphPath(entity);
                var nativeGraph = Serialize(Extract(archive, graphPath));
                int added = NativeGraph.Graft(nativeGraph, names);
                string prefix = depotRoot + @"\" + family + @"\" + mode;
                string graphDepot = prefix + ".animgraph", entityDepot = prefix + ".ent";
                var bankPaths = graph.Clips.Select(c => depotRoot + @"\" + family + @"\" + c.Id + ".anims").ToArray();
                NativeGraph.Mount(entity, graphDepot, bankPaths);
                var graphBytes = Deserialize(nativeGraph); var entityBytes = Deserialize(entity);
                // Read the cooked files again, rather than trusting the authored JSON.
                NativeGraph.Validate(Serialize(graphBytes), names);
                var checkedEntity = Serialize(entityBytes);
                var mounts = NativeGraph.Walk(checkedEntity).Where(n => NativeGraph.Text(n["$type"]) == "entAnimatedComponent" && NativeGraph.Text(n["name"]?["$value"]) == "root").ToArray();
                if (mounts.Length != 2 || mounts.Any(n => NativeGraph.Depot(NativeGraph.Text(n["graph"]?["DepotPath"]?["$value"])) != graphDepot
                    || NativeGraph.Text(n["animations"]?["hash"]) != NativeGraph.AnimationSetupHash(n["animations"]!["gameplay"]!.AsArray())
                    || bankPaths.Any(b => !n["animations"]!["gameplay"]!.AsArray().Any(e => NativeGraph.Depot(NativeGraph.Text(e?["animSet"]?["DepotPath"]?["$value"])) == b
                        && e?["variableNames"] is JsonArray conditions && conditions.Count == 0 && e?["priority"]?.GetValue<int>() == 200))))
                    throw new InvalidDataException("The cooked proxy does not keep the graph and the animation mounts asked for.");
                files.Add(new(graphDepot, graphBytes)); files.Add(new(entityDepot, entityBytes));
                variants.Add(new { gender, mode, entity = entityDepot, graph = graphDepot, addedNodes = added, entitySha256 = Sha(entityBytes), graphSha256 = Sha(graphBytes) });
                variantNames.Add(gender + " / " + mode);
            }
        }

        // The archive, read back resource by resource (WorldResourceWriter.Pack checks it).
        progress?.Report("Packing " + archiveName);
        // The archive alone (to install by hand when testing) and the receipt stay in the resource's
        // build folder: nothing is left loose in the folder the package goes to (a server's resources).
        var native = Path.Combine(resource, "build");
        var raw = Path.Combine(native, archiveName);
        if (Directory.Exists(raw)) Directory.Delete(raw, true);
        Directory.CreateDirectory(raw);
        var archivePath = Path.Combine(native, archiveName + ".archive");
        if (File.Exists(archivePath)) File.Delete(archivePath);
        WorldResourceWriter.Pack(gameDirectory, new GeneratedWorld("", [], []), raw, archivePath, ct, files);
        var archiveBytes = File.ReadAllBytes(archivePath);
        Directory.Delete(raw, true);

        Directory.CreateDirectory(Path.Combine(resource, "dist"));
        var zip = Path.Combine(resource, "dist", archiveName + ".zip");
        using (var z = ZipFile.Open(zip, ZipArchiveMode.Create)) z.CreateEntryFromFile(archivePath, "archive/pc/mod/" + archiveName + ".archive", CompressionLevel.Optimal);
        File.WriteAllText(Path.Combine(resource, "graph.locomotion.json"), graphJson);
        var package = new
        {
            schema = "open77.locomotion-package/1", id = graph.Id, name = graph.Name, revision,
            graph = "graph.locomotion.json", channelPrefix = NativeGraph.ChannelPrefix, sampleSlots = NativeGraph.SampleSlots,
            clips = graph.Clips.Select((c, i) => new { id = c.Id, selector = i, animation = names[i], duration = c.Duration }),
            variants, archive = "dist/" + Path.GetFileName(zip), archiveSha256 = Sha(archiveBytes), zipSha256 = Sha(File.ReadAllBytes(zip)),
            sourceArchiveSha256 = sourceHash
        };
        File.WriteAllText(Path.Combine(resource, "package.json"), JsonSerializer.Serialize(package, PackageJson));
        WriteResource(resource, graph.Id, Path.GetFileName(zip));
        File.WriteAllText(Path.Combine(native, "package-receipt.json"), JsonSerializer.Serialize(new
        {
            schema = "open77.locomotion-package-validation/1", nativeAssetsValidated = true, runtimeValidated = false, style = graph.Id, revision,
            assets = files.Count, sourceArchiveSha256 = sourceHash, archiveSha256 = Sha(archiveBytes), variants
        }, PackageJson));
        progress?.Report("Package ready: " + resource);
        return new LocomotionPackageResult(resource, resourceName, revision, archivePath, Sha(archiveBytes), zip, graph.Clips.Length, files.Count, variantNames);
    }

    private static readonly JsonSerializerOptions PackageJson = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // A lone .anims for modders (and its check beside it): <folder>\<name>.anims.
    public static string WriteAnims(GameArchiveIndex index, RigAnimation a, string name, string folder)
    {
        var cooked = AnimsCooker.Cook(index, a, name);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name + ".anims");
        File.WriteAllBytes(path, cooked.Bytes);
        File.WriteAllText(path + ".validation.json", JsonSerializer.Serialize(new
        {
            passed = true, rig = cooked.Rig, rigPath = a.Rig.DepotPath, animation = name, jointCount = cooked.Joints, duration = cooked.Duration,
            positionError = cooked.PositionError, rotationError = cooked.RotationError, sha256 = Sha(cooked.Bytes)
        }, PackageJson));
        return path;
    }

    // open77.lua, register.lua and README.txt of a package resource.
    public static void WriteResource(string resourceDirectory, string id, string zipName)
    {
        if (!LocomotionGraph.IsIdentifier(id) || Path.GetFileName(zipName) != zipName || !zipName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            || zipName.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.')))
            throw new InvalidDataException("Invalid locomotion resource name.");
        foreach (var relative in new[] { "package.json", "graph.locomotion.json", "dist/" + zipName })
            if (!File.Exists(Path.Combine(resourceDirectory, relative))) throw new InvalidDataException("Missing package file: " + relative);
        File.WriteAllText(Path.Combine(resourceDirectory, "open77.lua"), $$"""
            resource 'open77_locomotion_{{id}}'
            version '1.0.0'
            description 'Custom locomotion exported by NCWE Studio'
            shared_script 'register.lua'
            files { 'package.json', 'graph.locomotion.json' }
            preload_mod 'dist/{{zipName}}'
            permissions { 'locomotion.register' }
            """ + "\n");
        File.WriteAllText(Path.Combine(resourceDirectory, "register.lua"), """
            local style, reason = Open77.locomotion.register('package.json')
            assert(style, 'Locomotion package registration failed: ' .. tostring(reason))
            """ + "\n");
        File.WriteAllText(Path.Combine(resourceDirectory, "README.txt"), $$"""
            {{id}} - Open77 custom locomotion (made with NCWE Studio)

            Extract this resource into your server's resources directory and ensure
            open77_locomotion_{{id}}. The launcher installs its preload archive before
            starting Cyberpunk. Already running clients must restart after installation.

            In the resource that controls player styles, declare:
              dependency 'open77_locomotion_{{id}}'
              permissions { 'locomotion.control', 'locomotion.read' }

            Server Lua:
              local ok, reason = Open77.locomotion.set(playerId, '{{id}}')
              local selected = Open77.locomotion.get(playerId)
              Open77.locomotion.reset(playerId)

            Play one of the package's clips (after set):
              local ok, handle = Open77.locomotion.playClip(playerId, '<clip id>', { speed = 1.0, blendInMs = 80, blendOutMs = 120 })
              Open77.locomotion.stopClip(playerId, handle)

            set also accepts { durationMs = 60000, resetOnDeath = true }.
            The assigning resource owns the selection and releases it on stop.
            Native movement, collision and gameplay remain authoritative. The graph
            drives presentation bodies (remote players and local third-person view).
            Vehicle/workspot, airborne, traversal, swimming and combat poses retain
            native ownership. A missing/unregistered package keeps the native gait.

            Built-in parameters: speed (m/s), directionX/directionY (unit direction
            in the rendered body basis), grounded, crouched and sprinting. mounted
            remains false while custom locomotion is active. Other parameters keep
            their authored defaults.

            The export validates native asset structure and archive round trips.
            Test your clips on both bodies in game before distributing.
            An Open77 client and server with locomotion package v1 support are required.
            """ + "\n");
    }

    private static byte[] Extract(Archive archive, string depot)
    {
        ulong hash = WolvenKit.Common.FNV1A.FNV1A64HashAlgorithm.HashString(NativeGraph.Depot(depot));
        if (!archive.Files.TryGetValue(hash, out var entry)) throw new InvalidDataException("The installed Open77 archive has no " + depot + ".");
        using var data = new MemoryStream();
        entry.Extract(data);
        return data.ToArray();
    }

    // A CR2W file as the JSON WolvenKit's "convert serialize" writes ({"Header", "Data": {"RootChunk"}}).
    public static JsonObject Serialize(byte[] bytes)
    {
        using var file = CustomCr2w.Read(bytes);
        var json = RedJsonSerializer.Serialize(new RedFileDto(file));
        return JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { MaxDepth = 4096 })!.AsObject();
    }

    public static byte[] Deserialize(JsonObject document)
    {
        var dto = RedJsonSerializer.Deserialize<RedFileDto>(document.ToJsonString(NativeGraph.JsonOptions)) ?? throw new InvalidDataException("A native resource could not be rebuilt.");
        var file = dto.Data ?? throw new InvalidDataException("A native resource has no data.");
        using var stream = new MemoryStream();
        using (var writer = new CR2WWriter(stream, Encoding.UTF8, true)) writer.WriteFile(file);
        return stream.ToArray();
    }

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}

// Open77's custom sample layers grafted into a player proxy's animation graph (JSON surgery on
// WolvenKit's serialization), ported from Open77's native graph compiler.
public static class NativeGraph
{
    public const int SampleSlots = 8;
    public const string ChannelPrefix = "open77Locomotion";
    // Bumped when native compilation changes so installed packages never reuse old depot paths.
    public const string Revision = "open77.locomotion-compiler/2";
    public static readonly JsonSerializerOptions JsonOptions = new() { MaxDepth = 4096, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static IEnumerable<JsonObject> Walk(JsonNode? document)
    {
        var pending = new Stack<JsonNode>();
        if (document != null) pending.Push(document);
        while (pending.Count > 0)
        {
            var node = pending.Pop();
            if (node is JsonObject obj)
            {
                yield return obj;
                foreach (var child in obj.Reverse()) if (child.Value != null) pending.Push(child.Value);
            }
            else if (node is JsonArray array)
                foreach (var child in array.Reverse()) if (child != null) pending.Push(child);
        }
    }

    public static string Text(JsonNode? value) => value is JsonValue v && v.TryGetValue<string>(out var s) ? s : value is JsonValue n ? n.ToJsonString() : "";
    private static double Number(JsonNode? value) => value == null ? double.NaN : double.Parse(value.ToJsonString().Trim('"'), CultureInfo.InvariantCulture);
    public static string Depot(string path)
    {
        path = path.Replace('/', '\\');
        while (path.Contains("\\\\", StringComparison.Ordinal)) path = path.Replace("\\\\", "\\");
        return path;
    }
    private static JsonObject CName(string value) => new() { ["$type"] = "CName", ["$storage"] = "string", ["$value"] = value };
    private static JsonObject Link(string type, JsonNode? node) => new() { ["$type"] = type, ["node"] = node };
    private static Dictionary<string, JsonObject> Definitions(JsonNode document)
    {
        var result = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var node in Walk(document))
            if (node["HandleId"] is { } handle && node["Data"] is JsonObject data && !result.TryAdd(Text(handle), data))
                throw new InvalidDataException("Duplicate native handle: " + Text(handle));
        return result;
    }
    private static JsonObject? Resolve(JsonNode? wrapper, Dictionary<string, JsonObject> definitions)
        => wrapper?["Data"] as JsonObject ?? (definitions.TryGetValue(Text(wrapper?["HandleRefId"]), out var data) ? data : null);

    public static string GraphPath(JsonObject entity)
    {
        var paths = Roots(entity).Select(n => Depot(Text(n["graph"]?["DepotPath"]?["$value"]))).Distinct().ToArray();
        if (paths.Length != 1 || !paths[0].StartsWith(@"cyberm\animgraphs\", StringComparison.Ordinal) || !paths[0].EndsWith(".animgraph", StringComparison.Ordinal))
            throw new InvalidDataException("The Open77 proxy's graph layout is not one this exporter knows.");
        return paths[0];
    }

    private static JsonObject[] Roots(JsonNode entity)
    {
        var roots = Walk(entity).Where(n => Text(n["$type"]) == "entAnimatedComponent" && Text(n["name"]?["$value"]) == "root").ToArray();
        if (roots.Length != 2) throw new InvalidDataException("Expected both Open77 root animation components.");
        return roots;
    }

    public static void Mount(JsonObject entity, string graphPath, IReadOnlyList<string> banks)
    {
        if (banks.Count is < 1 or > 128 || banks.Distinct(StringComparer.Ordinal).Count() != banks.Count) throw new InvalidDataException("Invalid animation bank list.");
        foreach (var root in Roots(entity))
        {
            var entries = root["animations"]!["gameplay"]!.AsArray();
            var prototype = entries.FirstOrDefault(n => Depot(Text(n?["animSet"]?["DepotPath"]?["$value"])).StartsWith(@"cyberm\animations\", StringComparison.Ordinal))
                ?? throw new InvalidDataException("The Open77 animation mount prototype is missing.");
            foreach (var bank in banks)
            {
                var entry = prototype.DeepClone();
                entry["animSet"]!["DepotPath"]!["$value"] = Depot(bank);
                // The male template's first custom bank is gated by Wea_Fists: locomotion clips
                // must be resident while unarmed too.
                entry["variableNames"] = new JsonArray();
                entry["priority"] = 200;
                entries.Add(entry);
            }
            root["animations"]!["hash"] = AnimationSetupHash(entries);
            root["graph"]!["DepotPath"]!["$value"] = Depot(graphPath);
        }
    }

    // Matches Open77's scripts/animation_setup_hash.py: sorted compact JSON, normalized depot paths, FNV-1a.
    public static string AnimationSetupHash(JsonArray entries)
    {
        var normalized = entries.DeepClone();
        foreach (var n in Walk(normalized)) if (Text(n["$type"]) == "ResourcePath") n["$value"] = Depot(Text(n["$value"]));
        using var bytes = new MemoryStream();
        using (var writer = new Utf8JsonWriter(bytes, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            void WriteSorted(JsonNode? n)
            {
                if (n is JsonObject obj)
                {
                    writer.WriteStartObject();
                    foreach (var (key, value) in obj.OrderBy(kv => kv.Key, StringComparer.Ordinal)) { writer.WritePropertyName(key); WriteSorted(value); }
                    writer.WriteEndObject();
                }
                else if (n is JsonArray array) { writer.WriteStartArray(); foreach (var v in array) WriteSorted(v); writer.WriteEndArray(); }
                else if (n != null) n.WriteTo(writer, JsonOptions);
                else writer.WriteNullValue();
            }
            WriteSorted(normalized);
        }
        return Hash(bytes.ToArray()).ToString(CultureInfo.InvariantCulture);
    }

    public static ulong Hash(ReadOnlySpan<byte> bytes)
    {
        ulong hash = 14695981039346656037;
        foreach (var b in bytes) hash = unchecked((hash ^ b) * 1099511628211);
        return hash;
    }

    public static int Graft(JsonObject document, IReadOnlyList<string> animations)
    {
        if (animations.Count is < 1 or > 128 || animations.Distinct(StringComparer.Ordinal).Count() != animations.Count || animations.Any(string.IsNullOrWhiteSpace))
            throw new InvalidDataException("Expected 1 to 128 unique native animation names.");
        var root = document["Data"]!["RootChunk"]!.AsObject();
        var features = root["animFeatures"]!.AsArray();
        if (features.Any(f => Text(f?["name"]?["$value"]).StartsWith(ChannelPrefix, StringComparison.Ordinal)))
            throw new InvalidDataException("This graph already holds a custom locomotion layer.");
        var definitions = Definitions(document);
        var corrections = definitions.Values.Where(n => Text(n["$type"]) == "animAnimNode_PoseCorrection").ToArray();
        if (corrections.Length != 1) throw new InvalidDataException("Expected one native pose correction.");
        var seam = corrections[0]["inputLink"]!.AsObject();
        var visited = new HashSet<JsonObject>(ReferenceEqualityComparer.Instance);
        while (Resolve(seam["node"], definitions) is { } node)
        {
            if (!visited.Add(node)) throw new InvalidDataException("Cyclic native pose controls.");
            var group = Text(Resolve(node["weightNode"]?["node"], definitions)?["group"]?["$value"]);
            if (Text(node["$type"]) == "animAnimNode_BlendMultiple" && group == "open77SwimmingWeight")
            {
                if (node["inputNodes"]?.AsArray().Count != 2 || Number(node["minWeight"]) != 0 || Number(node["maxWeight"]) != 1)
                    throw new InvalidDataException("Unexpected swimming pose selector.");
                seam = node["inputNodes"]![0]!.AsObject();
            }
            else if (Text(node["$type"]) == "animAnimNode_Ik2" && group is "open77RpContactWeight" or "open77Pointing") seam = node["inputPoseNode"]!.AsObject();
            else break;
        }
        foreach (var mask in new[] { "r_arm_LS", "l_arm_LS" })
        {
            var node = Resolve(seam["node"], definitions);
            if (node == null || Text(node["$type"]) != "animAnimNode_BlendOverride" || Text(Resolve(node["blendMethod"], definitions)?["maskName"]?["$value"]) != mask)
                throw new InvalidDataException("The Open77 carrier arm layer is missing or incompatible.");
            seam = node["inputNode"]!.AsObject();
        }
        long handleId = definitions.Keys.Select(long.Parse).Max() + 1;
        var minted = new List<string>();
        JsonObject Node(string type)
        {
            var shape = definitions.Values.FirstOrDefault(n => Text(n["$type"]) == type) ?? throw new InvalidDataException("Missing native node prototype: " + type);
            var data = new JsonObject();
            foreach (var (key, value) in shape)
            {
                static bool IsLink(JsonNode? n) => n is JsonObject o && Text(o["$type"]).EndsWith("Link", StringComparison.Ordinal);
                if (IsLink(value) || (value is JsonArray a && a.Any(IsLink))) continue;
                data[key] = value?.DeepClone();
            }
            // None of these sample/value nodes requires a borrowed native sub-object.
            foreach (var key in new[] { "motionProvider", "syncMethod", "poseInfoLogger", "visMask" }) if (data.ContainsKey(key)) data[key] = null;
            var id = (handleId++).ToString(CultureInfo.InvariantCulture); minted.Add(id);
            return new JsonObject { ["HandleId"] = id, ["Data"] = data };
        }
        JsonObject Float(string group, string field)
        {
            var n = Node("animAnimNode_FloatInput"); n["Data"]!["group"] = CName(group); n["Data"]!["name"] = CName(field);
            return Link("animFloatLink", n);
        }
        JsonObject Selector(string group)
        {
            var n = Node("animAnimNode_IntInput"); n["Data"]!["group"] = CName(group); n["Data"]!["name"] = CName("explorationType");
            var converter = Node("animAnimNode_IntToFloatConverter"); converter["Data"]!["inputNode"] = Link("animIntLink", n);
            return Link("animFloatLink", converter);
        }
        JsonObject Blend(IEnumerable<JsonNode> nodes, JsonObject weight)
        {
            var list = nodes.ToArray(); var n = Node("animAnimNode_BlendMultiple"); var data = n["Data"]!;
            data["inputValues"] = new JsonArray([.. list.Select((_, i) => (JsonNode?)JsonValue.Create(i))]);
            data["sortedInputValues"] = data["inputValues"]!.DeepClone();
            data["minWeight"] = 0; data["maxWeight"] = list.Length - 1;
            data["radialBlending"] = 0; data["timeWarpingEnabled"] = 0;
            data["weightNode"] = weight;
            data["inputNodes"] = new JsonArray([.. list.Select(p => (JsonNode?)Link("animPoseLink", p))]);
            return n;
        }
        var pose = seam["node"] ?? throw new InvalidDataException("Missing base pose."); seam["node"] = null;
        for (int slot = 0; slot < SampleSlots; slot++)
        {
            var group = ChannelPrefix + slot;
            var samples = new List<JsonNode>();
            foreach (var animation in animations)
            {
                var n = Node("animAnimNode_SkFrameAnim"); var data = n["Data"]!;
                data["animation"] = CName(animation);
                foreach (var key in new[] { "isLooped", "applyMotion", "collectEvents", "fireAnimLoopEvent", "clipFront", "clipEnd", "resume", "fireAnimEndOnceOnAnimEnd", "convertToAdditive" }) data[key] = 0;
                foreach (var key in new[] { "clipFrontByEvent", "clipEndByEvent", "popDataByTag", "pushDataByTag", "pushSafeCutTag" }) data[key] = CName("None");
                data["progressLink"] = Link("animFloatLink", null); data["frameLink"] = Link("animFloatLink", null);
                data["timeLink"] = Float(group, "playbackTime"); samples.Add(n);
            }
            // One clip needs no selector; the public channel still exists for a uniform ABI.
            var bank = samples.Count == 1 ? samples[0] : Blend(samples, Selector(group));
            pose = Blend([pose, bank], Float(group + "Weight", "rotateDegree"));
            foreach (var (name, type) in new[] { (group, "animAnimFeature_NPCExploration"), (group + "Weight", "AnimFeature_PhotomodeBodyPartRotate") })
                features.Add(new JsonObject { ["$type"] = "animAnimFeatureEntry", ["name"] = CName(name), ["className"] = CName(type), ["debugEnabled"] = 0, ["forceAllocate"] = 0 });
        }
        seam["node"] = pose;
        foreach (var id in minted) root["nodesToInit"]!.AsArray().Add(new JsonObject { ["HandleRefId"] = id });
        Canonicalize(root, Definitions(document));
        Validate(document, animations);
        return minted.Count;
    }

    private static void Canonicalize(JsonNode root, Dictionary<string, JsonObject> definitions)
    {
        var placed = new HashSet<string>(StringComparer.Ordinal);
        void Visit(JsonNode? node)
        {
            if (node is JsonObject obj)
            {
                var id = Text(obj["HandleId"]); var reference = Text(obj["HandleRefId"]);
                if (id.Length > 0 && obj["Data"] is JsonObject)
                {
                    if (!placed.Add(id)) { obj.Remove("HandleId"); obj.Remove("Data"); obj["HandleRefId"] = id; return; }
                }
                else if (reference.Length > 0 && definitions.TryGetValue(reference, out var data) && placed.Add(reference))
                {
                    obj.Remove("HandleRefId"); obj["HandleId"] = reference; obj["Data"] = data.DeepClone();
                }
                foreach (var value in obj.ToArray()) Visit(value.Value);
            }
            else if (node is JsonArray array) foreach (var value in array) Visit(value);
        }
        Visit(root);
    }

    public static void Validate(JsonObject document, IReadOnlyList<string> animations)
    {
        var definitions = Definitions(document);
        foreach (var n in Walk(document))
            if (n["HandleRefId"] is { } reference && Text(reference) != "-1" && !definitions.ContainsKey(Text(reference)))
                throw new InvalidDataException("Dangling native graph reference: " + Text(reference));
        var root = document["Data"]!["RootChunk"]!;
        var registered = root["nodesToInit"]!.AsArray().Select(n => Text(n?["HandleId"] ?? n?["HandleRefId"])).ToHashSet(StringComparer.Ordinal);
        var names = root["animFeatures"]!.AsArray().Select(n => Text(n?["name"]?["$value"])).ToArray();
        for (int slot = 0; slot < SampleSlots; slot++)
        {
            var group = ChannelPrefix + slot;
            if (names.Count(n => n == group) != 1 || names.Count(n => n == group + "Weight") != 1)
                throw new InvalidDataException("Missing or duplicate locomotion feature channel.");
            var clips = definitions.Where(kv => Text(kv.Value["$type"]) == "animAnimNode_SkFrameAnim" && Text(Resolve(kv.Value["timeLink"]?["node"], definitions)?["group"]?["$value"]) == group).ToArray();
            if (clips.Length != animations.Count || !clips.Select(kv => Text(kv.Value["animation"]?["$value"])).ToHashSet().SetEquals(animations))
                throw new InvalidDataException("The native sample bank does not hold every animation asked for.");
            foreach (var (id, n) in clips)
                if (!registered.Contains(id) || Number(n["applyMotion"]) != 0 || Number(n["collectEvents"]) != 0 || Number(n["isLooped"]) != 0)
                    throw new InvalidDataException("Unsafe or unregistered custom animation sampler.");
            foreach (var (id, n) in definitions.Where(kv => Text(kv.Value["group"]?["$value"]) is var g && (g == group || g == group + "Weight")))
                if (!registered.Contains(id)) throw new InvalidDataException("A custom animation input was not registered.");
            var selectors = definitions.Where(kv => Text(kv.Value["$type"]) == "animAnimNode_BlendMultiple" &&
                Text(Resolve(Resolve(kv.Value["weightNode"]?["node"], definitions)?["inputNode"]?["node"], definitions)?["group"]?["$value"]) == group).ToArray();
            if (selectors.Length != (animations.Count > 1 ? 1 : 0)) throw new InvalidDataException("Missing or duplicate custom clip selector.");
            foreach (var (id, n) in selectors)
            {
                var values = n["inputValues"]?.AsArray(); var sorted = n["sortedInputValues"]?.AsArray(); var inputs = n["inputNodes"]?.AsArray();
                if (!registered.Contains(id) || values?.Count != animations.Count || sorted?.Count != animations.Count || inputs?.Count != animations.Count ||
                    Number(n["minWeight"]) != 0 || Number(n["maxWeight"]) != animations.Count - 1 || Number(n["timeWarpingEnabled"]) != 0 || n["motionProvider"] != null || n["syncMethod"] != null)
                    throw new InvalidDataException("Invalid custom clip selector bounds or synchronization.");
                for (int i = 0; i < animations.Count; i++)
                    if (Number(values![i]) != i || Number(sorted![i]) != i || Text(Resolve(inputs![i]?["node"], definitions)?["animation"]?["$value"]) != animations[i])
                        throw new InvalidDataException("The custom clip selector's order changed.");
            }
        }
    }
}
