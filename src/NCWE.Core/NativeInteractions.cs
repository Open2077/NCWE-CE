// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json.Nodes;

namespace NCWE.Core;

// NIF's project interchange, independently implemented from its public saved-file contract.
// Workspot transforms are game-space metres / Z-up. IconOffset is local to the workspot.
public sealed record NifField(string Key, string Label, string Kind, string Default = "\"\"", double Min = 0, double Max = 1000, bool Required = false, string? When = null, string[]? Choices = null);
public sealed record NifType(string Id, string Name, bool Workspot, params NifField[] Fields);

public static class NifCatalog
{
    private static NifField Ref(string key, string label, bool required = true, string? when = null) => new(key, label, "reference", Required: required, When: when);
    private static NifField Flag(string key, string label, bool value = true) => new(key, label, "boolean", value ? "true" : "false");
    private static NifField Number(string key, string label, int value, int min, int max) => new(key, label, "number", value.ToString(System.Globalization.CultureInfo.InvariantCulture), min, max);
    private static NifField Choice(string key, string label, int first, params string[] choices) => new(key, label, "choice", first.ToString(System.Globalization.CultureInfo.InvariantCulture), first, first + choices.Length - 1, Choices: choices);
    public static readonly ImmutableArray<NifType> Types =
    [
        new("wardrobe", "Wardrobe", false),
        new("couch", "Couch / TV", true, Flag("enableTVControls", "TV controls", false), Ref("tvRef", "TV", when: "enableTVControls"), Choice("sitType", "Sitting animation", 1, "Legs normal", "Legs wide", "Legs crossed")),
        new("chair", "Chair", true), new("lean", "Lean / smoke", true, Flag("enableSmoke", "Smoking")),
        new("coffee", "Coffee", true, Ref("coffeeMugRef", "Coffee mug"), Ref("coffeeMachineRef", "Coffee machine")),
        new("tea", "Tea", true, Ref("teapotRef", "Teapot"), Ref("teacupRef", "Teacup")),
        new("bed", "Bed", true, Flag("allowBedrot", "Stay in bed", false)),
        new("shower", "Shower", true, Ref("showerRef", "Shower device")),
        new("bar", "Bar stool / drink / smoke", true, Flag("enableDrink", "Drinking"), Flag("enableSmoke", "Smoking"), Ref("glassRef", "Glass", when: "enableDrink"), Flag("isDrinkWhiskey", "Whiskey"), Flag("isDrinkAlcohol", "Alcohol"), Number("resetDistance", "Reset distance (m)", 15, 1, 1000)),
        new("incense", "Incense", true, Ref("incenseRef", "Incense"), Number("resetDistance", "Reset distance (m)", 8, 1, 1000)),
        new("guitar", "Guitar", true, Ref("guitarRef", "Guitar")),
        new("mirror", "Mirror", true, Ref("mirrorDeviceRef", "Mirror device"), Ref("mirrorMeshRef", "Mirror mesh")),
        new("biliard", "Pool table", true, Ref("stickRef", "Cue stick"), Ref("ballRef", "Ball"), Ref("cueBallRef", "Cue ball"), Number("resetDistance", "Reset distance (m)", 10, 1, 1000)),
        new("meditate", "Meditation", true), new("dance", "Dance", true),
        new("netrunnerChair", "Netrunner chair", true, Choice("appearanceOption", "Appearance option", 0, "None", "Hairdresser", "Ripperdoc", "New game")),
        new("iguana", "Pet iguana", true, Ref("iguanaRef", "Iguana")),
        new("yakitori", "Eat yakitori", true, Ref("stickRef", "Yakitori skewer"), Number("resetDistance", "Reset distance (m)", 15, 1, 1000)),
        new("basketball", "Basketball", true, Ref("basketballRef", "Basketball")),
        new("appearance", "Change appearance", false, Choice("appearanceOption", "Appearance option", 0, "Hairdresser", "Ripperdoc", "New game"))
    ];
    public static NifType Get(string id) => Types.FirstOrDefault(t => t.Id == id) ?? throw new InvalidDataException("Unsupported NIF interaction type: " + id);
}

