// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using NCWE.Core;
using WolvenKit.RED4.Archive.IO;
using WolvenKit.RED4.CR2W.JSON;
using WolvenKit.RED4.Types;

namespace NCWE.Formats.Puppets;

public sealed record NifPreviewBank(string Path, int Priority, string[] Animations);
public sealed record NifPreviewOffset(float[] Position, float[] Rotation)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public PlacementTransform Transform => new(new(Position[0], Position[1], Position[2]), new System.Numerics.Quaternion(Rotation[0], Rotation[1], Rotation[2], Rotation[3]), System.Numerics.Vector3.One);
}
public sealed record NifSceneClip(string Id, string Animation, string Component, NifPreviewOffset Offset,
    float Duration, float ClipFront, float ClipEnd, float Stretch, bool RootMotion);
public sealed record NifSceneWorkspot(string Id, string Resource, NifPreviewOffset Offset, uint[] Entries);
public sealed record NifPreviewScene(string Scene, NifPreviewBank[] Banks, NifSceneClip[] Clips, NifSceneWorkspot[] Workspots);

// Scene metadata is kept separate from the player: a NIF scene may contain several
// player branches, other actors and props. Only player body events become choices.
public static class NifSceneReader
{
    public static NifPreviewScene Read(Stream stream, string path)
    {
        using var reader = new CR2WReader(stream);
        if (reader.ReadFile(out var file) != EFileReadErrorCodes.NoError || file is null) throw new InvalidDataException("NIF scene cannot be read: " + path);
        using (file)
        {
            if (file.RootChunk is not scnSceneResource) throw new InvalidDataException("Resource is not a NIF scene.");
            return Parse(JsonNode.Parse(RedJsonSerializer.Serialize(file.RootChunk))!, path);
        }
    }

