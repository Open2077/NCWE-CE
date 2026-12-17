// SPDX-License-Identifier: GPL-3.0-only
using System.Buffers.Binary;
using System.Collections.Immutable;
using NCWE.Core;
using WolvenKit.RED4.Archive.Buffer;
using WolvenKit.RED4.Types;
using Vector3 = System.Numerics.Vector3;

namespace NCWE.Formats;

// What a gameplay zone exports: its nodes, and for a security area the devices of the world's
// graph it adds or rewrites and their persistent states.
public sealed record ZoneExport(ImmutableArray<PreparedNode> Nodes, ImmutableArray<DeviceEntry> Devices, ImmutableArray<PersistentEntry> States)
{
    // A security area standing for one of the game's: the game area's reference and this one's.
    public (ulong Old, ulong New)? Replaces { get; init; }
}

// Gameplay zones (ZoneSettings) read from the game's nodes and written as the game writes its own
// (read on 2.31 with Phantom Liberty):
// - Rules: an area node; its worldInteriorAreaNotifier holds the restrictions (TweakDB ids), the
//   walking pace (SetTier2) and the interior flag; worldVehicleForbiddenAreaNotifier the vehicles'
//   rules (its inner area bound to the outer one); worldQuestPreventionNotifier the police's.
// - PoliceFree: a worldPreventionFreeAreaNode, an outline and nothing else.
// - Security: a worldDeviceNode of security_area_1.ent. Its instance data overrides two components
//   of the template, found by their ids: the area (gameStaticTriggerAreaComponent: the outline, in
//   metres, the node's scale being one) and the controller (SecurityAreaControllerPS: type, access
//   level). The area is a device of the world's graph under a security system (1,693 of the game's
//   2,323 have exactly one), and its state is in the world's persistent states.
// An area's outline is kept twice: Points, and the cooked Buffer (a count, x y z 1 per point, the
// height). The game's own area nodes keep the unit square in Points and their real points in the
// buffer alone: the buffer is read first.
public static class ZoneNodes
{
    public static bool IsSecurityArea(string template) => template.Contains(@"\security_area\", StringComparison.OrdinalIgnoreCase);

    // --- Reading -----------------------------------------------------------------------------------

    // The zone a game node is, or null when it is none.
    public static ZoneSettings? Read(worldNode node)
    {
        switch (node)
        {
            case worldPreventionFreeAreaNode free:
                return Shaped(new ZoneSettings { Kind = ZoneKind.PoliceFree }, free.Outline?.Chunk);
            case worldTriggerAreaNode area:
            {
                worldInteriorAreaNotifier? interior = null; worldVehicleForbiddenAreaNotifier? vehicles = null; worldQuestPreventionNotifier? police = null;
                foreach (var handle in area.Notifiers)
                    switch (handle.Chunk)
                    {
                        case worldInteriorAreaNotifier n: interior ??= n; break;
                        case worldVehicleForbiddenAreaNotifier n: vehicles ??= n; break;
                        case worldQuestPreventionNotifier n: police ??= n; break;
                    }
                if (interior is null && vehicles is null && police is null) return null;
                var zone = new ZoneSettings
                {
                    Kind = ZoneKind.Rules,
                    Restrictions = interior is null ? [] : [.. interior.GameRestrictionIDs.Select(RecordName).Where(n => n.Length > 0).Distinct(StringComparer.Ordinal).Take(ZoneSettings.MaxRestrictions)],
                    ForceWalk = interior is not null && interior.SetTier2, Interior = interior is not null && interior.TreatAsInterior,
                    Vehicles = vehicles is null ? null : new ZoneVehicles
                    {
                        SpeedLimit = float.IsFinite(vehicles.AreaSpeedLimit) ? Math.Clamp(vehicles.AreaSpeedLimit, 0, 500) : 0, Dismount = vehicles.Dismount,
                        Summoning = vehicles.EnableSummoning, NoTraffic = vehicles.EnableNullArea
                    },
                    Police = police is null ? ZonePolice.None : (Enums.worldQuestPreventionNotifierType)police.Type == Enums.worldQuestPreventionNotifierType.Clear ? ZonePolice.Clear : ZonePolice.Deescalate,
                    PoliceWhen = police is null ? ZonePoliceWhen.Always : (Enums.worldQuestPreventionNotifierActivation)police.Activation switch
                    {
                        Enums.worldQuestPreventionNotifierActivation.OnFootOnly => ZonePoliceWhen.OnFoot, Enums.worldQuestPreventionNotifierActivation.InVehicleOnly => ZonePoliceWhen.InVehicle, _ => ZonePoliceWhen.Always
                    },
                    Enabled = (interior?.IsEnabled ?? true) && (vehicles?.IsEnabled ?? true) && (police?.IsEnabled ?? true)
                };
                return Shaped(zone, area.Outline?.Chunk);
            }
            case worldEntityNode entity when IsSecurityArea(entity.EntityTemplate.DepotPath.GetResolvedText() ?? ""):
            {
                // The template's own values where the node overrides nothing: dangerous, level 0, a square of 8 m, 3 m high.
                var zone = new ZoneSettings
                {
                    Kind = ZoneKind.Security, Security = SecurityAreaKind.Dangerous, AccessLevel = 2,
                    Outline = [new(-4, -4, 0), new(4, -4, 0), new(4, 4, 0), new(-4, 4, 0)], Height = 3
                };
                if (entity.InstanceData?.Chunk?.Buffer.Data is not RedPackage package) return zone;
                foreach (var chunk in package.Chunks)
                    switch (chunk)
                    {
                        case gameStaticAreaShapeComponent shape:
                            zone = Shaped(zone, shape.Outline?.Chunk, placeholder: false) with { Enabled = shape.IsEnabled };
                            break;
                        case SecurityAreaController { PersistentState.Chunk: SecurityAreaControllerPS state }:
                            zone = zone with
                            {
                                Security = (Enums.ESecurityAreaType)state.SecurityAreaType switch
                                {
                                    Enums.ESecurityAreaType.SAFE => SecurityAreaKind.Safe, Enums.ESecurityAreaType.RESTRICTED => SecurityAreaKind.Restricted,
                                    Enums.ESecurityAreaType.DANGEROUS => SecurityAreaKind.Dangerous, _ => SecurityAreaKind.Disabled
                                },
                                AccessLevel = Math.Clamp(ZoneSettings.AccessLevels.IndexOf(((Enums.ESecurityAccessLevel)state.SecurityAccessLevel).ToString()), 0, ZoneSettings.AccessLevels.Length - 1)
                            };
                            break;
                    }
                return zone;
            }
            default: return null;
        }
    }

    private static string RecordName(TweakDBID id)
    {
        ulong raw = id;
        if (raw == 0) return "";
        return id.GetResolvedText() is { Length: > 0 } name && ZoneSettings.IsRecord(name) ? name : $"TweakDBID.x{raw:X}";
    }

    private static TweakDBID Record(string name) =>
        name.StartsWith("TweakDBID.x", StringComparison.Ordinal) && ulong.TryParse(name.AsSpan(11), System.Globalization.NumberStyles.HexNumber, null, out var raw) ? (TweakDBID)raw : (TweakDBID)name;

    // placeholder: an area node, whose Points may be the unit square standing for nothing (its
    // real points are then in the cooked buffer); a component's Points are its real ones.
    private static ZoneSettings Shaped(ZoneSettings zone, AreaShapeOutline? outline, bool placeholder = true)
    {
        if (ReadOutline(outline, placeholder) is not { } shape) return zone;
        return zone with { Outline = shape.Points, Height = shape.Height };
    }

    // An outline's points and height: the cooked buffer when it holds them, else the Points.
    public static (ImmutableArray<Vector3> Points, float Height)? ReadOutline(AreaShapeOutline? outline, bool cookedFirst = true)
    {
        if (outline is null) return null;
        (ImmutableArray<Vector3>, float)? cooked = null;
        byte[]? bytes = outline.Buffer;
        if (bytes is { Length: >= 4 + 3 * 16 + 4 })
        {
            int count = BinaryPrimitives.ReadInt32LittleEndian(bytes);
            if (count >= 3 && count <= 4096 && bytes.Length >= 4 + count * 16 + 4)
            {
                var points = ImmutableArray.CreateBuilder<Vector3>(count);
                for (int i = 0; i < count; i++)
                {
                    int at = 4 + i * 16;
                    points.Add(new(BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(at)), BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(at + 4)), BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(at + 8))));
                }
                float height = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(4 + count * 16));
                if (Usable(points, height)) cooked = (Simplified(points), height);
            }
        }
        (ImmutableArray<Vector3>, float)? listed = null;
        if (outline.Points.Count >= 3)
        {
            var points = ImmutableArray.CreateBuilder<Vector3>(outline.Points.Count);
            foreach (var p in outline.Points) points.Add(new(p.X, p.Y, p.Z));
            if (Usable(points, outline.Height)) listed = (Simplified(points), outline.Height);
        }
        return cookedFirst ? cooked ?? listed : listed ?? cooked;
    }

    private static bool Usable(ImmutableArray<Vector3>.Builder points, float height)
    {
        if (!float.IsFinite(height) || height <= 0) return false;
        foreach (var p in points) if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z)) return false;
        return true;
    }

    // At most ZoneSettings.MaxPoints points: the longest outlines of the game (a district's) keep one in every few.
    private static ImmutableArray<Vector3> Simplified(ImmutableArray<Vector3>.Builder points)
    {
        if (points.Count <= ZoneSettings.MaxPoints) return points.ToImmutable();
        var kept = ImmutableArray.CreateBuilder<Vector3>(ZoneSettings.MaxPoints);
        for (int i = 0; i < ZoneSettings.MaxPoints; i++) kept.Add(points[(int)((long)i * points.Count / ZoneSettings.MaxPoints)]);
        return kept.ToImmutable();
    }

    // --- Writing -----------------------------------------------------------------------------------

    // The global reference of a zone's device: "$/mod/ncwe_<project>/#<name>_<id>_<part>".
    public static string Reference(Guid project, AuthoredElement element, string part) => WorldResourceWriter.NodeReferencePath(project, element.Id, element.Name) + "_" + part;

    // The outline a zone is written with and its node's placement. A box follows the game's own:
    // the square -1..1 raised by 2 under a scale of half its size.
    private static (IReadOnlyList<Vector3> Points, float Height, PlacementTransform Node) Shape(AuthoredElement element, ZoneSettings zone)
    {
        var t = element.Transform.Validated();
        if (zone.IsBox) return ([new(-1, -1, 0), new(1, -1, 0), new(1, 1, 0), new(-1, 1, 0)], 2, t with { Scale = Vector3.Abs(t.Scale) / 2 });
        float low = zone.BaseZ;
        return ([.. zone.Outline.Select(p => new Vector3(p.X, p.Y, low))], zone.Height, t);
    }

    private static Bounds3 Bounds(AuthoredElement element, ZoneSettings zone) => Bounds3.From(zone.Corners(element.Transform.Validated()));

    // template: the game node a copied zone starts from, read fresh (it keeps what the editor does
    // not model: other notifiers, parking spots, device links). replaced: the hash of the global
    // reference of the game node the zone replaces (0: it replaces none). templates: entity
    // templates by path. device: the world's device graph.
    // reference: the replaced node's global reference itself. An area that stands for a game area
    // keeps it: quests wait for the player in "#afterlife_interior_area_inside" by that name. (A
    // security area takes a reference of its own: its state is kept under it.)
    public static ZoneExport Build(Guid project, AuthoredElement element, worldNode? template, ulong replaced, Func<string, entEntityTemplate?> templates, Func<ulong, DeviceEntry?> device, string? reference = null)
    {
        if (reference is not null && (replaced == 0 || ElevatorNodes.ReferenceHash(reference) != replaced)) reference = null;
        var zone = element.Properties.Zone ?? throw new InvalidDataException($"{element.Name} is not a zone.");
        var bounds = Bounds(element, zone);
        switch (zone.Kind)
        {
            case ZoneKind.PoliceFree:
            {
                if (template is not null and not worldPreventionFreeAreaNode) throw new InvalidDataException($"Zone \"{element.Name}\": its game node is not a police-free area.");
                var (points, height, placement) = Shape(element, zone);
                var node = template as worldPreventionFreeAreaNode ?? new worldPreventionFreeAreaNode { IsVisibleInGame = true };
                node.DebugName = element.Name;
                node.Outline = new CHandle<AreaShapeOutline>(InteriorNodes.Outline(points, height));
                return new([new PreparedNode(element.Id, node, placement, reference, bounds)], [], []);
            }
            case ZoneKind.Rules:
            {
                if (template is not null and not worldTriggerAreaNode) throw new InvalidDataException($"Zone \"{element.Name}\": its game node holds no rules.");
                var (points, height, placement) = Shape(element, zone);
                return new([new PreparedNode(element.Id, Rules(element.Name, zone, template as worldTriggerAreaNode, points, height), placement, reference, bounds)], [], []);
            }
            default:
                return Security(project, element, zone, template as worldEntityNode, replaced, templates, device, bounds);
        }
    }

    // A rules zone's node: the notifiers the zone has are set (or added), those it has not are removed;
    // a copied node's other notifiers (quests, districts...) are left as they are.
    public static worldTriggerAreaNode Rules(string name, ZoneSettings zone, worldTriggerAreaNode? template, IReadOnlyList<Vector3> points, float height)
    {
        var node = template ?? new worldInteriorAreaNode { IsVisibleInGame = true };
        node.DebugName = name;
        node.Outline = new CHandle<AreaShapeOutline>(InteriorNodes.Outline(points, height));
        T? Find<T>() where T : worldITriggerAreaNotifer => node.Notifiers.Select(h => h.Chunk).OfType<T>().FirstOrDefault();
        void Remove<T>() where T : worldITriggerAreaNotifer { for (int i = node.Notifiers.Count - 1; i >= 0; i--) if (node.Notifiers[i].Chunk is T) node.Notifiers.RemoveAt(i); }
        T Ensure<T>(Func<T> create) where T : worldITriggerAreaNotifer
        {
            if (Find<T>() is { } found) return found;
            var made = create(); node.Notifiers.Add(new CHandle<worldITriggerAreaNotifer>(made)); return made;
        }

        if (zone.Restrictions.Length > 0 || zone.ForceWalk || zone.Interior)
        {
            var interior = Ensure(() => new worldInteriorAreaNotifier { IncludeChannels = Enums.TriggerChannel.TC_Player });
            interior.GameRestrictionIDs.Clear();
            foreach (var restriction in zone.Restrictions) interior.GameRestrictionIDs.Add(Record(restriction));
            interior.SetTier2 = zone.ForceWalk; interior.TreatAsInterior = zone.Interior; interior.IsEnabled = zone.Enabled;
        }
        else Remove<worldInteriorAreaNotifier>();

        if (zone.Vehicles is { } v)
        {
            var vehicles = Ensure(() => new worldVehicleForbiddenAreaNotifier { IncludeChannels = Enums.TriggerChannel.TC_Player | Enums.TriggerChannel.TC_Vehicle, InnerAreaBoundToOuterArea = true });
            vehicles.AreaSpeedLimit = v.SpeedLimit; vehicles.Dismount = v.Dismount; vehicles.EnableSummoning = v.Summoning; vehicles.EnableNullArea = v.NoTraffic; vehicles.IsEnabled = zone.Enabled;
            // Its inner area follows the zone's unless the game's own node kept one apart.
            if (vehicles.InnerAreaBoundToOuterArea || vehicles.InnerAreaOutline?.Chunk is null) vehicles.InnerAreaOutline = new CHandle<AreaShapeOutline>(InteriorNodes.Outline(points, height));
        }
        else Remove<worldVehicleForbiddenAreaNotifier>();

        if (zone.Police != ZonePolice.None)
        {
            var police = Ensure(() => new worldQuestPreventionNotifier { IncludeChannels = Enums.TriggerChannel.TC_Player });
            police.Type = zone.Police == ZonePolice.Clear ? Enums.worldQuestPreventionNotifierType.Clear : Enums.worldQuestPreventionNotifierType.Deescalation;
            police.Activation = zone.PoliceWhen switch
            {
                ZonePoliceWhen.OnFoot => Enums.worldQuestPreventionNotifierActivation.OnFootOnly, ZonePoliceWhen.InVehicle => Enums.worldQuestPreventionNotifierActivation.InVehicleOnly,
                _ => Enums.worldQuestPreventionNotifierActivation.Always
            };
            police.IsEnabled = zone.Enabled;
        }
        else Remove<worldQuestPreventionNotifier>();
        return node;
    }

    // A security area: its device node, with its outline and its state in the node's instance data,
    // its entry in the world's device graph and its persistent state.
    // - Standing for one of the game's (a copy that replaces it): it takes the game area's place in
    //   the graph: same security system above, same devices and communities below, each of them
    //   rewritten to name it instead (ArchiveXL replaces graph entries of the same hash).
    // - New: it comes with its own security system, as the game's lone safe areas do (a system
    //   whose only child is the area).
    private static ZoneExport Security(Guid project, AuthoredElement element, ZoneSettings zone, worldEntityNode? template, ulong replaced,
        Func<string, entEntityTemplate?> templates, Func<ulong, DeviceEntry?> device, Bounds3 bounds)
    {
        var areaTemplate = templates(ZoneSettings.SecurityAreaTemplate) ?? throw new FileNotFoundException($"Zone \"{element.Name}\": the game's security area is missing: {ZoneSettings.SecurityAreaTemplate}");
        var controllerSource = Components(areaTemplate).OfType<SecurityAreaController>().FirstOrDefault() ?? throw new InvalidDataException("The security area has no controller.");
        var shapeSource = Components(areaTemplate).OfType<gameStaticTriggerAreaComponent>().FirstOrDefault() ?? throw new InvalidDataException("The security area has no area component.");
        var t = element.Transform.Validated();
        // The component's outline is in metres (an entity's scale does not reach it): the element's scale goes into the points.
        var scale = Vector3.Abs(t.Scale); float low = zone.BaseZ;
        var points = zone.Outline.Select(p => new Vector3(p.X * scale.X, p.Y * scale.Y, low * scale.Z)).ToArray();
        float height = zone.Height * scale.Z;
        var placement = t with { Scale = Vector3.One };

        var node = template as worldDeviceNode ?? new worldDeviceNode { IoPriority = Enums.entEntitySpawnPriority.Immediate, IsVisibleInGame = true };
        node.EntityTemplate = new CResourceAsyncReference<entEntityTemplate>(ZoneSettings.SecurityAreaTemplate);
        if (template is null) node.AppearanceName = "default";
        node.DebugName = element.Name;

        // Instance data: the node's own chunks when it has them (a copy), else the template's components.
        var package = node.InstanceData?.Chunk?.Buffer.Data as RedPackage;
        var shape = package?.Chunks.OfType<gameStaticTriggerAreaComponent>().FirstOrDefault() ?? (gameStaticTriggerAreaComponent)shapeSource.DeepCopy();
        var controller = package?.Chunks.OfType<SecurityAreaController>().FirstOrDefault() ?? (SecurityAreaController)controllerSource.DeepCopy();
        var state = controller.PersistentState?.Chunk as SecurityAreaControllerPS ?? throw new InvalidDataException("The security area has no persistent state.");
        shape.Outline = new CHandle<AreaShapeOutline>(InteriorNodes.Outline(points, height));
        shape.IsEnabled = zone.Enabled;
        state.SecurityAreaType = zone.Security switch
        {
            SecurityAreaKind.Safe => Enums.ESecurityAreaType.SAFE, SecurityAreaKind.Restricted => Enums.ESecurityAreaType.RESTRICTED,
            SecurityAreaKind.Dangerous => Enums.ESecurityAreaType.DANGEROUS, _ => Enums.ESecurityAreaType.DISABLED
        };
        state.SecurityAccessLevel = Enum.Parse<Enums.ESecurityAccessLevel>(ZoneSettings.AccessLevels[zone.AccessLevel]);
        var instance = new RedPackage();
        instance.Chunks.Add(shape); instance.Chunks.Add(controller);
        node.InstanceData = new CHandle<entEntityInstanceData>(new entEntityInstanceData { Buffer = new DataBuffer { Data = instance } });

        string areaRef = Reference(project, element, "area"); ulong areaHash = ElevatorNodes.ReferenceHash(areaRef);
        string controllerName = controllerSource.Name.GetResolvedText() ?? "controller";
        var nodes = ImmutableArray.CreateBuilder<PreparedNode>(); var devices = ImmutableArray.CreateBuilder<DeviceEntry>(); var states = ImmutableArray.CreateBuilder<PersistentEntry>();
        nodes.Add(new(element.Id, node, placement, areaRef, bounds));
        states.Add(new(ElevatorNodes.PersistentId(areaHash, controllerName), (IRedType)state.DeepCopy()));

        if (replaced != 0 && device(replaced) is { } old)
        {
            // In the game area's place: its parents and children, which Rewire turns towards it.
            devices.Add(new(areaHash, "SecurityAreaControllerPS", placement.Position, old.Parents, old.Children));
            return new(nodes.ToImmutable(), devices.ToImmutable(), states.ToImmutable()) { Replaces = (replaced, areaHash) };
        }

        // Its own security system, at the same place.
        node.DeviceConnections.Clear();
        var systemTemplate = templates(ZoneSettings.SecuritySystemTemplate) ?? throw new FileNotFoundException($"Zone \"{element.Name}\": the game's security system is missing: {ZoneSettings.SecuritySystemTemplate}");
        var systemSource = Components(systemTemplate).OfType<SecuritySystemController>().FirstOrDefault() ?? throw new InvalidDataException("The security system has no controller.");
        var systemController = (SecuritySystemController)systemSource.DeepCopy();
        var systemState = systemController.PersistentState?.Chunk as SecuritySystemControllerPS ?? throw new InvalidDataException("The security system has no persistent state.");
        var systemInstance = new RedPackage(); systemInstance.Chunks.Add(systemController);
        string systemRef = Reference(project, element, "system"); ulong systemHash = ElevatorNodes.ReferenceHash(systemRef);
        var system = new worldDeviceNode
        {
            EntityTemplate = new(ZoneSettings.SecuritySystemTemplate), AppearanceName = "default", DebugName = element.Name + " · system", IoPriority = Enums.entEntitySpawnPriority.Immediate, IsVisibleInGame = true,
            InstanceData = new CHandle<entEntityInstanceData>(new entEntityInstanceData { Buffer = new DataBuffer { Data = systemInstance } })
        };
        var link = new worldDeviceConnections { DeviceClassName = "SecurityAreaControllerPS" };
        link.NodeRefs.Add((NodeRef)areaRef);
        system.DeviceConnections.Add(link);
        nodes.Add(new(element.Id + ":system", system, placement, systemRef, bounds));
        devices.Add(new(systemHash, "SecuritySystemControllerPS", placement.Position, [], [areaHash]));
        devices.Add(new(areaHash, "SecurityAreaControllerPS", placement.Position, [systemHash], []));
        states.Add(new(ElevatorNodes.PersistentId(systemHash, systemSource.Name.GetResolvedText() ?? "controller"), (IRedType)systemState.DeepCopy()));
        return new(nodes.ToImmutable(), devices.ToImmutable(), states.ToImmutable());
    }

    // An entity template's components: listed, or packed in its compiled data.
    private static IEnumerable<IRedType> Components(entEntityTemplate template)
    {
        if (template.Components is { Count: > 0 } listed) return listed;
        return template.CompiledData?.Data is RedPackage package ? package.Chunks : [];
    }

    // The entries of the world's graph that named replaced security areas, turned towards the areas
    // that stand for them: every parent's children and every child's parents.
    public static IEnumerable<DeviceEntry> Rewire(IReadOnlyDictionary<ulong, ulong> replacements, Func<ulong, DeviceEntry?> device)
    {
        var touched = new HashSet<ulong>();
        foreach (var old in replacements.Keys)
        {
            if (device(old) is not { } entry) continue;
            foreach (var parent in entry.Parents) touched.Add(parent);
            foreach (var child in entry.Children) touched.Add(child);
        }
        foreach (var hash in touched.Order())
        {
            // (A replaced area is itself left out of the game: nothing points at it any more.)
            if (replacements.ContainsKey(hash) || device(hash) is not { } entry) continue;
            yield return entry with
            {
                Parents = [.. entry.Parents.Select(p => replacements.GetValueOrDefault(p, p))],
                Children = [.. entry.Children.Select(c => replacements.GetValueOrDefault(c, c))]
            };
        }
    }

    // The world's device graph as entries by hash.
    public static Dictionary<ulong, DeviceEntry> Graph(gameDeviceResource resource)
    {
        var graph = new Dictionary<ulong, DeviceEntry>();
        if (resource.Data?.Chunk is not { } data) return graph;
        foreach (var d in data.Unk1)
            graph[(ulong)d.Hash] = new((ulong)d.Hash, d.ClassName.ToString() ?? "", new(d.NodePosition.X, d.NodePosition.Y, d.NodePosition.Z), [.. d.Parents.Select(p => (ulong)p)], [.. d.Children.Select(c => (ulong)c)]);
        return graph;
    }
}
