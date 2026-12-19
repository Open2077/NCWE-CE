// SPDX-License-Identifier: GPL-3.0-only
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NCWE.Mcp;

// Resources (the guide, the live project, the prefab library), prompts and prefab storage.
internal sealed partial class ToolCatalog
{
    public JsonArray ResourcesJson() =>
    [
        new JsonObject { ["uri"] = "ncwe://guide", ["name"] = "guide", ["title"] = "How to build worlds with NCWE", ["description"] = "Conventions, workflows, asset folders and pitfalls (collision, occlusion, streaming).", ["mimeType"] = "text/markdown" },
        new JsonObject { ["uri"] = "ncwe://project", ["name"] = "project", ["title"] = "Current project", ["description"] = "What the open project changes (live from Studio).", ["mimeType"] = "application/json" },
        new JsonObject { ["uri"] = "ncwe://prefabs", ["name"] = "prefabs", ["title"] = "Prefab library", ["description"] = "Saved prefabs and their contents.", ["mimeType"] = "application/json" },
    ];

    public async Task<JsonObject> ReadResourceAsync(string uri, CancellationToken cancellation)
    {
        (string mime, string text) = uri switch
        {
            "ncwe://guide" => ("text/markdown", Guide.Text),
            "ncwe://project" => ("application/json", (await Call("api.project", null, cancellation)).ToJsonString(JsonOptions.Indented)),
            "ncwe://prefabs" => ("application/json", PrefabList().ToJsonString(JsonOptions.Indented)),
            _ => throw new RpcException(-32002, "Resource not found: " + uri)
        };
        return new JsonObject { ["contents"] = new JsonArray(new JsonObject { ["uri"] = uri, ["mimeType"] = mime, ["text"] = text }) };
    }

    public JsonArray PromptsJson() => new(Guide.Prompts.Select(p => (JsonNode)new JsonObject
    {
        ["name"] = p.Name, ["title"] = p.Title, ["description"] = p.Description,
        ["arguments"] = new JsonArray(p.Arguments.Select(x => (JsonNode)new JsonObject { ["name"] = x.Name, ["description"] = x.Description, ["required"] = x.Required }).ToArray())
    }).ToArray());