public sealed record NifInteraction(string Type)
{
    public Vector3 IconOffset { get; init; } = new(0, 0, .5f);
    public float IconRange { get; init; } = 5;
    public float InteractionRange { get; init; } = 1.5f;
    public float InteractionAngle { get; init; } = 80;
    // Keep unmodelled NIF settings on import (icon colour, future per-type options).
    // A string, rather than mutable JsonNodes, keeps undo and collaboration snapshots immutable.
    public string SettingsJson { get; init; } = "{}";
    // References linked to authored objects follow their NodeRef when it is edited or duplicated.
    public ImmutableDictionary<string, string> ObjectLinks { get; init; } = ImmutableDictionary<string, string>.Empty;

    public JsonObject Settings()
    {
        var data = JsonNode.Parse(SettingsJson) as JsonObject ?? throw new InvalidDataException("NIF settings must be a JSON object.");
        foreach (var field in NifCatalog.Get(Type).Fields)
            if (!data.ContainsKey(field.Key)) data[field.Key] = JsonNode.Parse(field.Default);
        return data;
    }

    public NifInteraction WithSetting(string key, JsonNode? value) => this with { SettingsJson = Set(Settings(), key, value).ToJsonString(), ObjectLinks = ObjectLinks.Remove(key) };
    private static JsonObject Set(JsonObject data, string key, JsonNode? value) { data[key] = value?.DeepClone(); return data; }

    public NifInteraction Validated()
    {
        if (!float.IsFinite(IconOffset.LengthSquared()) || !float.IsFinite(IconRange) || !float.IsFinite(InteractionRange) || !float.IsFinite(InteractionAngle)
            || IconRange <= 0 || IconRange > 1000 || InteractionRange <= 0 || InteractionRange > 1000 || InteractionAngle <= 0 || InteractionAngle > 180)
            throw new InvalidDataException("NIF ranges must be between 0 and 1,000 m and the interaction angle between 0 and 180 degrees.");
        if (SettingsJson.Length > 65536) throw new InvalidDataException("NIF interaction settings exceed 64 KiB.");
        var data = Settings();
        foreach (var field in NifCatalog.Get(Type).Fields)
        {
            var value = data[field.Key];
            if (field.Kind == "reference") NodeReferences.Validate(value?.GetValue<string>() ?? "");
            if (field.Kind == "boolean") _ = value!.GetValue<bool>();
            if (field.Kind is "number" or "choice" && (!double.IsFinite(value!.GetValue<double>()) || value.GetValue<double>() < field.Min || value.GetValue<double>() > field.Max
                || field.Kind == "choice" && value.GetValue<double>() != Math.Truncate(value.GetValue<double>())))
                throw new InvalidDataException($"{field.Label} must be between {field.Min} and {field.Max}.");
        }
        foreach (var key in ObjectLinks.Keys)
            if (!NifCatalog.Get(Type).Fields.Any(f => f.Key == key && f.Kind == "reference")) throw new InvalidDataException("Unknown NIF prop link: " + key);
        return this;
    }

    public JsonObject Export(AuthoredElement element, ProjectData project, bool requireReferences = true)
    {
        Validated(); var data = Settings(); var type = NifCatalog.Get(Type);
        foreach (var field in type.Fields.Where(f => f.Kind == "reference"))
        {
            if (ObjectLinks.TryGetValue(field.Key, out string? target))
            {
                string resolved = NodeReferences.Of(project, target);
                if (resolved.Length == 0) throw new InvalidDataException($"{element.Name}: linked {field.Label} is missing or has no NodeRef.");
                data[field.Key] = resolved;
            }
            bool required = field.Required && (field.When is null || data[field.When]?.GetValue<bool>() == true);
            if (requireReferences && required && string.IsNullOrWhiteSpace(data[field.Key]?.GetValue<string>())) throw new InvalidDataException($"{element.Name}: assign the {field.Label} NodeRef before exporting NIF.");
        }
        data["modulePath"] = "interactions/" + Type; data["name"] = element.Name;
        data["worldIconRange"] = IconRange; data["interactionRange"] = InteractionRange; data["interactionAngle"] = InteractionAngle;
        data["worldIconPosition"] = Vector(element.Transform.Position + Vector3.Transform(IconOffset, element.Transform.Rotation));
        // NIF allocates a fresh scene choice ID on load. Duplicated interactions must not reuse one.
        data["choiceUniqueID"] = -1;
        if (type.Workspot)
        {
            data["workspotPosition"] = Vector(element.Transform.Position);
            var angle = EulerAngles.FromQuaternion(element.Transform.Rotation);
            data["workspotRotation"] = new JsonObject { ["roll"] = angle.Roll, ["pitch"] = angle.Pitch, ["yaw"] = angle.Yaw };
        }
        return data;
    }
    internal static JsonObject Vector(Vector3 p) => new() { ["x"] = p.X, ["y"] = p.Y, ["z"] = p.Z };
}

