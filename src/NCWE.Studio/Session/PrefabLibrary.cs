// SPDX-License-Identifier: GPL-3.0-only
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NCWE.Studio.Session;

// Saved prefabs: one "<name>.ncwe-prefab.json" per prefab (the format the MCP server's
// prefab_save writes, so agents and the editor share one library) and an optional
// "<name>.ncwe-prefab.png" thumbnail. The folder is <state>\Prefabs (%LOCALAPPDATA%\NCWE\Prefabs).
internal static partial class PrefabLibrary
{
    public sealed record Entry(string Name, string Description, DateTimeOffset Saved, int Items, string Path, string? Thumbnail, string Contents);

    public static string Directory => System.IO.Path.Combine(StudioSettings.StateDirectory, "Prefabs");

    // The JSON shape of prefabs and clipboard contents (the automation pipe's own settings).
    public static readonly JsonSerializerOptions Json = new()
    {
        IncludeFields = true, NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    [GeneratedRegex(@"[^\w\- ]")] private static partial Regex Unsafe();

    // Subfolders of the prefab library: "Folder / Name" names a subfolder (PrefabFolders).
    public static string PathOf(string name) => PrefabFolders.PathOf(name);

    public static string ThumbnailOf(string path) => path[..^".json".Length] + ".png";

    // The open folder of the library (folder tiles first), or every folder while the search box holds text (PrefabFolders).
    public static IReadOnlyList<Entry> List() => PrefabFolders.List();

    public static StudioSession.Prefab Load(string path)
    {
        var file = JsonNode.Parse(File.ReadAllText(path)) ?? throw new InvalidDataException("Empty prefab file.");
        return file["prefab"].Deserialize<StudioSession.Prefab>(Json) ?? throw new InvalidDataException("This prefab file has no prefab.");
    }

    // Writes (or replaces) a prefab; returns its path.
    public static string Save(StudioSession.Prefab prefab, string name, string description)
    {
        System.IO.Directory.CreateDirectory(Directory);
        string path = PathOf(name);
        var file = new JsonObject
        {
            ["name"] = name.Trim(), ["description"] = description, ["saved"] = DateTimeOffset.Now.ToString("O"),
            ["items"] = prefab.Items.Length, ["prefab"] = JsonSerializer.SerializeToNode(prefab with { Name = name.Trim() }, Json)
        };
        File.WriteAllText(path + ".tmp", file.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(path + ".tmp", path, true);
        return path;
    }

    public static void Delete(string path)
    {
        // A folder tile deletes its folder when it is empty.
        if (PrefabFolders.Delete(path)) return;
        File.Delete(path);
        if (File.Exists(ThumbnailOf(path))) File.Delete(ThumbnailOf(path));
    }

    // A prefab stays in its folder unless the new name gives another; a folder tile renames its folder (PrefabFolders).
    public static string Rename(string path, string name) => PrefabFolders.Rename(path, name);
}
