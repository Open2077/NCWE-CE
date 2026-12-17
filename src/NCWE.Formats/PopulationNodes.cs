// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using NCWE.Core;
using WolvenKit.RED4.Types;
using Vector3 = System.Numerics.Vector3;

namespace NCWE.Formats;

// Native population nodes. Community schedules must be written twice: readable records in
// the global registry, and resolved spot hashes in each community area. Both are built from
// one resolution pass to prevent an apparently valid community with no usable activities.
public static class PopulationNodes
{
    public static ImmutableArray<PreparedNode> Build(ProjectData project, IReadOnlyDictionary<string, worldNode>? templates = null,
        IReadOnlyDictionary<string, worldCommunityRegistryItem>? communityTemplates = null)
    {
        var elements = project.Changes.Elements.Values.Where(e => PopulationRules.IsPopulation(e.Properties.Kind)).OrderBy(e => e.Id, StringComparer.Ordinal).ToArray();
        if (elements.Length == 0) return [];
        NodeReferences.ValidateProject(project);
        PopulationRules.ValidateMasters(project);
        var nodes = ImmutableArray.CreateBuilder<PreparedNode>();
        var registry = new worldCommunityRegistryNode { DebugName = "NCWE population registry", RepresentsCrowd = false };
        foreach (var input in elements)
        {
            var e = input.Validated();
            var template = templates?.GetValueOrDefault(e.Id);
            string reference = NodeReferences.Of(project, e.Id);
            worldNode node;
            bool alwaysLoaded = false;
            float distance = 200;
            Bounds3 bounds = new(e.Transform.Position - new Vector3(1), e.Transform.Position + new Vector3(1, 1, 2));
            switch (e.Properties.Kind)
            {
                case ElementKind.NpcSpawner:
                    node = Spawner(e, template as worldPopulationSpawnerNode);
                    break;
                case ElementKind.Workspot:
                    node = Workspot(project, e, template as worldAISpotNode);
                    alwaysLoaded = true;
                    var position = e.Transform.Position;
                    var forward = Vector3.Transform(Vector3.UnitY, e.Transform.Rotation);
                    // RED's yaw is in degrees, positive around game Z. FixedPoint stores 17
                    // fractional bits; floor matches the world community compiler.
                    registry.WorkspotsPersistentData.Add(new AISpotPersistentData {
                        GlobalNodeId = new() { Hash = (ulong)Ref(reference) }, IsEnabled = e.Properties.Workspot!.Enabled,
                        WorldPosition = new() { X = Fixed(position.X), Y = Fixed(position.Y), Z = Fixed(position.Z) },
                        Yaw = MathF.Atan2(-forward.X, forward.Y) * 180 / MathF.PI
                    });
                    break;
                case ElementKind.Community:
                    var settings = e.Properties.Community!;
                    if (settings.Entries.Length == 0) throw new InvalidDataException($"Community '{e.Name}' has no NPC entries.");
                    var (area, item) = Community(project, e, communityTemplates?.GetValueOrDefault(e.Id), template as worldCompiledCommunityAreaNode);
                    node = area;
                    registry.CommunitiesData.Add(item);
                    if (settings.SpawnSetReference.Length > 0) registry.SpawnSetNameToCommunityID.Entries.Add(new() {
                        CommunityId = item.CommunityId, NameReference = Name(settings.SpawnSetReference) });
                    alwaysLoaded = true;
                    distance = settings.StreamingDistance;
                    // Include linked workspots even when they are further from the community marker.
                    var linked = settings.Entries.SelectMany(a => a.Phases).SelectMany(a => a.Periods).SelectMany(p => p.SpotIds).Distinct();
                    bounds = Bounds3.From(linked.Select(id => project.Changes.Elements[id].Transform.Position).Append(e.Transform.Position));
                    break;
                case ElementKind.CrowdExclusion:
                    var crowd = e.Properties.CrowdExclusion!;
                    var exclusion = template as worldCrowdNullAreaNode ?? new worldCrowdNullAreaNode();
                    exclusion.PermanentlyEnabledByDefault = crowd.Enabled; exclusion.IsForBlockade = crowd.ForBlockade;
                    exclusion.Outline = new(InteriorNodes.Outline(crowd.Outline, crowd.Height));
                    node = exclusion;
                    bounds = Bounds3.From(crowd.Shape().Corners(e.Transform));
                    break;
                default: throw new InvalidDataException("Unknown population element.");
            }
            node.DebugName = e.Name;
            nodes.Add(new(e.Id, node, e.Transform, reference, bounds) { AlwaysLoaded = alwaysLoaded, StreamingDistance = distance });
        }
        if (registry.WorkspotsPersistentData.Count > 0 || registry.CommunitiesData.Count > 0)
            nodes.Add(new("population:registry", registry, PlacementTransform.Identity, null, new(new(-1), new(1))) {
                AlwaysLoaded = true, PopulationRegistry = true, StreamingDistance = 17.320507f });
        return nodes.ToImmutable();
    }