    public JsonObject GetPrompt(string name, JsonObject? arguments)
    {
        var prompt = Guide.Prompts.FirstOrDefault(p => p.Name == name) ?? throw new RpcException(-32602, "Unknown prompt: " + name);
        var values = new Dictionary<string, string>();
        if (arguments is not null) foreach (var (key, value) in arguments) values[key] = value?.ToString() ?? "";
        foreach (var argument in prompt.Arguments.Where(x => x.Required && !values.ContainsKey(x.Name)))
            throw new RpcException(-32602, $"Missing argument {argument.Name}.");
        return new JsonObject
        {
            ["description"] = prompt.Description,
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = new JsonObject { ["type"] = "text", ["text"] = prompt.Build(values) } })
        };
    }

    // --- Prefabs (files in the prefab folder and its subfolders; the item format belongs to Studio) -------------

    private const string PrefabSuffix = ".ncwe-prefab.json";
    private static readonly char[] PrefabSeparators = ['/', '\\'];

    // "a/b/name" or "a\b\name" -> its parts, each made safe as Studio names a prefab file. A part made of dots
    // alone is refused: the path stays inside the library.
    private static string[] PrefabParts(string? text)
    {
        string[] raw = (text ?? "").Split(PrefabSeparators, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (raw.Any(p => p.Trim('.').Length == 0))
            throw new InvalidOperationException($"\"{text}\": a prefab path cannot hold \".\" or \"..\" parts.");
        return raw.Select(p => Regex.Replace(p, @"[^\w\- ]", "_").Trim()).Where(p => p.Length > 0).ToArray();
    }

    private static string PrefabRelative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');

    private static string PrefabNameOf(string root, string file) => PrefabRelative(root, file)[..^PrefabSuffix.Length];

    // The file of a prefab name. A name with a folder names its file. A bare name is the root's file when there is
    // one, else the only file of that name in a subfolder (two or more: an error that lists them), else the root's
    // (prefab_place then answers "No prefab named").
    private string PrefabPath(string name)
    {
        string root = _options.PrefabDirectory;
        string[] parts = PrefabParts(name);
        if (parts.Length == 0) throw new InvalidOperationException("A prefab needs a name.");
        string direct = Path.Combine(root, Path.Combine(parts)) + PrefabSuffix;
        if (parts.Length > 1 || File.Exists(direct) || !Directory.Exists(root)) return direct;
        string[] found = Directory.EnumerateFiles(root, parts[0] + PrefabSuffix, SearchOption.AllDirectories).ToArray();
        return found.Length switch
        {
            0 => direct,
            1 => found[0],
            _ => throw new InvalidOperationException($"{found.Length} prefabs are named {parts[0]}: give its folder, one of "
                + string.Join(", ", found.Select(f => PrefabNameOf(root, f))) + "."),
        };
    }

    // "folder" (or a name "a/b/name") picks the subfolder, created when missing. A bare name with no folder replaces
    // the prefab of that name where it is, else goes to the root. The file's "name" is the last part, the name the
    // Library card shows.
    private async Task<ToolResult> PrefabSaveAsync(JsonObject a, CancellationToken ct)
    {
        string root = _options.PrefabDirectory;
        string given = a["name"]!.GetValue<string>();
        string[] folder = PrefabParts(a["folder"]?.GetValue<string>());
        string[] parts = PrefabParts(given);
        if (parts.Length == 0) throw new InvalidOperationException("A prefab needs a name.");
        string name = given.Split(PrefabSeparators, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Last();
        string path = folder.Length > 0 ? Path.Combine(root, Path.Combine(folder.Concat(parts).ToArray())) + PrefabSuffix : PrefabPath(given);
        var reply = await Call("api.prefab.capture", new JsonObject { ["ids"] = a["ids"]!.DeepClone(), ["name"] = name, ["pivot"] = a["pivot"]?.DeepClone() }, ct);
        var prefab = reply["prefab"]!;
        var file = new JsonObject
        {
            ["name"] = name, ["description"] = a["description"]?.GetValue<string>() ?? "", ["saved"] = DateTimeOffset.Now.ToString("O"),
            ["items"] = prefab["Items"]?.AsArray().Count ?? 0, ["prefab"] = prefab.DeepClone()
        };
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path + ".tmp", file.ToJsonString(JsonOptions.Indented), ct);
        File.Move(path + ".tmp", path, true);
        string saved = PrefabNameOf(root, path);
        int slash = saved.LastIndexOf('/');
        return ToolResult.Json(new JsonObject
        {
            ["saved"] = name, ["path"] = saved, ["folder"] = slash < 0 ? "" : saved[..slash], ["file"] = path,
            ["items"] = file["items"]!.DeepClone(), ["skipped"] = reply["skipped"]?.DeepClone()
        });
    }

    // "ground" goes to Studio only when the call gives it: Studio reads it with GetBoolean, so a null fails the call.
    private async Task<ToolResult> PrefabPlaceAsync(JsonObject a, CancellationToken ct)
    {
        string path = PrefabPath(a["name"]!.GetValue<string>());
        if (!File.Exists(path)) return ToolResult.Fail($"No prefab named {a["name"]} (prefab_list).");
        var file = JsonNode.Parse(await File.ReadAllTextAsync(path, ct))!;
        var request = new JsonObject { ["prefab"] = file["prefab"]!.DeepClone(), ["position"] = a["position"]!.DeepClone() };
        if (a["ground"] is { } ground) request["ground"] = ground.DeepClone();
        if (a["rotation"] is { } rotation) request["rotation"] = rotation.DeepClone();
        else if (a["yaw"] is { } yaw) request["yaw"] = yaw.DeepClone();
        return ToolResult.Json(await Call("api.prefab.place", request, ct, TimeSpan.FromMinutes(2)));
    }

    // Every prefab under the library, or under args.folder, subfolders included. Each prefab carries its folder and
    // the path prefab_place takes; "folders" lists the subfolders.
    private JsonObject PrefabList(JsonObject? args = null)
    {
        string root = _options.PrefabDirectory;
        string folder = string.Join('/', PrefabParts(args?["folder"]?.GetValue<string>()));
        string start = folder.Length == 0 ? root : Path.Combine(root, folder);
        bool exists = Directory.Exists(start);
        var prefabs = new JsonArray((exists ? Directory.EnumerateFiles(start, "*" + PrefabSuffix, SearchOption.AllDirectories) : [])
            .OrderBy(f => PrefabNameOf(root, f), StringComparer.OrdinalIgnoreCase)
            .Select(f => (JsonNode)PrefabEntry(root, f)).ToArray());
        var folders = new JsonArray((exists ? Directory.EnumerateDirectories(start, "*", SearchOption.AllDirectories) : [])
            .Select(d => PrefabRelative(root, d)).Order(StringComparer.OrdinalIgnoreCase)
            .Select(d => (JsonNode)JsonValue.Create(d)!).ToArray());
        var result = new JsonObject { ["library"] = root, ["folder"] = folder, ["folders"] = folders, ["prefabs"] = prefabs };
        if (!exists && folder.Length > 0) result["error"] = $"No folder {folder} in the prefab library.";
        return result;
    }

    private static JsonObject PrefabEntry(string root, string file)
    {
        string path = PrefabNameOf(root, file);
        int slash = path.LastIndexOf('/');
        var entry = new JsonObject { ["path"] = path, ["folder"] = slash < 0 ? "" : path[..slash] };
        try
        {
            var node = JsonNode.Parse(File.ReadAllText(file))!;
            var items = node["prefab"]?["Items"]?.AsArray();
            entry["name"] = node["name"]?.GetValue<string>();
            entry["description"] = node["description"]?.GetValue<string>();
            entry["saved"] = node["saved"]?.GetValue<string>();
            entry["items"] = node["items"]?.DeepClone();
            entry["contents"] = items is null ? null : new JsonObject(items.GroupBy(i => i?["Kind"]?.GetValue<string>() ?? "?")
                .Select(g => KeyValuePair.Create(g.Key, (JsonNode?)g.Count())));
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or InvalidOperationException) { entry["error"] = ex.Message; }
        return entry;
    }

    private Task<ToolResult> PrefabDeleteAsync(JsonObject a, CancellationToken ct)
    {
        string path = PrefabPath(a["name"]!.GetValue<string>());
        if (!File.Exists(path)) return Task.FromResult(ToolResult.Fail($"No prefab named {a["name"]}."));
        File.Delete(path);
        return Task.FromResult(ToolResult.Json(new JsonObject { ["deleted"] = a["name"]!.DeepClone() }));
    }
}
