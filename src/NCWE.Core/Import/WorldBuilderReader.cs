// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NCWE.Core.Import;

// Reads the files of World Builder (CP77_entSpawner, as of commit d9680f4):
// - a saved group or object (data/objects/<name>.json): a tree of groups whose leaves carry a
//   "spawnable" with its world position, its rotation as roll / pitch / yaw and what it places;
// - a project (data/exportTemplates/<name>.json): the names of the groups it exports, read from
//   the objects folder beside it;
// - an export (export/<name>_exported.json): sectors of nodes, as its WolvenKit script takes them;
// and an AMM preset (Appearance Menu Mod decor), which World Builder itself imports.
public static partial class WorldBuilderReader
{
    public enum FileKind { Unknown, Group, Project, Export, AmmPreset }

    public static FileKind Detect(JsonNode? root)
    {
        if (root is not JsonObject o) return FileKind.Unknown;
        if (o["sectors"] is JsonArray) return FileKind.Export;
        if (o["groups"] is JsonArray && o.ContainsKey("projectName")) return FileKind.Project;
        if (o["props"] is JsonArray) return FileKind.AmmPreset;
        if (o["spawnable"] is JsonObject || o["childs"] is JsonArray || o.ContainsKey("modulePath")) return FileKind.Group;
        return FileKind.Unknown;
    }

    // group: the saved group of a name, for a project (null when the file is not there).
    public static WorldImport Read(JsonNode root, string fileName, Func<string, JsonNode?>? group = null)
    {
        string name = Path.GetFileNameWithoutExtension(fileName);
        switch (Detect(root))
        {
            case FileKind.Export:
            {
                var import = new WorldImport("World Builder export", Text(root["name"]) is { Length: > 0 } n ? n : name);
                ReadExport((JsonObject)root, import);
                return import;
            }
            case FileKind.Project:
            {
                var import = new WorldImport("World Builder project", Text(root["projectName"]) is { Length: > 0 } n ? n : name);
                foreach (var entry in ((JsonObject)root)["groups"]!.AsArray())
                {
                    string groupName = Text(entry?["name"]) ?? "";
                    if (groupName.Length == 0) continue;
                    if (group?.Invoke(groupName) is not JsonObject saved) { import.Note($"The group \"{groupName}\" of the project was not found beside it (data/objects/{groupName}.json)."); continue; }
                    ReadSaved(saved, [], false, import);
                }
                return import;
            }
            case FileKind.AmmPreset:
            {
                var import = new WorldImport("AMM preset", (Text(root["file_name"]) ?? name).Replace(".json", "", StringComparison.OrdinalIgnoreCase));
                ReadAmm((JsonObject)root, import);
                return import;
            }
            case FileKind.Group:
            {
                var import = new WorldImport(root["spawnable"] is JsonObject ? "World Builder object" : "World Builder group", Text(root["name"]) is { Length: > 0 } n ? n : name);
                ReadSaved((JsonObject)root, [], false, import);
                return import;
            }
            default: throw new InvalidDataException("This file is not a World Builder group, project or export, nor an AMM preset.");
        }
    }

    // --- Saved groups ------------------------------------------------------------------------------------

    private static void ReadSaved(JsonObject node, ImmutableArray<string> folder, bool hidden, WorldImport import)
    {
        string name = Text(node["name"]) ?? "";
        hidden |= !Flag(node["visible"], true);
        if (node["spawnable"] is JsonObject spawnable)
        {
            if (Saved(spawnable, name.Length > 0 ? name : "Object", import) is { } made) import.Objects.Add(made with { Folder = folder, Hidden = hidden, NodeReference = NodeReferences.Validate(Text(spawnable["nodeRef"]) ?? "") });
            return;
        }
        string module = Text(node["modulePath"]) ?? "";
        bool randomized = module.EndsWith("randomizedGroup", StringComparison.Ordinal);
        if (module.EndsWith("scatteredGroup", StringComparison.Ordinal)) import.Note("Scattered groups are imported as they were saved: what they scatter is not made again.");
        var inside = folder.Add(name.Length > 0 ? name : "Group");
        foreach (var child in node["childs"] as JsonArray ?? [])
        {
            if (child is not JsonObject c) continue;
            // A randomized group shows the objects it drew and hides the others: only the shown ones are exported by World Builder too.
            if (randomized && !Flag(c["visible"], true)) { import.Skip("alternatives of randomized groups"); continue; }
            ReadSaved(c, inside, hidden, import);
        }
    }