    private static FixedPoint Fixed(float value) => new() { Bits = checked((int)Math.Floor((double)value * 131072)) };

    public static worldPopulationSpawnerNode Spawner(AuthoredElement element, worldPopulationSpawnerNode? template = null)
    {
        var p = element.Properties.Npc!.Validated();
        var node = template ?? new worldPopulationSpawnerNode();
        node.ObjectRecordId = Record(p.CharacterRecord);
        node.AppearanceName = Name(element.Properties.Appearance.Length == 0 ? "default" : element.Properties.Appearance);
        node.SpawnOnStart = p.SpawnOnStart; node.AlwaysSpawned = Always(p.AlwaysSpawned); node.SpawnInView = InView(p.SpawnInView);
        node.PrefetchAppearance = p.PrefetchAppearance; node.IsVehicle = false;
        return node;
    }

    private static worldAISpotNode Workspot(ProjectData project, AuthoredElement element, worldAISpotNode? template)
    {
        var p = element.Properties.Workspot!;
        if (p.MasterSpotId == element.Id) throw new InvalidDataException("A workspot cannot be its own master: " + element.Name);
        var node = template ?? new worldAISpotNode();
        if (template is not null && template.Spot?.Chunk is not AIActionSpot) throw new InvalidDataException("This AI spot is not an animation workspot: " + element.Name);
        var action = node.Spot?.Chunk as AIActionSpot ?? new AIActionSpot();
        action.Resource = new(element.Properties.Resource);
        action.ActorBodytypeE3 = Enum.Parse<Enums.AISocketsForRig>(p.Body.ToString());
        action.MasterNodeRef = Ref(p.MasterSpotId.Length > 0 ? PopulationRules.SpotReference(project, p.MasterSpotId) : p.MasterNodeRef);
        action.EnabledWhenMasterOccupied = p.EnabledWhenMasterOccupied; action.SnapToGround = p.SnapToGround;
        action.UseClippingSpace = p.UseClippingSpace; action.ClippingSpaceOrientation = p.ClippingSpaceOrientation; action.ClippingSpaceRange = p.ClippingSpaceRange;
        node.Spot = new CHandle<AISpot>(action);
        node.IsWorkspotInfinite = p.Infinite; node.IsWorkspotStatic = p.Static; node.DisableBumps = p.DisableBumps;
        node.Markings = Names(p.Markings); node.LookAtTarget = Ref(p.LookAtNodeRef);
        node.UseCrowdWhitelist = p.UseCrowdWhitelist; node.UseCrowdBlacklist = p.UseCrowdBlacklist;
        node.CrowdWhitelist = new() { Tags = Names(p.CrowdWhitelist) }; node.CrowdBlacklist = new() { Tags = Names(p.CrowdBlacklist) };
        return node;
    }

