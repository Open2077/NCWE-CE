// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;

namespace NCWE.Core;

public sealed partial class EditorDocument
{
    // A scene link may target a native workspot. Keep its reference without copying the
    // workspot; promoting a native resident/community and linking it is one undo operation.
    public string AssignPopulationWorkspot(string residentId, string spotId, int entryIndex = 0, int phaseIndex = 0, int periodIndex = 0)
    {
        var resident = RequireEditable(residentId); var spot = RequireEditable(spotId);
        if (resident.Deleted || spot.Deleted || spot.ElementProperties?.Workspot is null) throw new InvalidOperationException("Choose an existing workspot.");
        var properties = resident.ElementProperties ?? throw new InvalidOperationException("Choose a resident or community.");
        string reference = spot.Element is null ? spot.Original?.PopulationId is > 0 ? $"NodeRef.x{spot.Original.PopulationId:X}" : throw new InvalidOperationException("The workspot has no global reference.") : "";
        var ids = spot.Element is null ? ImmutableArray<string>.Empty : [spotId];
        var refs = reference.Length == 0 ? ImmutableArray<string>.Empty : [reference];
        bool convert = properties.Npc is not null;
        if (properties.Npc is { } npc)
            properties = new(ElementKind.Community) { Community = new() { Entries = [new() { CharacterRecord = npc.CharacterRecord, ActiveOnStart = npc.SpawnOnStart,
                SpawnInView = npc.SpawnInView, Phases = [new() { AlwaysSpawned = npc.AlwaysSpawned, PrefetchAppearance = npc.PrefetchAppearance,
                    Appearances = [properties.Appearance.Length == 0 ? "default" : properties.Appearance], Periods = [new() { SpotIds = ids, ExternalSpotRefs = refs }] }] }] } };
        else if (properties.Community is { } community)
        {
            if (entryIndex < 0 || entryIndex >= community.Entries.Length) throw new InvalidOperationException("The resident entry no longer exists.");
            var entry = community.Entries[entryIndex];
            if (phaseIndex < 0 || phaseIndex >= entry.Phases.Length) throw new InvalidOperationException("The phase no longer exists.");
            var phase = entry.Phases[phaseIndex];
            if (periodIndex < 0 || periodIndex >= phase.Periods.Length) throw new InvalidOperationException("The schedule no longer exists.");
            var period = phase.Periods[periodIndex];
            period = period with { SpotIds = [.. period.SpotIds.Union(ids)], ExternalSpotRefs = [.. period.ExternalSpotRefs.Union(refs)] };
            phase = phase with { Periods = phase.Periods.SetItem(periodIndex, period) };
            entry = entry with { Phases = entry.Phases.SetItem(phaseIndex, phase) };
            properties = properties with { Community = community with { Entries = community.Entries.SetItem(entryIndex, entry) } };
        }
        else throw new InvalidOperationException("Choose a resident or community.");
        var changes = Project.Changes;
        var element = resident.Element ?? new AuthoredElement(AuthoredElement.NewId(), resident.Name, properties, resident.Transform) {
            Template = resident.Original!.Source, NativePopulationId = resident.Original.PopulationId, Replaces = [resident.Id] };
        if (resident.Original is { } original)
            changes = changes with { Modified = changes.Modified.SetItem(resident.Id, new(original.Source, changes.Modified.GetValueOrDefault(resident.Id)?.Transform, true)) };
        element = (element with { Properties = properties, Template = convert ? null : element.Template, NativePopulationId = convert ? 0 : element.NativePopulationId,
            Transform = convert ? element.Transform with { Scale = System.Numerics.Vector3.One } : element.Transform }).Validated();
        Execute("Assign population activity", changes with { Elements = changes.Elements.SetItem(element.Id, element) });
        return element.Id;
    }

    // Assigning an activity replaces the independent spawner with one community resident,
    // avoiding two NPCs at the same location. Everything, including the old spawner, is undoable.
    public string AssignNpcWorkspot(string npcId, string spotId)
    {
        _ = PopulationRules.SpotReference(Project, spotId);
        if (!Project.Changes.Elements.TryGetValue(npcId, out var npc) || npc.Properties.Npc is not { } settings)
            throw new InvalidOperationException("Select a project NPC to assign an activity.");
        var entry = new CommunityEntry { CharacterRecord = settings.CharacterRecord, ActiveOnStart = settings.SpawnOnStart,
            SpawnInView = settings.SpawnInView, Phases = [new() { AlwaysSpawned = settings.AlwaysSpawned, PrefetchAppearance = settings.PrefetchAppearance,
                Appearances = [npc.Properties.Appearance.Length > 0 ? npc.Properties.Appearance : "default"], Periods = [new() { SpotIds = [spotId] }] }] };
        var community = (npc with { Properties = new(ElementKind.Community) { Community = new() { Entries = [entry] } }, Template = null, NativePopulationId = 0 }).Validated();
        Execute("Assign NPC activity", Project.Changes with { Elements = Project.Changes.Elements.SetItem(npcId, community) });
        return npcId;
    }

    public void LinkCommunityWorkspot(string communityId, int entryIndex, int phaseIndex, int periodIndex, string spotId, bool remove = false)
    {
        if (!remove) _ = PopulationRules.SpotReference(Project, spotId);
        if (!Project.Changes.Elements.TryGetValue(communityId, out var element) || element.Properties.Community is not { } settings)
            throw new InvalidOperationException("Select a project community to assign workspots.");
        if (entryIndex < 0 || entryIndex >= settings.Entries.Length) throw new InvalidOperationException("The community entry no longer exists.");
        var entry = settings.Entries[entryIndex];
        if (phaseIndex < 0 || phaseIndex >= entry.Phases.Length) throw new InvalidOperationException("The community phase no longer exists.");
        var phase = entry.Phases[phaseIndex];
        if (periodIndex < 0 || periodIndex >= phase.Periods.Length) throw new InvalidOperationException("The schedule no longer exists.");
        var period = phase.Periods[periodIndex];
        var ids = remove ? period.SpotIds.Remove(spotId) : period.SpotIds.Contains(spotId) ? period.SpotIds : period.SpotIds.Add(spotId);
        period = period with { SpotIds = ids };
        phase = phase with { Periods = phase.Periods.SetItem(periodIndex, period) };
        entry = entry with { Phases = entry.Phases.SetItem(phaseIndex, phase) };
        UpdateElement(element with { Properties = element.Properties with { Community = settings with { Entries = settings.Entries.SetItem(entryIndex, entry) } } }, remove ? "Remove activity assignment" : "Assign community activity");
    }
}
