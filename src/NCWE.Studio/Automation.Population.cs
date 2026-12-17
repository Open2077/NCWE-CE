// SPDX-License-Identifier: GPL-3.0-only
using System.Text.Json;
using System.Text.Json.Serialization;
using NCWE.Core;
using NCWE.Formats;
using NCWE.Studio.Session;

namespace NCWE.Studio;

internal sealed partial class Automation
{
    private static readonly JsonSerializerOptions PopulationJson = new(ProjectStorage.JsonOptions) {
        PropertyNameCaseInsensitive = true, Converters = { new JsonStringEnumConverter() }
    };

    private object ExecutePopulation(string op, JsonElement c, StudioSession s)
    {
        switch (op)
        {
            case "api.population.catalog":
            {
                _ = s.LoadPopulationDataAsync();
                string query = Str(c, "query") ?? ""; int limit = Math.Clamp(Int(c, "limit", 100), 1, 500);
                return new { ok = true, ready = s.PopulationLibrary is not null,
                    characters = s.PopulationLibrary?.Characters.Where(x => x.Record.Contains(query, StringComparison.OrdinalIgnoreCase)).Take(limit),
                    workspots = s.PopulationLibrary?.Workspots.Where(x => x.Path.Contains(query, StringComparison.OrdinalIgnoreCase)).Take(limit) };
            }
            case "api.population.crowd.catalog":
            {
                _ = s.LoadPopulationDataAsync();
                string query = Str(c, "query") ?? "";
                return new { ok = true, ready = !s.NativeCrowdProfiles.IsEmpty,
                    profiles = s.NativeCrowdProfiles.Where(p => p.Kind == "Pedestrian" && p.Label.Contains(query, StringComparison.OrdinalIgnoreCase)).Take(Math.Clamp(Int(c, "limit", 100), 1, 1000)),
                    project = s.Document.Project.Changes.CrowdProfiles.Values };
            }
            case "api.population.crowd.set":
            {
                var profile = c.GetProperty("profile").Deserialize<CrowdProfile>(PopulationJson) ?? throw new InvalidDataException("Missing crowd profile.");
                s.Document.UpdateCrowdProfile(profile);
                return new { ok = true, profile };
            }
            case "api.population.crowd.duplicate":
            {
                if (Str(c, "id") is null && s.NativeCrowdProfiles.IsEmpty) throw new InvalidOperationException("The population library is still loading. Query the crowd catalog until ready.");
                var crowdSource = Str(c, "id") is { } id ? s.Document.Project.Changes.CrowdProfiles[id]
                    : s.NativeCrowdProfiles.First(p => p.Index == Int(c, "index", -1) && p.Kind == "Pedestrian").Profile;
                var profile = crowdSource with { Id = "crowd:" + Guid.NewGuid().ToString("N"), Name = Str(c, "name") ?? crowdSource.Name + " copy",
                    SourceIndex = null, TemplateIndex = crowdSource.SourceIndex ?? crowdSource.TemplateIndex };
                s.Document.UpdateCrowdProfile(profile);
                return new { ok = true, profile };
            }
            case "api.population.crowd.remove":
                s.Document.RemoveCrowdProfile(c.GetProperty("id").GetString()!);
                return new { ok = true };
            case "api.population.crowd.assign":
            {
                if (Str(c, "lane") is { } lane) s.SelectLane(lane);
                string? id = Str(c, "id");
                uint native = id is not null ? (uint)s.Document.Project.Changes.CrowdProfiles[id].TemplateIndex : checked((uint)Int(c, "index", 0));
                if (id is null && !s.NativeCrowdProfiles.Any(p => p.Index == native && p.Kind == "Pedestrian")) throw new InvalidDataException("Unknown pedestrian crowd profile.");
                if (!s.AssignCrowdProfile(native, id, Int(c, "fragment", -1))) throw new InvalidOperationException("Select an editable pedestrian route.");
                return new { ok = true, lane = s.SelectedLane, crowd = s.SelectedLaneState?.Crowd };
            }
            case "api.population.crowd.count":
                if (Str(c, "lane") is { } selectedLane) s.SelectLane(selectedLane);
                if (!s.SetCrowdSlots(Int(c, "period", 0), c.GetProperty("count").GetSingle())) throw new InvalidOperationException("Select a populated pedestrian route.");
                return new { ok = true, crowd = s.SelectedLaneState?.Crowd };
            case "api.population.list":
            {
                bool city = c.TryGetProperty("include_city", out var includeCity) && includeCity.GetBoolean();
                string query = Str(c, "query") ?? "";
                return new { ok = true, elements = s.PopulationSceneObjects().Where(e => (city || e.Element is not null) && (query.Length == 0 || e.Name.Contains(query, StringComparison.OrdinalIgnoreCase)))
                    .Take(Math.Clamp(Int(c, "limit", 1000), 1, 5000)).Select(e => new {
                        e.Id, e.Name, kind = e.ElementProperties!.Kind.ToString(), e.Transform, properties = e.ElementProperties, native = e.Original is not null,
                        nodeRef = e.Element is not null ? NodeReferences.Of(s.Document.Project, e.Id) : $"NodeRef.x{e.Original!.PopulationId:X}"
                    }), linking = s.PopulationLinking };
            }
            case "api.population.preview":
            {
                string id = Str(c, "id") ?? s.SelectedId ?? throw new InvalidOperationException("Select a community.");
                s.Select(id);
                s.PreviewPopulationActivity(id, Int(c, "entry", 0), Int(c, "phase", 0), Int(c, "period", 0), Str(c, "spot"));
                s.RefreshPuppet();
                return new { ok = true, preview = s.PuppetState() };
            }
            case "api.population.link":
            {
                string id = c.GetProperty("id").GetString()!, target = c.GetProperty("target").GetString()!;
                if (c.TryGetProperty("remove", out var remove) && remove.GetBoolean())
                    s.Document.LinkCommunityWorkspot(id, Int(c, "entry", 0), Int(c, "phase", 0), Int(c, "period", 0), target, true);
                else id = s.Document.AssignPopulationWorkspot(id, target, Int(c, "entry", 0), Int(c, "phase", 0), Int(c, "period", 0));
                s.Select(id);
                return new { ok = true, id };
            }
            case "api.population.link_mode":
                if (Str(c, "id") is { } source) s.BeginPopulationLink(source, Int(c, "entry", 0), Int(c, "phase", 0), Int(c, "period", 0));
                else s.CancelPopulationLink();
                return new { ok = true, linking = s.PopulationLinking };
            case "api.population.validate":
            {
                var prepared = PopulationNodes.Build(s.Document.Project);
                return new { ok = true, nodes = prepared.Select(n => new { n.Id, type = n.Node.GetType().Name, n.GlobalReference, n.AlwaysLoaded, n.PopulationRegistry }) };
            }
            default: throw new InvalidDataException("Unknown population operation: " + op);
        }
    }

    private static ElementProperties PopulationFromJson(JsonElement json, ElementProperties properties)
    {
        if (json.TryGetProperty("workspot", out var workspot)) properties = properties with { Workspot = workspot.Deserialize<WorkspotSettings>(PopulationJson) };
        if (json.TryGetProperty("npc", out var npc)) properties = properties with { Npc = npc.Deserialize<NpcSpawnSettings>(PopulationJson) };
        if (json.TryGetProperty("community", out var community)) properties = properties with { Community = community.Deserialize<CommunitySettings>(PopulationJson) };
        if (json.TryGetProperty("crowdExclusion", out var crowd)) properties = properties with { CrowdExclusion = crowd.Deserialize<CrowdExclusionSettings>(PopulationJson) };
        return properties;
    }
}