    private static (worldCompiledCommunityAreaNode Area, worldCommunityRegistryItem Registry) Community(ProjectData project, AuthoredElement element, worldCommunityRegistryItem? template, worldCompiledCommunityAreaNode? areaTemplate)
    {
        var settings = element.Properties.Community!;
        ulong hash = Ref(NodeReferences.Of(project, element.Id));
        var area = areaTemplate?.Area?.Chunk is { } originalArea ? (communityArea)originalArea.DeepCopy() : new communityArea();
        area.EntriesData = [];
        var item = template ?? new worldCommunityRegistryItem();
        item.CommunityId = new() { EntityId = new() { Hash = hash } };
        if (template is null) item.CommunityAreaType = Enums.worldCommunityRegistryItemAreaNodeType.Regular;
        item.EntriesInitialState = [];
        var data = item.Template?.Chunk ?? new communityCommunityTemplateData();
        var oldEntries = data.Entries.Select(h => h.Chunk).OfType<communitySpawnEntry>().ToDictionary(e => Text(e.EntryName), StringComparer.Ordinal);
        data.Entries = [];
        data.SpawnSetReference = Name(settings.SpawnSetReference);
        foreach (var entry in settings.Entries)
        {
            item.EntriesInitialState.Add(new() { EntryName = Name(entry.Name), InitialPhaseName = Name(entry.InitialPhase), EntryActiveOnStart = entry.ActiveOnStart });
            var nativeEntry = oldEntries.GetValueOrDefault(entry.Name) ?? new communitySpawnEntry();
            nativeEntry.EntryName = Name(entry.Name); nativeEntry.CharacterRecordId = Record(entry.CharacterRecord); nativeEntry.SpawnInView = InView(entry.SpawnInView);
            var oldPhases = nativeEntry.Phases.Select(h => h.Chunk).OfType<communitySpawnPhase>().ToDictionary(p => Text(p.PhaseName), StringComparer.Ordinal);
            nativeEntry.Phases = [];
            var areaEntry = new communityCommunityEntrySpotsData { EntryName = Name(entry.Name) };
            foreach (var phase in entry.Phases)
            {
                var nativePhase = oldPhases.GetValueOrDefault(phase.Name) ?? new communitySpawnPhase();
                nativePhase.PhaseName = Name(phase.Name); nativePhase.Appearances = Names(phase.Appearances);
                nativePhase.AlwaysSpawned = Always(phase.AlwaysSpawned); nativePhase.PrefetchAppearance = phase.PrefetchAppearance;
                var oldPeriods = nativePhase.TimePeriods.ToDictionary(p => p.Hour.ToString(), StringComparer.Ordinal);
                nativePhase.TimePeriods = [];
                var areaPhase = new communityCommunityEntryPhaseSpotsData { EntryPhaseName = Name(phase.Name) };
                foreach (var period in phase.Periods)
                {
                    ImmutableArray<string> references;
                    try { references = PopulationRules.Resolve(project, period, inherited: template is not null || element.NativePopulationId != 0); }
                    catch (InvalidDataException ex) { throw new InvalidDataException($"Community '{element.Name}', {entry.Name}/{phase.Name}/{period.Hour}: {ex.Message}", ex); }
                    var nativePeriod = oldPeriods.GetValueOrDefault(period.Hour) ?? new communityPhaseTimePeriod();
                    nativePeriod.Hour = Enum.Parse<Enums.communityECommunitySpawnTime>(period.Hour);
                    nativePeriod.Quantity = checked((ushort)period.Quantity); nativePeriod.IsSequence = period.Sequence;
                    nativePeriod.Markings = Names(period.Markings); nativePeriod.SpotNodeRefs = new(references.Select(Ref).ToList());
                    nativePhase.TimePeriods.Add(nativePeriod);
                    var areaPeriod = new communityCommunityEntryPhaseTimePeriodData { PeriodName = Name(period.Hour), IsSequence = period.Sequence };
                    foreach (var reference in references) areaPeriod.SpotNodeIds.Add(new() { Hash = (ulong)Ref(reference) });
                    areaPhase.TimePeriodsData.Add(areaPeriod);
                }
                nativeEntry.Phases.Add(new(nativePhase)); areaEntry.PhasesData.Add(areaPhase);
            }
            data.Entries.Add(new(nativeEntry)); area.EntriesData.Add(areaEntry);
        }
        item.Template = new(data);
        var node = areaTemplate is null ? new worldCompiledCommunityAreaNode_Streamable() : (worldCompiledCommunityAreaNode)areaTemplate.DeepCopy();
        node.SourceObjectId = new() { Hash = hash }; node.Area = new(area);
        if (node is worldCompiledCommunityAreaNode_Streamable streamable) streamable.StreamingDistance = settings.StreamingDistance;
        return (node, item);
    }

    public static ElementProperties? Read(worldNode node)
    {
        if (node is worldPopulationSpawnerNode npc && !npc.IsVehicle) return new(ElementKind.NpcSpawner) {
            Appearance = Text(npc.AppearanceName), Npc = new() { CharacterRecord = RecordText(npc.ObjectRecordId), SpawnOnStart = npc.SpawnOnStart,
                AlwaysSpawned = Policy(npc.AlwaysSpawned.ToString()), SpawnInView = Policy(npc.SpawnInView.ToString()), PrefetchAppearance = npc.PrefetchAppearance } };
        if (node is worldAISpotNode spot && spot.Spot?.Chunk is AIActionSpot action && action.Resource.DepotPath.GetResolvedText() is { Length: > 0 } resource)
            return new(ElementKind.Workspot) { Resource = resource, Workspot = new() {
                Body = Enum.TryParse<WorkspotBody>(action.ActorBodytypeE3.ToString(), out var body) ? body : WorkspotBody.Undefined,
                Infinite = spot.IsWorkspotInfinite, Static = spot.IsWorkspotStatic, SnapToGround = action.SnapToGround,
                MasterNodeRef = RawRef(action.MasterNodeRef), EnabledWhenMasterOccupied = action.EnabledWhenMasterOccupied,
                DisableBumps = spot.DisableBumps, LookAtNodeRef = RefText(spot.LookAtTarget), Markings = [.. spot.Markings.Select(Text)],
                UseClippingSpace = action.UseClippingSpace, ClippingSpaceOrientation = action.ClippingSpaceOrientation, ClippingSpaceRange = action.ClippingSpaceRange,
                UseCrowdWhitelist = spot.UseCrowdWhitelist, UseCrowdBlacklist = spot.UseCrowdBlacklist,
                CrowdWhitelist = [.. spot.CrowdWhitelist.Tags.Select(Text)], CrowdBlacklist = [.. spot.CrowdBlacklist.Tags.Select(Text)] } };
        if (node is worldCrowdNullAreaNode crowd && ZoneNodes.ReadOutline(crowd.Outline?.Chunk) is { } outline) return new(ElementKind.CrowdExclusion) {
            CrowdExclusion = new() { Outline = outline.Points, Height = outline.Height, Enabled = crowd.PermanentlyEnabledByDefault, ForBlockade = crowd.IsForBlockade } };
        return null;
    }

