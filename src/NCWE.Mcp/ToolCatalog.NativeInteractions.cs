// SPDX-License-Identifier: GPL-3.0-only
namespace NCWE.Mcp;

internal sealed partial class ToolCatalog
{
    private void RegisterNativeInteractions()
    {
        Add("puppet_preview", "Control animated character preview", "Reads or controls the selected NIF character preview. Models and animation clips come from the local game. Choose an animation by its returned option id, scrub time in seconds, pause/play, loop, choose Male/Female, show the skeleton or see through scenery. Preview settings never alter exported game content.",
            """{"type":"object","properties":{"enabled":{"type":"boolean"},"body":{"enum":["Male","Female"]},"animation":{"type":"string"},"time":{"type":"number","minimum":0},"playing":{"type":"boolean"},"loop":{"type":"boolean"},"speed":{"type":"number","minimum":0.05,"maximum":4},"opacity":{"type":"number","minimum":0,"maximum":1},"skeleton":{"type":"boolean"},"xray":{"type":"boolean"},"frame":{"type":"boolean"}}}""", Forward("api.puppet.preview"), idempotent: true);
        Add("nif_types", "NIF interaction types", "Lists supported Native Interactions Framework types, settings and prop reference fields.",
            """{"type":"object","properties":{}}""", Forward("api.nif.types"), readOnly: true, idempotent: true);
        Add("node_reference", "Read or set a NodeRef", "Reads an object's NodeRef. Set value or generate:true to assign a unique reference to an authored object. Existing game references are read-only. Linked NIF props follow changes.",
            """{"type":"object","properties":{"id":{"type":"string"},"value":{"type":"string"},"generate":{"type":"boolean"}},"required":["id"]}""", Forward("api.node_ref"), idempotent: true);
        Add("nif_add", "Add a native interaction", "Adds an NIF interaction at its animation origin (metres, Z-up). Consult nif_types for settings. Export the full ArchiveXL package and install NIF to use it in-game.",
            """{"type":"object","properties":{"type":{"type":"string"},"name":{"type":"string"},"position":@Vec,"rotation":@Rot,"settings":{"type":"object"}},"required":["type","position"]}""", Forward("api.nif.add"));
        Add("nif_link_prop", "Link an interaction prop", "Links an NIF reference field to an authored mesh or entity; generates its NodeRef if needed. The link follows renames and group duplication.",
            """{"type":"object","properties":{"id":{"type":"string"},"field":{"type":"string"},"target":{"type":"string"}},"required":["id","field","target"]}""", Forward("api.nif.link"), idempotent: true);
        Add("nif_project", "Read NIF project", "Returns the current NIF project JSON with resolved prop links. Reports broken links.",
            """{"type":"object","properties":{}}""", Forward("api.nif.project"), readOnly: true, idempotent: true);
        Add("nif_import", "Import NIF project", "Imports a local NIF project JSON into the current world as one undo step. Links matching authored NodeRefs. Unsupported types or removals fail explicitly.",
            """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}""", Forward("api.nif.import"));
        Add("nif_export", "Export NIF JSON", "Writes NIF project JSON to path after validating required prop references. The full ArchiveXL export also includes this file alongside the world props.",
            """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}""", Forward("api.nif.export"), idempotent: true);
        Add("nif_helpers", "List installed NIF helpers", "Reads supported alignment helpers from a local NIF World Builder favorites JSON file.",
            """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}""", Forward("api.nif.helpers"), readOnly: true, idempotent: true);
        Add("nif_place_helper", "Place an aligned NIF group", "Places a helper's props and interaction together, links their NodeRefs, and selects the group. Position and rotation set the animation marker. Keep the group together when moving it.",
            """{"type":"object","properties":{"path":{"type":"string"},"name":{"type":"string"},"position":@Vec,"rotation":@Rot},"required":["path","name","position"]}""", Forward("api.nif.place_helper", Slow));
    }
}