    private static ImportedObject? Saved(JsonObject s, string name, WorldImport import)
    {
        string module = Text(s["modulePath"]) ?? "";
        string resource = Text(s["spawnData"]) ?? "";
        var position = Vector(s["position"]) ?? Vector3.Zero;
        var angles = s["rotation"];
        var rotation = new EulerAngles((float)Number(angles?["yaw"]), (float)Number(angles?["pitch"]), (float)Number(angles?["roll"])).ToQuaternion();
        var scale = Vector(s["scale"]) ?? Vector3.One;
        var at = new PlacementTransform(position, rotation, Vector3.One);
        switch (module)
        {
            case "mesh/mesh" or "mesh/rotatingMesh" or "mesh/clothMesh" or "physics/dynamicMesh":
            {
                if (module != "mesh/mesh") import.Note("Rotating, cloth and dynamic meshes are imported as static meshes.");
                int occluder = (int)Number(s["occluderType"]);
                return new(ImportedKind.Mesh, name, at with { Scale = scale })
                {
                    Resource = resource, Appearance = Text(s["app"]) is { Length: > 0 } app ? app : "default",
                    Occluder = occluder > 0 && occluder < MeshOccluder.Types.Length ? new MeshOccluder(MeshOccluder.Types[occluder]) : null
                };
            }
            case "entity/entityTemplate" or "entity/ammEntity" or "entity/device":
                if (s["instanceDataChanges"] is JsonObject { Count: > 0 }) import.Note("Entities keep their template and appearance; the properties changed on them in World Builder (instance data) are not kept.");
                if (module == "entity/device") import.Note("Devices are imported as plain entities: their connections to other devices are not kept.");
                return new(ImportedKind.Entity, name, at) { Resource = resource, Appearance = Text(s["app"]) is { Length: > 0 } look ? look : "default" };
            case "light/light":
            {
                var color = s["color"] as JsonArray;
                var properties = new ElementProperties(ElementKind.Light)
                {
                    LightType = (int)Number(s["lightType"], 1) switch { 0 => LightKind.Point, 2 => LightKind.Area, _ => LightKind.Spot },
                    Color = color is { Count: >= 3 } ? Vector3.Clamp(new((float)Number(color[0], 1), (float)Number(color[1], 1), (float)Number(color[2], 1)), Vector3.Zero, new(64)) : Vector3.One,
                    Temperature = (float)Number(s["temperature"], -1), Intensity = Math.Clamp((float)Number(s["intensity"], 100), 0, 1_000_000),
                    Radius = Math.Clamp((float)Number(s["radius"], 15), .01f, 1000), InnerAngle = Math.Clamp((float)Number(s["innerAngle"], 20), 0, 360),
                    OuterAngle = Math.Clamp((float)Number(s["outerAngle"], 60), 0, 360), Shadows = Flag(s["localShadows"], true)
                };
                if (Number(s["flickerStrength"]) != 0) import.Note("Lights keep their kind, color, power, reach and cone; their flicker is not kept.");
                return new(ImportedKind.Light, name, at) { Properties = properties };
            }
            case "visual/decal":
                if (Flag(s["horizontalFlip"], false) || Flag(s["verticalFlip"], false)) import.Note("Decals keep their material, size and opacity; mirrored ones are imported unmirrored.");
                return new(ImportedKind.Decal, name, at with { Scale = scale })
                { Resource = resource, Properties = new ElementProperties(ElementKind.Decal) { Resource = resource, Alpha = Math.Clamp((float)Number(s["alpha"], 1), 0, 1) } };
            case "visual/particle":
                return new(ImportedKind.Particle, name, at) { Resource = resource };
            case "visual/effect":
                return new(ImportedKind.Effect, name, at) { Resource = resource };
            case "collision/collider":
            {
                int kind = (int)Number(s["shape"]);
                // As World Builder's export writes them: a box's half sizes, a capsule's radius and length, a sphere's radius.
                var shape = kind switch
                {
                    1 => new CollisionShape(CollisionShapeKind.Capsule, Vector3.Zero, Quaternion.Identity, new(MathF.Max(scale.Y, .01f), MathF.Max(scale.Z, 0), 0)),
                    2 => new CollisionShape(CollisionShapeKind.Sphere, Vector3.Zero, Quaternion.Identity, new(MathF.Max(scale.X, .01f), 0, 0)),
                    _ => new CollisionShape(CollisionShapeKind.Box, Vector3.Zero, Quaternion.Identity, Vector3.Max(scale, new(.005f)))
                };
                return new(ImportedKind.Collision, name, at) { Shapes = [shape with { Preset = Preset(s["preset"]), Material = Material(s["material"]) }] };
            }
            case "collision/meshCollider":
            {
                if (!ulong.TryParse(Text(s["shapeHash"]), NumberStyles.None, CultureInfo.InvariantCulture, out ulong mesh) || mesh == 0) { import.Skip("collision meshes without their shape"); return null; }
                _ = ulong.TryParse(Text(s["sectorHash"]), NumberStyles.None, CultureInfo.InvariantCulture, out ulong sector);
                var shapeKind = Text(s["meshType"]) == "ConvexMesh" ? CollisionShapeKind.ConvexMesh : CollisionShapeKind.TriangleMesh;
                return new(ImportedKind.Collision, name, at with { Scale = scale })
                {
                    CookedSector = sector,
                    Shapes = [new CollisionShape(shapeKind, Vector3.Zero, Quaternion.Identity, Vector3.One) { MeshHash = mesh, Preset = Preset(s["preset"]), Material = Material(s["material"]) }]
                };
            }
            case "meta/occluder":
            {
                int mesh = (int)Number(s["occluderMesh"], 1), type = (int)Number(s["occluderType"]);
                string path = mesh >= 1 && mesh <= OccluderMeshes.Length ? OccluderMeshes[mesh - 1] : OccluderMeshes[0];
                return new(ImportedKind.Occluder, name, at with { Scale = scale })
                { Resource = path, Occluder = new MeshOccluder(type >= 0 && type < MeshOccluder.Types.Length ? MeshOccluder.Types[type] : "Default") };
            }
            case "visual/audio":
                import.Skip("sound emitters"); import.Note("Sound emitters are not imported: in Studio a game sound is placed by copying one of the game's emitters.");
                return null;
            default:
                import.Skip(Text(s["dataType"]) is { Length: > 0 } called ? called : module.Length > 0 ? module : "unknown objects");
                return null;
        }
    }