    public static CommunitySettings ReadCommunity(worldCommunityRegistryItem item, float streamingDistance = 200)
    {
        var data = item.Template?.Chunk ?? throw new InvalidDataException("The community registry entry has no template.");
        return new() { StreamingDistance = streamingDistance, SpawnSetReference = Text(data.SpawnSetReference), Entries = [.. data.Entries.Select(h => h.Chunk).OfType<communitySpawnEntry>().Select(entry => {
            var initial = item.EntriesInitialState.FirstOrDefault(s => s.EntryName == entry.EntryName);
            return new CommunityEntry { Name = Text(entry.EntryName), CharacterRecord = RecordText(entry.CharacterRecordId),
                ActiveOnStart = initial?.EntryActiveOnStart ?? true, InitialPhase = initial is null ? "default" : Text(initial.InitialPhaseName),
                SpawnInView = Policy(entry.SpawnInView.ToString()), Phases = [.. entry.Phases.Select(h => h.Chunk).OfType<communitySpawnPhase>().Select(phase => new CommunityPhase {
                    Name = Text(phase.PhaseName), Appearances = [.. phase.Appearances.Select(Text)], AlwaysSpawned = Policy(phase.AlwaysSpawned.ToString()), PrefetchAppearance = phase.PrefetchAppearance,
                    Periods = [.. phase.TimePeriods.Select(period => new CommunityPeriod { Hour = period.Hour.ToString(), Quantity = period.Quantity, Sequence = period.IsSequence,
                        Markings = [.. period.Markings.Select(Text)], ExternalSpotRefs = [.. period.SpotNodeRefs.Select(RawRef)] })] })] };
        })] };
    }

    public static NodeRef Ref(string value) => value.Length == 0 ? default : value.StartsWith("NodeRef.x", StringComparison.Ordinal) ? (NodeRef)Convert.ToUInt64(value[9..], 16) : (NodeRef)value;
    public static string RawRef(NodeRef value) => (ulong)value == 0 ? "" : $"NodeRef.x{(ulong)value:X}";
    public static string RefText(NodeRef value) => (ulong)value == 0 ? "" : value.GetResolvedText() is { Length: > 0 } text ? text : $"NodeRef.x{(ulong)value:X}";
    public static TweakDBID Record(string value) => value.Length == 0 ? default : value.StartsWith("TweakDBID.x", StringComparison.Ordinal) ? (TweakDBID)Convert.ToUInt64(value[11..], 16) : (TweakDBID)value;
    public static string RecordText(TweakDBID value) => (ulong)value == 0 ? "" : value.GetResolvedText() is { Length: > 0 } text ? text : $"TweakDBID.x{(ulong)value:X}";
    public static string Text(CName value) => (ulong)value == 0 ? "" : value.GetResolvedText() is { Length: > 0 } text ? text : $"CName.x{(ulong)value:X}";
    public static CName Name(string value) => value.Length == 0 ? default : value.StartsWith("CName.x", StringComparison.Ordinal) ? (CName)Convert.ToUInt64(value[7..], 16) : (CName)value;
    private static CArray<CName> Names(IEnumerable<string> values) => new(values.Select(Name).ToList());
    private static Enums.gameAlwaysSpawnedState Always(PopulationOverride value) => value switch { PopulationOverride.Yes => Enums.gameAlwaysSpawnedState.true_, PopulationOverride.No => Enums.gameAlwaysSpawnedState.false_, _ => Enums.gameAlwaysSpawnedState.default__false_ };
    private static Enums.gameSpawnInViewState InView(PopulationOverride value) => value switch { PopulationOverride.Yes => Enums.gameSpawnInViewState.true_, PopulationOverride.No => Enums.gameSpawnInViewState.false_, _ => Enums.gameSpawnInViewState.default__true_ };
    private static PopulationOverride Policy(string value) => value switch { "true_" => PopulationOverride.Yes, "false_" => PopulationOverride.No, _ => PopulationOverride.Default };
}
