// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;

namespace NCWE.Core;

// What a merged project is brought back to, so that it can always be saved. Edits from several people meet object by
// object: the last one in the session's order holds each object. Two objects that depend on each other can then come
// from two different edits. A replacement needs its game node deleted, and an edit needs its sector's baseline.
// - An edit that touches a replacement carries the state of the node it replaces (ProjectDelta.Between): the two
//   come from one edit, the last, for everyone.
// - What can still disagree is settled here, after a collaborator's edit, an undo or a redo. After a collaborator's
//   edit the result depends on the merged project alone: every participant gets the same one, without another edit
//   being sent. Nothing that was placed is removed, and each repair is logged.
// - What was settled is remembered as the session holds it (_held) and put back before the next edit is merged:
//   edits reach the participants at different moments, and a repair that outlived its cause would make them differ.
public sealed partial class EditorDocument
{
    private const string MergePart = "collab";

    // The objects settled here, as the session holds them (null: none). An object leaves it when an edit of this
    // document sends it.
    private ProjectDelta? _held;

    // Merges a collaborator's edit. Returns that edit with the objects settled before it or by it, for the undo steps.
    private ProjectDelta Merge(ProjectDelta delta)
    {
        var merged = delta.ApplyTo(_held is null ? Project : _held.ApplyTo(Project));
        var settled = Settled(merged, _held is null ? delta : null, null);
        var held = ReferenceEquals(settled, merged) ? null : ProjectDelta.Between(settled, merged);
        var effective = delta;
        foreach (var touched in new[] { _held, held })
            if (touched is not null) effective = effective.WithValuesOf(touched, settled.Changes);
        Project = settled; _held = held;
        return effective;
    }

    // Bound to a collaboration session (set by LiveProject).
    public bool InSession { get; set; }

    // The baselines an undo or a redo leaves. In a session they stay as they are: baselines only ever grow there, and
    // one taken away here alone would come back as another participant's.
    private ImmutableDictionary<ulong, ResourceIdentity> SourcesOf(ImmutableDictionary<ulong, ResourceIdentity> step)
        => InSession ? Project.Sources : step.SetItems(_explicitSources);

    // After an edit of this document: what it changes is sent, and held by the session as it is here.
    private void Sent(ProjectData previous)
    {
        if (_held is null) return;
        _held = _held.Except([ProjectDelta.Between(previous, Project)]);
        if (_held.IsEmpty) _held = null;
    }

    // delta: the collaborator's edit just merged, when it alone can have broken something; null: the whole project is read.
    // previous: the project before an undo or a redo (its result is sent as any edit, so it may use what only this
    // document knows); null for a collaborator's edit.
    private static ProjectData Settled(ProjectData merged, ProjectDelta? delta, ProjectData? previous)
    {
        var settled = SettleReplacements(merged, delta, previous);
        return SettleSources(settled, ReferenceEquals(settled, merged) ? delta : null, previous);
    }

    // The node a replacement stands for is deleted while the replacement exists. A node that came back (moved or
    // restored by an edit that did not know of the replacement) is deleted again, its other edits kept. A node with no
    // edit left is deleted from the replacement's own template. Without one, the replacement becomes an object of its
    // own and the node stays.
    private static ProjectData SettleReplacements(ProjectData project, ProjectDelta? delta, ProjectData? previous)
    {
        if (delta is { Modified.IsEmpty: true, Added.IsEmpty: true, Elements.IsEmpty: true, Collisions.IsEmpty: true, Roads.IsEmpty: true }) return project;
        var changes = project.Changes;
        var modified = changes.Modified;

        ImmutableArray<string> Settle(string name, ImmutableArray<string> replaces, SourceAnchor? template)
        {
            if (replaces.IsDefaultOrEmpty) return replaces;
            ImmutableArray<string> kept = replaces;
            foreach (string id in replaces)
            {
                modified.TryGetValue(id, out var edit);
                if (edit is { Deleted: true }) continue;
                if (edit is null && previous?.Changes.Modified.GetValueOrDefault(id) is { Deleted: true } known) edit = known;
                if (edit is null && template?.ObjectId == id) edit = new(template);
                if (edit is null)
                {
                    kept = kept.Remove(id);
                    StudioLog.Warn(MergePart, $"\"{name}\" no longer replaces {id}: the node was restored by another edit. Both stay");
                    continue;
                }
                modified = modified.SetItem(id, edit with { Deleted = true });
                StudioLog.Warn(MergePart, $"{id} stays deleted: \"{name}\" replaces it, and another edit had brought it back");
            }
            return kept.IsEmpty ? ImmutableArray<string>.Empty : kept;
        }

        var added = changes.Added; var elements = changes.Elements; var collisions = changes.Collisions; var roads = changes.Roads;
        foreach (var (id, item) in changes.Added)
            if (Settle(item.Name, item.Replaces, item.Template) is var kept && kept != item.Replaces) added = added.SetItem(id, item with { Replaces = kept });
        foreach (var (id, item) in changes.Elements)
            if (Settle(item.Name, item.Replaces, item.Template) is var kept && kept != item.Replaces) elements = elements.SetItem(id, item with { Replaces = kept });
        foreach (var (id, item) in changes.Collisions)
            if (Settle(item.Name, item.Replaces, null) is var kept && kept != item.Replaces) collisions = collisions.SetItem(id, item with { Replaces = kept });
        foreach (var (id, item) in changes.Roads)
            if (Settle(item.Name, item.Replaces, null) is var kept && kept != item.Replaces) roads = roads.SetItem(id, item with { Replaces = kept });
        if (ReferenceEquals(modified, changes.Modified) && ReferenceEquals(added, changes.Added) && ReferenceEquals(elements, changes.Elements)
            && ReferenceEquals(collisions, changes.Collisions) && ReferenceEquals(roads, changes.Roads)) return project;
        return project with { Changes = changes with { Modified = modified, Added = added, Elements = elements, Collisions = collisions, Roads = roads } };
    }

