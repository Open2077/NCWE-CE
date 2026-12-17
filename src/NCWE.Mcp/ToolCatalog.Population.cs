// SPDX-License-Identifier: GPL-3.0-only
namespace NCWE.Mcp;

internal sealed partial class ToolCatalog
{
    private void RegisterPopulation()
    {
        Add("population_catalog", "Population library", "Search the installed game's Character records, appearances and .workspot resources. ready is false until the Population workspace finishes loading. Use add_elements with NpcSpawner, Workspot, Community or CrowdExclusion. Native NPCs use Character records, not static entity templates.",
            """{"type":"object","properties":{"query":{"type":"string"},"limit":{"type":"integer","minimum":1,"maximum":500}}}""", Forward("api.population.catalog"), readOnly: true, idempotent: true);
        Add("population_project", "Project population", "List authored NPCs, workspots, communities and crowd exclusion areas with properties, transforms and native references. include_city also lists editable native population from loaded sectors. Move the camera to load the desired area.",
            """{"type":"object","properties":{"include_city":{"type":"boolean"},"query":{"type":"string"},"limit":{"type":"integer","minimum":1,"maximum":5000}}}""", Forward("api.population.list"), readOnly: true, idempotent: true);
        Add("population_link", "Assign a resident activity", "Assign workspot target to a community's entry/phase/period (zero-based). An independent NPC is converted into a community resident in one undo step, avoiding a second spawn. remove unlinks a community schedule.",
            """{"type":"object","properties":{"id":{"type":"string"},"target":{"type":"string"},"entry":{"type":"integer","minimum":0},"phase":{"type":"integer","minimum":0},"period":{"type":"integer","minimum":0},"remove":{"type":"boolean"}},"required":["id","target"]}""", Forward("api.population.link"), idempotent: true);
        Add("population_validate", "Validate native population", "Resolve scheduled workspots, validate population properties and build native nodes without writing an export. A successful check does not assert in-game behavior.",
            """{"type":"object","properties":{}}""", Forward("api.population.validate"), readOnly: true, idempotent: true);
        Add("population_preview", "Preview a resident activity", "Select a community and preview one resident entry/phase/period at a linked workspot. Uses the Character record's appearance and skin meshes, with the workspot's native animation. spot optionally chooses one linked workspot. Playback controls are available through puppet_preview. This previews the selected resident and activity, not the game's AI or spawn budget.",
            """{"type":"object","properties":{"id":{"type":"string"},"entry":{"type":"integer","minimum":0},"phase":{"type":"integer","minimum":0},"period":{"type":"integer","minimum":0},"spot":{"type":"string"}}}""", Forward("api.population.preview"));
        Add("crowd_profiles", "Pedestrian crowd profiles", "catalog: native profiles and project edits. duplicate: native index or project id into a new project profile. set: full profile returned by catalog/duplicate, with four Periods (Morning, Day, Evening, Night), each Density, WorkspotsUsage (0..1), Characters and ReducedCharacters [{Record,Weight}]. remove: unused project id. assign: lane key and native index or project id, optionally fragment index (-1/all). count: lane, period 0..3, desired pedestrian count. Route topology is edited through traffic. New profiles append to the native registry and do not modify the original profile; editing a SourceIndex replaces that city profile everywhere it is used. All changes are undoable.",
            """{"type":"object","properties":{"action":{"enum":["catalog","duplicate","set","remove","assign","count"]},"query":{"type":"string"},"limit":{"type":"integer"},"id":{"type":"string"},"index":{"type":"integer","minimum":0},"name":{"type":"string"},"profile":{"type":"object"},"lane":{"type":"string"},"fragment":{"type":"integer","minimum":-1},"period":{"type":"integer","minimum":0,"maximum":3},"count":{"type":"number","minimum":0}},"required":["action"]}""",
            async (args, ct) => ToolResult.Json(await Call("api.population.crowd." + args["action"]!.GetValue<string>(), args, ct)));
    }
}
