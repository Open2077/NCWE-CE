// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json.Nodes;
using NCWE.Core.Import;

namespace NCWE.Core;

public sealed record NifPlacementBundle(AuthoredPlacement[] Objects, AuthoredElement[] Elements, AuthoredCollision[] Collisions, string InteractionId);

// Read the user's NIF/World Builder favorites; no framework scripts or prefab assets are bundled.
// Saved WB transforms are already world transforms, including leaves of nested groups.
public sealed record NifPlacementHelper(string Name, string Type, string GroupJson)
{
    public static NifPlacementHelper[] Read(string json)
    {
        if (json.Length > 16 * 1024 * 1024) throw new InvalidDataException("NIF helper file exceeds 16 MiB.");
        var root = JsonNode.Parse(json)!;
        var entries = root["favorites"] as JsonArray ?? throw new InvalidDataException("Choose NIF's World Builder favorites JSON (entSpawner/data/favorite/NIF_*.json).");
        return entries.Select(f =>
        {
            string name = f!["name"]!.GetValue<string>();
            string? type = name switch { "Pool Table" => "biliard", "Bar Whiskey" => "bar", "Yakitori Eating" => "yakitori", _ => NifCatalog.Types.FirstOrDefault(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase) || t.Id.Equals(name, StringComparison.OrdinalIgnoreCase))?.Id };
            return type is null ? null : new NifPlacementHelper(name, type, f["data"]!.ToJsonString());
        }).OfType<NifPlacementHelper>().ToArray();
    }

    public NifPlacementBundle Place(Guid project, PlacementTransform target, Func<string, ulong> resolve)
    {
        target = target.Validated();
        if (target.Scale != Vector3.One) throw new InvalidDataException("NIF alignment helpers must not be scaled.");
        var group = JsonNode.Parse(GroupJson)!.AsObject();
        var nodes = Leaves(group).ToArray();
        var marker = nodes.SingleOrDefault(n => n["name"]?.GetValue<string>() == "Workspot_Position_And_Rotation")?["spawnable"]
            ?? throw new InvalidDataException("NIF helper has no unique Workspot_Position_And_Rotation marker.");
        var origin = Transform(marker); var inverse = Quaternion.Inverse(origin.Rotation);
        var delta = Quaternion.Normalize(target.Rotation * inverse);
        PlacementTransform Move(PlacementTransform t) => t with { Position = target.Position + Vector3.Transform(t.Position - origin.Position, delta), Rotation = Quaternion.Normalize(delta * t.Rotation) };
        // Markers are authoring aids. NIF itself owns the animation workspot.
        StripMarkers(group);
        var import = WorldBuilderReader.Read(group, Name);
        if (import.Skipped.Count > 0) throw new InvalidDataException("Unsupported NIF helper objects: " + string.Join(", ", import.Skipped.Keys));
        var objects = new List<AuthoredPlacement>(); var elements = new List<AuthoredElement>(); var collisions = new List<AuthoredCollision>();
        var links = ImmutableDictionary.CreateBuilder<string, string>();
        foreach (var item in import.Objects)
        {
            var t = Move(item.Transform); string id, reference;
            string? field = PropField(Type, item.Name);
            if (item.Kind == ImportedKind.Mesh)
            {
                id = EditorDocument.NewObjectId(); reference = field is null ? "" : NodeReferences.Generated(project, id, item.Name);
                objects.Add(new(id, item.Name, new(resolve(item.Resource), item.Resource, item.Appearance), t) { NodeReference = reference, Occluder = item.Occluder });
            }
            else if (item.Kind == ImportedKind.Collision)
            {
                id = AuthoredCollision.NewId();
                collisions.Add(new AuthoredCollision(id, item.Name, t, item.Shapes));
            }
            else
            {
                if (item.Resource.Length > 0 && item.Kind != ImportedKind.Light) _ = resolve(item.Resource);
                var properties = item.Properties ?? new ElementProperties(item.Kind switch {
                    ImportedKind.Entity => ElementKind.Entity, ImportedKind.Particle => ElementKind.Particle, ImportedKind.Effect => ElementKind.Effect,
                    ImportedKind.Decal => ElementKind.Decal, ImportedKind.Light => ElementKind.Light, ImportedKind.Occluder => ElementKind.Occluder,
                    _ => throw new InvalidDataException("Unsupported NIF helper element: " + item.Kind)
                }) { Resource = item.Resource, Appearance = item.Appearance };
                id = AuthoredElement.NewId(); reference = field is null ? "" : NodeReferences.Generated(project, id, item.Name);
                elements.Add(new AuthoredElement(id, item.Name, properties, t) { NodeReference = reference }.Validated());
            }
            if (field is not null && !links.TryAdd(field, id)) throw new InvalidDataException("Ambiguous NIF helper prop: " + field);
        }
        string interactionId = AuthoredElement.NewId();
        var settings = new NifInteraction(Type) { ObjectLinks = links.ToImmutable() };
        var interaction = new AuthoredElement(interactionId, Name, new(ElementKind.NativeInteraction) { Interaction = settings }, target).Validated();
        elements.Add(interaction);
        var trial = ProjectData.Create("NIF helper") with { Id = project, Changes = ChangeSet.Empty with {
            Added = objects.ToImmutableDictionary(o => o.Id), Elements = elements.ToImmutableDictionary(e => e.Id) } };
        _ = settings.Export(interaction, trial); // Check every required prop before anything is placed.
        return new(objects.ToArray(), elements.ToArray(), collisions.ToArray(), interactionId);
    }

    private static string? PropField(string type, string name)
    {
        string n = name.ToLowerInvariant();
        return type switch {
            "coffee" => n.Contains("mug") ? "coffeeMugRef" : n.Contains("machine") ? "coffeeMachineRef" : null,
            "tea" => n.Contains("teacup") ? "teacupRef" : n.Contains("teapot") ? "teapotRef" : null,
            "biliard" => n.Contains("cueball") ? "cueBallRef" : n.StartsWith("ball_") ? "ballRef" : n.StartsWith("stick_") ? "stickRef" : null,
            "mirror" => n.StartsWith("mirror_device") ? "mirrorDeviceRef" : n.StartsWith("mirror_mesh") ? "mirrorMeshRef" : null,
            "shower" => n.Contains("assign_noderef") ? "showerRef" : null,
            "bar" => n.Contains("assign_noderef") ? "glassRef" : null,
            "incense" => n.Contains("assign_noderef") ? "incenseRef" : null,
            "guitar" => n.Contains("guitar") ? "guitarRef" : null,
            "iguana" => n.Contains("assign_noderef") ? "iguanaRef" : null,
            "yakitori" => n.Contains("assign_noderef") ? "stickRef" : null,
            "basketball" => n.Contains("assign_noderef") ? "basketballRef" : null,
            _ => null
        };
    }
    private static IEnumerable<JsonObject> Leaves(JsonObject n)
    {
        if (n["spawnable"] is JsonObject) yield return n;
        foreach (var child in (n["childs"] as JsonArray ?? []).OfType<JsonObject>()) foreach (var leaf in Leaves(child)) yield return leaf;
    }
    private static void StripMarkers(JsonObject n)
    {
        if (n["childs"] is not JsonArray children) return;
        for (int i = children.Count - 1; i >= 0; i--)
            if (children[i] is JsonObject child)
            {
                if (child["spawnable"]?["modulePath"]?.GetValue<string>() == "meta/staticMarker") children.RemoveAt(i);
                else StripMarkers(child);
            }
    }
    private static PlacementTransform Transform(JsonNode s)
    {
        var p = s["position"]!; var r = s["rotation"]!;
        return new(new(p["x"]!.GetValue<float>(), p["y"]!.GetValue<float>(), p["z"]!.GetValue<float>()),
            new EulerAngles(r["yaw"]!.GetValue<float>(), r["pitch"]!.GetValue<float>(), r["roll"]!.GetValue<float>()).ToQuaternion(), Vector3.One);
    }
}