    // A project holds one baseline per sector. Two people whose game files differ can each edit a sector the session had
    // no baseline for yet: the last baseline in the session's order holds, and the edits made on the other one are
    // kept on it. Their guards (node, type, identity, counts) stay as they were made: the export compares them with the
    // sector and names an edit whose node is not the same one. A sector without a baseline gets the one of its edits.
    private static ProjectData SettleSources(ProjectData project, ProjectDelta? delta, ProjectData? previous)
    {
        var sources = project.Sources;
        bool Held(SourceAnchor? anchor) => anchor is null || (sources.TryGetValue(anchor.Sector.Hash, out var baseline) && baseline == anchor.Sector);
        if (delta is not null && delta.Sources.IsEmpty && delta.Modified.Values.All(e => Held(e?.Source))
            && delta.Added.Values.All(a => Held(a?.Template)) && delta.Elements.Values.All(e => Held(e?.Template))) return project;

        var changes = project.Changes;
        var missing = new Dictionary<ulong, ResourceIdentity>();
        foreach (var anchor in changes.Modified.Values.Select(e => e.Source).Concat(changes.Added.Values.Select(a => a.Template)).Concat(changes.Elements.Values.Select(e => e.Template)).OfType<SourceAnchor>())
        {
            ulong hash = anchor.Sector.Hash;
            if (sources.ContainsKey(hash)) continue;
            if (previous?.Sources.TryGetValue(hash, out var known) == true) missing[hash] = known;
            // The same one for everyone, whatever order the edits are read in.
            else if (!missing.TryGetValue(hash, out var found) || string.CompareOrdinal(anchor.Sector.Fingerprint, found.Fingerprint) < 0) missing[hash] = anchor.Sector;
        }
        if (missing.Count > 0) sources = sources.SetItems(missing);

        var moved = new Dictionary<ulong, int>();
        SourceAnchor? OnBaseline(SourceAnchor? anchor)
        {
            if (Held(anchor)) return anchor;
            ulong hash = anchor!.Sector.Hash;
            moved[hash] = moved.GetValueOrDefault(hash) + 1;
            return anchor with { Sector = sources[hash] };
        }
        var modified = changes.Modified; var added = changes.Added; var elements = changes.Elements;
        foreach (var (id, edit) in changes.Modified)
            if (OnBaseline(edit.Source) is var source && !ReferenceEquals(source, edit.Source)) modified = modified.SetItem(id, edit with { Source = source! });
        foreach (var (id, item) in changes.Added)
            if (OnBaseline(item.Template) is var template && !ReferenceEquals(template, item.Template)) added = added.SetItem(id, item with { Template = template });
        foreach (var (id, item) in changes.Elements)
            if (OnBaseline(item.Template) is var template && !ReferenceEquals(template, item.Template)) elements = elements.SetItem(id, item with { Template = template });
        foreach (var (hash, count) in moved)
            StudioLog.Warn(MergePart, $"{sources[hash].Path}: {count} edits were made on another version of this sector and are kept on the session's. The participants' game files differ: the export checks each edit");
        if (moved.Count > 0) return project with { Sources = sources, Changes = changes with { Modified = modified, Added = added, Elements = elements } };
        return missing.Count > 0 ? project with { Sources = sources } : project;
    }
}