public static class NifProjectFormat
{
    public const string ProjectDirectory = "bin/x64/plugins/cyber_engine_tweaks/mods/nativeInteractions/projects";
    public static JsonObject Export(ProjectData project, bool requireReferences = true)
    {
        NodeReferences.ValidateProject(project);
        return new() { ["name"] = project.Name, ["removals"] = new JsonArray(), ["interactions"] = new JsonArray(project.Changes.Elements.Values
            .Where(e => e.Properties.Kind == ElementKind.NativeInteraction).OrderBy(e => e.Id, StringComparer.Ordinal)
            .Select(e => (JsonNode)e.Properties.Interaction!.Export(e, project, requireReferences)).ToArray()) };
    }

    public static AuthoredElement[] Import(string json)
    {
        if (json.Length > 16 * 1024 * 1024) throw new InvalidDataException("NIF project exceeds 16 MiB.");
        var root = JsonNode.Parse(json) as JsonObject ?? throw new InvalidDataException("Expected an NIF project object.");
        if (root["removals"] is JsonArray { Count: > 0 } || root["removals"] is JsonObject { Count: > 0 })
            throw new InvalidDataException("This NIF project contains interaction removals. Import a project without removals; they cannot yet be represented in NCWE.");
        var interactions = root["interactions"] as JsonArray ?? throw new InvalidDataException("The NIF project has no interactions array.");
        if (interactions.Count > 10000) throw new InvalidDataException("Too many NIF interactions.");
        return interactions.Select(n =>
        {
            var data = n?.DeepClone() as JsonObject ?? throw new InvalidDataException("Invalid NIF interaction.");
            string module = data["modulePath"]?.GetValue<string>() ?? "";
            if (!module.StartsWith("interactions/", StringComparison.Ordinal)) throw new InvalidDataException("Invalid NIF interaction module.");
            var type = NifCatalog.Get(module[13..]);
            var icon = ReadVector(data["worldIconPosition"]);
            var position = type.Workspot ? ReadVector(data["workspotPosition"]) : icon;
            var rotation = type.Workspot ? ReadAngles(data["workspotRotation"]).ToQuaternion() : Quaternion.Identity;
            var settings = new NifInteraction(type.Id) {
                IconOffset = Vector3.Transform(icon - position, Quaternion.Inverse(rotation)),
                IconRange = data["worldIconRange"]?.GetValue<float>() ?? 5,
                InteractionRange = data["interactionRange"]?.GetValue<float>() ?? 1.5f,
                InteractionAngle = data["interactionAngle"]?.GetValue<float>() ?? 80
            };
            string name = data["name"]?.GetValue<string>() ?? type.Name;
            foreach (var key in new[] { "modulePath", "name", "worldIconPosition", "workspotPosition", "workspotRotation", "worldIconRange", "interactionRange", "interactionAngle", "choiceUniqueID" }) data.Remove(key);
            settings = (settings with { SettingsJson = data.ToJsonString() }).Validated();
            return new AuthoredElement(AuthoredElement.NewId(), name, new(ElementKind.NativeInteraction) { Interaction = settings }, new(position, rotation, Vector3.One)).Validated();
        }).ToArray();
    }
    private static Vector3 ReadVector(JsonNode? p) => p is null ? throw new InvalidDataException("Missing NIF position.") : new(p["x"]!.GetValue<float>(), p["y"]!.GetValue<float>(), p["z"]!.GetValue<float>());
    private static EulerAngles ReadAngles(JsonNode? p) => p is null ? throw new InvalidDataException("Missing NIF workspot rotation.") : new(p["yaw"]!.GetValue<float>(), p["pitch"]!.GetValue<float>(), p["roll"]!.GetValue<float>());
}
