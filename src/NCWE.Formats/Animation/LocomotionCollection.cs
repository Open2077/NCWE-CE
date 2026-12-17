// SPDX-License-Identifier: GPL-3.0-only
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NCWE.Core.Animation.Locomotion;

namespace NCWE.Formats.Animation;

public sealed record LocomotionCollectionResult(string ResourceDirectory, string ResourceName, string ZipPath,
    int Styles, int Clips, int Archives);

/// <summary>Groups existing exports without replacing their individual graphs or recooking native assets.</summary>
public static class LocomotionCollection
{
    public const int MaximumStyles = 1024;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private sealed record Source(string Id, string Name, string Kind, string GraphJson, LocomotionGraph Graph,
        JsonObject Metadata, string Zip, string Entry, long Length, string ArchiveHash);

    public static LocomotionCollectionResult Export(string id, string name, IReadOnlyList<string> resources,
        string outputDirectory, CancellationToken ct = default)
    {
        if (!LocomotionGraph.IsIdentifier(id) || string.IsNullOrWhiteSpace(name) || name.Length > 120)
            throw new InvalidDataException("A collection needs a valid id and a name of 1 to 120 characters.");
        if (resources.Count is < 1 or > MaximumStyles)
            throw new InvalidDataException($"Choose between 1 and {MaximumStyles} exported packages.");
        string resourceName = "open77_locomotion_collection_" + id;
        if (resourceName.Length > 64)
            throw new InvalidDataException("The collection id is too long: the generated resource name must fit in 64 characters.");
        string output = Path.GetFullPath(outputDirectory), target = Path.Combine(output, resourceName);
        if (Directory.Exists(target) || File.Exists(target))
            throw new IOException("The collection already exists; choose a new output folder: " + target);
        foreach (string resource in resources)
        {
            string sourceRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(resource));
            if (target.StartsWith(sourceRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Choose an output folder outside the original exported resources.");
        }
        var sources = resources.Select(path => Read(path, ct)).ToArray();
        if (sources.Select(s => s.Id).Distinct(StringComparer.Ordinal).Count() != sources.Length)
            throw new InvalidDataException("Two packages have the same style id. Keep one revision of each style.");
        // Windows resource files are case-insensitive even though graph IDs are not.
        if (sources.Select(s => s.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != sources.Length)
            throw new InvalidDataException("Style ids must not differ only by letter case in a collection.");
        var entries = new Dictionary<string, Source>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in sources)
        {
            if (entries.TryGetValue(s.Entry, out var old) && (old.ArchiveHash != s.ArchiveHash || old.Length != s.Length))
                throw new InvalidDataException("Conflicting native archive filename: " + s.Entry);
            entries.TryAdd(s.Entry, s);
        }
        Directory.CreateDirectory(output);
        string stage = Path.Combine(output, "." + resourceName + ".staging-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            Directory.CreateDirectory(Path.Combine(stage, "dist"));
            string zipRelative = "dist/" + id + ".zip", zipPath = Path.Combine(stage, zipRelative);
            using (var result = ZipFile.Open(zipPath, ZipArchiveMode.Create))
                foreach (var s in entries.Values)
                {
                    ct.ThrowIfCancellationRequested();
                    using var original = ZipFile.OpenRead(s.Zip);
                    var entry = original.GetEntry(s.Entry) ?? throw new InvalidDataException("An input archive changed during export.");
                    using var input = entry.Open();
                    using var destination = result.CreateEntry(s.Entry, CompressionLevel.Optimal).Open();
                    if (CopyHash(input, destination, ct) != s.ArchiveHash)
                        throw new InvalidDataException("An input archive changed during export: " + s.Id);
                }
            string zipHash = FileHash(zipPath);
            var catalogue = new List<object>();
            var lua = new StringBuilder("-- Generated catalogue; each style keeps its own state machine.\nOpen77LocomotionCollection = {\n  id = ")
                .Append(Quote(id)).Append(", name = ").Append(Quote(name)).Append(", styles = {\n");
            foreach (var s in sources)
            {
                ct.ThrowIfCancellationRequested();
                string prefix = "styles/" + s.Id;
                Directory.CreateDirectory(Path.Combine(stage, prefix));
                // Preserve the exact graph, its selectors and its native revision.
                File.WriteAllText(Path.Combine(stage, prefix, "graph.locomotion.json"), s.GraphJson);
                s.Metadata["graph"] = "graph.locomotion.json";
                s.Metadata["archive"] = "../../" + zipRelative;
                s.Metadata["archiveEntry"] = s.Entry;
                s.Metadata["zipSha256"] = zipHash;
                File.WriteAllText(Path.Combine(stage, prefix, "package.json"), s.Metadata.ToJsonString(Json));
                var clips = s.Graph.Clips.Select(c => new { id = c.Id, name = c.Name }).ToArray();
                catalogue.Add(new { id = s.Id, name = s.Name, kind = s.Kind, package = prefix + "/package.json", clips });
                lua.Append("    { id = ").Append(Quote(s.Id)).Append(", name = ").Append(Quote(s.Name))
                    .Append(", kind = ").Append(Quote(s.Kind)).Append(", package = ").Append(Quote(prefix + "/package.json")).Append(", clips = {\n");
                foreach (var c in s.Graph.Clips)
                    lua.Append("      { id = ").Append(Quote(c.Id)).Append(", name = ").Append(Quote(c.Name)).Append(" },\n");
                lua.Append("    } },\n");
            }
            lua.Append("  }\n}\n");
            File.WriteAllText(Path.Combine(stage, "catalogue.lua"), lua.ToString());
            File.WriteAllText(Path.Combine(stage, "collection.json"), JsonSerializer.Serialize(new
            {
                schema = "open77.locomotion-collection/1", id, name, styles = catalogue, archive = zipRelative, zipSha256 = zipHash,
                runtimeValidated = false
            }, Json));
            File.WriteAllText(Path.Combine(stage, "register.lua"), """
                for _, entry in ipairs(Open77LocomotionCollection.styles) do
                    local registered, reason = Open77.locomotion.register(entry.package)
                    assert(registered == entry.id, 'Collection registration failed for ' .. entry.id .. ': ' .. tostring(reason))
                end
                exports('catalogue', function() return Open77LocomotionCollection end)
                """ + "\n");
            // Explicit files keep this usable by manifests without recursive glob support.
            var manifest = new StringBuilder("resource ").Append(Quote(resourceName)).Append("\nversion '1.0.0'\n")
                .Append("shared_script 'catalogue.lua'\nshared_script 'register.lua'\npermission 'locomotion.register'\npreload_mod ")
                .Append(Quote(zipRelative)).Append("\nfiles { 'collection.json',\n");
            foreach (var s in sources)
                manifest.Append("  ").Append(Quote("styles/" + s.Id + "/package.json")).Append(", ")
                    .Append(Quote("styles/" + s.Id + "/graph.locomotion.json")).Append(",\n");
            manifest.Append("}\n");
            File.WriteAllText(Path.Combine(stage, "open77.lua"), manifest.ToString());
            File.WriteAllText(Path.Combine(stage, "README.txt"), $$"""
                {{name}} — {{sources.Length}} independent Open77 styles in one resource / one preload ZIP.

                Install {{resourceName}} and stop the original resources for these style IDs.
                Do not run the original per-package example controllers alongside your menu.
                Keep the original exports as backups. This export does not modify them.
                Clients restart after installing the preload ZIP. More than 64 simultaneous
                packages requires the Open77 collection-capable client/server update (1024 limit).

                In your menu resource:
                  dependency '{{resourceName}}'
                  permissions { 'locomotion.control', 'locomotion.read' }

                Server Lua (inside a started thread, command or event callback):
                  -- Do not call another resource's exports during top-level initialization.
                  local catalogue = exports['{{resourceName}}']:catalogue()
                  -- catalogue.styles: { id, name, kind, package, clips = { {id, name}, ... } }
                  -- Validate the player's requested style against this catalogue, then:
                  local ok, reason = Open77.locomotion.set(playerId, catalogue.styles[1].id)
                  -- A kind='style' entry follows its own movement states and transitions.
                  -- For kind='clips', set its style first, then play a declared clip:
                  -- Open77.locomotion.playClip(playerId, clipId, { blendInMs=120, blendOutMs=160 })
                  -- Open77.locomotion.reset(playerId) restores native movement.

                Use one controller resource for all menu selections: assignments are resource-owned.
                Each original graph, clip selector, revision and native archive is preserved.
                Changing styles is the existing package switch; it does not add a crossfade
                between separate graphs. Transitions inside each style remain intact.
                Export checks structure and hashes, not foot sliding or native playback.
                Test your chosen styles in game on both body families and a second viewer.
                """ + "\n");
            ct.ThrowIfCancellationRequested();
            Directory.Move(stage, target);
            return new(target, resourceName, Path.Combine(target, zipRelative), sources.Length,
                sources.Sum(s => s.Graph.Clips.Length), entries.Count);
        }
        finally
        {
            // This unique staging directory was created above; never remove the target or inputs.
            if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
        }
    }

    private static Source Read(string directory, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string root = Path.GetFullPath(directory);
        var meta = JsonNode.Parse(ReadJson(SafeFile(root, "package.json"))) as JsonObject
            ?? throw new InvalidDataException("Expected package.json object.");
        string Text(string key) => meta[key]?.GetValue<string>() ?? throw new InvalidDataException("Missing package field: " + key);
        string id = Text("id"), revision = Text("revision");
        if (Text("schema") != "open77.locomotion-package/1" || !LocomotionGraph.IsIdentifier(id) || !Digest(revision)
            || Text("channelPrefix") != "open77Locomotion" || meta["sampleSlots"]?.GetValue<int>() != 8)
            throw new InvalidDataException("Invalid locomotion package: " + root);
        string graphJson = ReadJson(SafeFile(root, Text("graph")));
        var graph = LocomotionGraph.FromJson(graphJson);
        graph.RequireValid();
        if (graph.Id != id || graph.Clips.Length == 0) throw new InvalidDataException("Package and graph identity differ: " + id);
        var clips = meta["clips"] as JsonArray ?? throw new InvalidDataException("Missing package clips.");
        if (clips.Count != graph.Clips.Length) throw new InvalidDataException("Package and graph clips differ: " + id);
        for (int i = 0; i < clips.Count; ++i)
            if (clips[i]?["id"]?.GetValue<string>() != graph.Clips[i].Id || clips[i]?["selector"]?.GetValue<int>() != i
                || clips[i]?["animation"]?.GetValue<string>() != "open77__" + id + "_" + graph.Clips[i].Id
                || clips[i]?["duration"] is not JsonValue duration || !duration.TryGetValue<double>(out var seconds)
                || !double.IsFinite(seconds) || Math.Abs(seconds - graph.Clips[i].Duration) > 1e-6)
                throw new InvalidDataException("Package selector/duration differs from its graph: " + id);
        var variants = meta["variants"] as JsonArray ?? throw new InvalidDataException("Missing proxy variants.");
        var expected = new HashSet<string>(new[] { "Male/native", "Female/native", "Male/mirror", "Female/mirror" });
        foreach (var v in variants)
        {
            string gender = v?["gender"]?.GetValue<string>() ?? "", mode = v?["mode"]?.GetValue<string>() ?? "";
            string prefix = @"open77\locomotion\" + id + @"\" + revision[..12] + @"\" + (gender == "Male" ? "ma" : "wa") + @"\" + mode;
            if (!expected.Remove(gender + "/" + mode) || v?["entity"]?.GetValue<string>() != prefix + ".ent"
                || v?["graph"]?.GetValue<string>() != prefix + ".animgraph") throw new InvalidDataException("Invalid proxy variant: " + id);
        }
        if (expected.Count != 0) throw new InvalidDataException("Incomplete proxy variants: " + id);
        string zip = SafeFile(root, Text("archive")), archiveHash = Text("archiveSha256");
        if (!Digest(archiveHash) || !Digest(Text("zipSha256")) || FileHash(zip) != Text("zipSha256"))
            throw new InvalidDataException("Package archive hash mismatch: " + id);
        using var source = ZipFile.OpenRead(zip);
        // Existing NCWE/Open77 exports have one cooked archive. Other payloads must
        // not be silently discarded while grouping them.
        if (source.Entries.Count != 1) throw new InvalidDataException("Expected one native archive in the original package: " + id);
        var entry = source.Entries[0];
        if (!entry.FullName.StartsWith("archive/pc/mod/", StringComparison.Ordinal)
            || !entry.FullName.EndsWith(".archive", StringComparison.OrdinalIgnoreCase)
            || entry.FullName[15..].Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.'))
            || entry.Length is <= 0 or > 1_073_741_824)
            throw new InvalidDataException("Unexpected native archive entry: " + entry.FullName);
        using var stream = entry.Open();
        if (CopyHash(stream, Stream.Null, ct) != archiveHash) throw new InvalidDataException("Native archive hash mismatch: " + id);
        string kind = graph.Transitions.Length == 0 && graph.States.All(s => s.Motion.Type == "native") ? "clips" : "style";
        return new(id, Text("name"), kind, graphJson, graph, meta, zip, entry.FullName, entry.Length, archiveHash);
    }

    private static string SafeFile(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative)) throw new InvalidDataException("Expected a relative package path.");
        string full = Path.GetFullPath(Path.Combine(root, relative));
        if (!full.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("A package path escapes its resource.");
        for (string? p = full; p is not null && p.Length >= root.Length; p = Path.GetDirectoryName(p))
            if ((File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Package paths cannot use symbolic links.");
        return full;
    }
    private static string ReadJson(string path) => new FileInfo(path).Length <= 2 * 1024 * 1024
        ? File.ReadAllText(path) : throw new InvalidDataException("Package JSON exceeds 2 MiB.");
    private static bool Digest(string s) => s.Length == 64 && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static string FileHash(string path) { using var f = File.OpenRead(path); return Convert.ToHexStringLower(SHA256.HashData(f)); }
    private static string CopyHash(Stream input, Stream output, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        int count;
        while ((count = input.Read(buffer)) > 0) { ct.ThrowIfCancellationRequested(); output.Write(buffer, 0, count); hash.AppendData(buffer, 0, count); }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
    private static string Quote(string s)
    {
        var b = new StringBuilder("\"");
        foreach (char c in s)
            if (c is '\\' or '"') b.Append('\\').Append(c);
            else if (char.IsControl(c)) b.Append('\\').Append(((int)c).ToString("D3", System.Globalization.CultureInfo.InvariantCulture));
            else b.Append(c);
        return b.Append('"').ToString();
    }
}