    // The occluder meshes of World Builder's list, in its order.
    public static readonly ImmutableArray<string> OccluderMeshes =
    [
        @"engine\meshes\editor\box_occluder.w2mesh", @"engine\meshes\editor\plane_occluder_onesided_xz.mesh", @"engine\meshes\editor\plane_occluder_twosided_xz.mesh"
    ];

    // --- Exports -----------------------------------------------------------------------------------------

    private static void ReadExport(JsonObject root, WorldImport import)
    {
        foreach (var entry in root["sectors"]!.AsArray())
        {
            if (entry is not JsonObject sector) continue;
            string sectorName = Text(sector["name"]) ?? "sector";
            if (sector["variants"] is JsonArray { Count: > 0 }) import.Note("The export has variants (states a quest switches): their nodes are imported as plain objects.");
            foreach (var item in sector["nodes"] as JsonArray ?? [])
            {
                if (item is not JsonObject node) continue;
                if (Exported(node, import) is { } made) import.Objects.Add(made with { Folder = [sectorName], NodeReference = NodeReferences.Validate(Text(node["nodeRef"]) ?? "") });
            }
        }
        if (root["devices"] is JsonObject { Count: > 0 }) import.Note("Devices are imported as plain entities: their connections to other devices are not kept.");
    }

    private static ImportedObject? Exported(JsonObject node, WorldImport import)
    {
        string type = Text(node["type"]) ?? "";
        string name = Text(node["name"]) is { Length: > 0 } n ? n : type;
        var position = Vector(node["position"]) ?? Vector3.Zero;
        var q = node["rotation"];
        var rotation = q is null ? Quaternion.Identity : new Quaternion((float)Number(q["i"]), (float)Number(q["j"]), (float)Number(q["k"]), (float)Number(q["r"], 1));
        if (rotation.LengthSquared() < 1e-8f) rotation = Quaternion.Identity;
        var scale = Vector(node["scale"]) ?? Vector3.One;
        var at = new PlacementTransform(position, Quaternion.Normalize(rotation), Vector3.One);
        var data = node["data"] as JsonObject ?? [];
        switch (type)
        {
            case "worldMeshNode" or "worldRotatingMeshNode" or "worldDynamicMeshNode" or "worldClothMeshNode":
            {
                if (type != "worldMeshNode") import.Note("Rotating, cloth and dynamic meshes are imported as static meshes.");
                string occluder = Text(data["occluderType"]) ?? "Default";
                return new(ImportedKind.Mesh, name, at with { Scale = scale })
                {
                    Resource = Depot(data["mesh"]), Appearance = Value(data["meshAppearance"]) is { Length: > 0 } app ? app : "default",
                    Occluder = occluder != "Default" && MeshOccluder.Types.Contains(occluder) ? new MeshOccluder(occluder) : null
                };
            }
            case "worldEntityNode" or "worldDeviceNode":
                if (data["instanceData"] is not null) import.Note("Entities keep their template and appearance; the properties changed on them in World Builder (instance data) are not kept.");
                return new(ImportedKind.Entity, name, at) { Resource = Depot(data["entityTemplate"]), Appearance = Value(data["appearanceName"]) is { Length: > 0 } look ? look : "default" };
            case "worldStaticLightNode":
            {
                var color = data["color"];
                var properties = new ElementProperties(ElementKind.Light)
                {
                    LightType = Text(data["type"]) switch { "LT_Point" => LightKind.Point, "LT_Area" => LightKind.Area, _ => LightKind.Spot },
                    Color = color is null ? Vector3.One : new Vector3((float)Number(color["Red"], 255), (float)Number(color["Green"], 255), (float)Number(color["Blue"], 255)) / 255,
                    Intensity = Math.Clamp((float)Number(data["intensity"], 100), 0, 1_000_000), Radius = Math.Clamp((float)Number(data["radius"], 15), .01f, 1000),
                    InnerAngle = Math.Clamp((float)Number(data["innerAngle"], 20), 0, 360), OuterAngle = Math.Clamp((float)Number(data["outerAngle"], 60), 0, 360),
                    Shadows = Number(data["enableLocalShadows"], 1) != 0
                };
                return new(ImportedKind.Light, name, at) { Properties = properties };
            }
            case "worldStaticDecalNode":
            {
                string material = Depot(data["material"]);
                return new(ImportedKind.Decal, name, at with { Scale = scale })
                { Resource = material, Properties = new ElementProperties(ElementKind.Decal) { Resource = material, Alpha = Math.Clamp((float)Number(data["alpha"], 1), 0, 1) } };
            }
            case "worldStaticParticleNode": return new(ImportedKind.Particle, name, at) { Resource = Depot(data["particleSystem"]) };
            case "worldEffectNode": return new(ImportedKind.Effect, name, at) { Resource = Depot(data["effect"]) };
            case "worldStaticOccluderMeshNode":
            {
                string occluder = Text(data["occluderType"]) ?? "Default";
                return new(ImportedKind.Occluder, name, at with { Scale = scale })
                { Resource = Depot(data["mesh"]), Occluder = new MeshOccluder(MeshOccluder.Types.Contains(occluder) ? occluder : "Default") };
            }
            case "worldCollisionNode":
            {
                _ = ulong.TryParse(Text(data["sectorHash"]), NumberStyles.None, CultureInfo.InvariantCulture, out ulong cooked);
                var actors = data["compiledData"]?["Data"]?["Actors"] as JsonArray;
                ImportedObject? first = null; int count = 0;
                foreach (var actor in actors ?? [])
                {
                    if (actor is not JsonObject a) continue;
                    var place = new Vector3(Fixed(a["Position"]?["x"]), Fixed(a["Position"]?["y"]), Fixed(a["Position"]?["z"]));
                    var size = a["Scale"] is { } s ? new Vector3((float)Number(s["X"], 1), (float)Number(s["Y"], 1), (float)Number(s["Z"], 1)) : Vector3.One;
                    var shapes = ImmutableArray.CreateBuilder<CollisionShape>();
                    foreach (var entry in a["Shapes"] as JsonArray ?? [])
                    {
                        if (entry is not JsonObject shape) continue;
                        var turn = shape["Rotation"] is { } r ? new Quaternion((float)Number(r["i"]), (float)Number(r["j"]), (float)Number(r["k"]), (float)Number(r["r"], 1)) : Quaternion.Identity;
                        if (turn.LengthSquared() < 1e-8f) turn = Quaternion.Identity;
                        var offset = shape["Position"] is { } p ? new Vector3((float)Number(p["X"]), (float)Number(p["Y"]), (float)Number(p["Z"])) : Vector3.Zero;
                        var dimensions = shape["Size"] is { } d ? new Vector3((float)Number(d["X"]), (float)Number(d["Y"]), (float)Number(d["Z"])) : Vector3.One;
                        string preset = Value(shape["Preset"]) is { Length: > 0 } named ? named : CollisionPresets.Default;
                        string material = (shape["Materials"] as JsonArray)?.Select(Value).FirstOrDefault(m => !string.IsNullOrEmpty(m)) ?? "concrete.physmat";
                        var made = Text(shape["ShapeType"]) switch
                        {
                            "Box" => new CollisionShape(CollisionShapeKind.Box, offset, Quaternion.Normalize(turn), Vector3.Max(dimensions, new(.005f))),
                            "Capsule" => new CollisionShape(CollisionShapeKind.Capsule, offset, Quaternion.Normalize(turn), new(MathF.Max(dimensions.X, .01f), MathF.Max(dimensions.Y, 0), 0)),
                            "Sphere" => new CollisionShape(CollisionShapeKind.Sphere, offset, Quaternion.Normalize(turn), new(MathF.Max(dimensions.X, .01f), 0, 0)),
                            "ConvexMesh" or "TriangleMesh" when ulong.TryParse(Text(shape["Hash"]), NumberStyles.None, CultureInfo.InvariantCulture, out ulong hash) && hash != 0
                                => new CollisionShape(Text(shape["ShapeType"]) == "ConvexMesh" ? CollisionShapeKind.ConvexMesh : CollisionShapeKind.TriangleMesh, offset, Quaternion.Normalize(turn), Vector3.One) { MeshHash = hash },
                            _ => null
                        };
                        if (made is null) { import.Skip("collision shapes of an unknown kind"); continue; }
                        shapes.Add(made with { Preset = preset, Material = material });
                    }
                    if (shapes.Count == 0) continue;
                    var item = new ImportedObject(ImportedKind.Collision, count == 0 ? name : $"{name} ({count + 1})", new(place, Quaternion.Identity, size)) { Shapes = shapes.ToImmutable(), CookedSector = cooked };
                    if (first is null) first = item; else import.Objects.Add(item);
                    count++;
                }
                if (first is null) import.Skip("collision nodes without a shape");
                return first;
            }
            case "worldStaticSoundEmitterNode":
                import.Skip("sound emitters"); import.Note("Sound emitters are not imported: in Studio a game sound is placed by copying one of the game's emitters.");
                return null;
            default:
                import.Skip(type.Length > 0 ? type : "unknown nodes");
                return null;
        }
    }