    public static NifPreviewScene Parse(JsonNode scene, string path)
    {
        var handles = Walk(scene).Where(n => n["HandleId"] is not null && n["Data"] is JsonObject)
            .GroupBy(n => n["HandleId"]!.ToString()).ToDictionary(g => g.Key, g => g.First()["Data"]!);
        JsonNode? Data(JsonNode? node) => node?["Data"] ?? (node?["HandleRefId"] is { } id ? handles.GetValueOrDefault(id.ToString()) : node);
        var players = (scene["debugSymbols"]?["performersDebugSymbols"]?.AsArray() ?? [])
            .Where(p => Text(p?["entityRef"]?["reference"]) == "#player")
            .Select(p => Number(p?["performerId"]?["id"])).ToHashSet();
        var refs = scene["resouresReferences"];
        var banks = new List<NifPreviewBank>();
        foreach (string kind in new[] { "cinematic", "gameplay" })
        {
            var sets = refs?[kind + "AnimSets"]?.AsArray() ?? [];
            var names = refs?[kind + "AnimNames"]?.AsArray() ?? [];
            for (int i = 0; i < sets.Count; i++)
            {
                string depot = Text(sets[i]?["asyncAnimSet"]?["DepotPath"]);
                if (!depot.EndsWith(".anims", StringComparison.OrdinalIgnoreCase)) continue;
                banks.Add(new(depot, (int)Number(sets[i]?["priority"]), i < names.Count
                    ? (names[i]?["animationNames"]?.AsArray() ?? []).Select(Text).Where(ValidName).Distinct().ToArray() : []));
            }
        }
        var clips = new List<NifSceneClip>();
        var graph = Data(scene["sceneGraph"])?["graph"]?.AsArray() ?? [];
        var nodes = graph.Select(Data).OfType<JsonObject>().ToDictionary(n => Number(n["nodeId"]?["id"]));
        var reachable = new HashSet<double>(); var pending = new Queue<double>();
        foreach (var entry in scene["entryPoints"]?.AsArray() ?? []) pending.Enqueue(Number(entry?["nodeId"]?["id"]));
        while (pending.TryDequeue(out double nodeId))
        {
            if (!reachable.Add(nodeId) || !nodes.TryGetValue(nodeId, out var node)) continue;
            foreach (var socket in node["outputSockets"]?.AsArray() ?? [])
                foreach (var destination in socket?["destinations"]?.AsArray() ?? []) pending.Enqueue(Number(destination?["nodeId"]?["id"]));
        }
        // Scene files keep abandoned original-game branches. They must never
        // become placement options: their offsets can be several metres away.
        var activeNodes = nodes.Where(pair => reachable.Contains(pair.Key)).Select(pair => pair.Value).ToArray();
        foreach (var section in activeNodes)
        {
            foreach (var eventHandle in section?["events"]?.AsArray() ?? [])
            {
                var evt = Data(eventHandle);
                if (evt?["$type"]?.ToString() != "scnPlaySkAnimEvent" || !players.Contains(Number(evt["performer"]?["id"]))) continue;
                string component = Text(evt["actorComponent"]);
                if (component is not ("body" or "None" or "")) continue;
                string animation = Text(Data(evt["animName"])?["unk1"]?.AsArray().FirstOrDefault());
                if (!ValidName(animation)) continue;
                string id = $"scene:{Number(section?["nodeId"]?["id"])}:{Number(evt["id"]?["id"])}:{clips.Count}";
                var basic = evt["animData"]?["basic"];
                clips.Add(new(id, animation, component, Offset(evt["rootMotionData"]?["originOffset"]),
                    (float)Number(evt["duration"]) / 1000f, Float(basic?["clipFront"]), Float(basic?["clipEnd"]),
                    basic?["stretch"] is null ? 1 : Float(basic["stretch"]), Number(evt["rootMotionData"]?["enabled"]) != 0));
            }
        }
        var sources = (scene["workspots"]?.AsArray() ?? []).Select(Data).Where(w => w is not null)
            .ToDictionary(w => Number(w!["dataId"]?["id"]), w => Text(w!["workspotResource"]?["DepotPath"]));
        var commands = activeNodes.SelectMany(Walk).Where(n => n["$type"]?.ToString() == "scnUseSceneWorkspotParamsV1" && Number(n["isPlayer"]) != 0).ToArray();
        var workspots = new List<NifSceneWorkspot>();
        foreach (var workspot in scene["workspotInstances"]?.AsArray() ?? [])
        {
            uint id = (uint)Number(workspot?["workspotInstanceId"]?["id"]);
            var entries = commands.Where(c => Number(c["workspotInstanceId"]?["id"]) == id)
                .Select(c => (uint)Number(c["entryId"]?["id"])).Distinct().ToArray();
            if (entries.Length == 0) continue;
            if (sources.TryGetValue(Number(workspot?["dataId"]?["id"]), out var resource) && resource.EndsWith(".workspot", StringComparison.OrdinalIgnoreCase))
                workspots.Add(new(id.ToString(System.Globalization.CultureInfo.InvariantCulture), resource, Offset(workspot?["localTransform"]), entries));
        }
        return new(path, banks.ToArray(), clips.ToArray(), workspots.ToArray());
    }

    private static NifPreviewOffset Offset(JsonNode? transform)
    {
        var p = transform?["position"]; var q = transform?["orientation"];
        return new([Float(p?["X"]), Float(p?["Y"]), Float(p?["Z"])],
            [Float(q?["i"]), Float(q?["j"]), Float(q?["k"]), q?["r"] is null ? 1 : Float(q["r"])]);
    }
    internal static IEnumerable<JsonObject> Walk(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            yield return obj;
            foreach (var child in obj) foreach (var found in Walk(child.Value)) yield return found;
        }
        else if (node is JsonArray array) foreach (var child in array) foreach (var found in Walk(child)) yield return found;
    }
    internal static string Text(JsonNode? node) => node is JsonObject obj ? obj["$value"]?.ToString() ?? "" : node?.ToString() ?? "";
    // IDs use uint32: read numbers as double to retain all bits, not a float.
    internal static double Number(JsonNode? node) => node is JsonValue v && v.TryGetValue<double>(out var number) ? number : 0;
    private static float Float(JsonNode? node) => (float)Number(node);
    internal static bool ValidName(string value) => value is not ("" or "None" or "0" or "(None)");
}
