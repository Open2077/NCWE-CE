// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using NCWE.Core;

namespace NCWE.Studio.Session;

internal sealed partial class StudioSession
{
    public System.Collections.Immutable.ImmutableArray<NCWE.Formats.NativeCrowdProfile> NativeCrowdProfiles { get; set; } = [];
    public NCWE.Formats.PopulationCatalog? PopulationLibrary { get; private set; }
    private NCWE.Formats.GameArchiveIndex? _populationLibraryIndex;
    private Task? _populationLibraryTask;
    public string PopulationLibraryError { get; private set; } = "";
    private Dictionary<string, NCWE.Formats.PopulationCharacter> _populationCharacters = new(StringComparer.Ordinal);
    public void SetPopulationLibrary(NCWE.Formats.PopulationCatalog? catalog)
    {
        PopulationLibrary = catalog;
        _populationCharacters = catalog?.Characters.ToDictionary(c => c.Record, StringComparer.Ordinal) ?? new(StringComparer.Ordinal);
        if (catalog is not null) foreach (var character in catalog.Characters)
            _populationCharacters.TryAdd($"TweakDBID.x{(ulong)NCWE.Formats.PopulationNodes.Record(character.Record):X}", character);
        _sceneDirty = true; ElementVersion++;
    }
    public NCWE.Formats.PopulationCharacter? PopulationCharacter(string record) => _populationCharacters.GetValueOrDefault(record);
    public Task LoadPopulationDataAsync()
    {
        if (Index is not { } index) return Task.CompletedTask;
        if (ReferenceEquals(_populationLibraryIndex, index) && _populationLibraryTask is not null) return _populationLibraryTask;
        _populationLibraryIndex = index; SetPopulationLibrary(null); NativeCrowdProfiles = []; PopulationLibraryError = "";
        return _populationLibraryTask = Load();
        async Task Load()
        {
            try
            {
                var catalog = await Task.Run(() => NCWE.Formats.PopulationCatalog.Load(index, _shutdown.Token));
                if (Index != index) return;
                SetPopulationLibrary(catalog);
                var crowds = await Task.Run(() => NCWE.Formats.CrowdProfiles.Load(index), _shutdown.Token);
                if (Index == index) NativeCrowdProfiles = crowds;
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { if (Index == index) PopulationLibraryError = ex.Message; }
        }
    }
    private void EnsurePopulationVisuals()
    {
        if (Index is not null && (PopulationMode || Elements.Values.Any(e => e.Properties.Npc is not null))) _ = LoadPopulationDataAsync();
    }
    public bool PopulationMode { get; set; }
    public bool ShowPopulationLinks { get; set; } = true;
    public ElementKind? PopulationFilter { get; set; }
    public float PopulationMarkerRange { get; set; } = 60;
    public bool MatchesPopulationFilter(ElementKind kind) => PopulationRules.IsPopulation(kind)
        && (PopulationLinking is not null ? kind == ElementKind.Workspot : PopulationFilter is null || kind == PopulationFilter);
    private static Vector4 PopulationColor(ElementKind kind) => kind switch
    {
        ElementKind.Workspot => new(.25f, .9f, .75f, 1), ElementKind.Community => new(.85f, .65f, 1, 1),
        ElementKind.CrowdExclusion => new(1, .45f, .35f, 1), _ => new(.4f, .75f, 1, 1)
    };
    private (string? Id, int Entry, int Phase, int Period, string? Spot) _populationPreviewSelection;
    private sealed record PopulationActivityTarget(ScenePlacement Spot, string Record, string Appearance);
    public void PreviewPopulationActivity(string id, int entry, int phase, int period, string? spot = null)
    {
        var community = Document.TryGetObject(id)?.ElementProperties?.Community ?? throw new InvalidOperationException("Select a community.");
        if (entry < 0 || entry >= community.Entries.Length || phase < 0 || phase >= community.Entries[entry].Phases.Length
            || period < 0 || period >= community.Entries[entry].Phases[phase].Periods.Length)
            throw new InvalidOperationException("The selected resident schedule no longer exists.");
        if (spot is not null && !PopulationActivitySpots(community.Entries[entry].Phases[phase].Periods[period]).Contains(spot))
            throw new InvalidOperationException("The preview workspot is not assigned to this schedule.");
        _populationPreviewSelection = (id, entry, phase, period, spot);
    }
    private long _populationObjectsRevision = -1;
    private EditorDocument? _populationObjectsDocument;
    private ScenePlacement[] _populationObjects = [];
    private readonly Dictionary<CommunityPeriod, string[]> _populationActivityCache = new();
    public ScenePlacement[] PopulationSceneObjects()
    {
        if (_populationObjectsRevision != Document.Revision || !ReferenceEquals(_populationObjectsDocument, Document))
        {
            _populationObjectsDocument = Document;
            _populationObjectsRevision = Document.Revision;
            _populationActivityCache.Clear();
            _populationObjects = [.. Elements.Keys.Concat(Document.ResidentSectors.Values.SelectMany(s => s.Placements)
                .Where(p => p.Element is { } e && PopulationRules.IsPopulation(e.Kind)).Select(p => p.Id)).Distinct()
                .Select(Document.TryGetObject).OfType<ScenePlacement>().Where(p => !p.Deleted && p.ElementProperties is { } e && PopulationRules.IsPopulation(e.Kind))];
        }
        return _populationObjects;
    }
    private string PopulationReference(ScenePlacement p) => p.Element is not null ? NodeReferences.Of(Document.Project, p.Id) : $"NodeRef.x{p.Original!.PopulationId:X}";
    public string[] PopulationActivitySpots(CommunityPeriod period)
    {
        var objects = PopulationSceneObjects();
        if (_populationActivityCache.TryGetValue(period, out var cached)) return cached;
        var external = period.ExternalSpotRefs.Select(r => (ulong)NCWE.Formats.PopulationNodes.Ref(r)).ToHashSet();
        return _populationActivityCache[period] = [.. objects.Where(p => p.ElementProperties?.Workspot is { } w && (period.SpotIds.Contains(p.Id)
            || w.Markings.Any(period.Markings.Contains) || external.Contains((ulong)NCWE.Formats.PopulationNodes.Ref(PopulationReference(p))))).Select(p => p.Id)];
    }
    private (CommunityEntry Entry, CommunityPhase Phase, CommunityPeriod Period, string? Spot)? SelectedPopulationSchedule()
    {
        if (Selected is not { ElementProperties.Community: { } community } selected) return null;
        var choice = _populationPreviewSelection.Id == selected.Id ? _populationPreviewSelection : (selected.Id, 0, 0, 0, (string?)null);
        if (choice.Item2 < 0 || choice.Item2 >= community.Entries.Length) return null;
        var entry = community.Entries[choice.Item2];
        if (choice.Item3 < 0 || choice.Item3 >= entry.Phases.Length) return null;
        var phase = entry.Phases[choice.Item3];
        if (choice.Item4 < 0 || choice.Item4 >= phase.Periods.Length || phase.Periods[choice.Item4].Quantity == 0) return null;
        return (entry, phase, phase.Periods[choice.Item4], choice.Item5);
    }
    private PopulationActivityTarget? SelectedPopulationActivity()
    {
        if (SelectedPopulationSchedule() is not { } schedule) return null;
        var spots = PopulationActivitySpots(schedule.Period);
        string? id = schedule.Spot is { } target && spots.Contains(target) ? target : spots.FirstOrDefault();
        return id is null || Document.TryGetObject(id) is not { } spot ? null : new(spot, schedule.Entry.CharacterRecord, schedule.Phase.Appearances.FirstOrDefault() ?? "default");
    }
    public sealed record PopulationLink(string SourceId, int Entry, int Phase, int Period);
    public PopulationLink? PopulationLinking { get; private set; }

    public void BeginPopulationLink(string id, int entry = 0, int phase = 0, int period = 0)
    {
        if (Document.TryGetObject(id)?.ElementProperties?.Kind is not (ElementKind.NpcSpawner or ElementKind.Community)) return;
        ArmElement(null);
        PopulationLinking = new(id, entry, phase, period);
        Status = Loc.T("Click a workspot in the scene to assign it. Esc to cancel.");
    }
    public void CancelPopulationLink() { PopulationLinking = null; Status = ""; }

    private bool TryPopulationLink(string? id)
    {
        if (PopulationLinking is not { } link) return false;
        if (id is null) { CancelPopulationLink(); return false; }
        if (Document.TryGetObject(id) is not { ElementProperties.Kind: ElementKind.Workspot } spot) return false;
        string? linked = null;
        bool applied = Apply(() => linked = Document.AssignPopulationWorkspot(link.SourceId, id, link.Entry, link.Phase, link.Period));
        if (applied)
        {
            PopulationLinking = null;
            Select(linked);
            ElementVersion++;
            Status = Loc.F("Activity assigned: {0}", spot.Name);
        }
        return true;
    }

    private void BuildPopulationOverlay()
    {
        if (!PopulationMode && !CachedSelection().Any(p => p.ElementProperties is { } e && PopulationRules.IsPopulation(e.Kind))) return;
        var eye = Coordinates.ViewToGame(Camera.Eye);
        PlacementTransform At(ScenePlacement e) => _previews?.GetValueOrDefault(e.Id) ?? e.Transform;
        void Line(Vector3 a, Vector3 b, Vector4 color) => _renderer.OverlayLines.Add(new(Coordinates.GameToView(a), Coordinates.GameToView(b), color));
        // Unselected objects use clickable icons. Detailed geometry is useful only for the
        // selection/hover; drawing every loaded city's footprint and schedule hides the world.
        var detailed = CachedSelection().AsEnumerable();
        if (PopulationMode && HoverId is { } hovered && !IsSelected(hovered) && Document.TryGetObject(hovered) is { } item) detailed = detailed.Append(item);
        foreach (var e in detailed)
        {
            if (e.Deleted || e.ElementProperties is not { } p || !PopulationRules.IsPopulation(p.Kind) || !IsShown(e.Id)) continue;
            var t = At(e);
            bool selected = IsSelected(e.Id);
            var color = PopulationColor(p.Kind) with { W = selected ? 1 : .65f };
            Vector3 Point(Vector3 local) => Vector3.Transform(local, t.GameMatrix);
            if (p.CrowdExclusion is { } crowd)
            {
                for (int i = 0; i < crowd.Outline.Length; i++)
                {
                    var a = crowd.Outline[i]; var b = crowd.Outline[(i + 1) % crowd.Outline.Length]; var up = Vector3.UnitZ * crowd.Height;
                    Line(Point(a), Point(b), color); Line(Point(a + up), Point(b + up), color); Line(Point(a), Point(a + up), color);
                }
            }
            else if (p.Kind is ElementKind.Workspot or ElementKind.NpcSpawner)
            {
                Line(Point(new(-.3f, -.3f, .02f)), Point(new(.3f, -.3f, .02f)), color);
                Line(Point(new(.3f, -.3f, .02f)), Point(new(.3f, .3f, .02f)), color);
                Line(Point(new(.3f, .3f, .02f)), Point(new(-.3f, .3f, .02f)), color);
                Line(Point(new(-.3f, .3f, .02f)), Point(new(-.3f, -.3f, .02f)), color);
                Line(Point(new(0, 0, .02f)), Point(new(0, .9f, .02f)), color);
                Line(Point(new(0, .9f, .02f)), Point(new(-.15f, .65f, .02f)), color);
                Line(Point(new(0, .9f, .02f)), Point(new(.15f, .65f, .02f)), color);
                if (p.Kind == ElementKind.NpcSpawner) Line(t.Position, Point(new(0, 0, 1.7f)), color);
            }
            // Only the active resident/phase/time period of the primary selection. A nearby
            // city community can reference hundreds of distant activities in other schedules.
            if (ShowPopulationLinks && e.Id == SelectedId && SelectedPopulationSchedule() is { } schedule)
            {
                Vector3 previous = t.Position + Vector3.UnitZ;
                var period = schedule.Period;
                foreach (string id in PopulationActivitySpots(period))
                {
                    if (Document.TryGetObject(id) is not { } spot) continue;
                    var at = At(spot).Position + Vector3.UnitZ * .12f;
                    float range = Math.Clamp(PopulationMarkerRange, 10, 150);
                    if (IsShown(id) && Vector3.DistanceSquared(at, eye) <= range * range && Vector3.DistanceSquared(previous, eye) <= range * range)
                        Line(previous, at, color);
                    if (period.Sequence) previous = at;
                }
            }
        }
    }
}