    // --- AMM presets -------------------------------------------------------------------------------------

    private const string AmmAreaLight = @"base\amm_props\entity\ambient_area_light", AmmPointLight = @"base\amm_props\entity\ambient_point_light", AmmSpotLight = @"base\amm_props\entity\ambient_spot_light";

    private static void ReadAmm(JsonObject root, WorldImport import)
    {
        var lights = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var light in root["lights"] as JsonArray ?? [])
            if (light is JsonObject l && Text(l["uid"]) is { Length: > 0 } uid) lights[uid] = l;
        foreach (var entry in root["props"]!.AsArray())
        {
            if (entry is not JsonObject prop) continue;
            var place = LuaTable(Text(prop["pos"]));
            var position = new Vector3((float)place.GetValueOrDefault("x"), (float)place.GetValueOrDefault("y"), (float)place.GetValueOrDefault("z"));
            var angles = new EulerAngles((float)place.GetValueOrDefault("yaw"), (float)place.GetValueOrDefault("pitch"), (float)place.GetValueOrDefault("roll"));
            var size = LuaTable(Text(prop["scale"]));
            var scale = size.Count >= 3 ? new Vector3((float)size.GetValueOrDefault("x", 100), (float)size.GetValueOrDefault("y", 100), (float)size.GetValueOrDefault("z", 100)) : new Vector3(100);
            // AMM once wrote the position where the scale goes (World Builder mends it the same way).
            if (Vector3.Distance(position, scale) < 100) scale = new(100);
            string path = Text(prop["template_path"]) ?? "", name = Text(prop["name"]) is { Length: > 0 } n ? n : Path.GetFileNameWithoutExtension(path);
            string uid = Text(prop["uid"]) ?? "";
            bool lightProp = path.Contains(AmmAreaLight, StringComparison.OrdinalIgnoreCase) || path.Contains(AmmPointLight, StringComparison.OrdinalIgnoreCase) || path.Contains(AmmSpotLight, StringComparison.OrdinalIgnoreCase);
            if (lightProp && lights.TryGetValue(uid, out var light))
            {
                // AMM's light props are entities holding a light: World Builder makes a light node of them, with the offset of that light in its entity.
                var color = LuaList(Text(light["color"])); var cone = LuaTable(Text(light["angles"]));
                var rotation = angles.ToQuaternion();
                var turned = new EulerAngles(angles.Yaw - 90.25572f, angles.Pitch - 65.13491f, angles.Roll - 90.23202f).ToQuaternion();
                var moved = position + Vector3.Transform(new Vector3(.061408997f, -.05025482f, -.21749115f), rotation);
                import.Objects.Add(new(ImportedKind.Light, name, new(moved, turned, Vector3.One))
                {
                    Folder = ["Lights"],
                    Properties = new ElementProperties(ElementKind.Light)
                    {
                        LightType = path.Contains(AmmAreaLight, StringComparison.OrdinalIgnoreCase) ? LightKind.Area : path.Contains(AmmPointLight, StringComparison.OrdinalIgnoreCase) ? LightKind.Point : LightKind.Spot,
                        Color = color.Count >= 3 ? Vector3.Clamp(new((float)color[0], (float)color[1], (float)color[2]), Vector3.Zero, new(64)) : Vector3.One,
                        Intensity = Math.Clamp((float)Number(light["intensity"], 100), 0, 1_000_000), Radius = Math.Clamp((float)Number(light["radius"], 15), .01f, 1000),
                        InnerAngle = Math.Clamp((float)cone.GetValueOrDefault("inner", 20), 0, 360), OuterAngle = Math.Clamp((float)cone.GetValueOrDefault("outer", 60), 0, 360), Shadows = true
                    }
                });
                continue;
            }
            if (path.Length == 0) { import.Skip("props without a template"); continue; }
            if (scale != new Vector3(100)) import.Note("Scaled AMM props are imported as entities with their scale; an entity takes it only where its components do.");
            import.Objects.Add(new(ImportedKind.Entity, name, new(position, angles.ToQuaternion(), scale / 100))
            { Resource = path, Appearance = Text(prop["app"]) is { Length: > 0 } look ? look : "default", Folder = ["Props"] });
        }
    }

    // "{x = 1.5, y = -2, yaw = 90}" as AMM writes its positions, scales and cones.
    private static Dictionary<string, double> LuaTable(string? text)
    {
        var values = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in LuaField().Matches(text ?? ""))
            if (double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double v)) values[m.Groups[1].Value] = v;
        return values;
    }

    private static List<double> LuaList(string? text)
    {
        var values = new List<double>();
        foreach (Match m in LuaNumber().Matches((text ?? "").Trim().TrimStart('{').TrimEnd('}')))
            if (double.TryParse(m.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double v)) values.Add(v);
        return values;
    }

    [GeneratedRegex(@"([A-Za-z_]\w*)\s*=\s*(-?(?:\d+\.?\d*|\.\d+)(?:[eE][-+]?\d+)?)")] private static partial Regex LuaField();
    [GeneratedRegex(@"-?(?:\d+\.?\d*|\.\d+)(?:[eE][-+]?\d+)?")] private static partial Regex LuaNumber();

    // --- Values ------------------------------------------------------------------------------------------

    // Numbers come as numbers, or as text where a tool wrote them so (hashes are kept as text).
    internal static double Number(JsonNode? node, double fallback = 0)
    {
        if (node is not JsonValue value) return fallback;
        if (value.TryGetValue(out double number)) return double.IsFinite(number) ? number : fallback;
        if (value.TryGetValue(out bool flag)) return flag ? 1 : 0;
        return value.TryGetValue(out string? text) && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) && double.IsFinite(parsed) ? parsed : fallback;
    }

    internal static bool Flag(JsonNode? node, bool fallback)
    {
        if (node is not JsonValue value) return fallback;
        if (value.TryGetValue(out bool flag)) return flag;
        if (value.TryGetValue(out double number)) return number != 0;
        return value.TryGetValue(out string? text) ? text is "true" or "1" : fallback;
    }

    internal static string? Text(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue(out string? text)) return text;
        // A hash written as a number: its digits, not a rounded double.
        return value.ToJsonString().Trim('"');
    }

    internal static Vector3? Vector(JsonNode? node) => node is JsonObject o && (o.ContainsKey("x") || o.ContainsKey("X"))
        ? new Vector3((float)Number(o["x"] ?? o["X"]), (float)Number(o["y"] ?? o["Y"]), (float)Number(o["z"] ?? o["Z"])) : null;

    // { "$storage": "string", "$value": "..." } as WolvenKit's JSON writes names and paths; a plain text too.
    private static string? Value(JsonNode? node) => node is JsonObject o ? Text(o["$value"]) : Text(node);
    private static string Depot(JsonNode? reference) => Value(reference?["DepotPath"]) ?? "";
    // A FixedPoint of a WorldPosition: 17 fractional bits.
    private static float Fixed(JsonNode? coordinate) => (float)(Number(coordinate?["Bits"]) / 131072.0);

    private static string Preset(JsonNode? index) => (int)Number(index, 33) is var i && i >= 0 && i < Presets.Length ? Presets[i] : CollisionPresets.Default;
    private static string Material(JsonNode? index) => (int)Number(index, -1) is var i && i >= 0 && i < Materials.Length ? Materials[i] : "concrete.physmat";
}
