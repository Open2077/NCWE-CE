// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using NCWE.Core;
using NCWE.Export;
using NCWE.Studio.Session;

namespace NCWE.Studio;

internal sealed partial class Automation
{
    private object ExecuteNif(string op, JsonElement c, StudioSession s)
    {
        string Text(string key) => c.GetProperty(key).GetString()!;
        switch (op)
        {
            case "api.nif.types": return new { ok = true, types = NifCatalog.Types };
            case "api.node_ref":
            {
                string id = Text("id"); var item = s.Document.TryGetObject(id) ?? throw new InvalidDataException("Unknown object.");
                if (c.TryGetProperty("value", out var value)) s.Document.SetNodeReference(id, value.GetString() ?? "");
                if (c.TryGetProperty("generate", out var generate) && generate.GetBoolean()) s.Document.SetNodeReference(id, NodeReferences.Generated(s.Document.Project.Id, id, item.Name));
                return new { ok = true, id, reference = item.Original is { } original ? s.Index?.ReadNodeReference(original.Source) : NodeReferences.Of(s.Document.Project, id), hash = item.Original?.QuestPrefabRef };
            }
            case "api.nif.add":
            {
                var type = NifCatalog.Get(Text("type"));
                var nif = new NifInteraction(type.Id) { SettingsJson = c.TryGetProperty("settings", out var settings) ? settings.GetRawText() : "{}" };
                var element = new AuthoredElement(AuthoredElement.NewId(), Str(c, "name") ?? type.Name, new(ElementKind.NativeInteraction) { Interaction = nif },
                    new(V3(c.GetProperty("position")), Rotation(c) ?? Quaternion.Identity, Vector3.One));
                string id = s.Document.AddElement(element); s.Select(id);
                return new { ok = true, id };
            }
            case "api.nif.link": s.Document.LinkNifProp(Text("id"), Text("field"), Text("target")); return new { ok = true };
            case "api.nif.import": return new { ok = s.ImportNif(File.ReadAllText(Text("path"))).Count > 0, error = s.Error, ids = s.SelectedIds };
            case "api.nif.export": return new { ok = true, path = NifExporter.Write(s.Document.Project, Text("path")) };
            case "api.nif.project": return new { ok = true, project = NifProjectFormat.Export(s.Document.Project, false) };
            case "api.nif.helpers": return new { ok = true, helpers = NifPlacementHelper.Read(File.ReadAllText(Text("path"))).Select(h => new { h.Name, h.Type }) };
            case "api.nif.place_helper":
            {
                var helper = NifPlacementHelper.Read(File.ReadAllText(Text("path"))).Single(h => h.Name == Text("name"));
                string? id = s.PlaceNifHelper(helper, new(V3(c.GetProperty("position")), Rotation(c) ?? Quaternion.Identity, Vector3.One));
                return new { ok = id is not null, id, error = s.Error, created = s.SelectedIds };
            }
            default: throw new InvalidDataException("Unknown NIF operation: " + op);
        }
    }
}
