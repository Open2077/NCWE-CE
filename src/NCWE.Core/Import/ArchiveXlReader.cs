// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json.Nodes;

namespace NCWE.Core.Import;

// Reads what an ArchiveXL file (.xl, YAML or JSON) says of the world: the streaming blocks it
// adds and the changes it makes to the game's sectors (nodes deleted or moved, found by their
// place in the sector's node data and guarded by the sector's count of them). The file is given
// as a JSON tree (the caller parses YAML into one).
public static class ArchiveXlReader
{
    // The blocks the file adds (depot paths). Edits go to the import.
    public static IReadOnlyList<string> Read(JsonNode? root, WorldImport import)
    {
        var blocks = new List<string>();
        if (root is not JsonObject file) return blocks;
        var others = file.Select(p => p.Key).Where(k => k != "streaming").Order(StringComparer.Ordinal).ToArray();
        if (others.Length != 0) import.Note($"Only the world changes of an ArchiveXL file are imported (streaming); it also has: {string.Join(", ", others)}.");
        if (file["streaming"] is not JsonObject streaming) return blocks;
        foreach (var block in streaming["blocks"] as JsonArray ?? [])
            if (WorldBuilderReader.Text(block) is { Length: > 0 } path) blocks.Add(path);
        foreach (var entry in streaming["sectors"] as JsonArray ?? [])
        {
            if (entry is not JsonObject sector || WorldBuilderReader.Text(sector["path"]) is not { Length: > 0 } path) continue;
            int expected = (int)WorldBuilderReader.Number(sector["expectedNodes"], -1);
            foreach (var item in sector["nodeDeletions"] as JsonArray ?? [])
                if (item is JsonObject node && Edit(path, expected, node, true) is { } edit) import.Edits.Add(edit);
            foreach (var item in sector["nodeMutations"] as JsonArray ?? [])
                if (item is JsonObject node && Edit(path, expected, node, false) is { } edit) import.Edits.Add(edit);
        }
        return blocks;
    }

    private static ImportedEdit? Edit(string sector, int expected, JsonObject node, bool deletion)
    {
        int index = (int)WorldBuilderReader.Number(node["index"], -1);
        if (index < 0) return null;
        string type = WorldBuilderReader.Text(node["type"]) ?? "";
        string name = WorldBuilderReader.Text(node["debugName"]) ?? "";
        var parts = ImmutableArray.CreateBuilder<ImportedPartEdit>();
        int expectedParts = -1;
        if (deletion)
        {
            // Some actors of a collision node, or some shapes of them ([actor, shape]).
            foreach (var actor in node["actorDeletions"] as JsonArray ?? [])
            {
                if (actor is JsonArray pair && pair.Count >= 2) parts.Add(new((int)WorldBuilderReader.Number(pair[0], -1), true) { Shape = (int)WorldBuilderReader.Number(pair[1], -1) });
                else if (actor is JsonValue) parts.Add(new((int)WorldBuilderReader.Number(actor, -1), true));
            }
            foreach (var instance in node["instanceDeletions"] as JsonArray ?? [])
                if (instance is JsonValue) parts.Add(new((int)WorldBuilderReader.Number(instance, -1), true));
            if (parts.Count != 0) expectedParts = (int)WorldBuilderReader.Number(node["expectedActors"] ?? node["expectedInstances"], -1);
            // A deletion's position and orientation only say where the node was: they change nothing.
            return new(sector, expected, index, type, parts.Count == 0) { Name = name, ExpectedParts = expectedParts, Parts = parts.ToImmutable() };
        }
        foreach (var child in (node["actorMutations"] ?? node["instanceMutations"]) as JsonArray ?? [])
        {
            if (child is not JsonObject part) continue;
            parts.Add(new((int)WorldBuilderReader.Number(part["index"], -1), false) { Position = Vector(part["position"]), Rotation = Turn(part["orientation"]), Scale = Vector(part["scale"]) });
        }
        if (parts.Count != 0) expectedParts = (int)WorldBuilderReader.Number(node["expectedActors"] ?? node["expectedInstances"], -1);
        Vector3? position = Vector(node["position"]), scale = Vector(node["scale"]); var rotation = Turn(node["orientation"]);
        // Nothing the editor models (a proxy's count of nodes under it, for one): left out.
        if (parts.Count == 0 && position is null && rotation is null && scale is null) return null;
        return new(sector, expected, index, type, false) { Name = name, Position = position, Rotation = rotation, Scale = scale, ExpectedParts = expectedParts, Parts = parts.ToImmutable() };
    }

    // [x, y, z] or [x, y, z, w], or { x, y, z }.
    private static Vector3? Vector(JsonNode? node) => node switch
    {
        JsonArray { Count: >= 3 } a => new Vector3((float)WorldBuilderReader.Number(a[0]), (float)WorldBuilderReader.Number(a[1]), (float)WorldBuilderReader.Number(a[2])),
        JsonObject => WorldBuilderReader.Vector(node),
        _ => null
    };

    // [i, j, k, r] or { i, j, k, r }.
    private static Quaternion? Turn(JsonNode? node)
    {
        Quaternion q;
        if (node is JsonArray { Count: >= 4 } a) q = new((float)WorldBuilderReader.Number(a[0]), (float)WorldBuilderReader.Number(a[1]), (float)WorldBuilderReader.Number(a[2]), (float)WorldBuilderReader.Number(a[3], 1));
        else if (node is JsonObject o && o.ContainsKey("r")) q = new((float)WorldBuilderReader.Number(o["i"]), (float)WorldBuilderReader.Number(o["j"]), (float)WorldBuilderReader.Number(o["k"]), (float)WorldBuilderReader.Number(o["r"], 1));
        else return null;
        return q.LengthSquared() < 1e-8f ? Quaternion.Identity : Quaternion.Normalize(q);
    }
}
