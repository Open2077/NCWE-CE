// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using NCWE.Core;
using NCWE.Formats.CustomMeshes;

namespace NCWE.Studio.Session;

internal sealed partial class StudioSession
{
    public bool NifMode { get; set; }
    public bool SetSelectedNodeReference(string reference)
    {
        if (Selected is not { } selected) return false;
        bool changed = Apply(() => Document.SetNodeReference(selected.Id, reference));
        if (changed) ElementVersion++;
        return changed;
    }
    public string? PlaceNifHelper(NifPlacementHelper helper, PlacementTransform transform)
    {
        if (Index is not { } index) { Error = Loc.T("Choose a game installation first."); return null; }
        string? id = null;
        if (!Apply(() =>
        {
            ulong Resolve(string path)
            {
                ulong hash = CustomMeshInfo.Fnv1a64(path);
                if (index.Find(hash) is null) throw new InvalidDataException("NIF helper resource is missing from the game: " + path);
                return hash;
            }
            var bundle = helper.Place(Document.Project.Id, transform, Resolve);
            var created = Document.Import("Place NIF helper", helper.Name, bundle.Objects, bundle.Elements, bundle.Collisions, [],
                new Dictionary<string, ImmutableArray<string>>(), new HashSet<string>());
            SelectMany(created.Where(x => x != bundle.InteractionId).Append(bundle.InteractionId), recordHistory: false); id = bundle.InteractionId;
        })) return null;
        ElementVersion++; Status = Loc.T("NIF helper placed. Move or rotate the selected group together to keep the props aligned.");
        return id;
    }
    public IReadOnlyList<string> ImportNif(string json)
    {
        IReadOnlyList<string> created = [];
        if (Apply(() =>
        {
            var elements = NifProjectFormat.Import(json);
            // Match references to authored objects already in this world, when possible.
            var references = Document.Project.Changes.Added.Keys.Concat(Document.Project.Changes.Elements.Keys)
                .Select(id => (id, reference: NodeReferences.Of(Document.Project, id))).Where(x => x.reference.Length > 0).ToDictionary(x => x.reference, x => x.id);
            elements = elements.Select(e =>
            {
                var nif = e.Properties.Interaction!; var data = nif.Settings(); var links = nif.ObjectLinks;
                foreach (var field in NifCatalog.Get(nif.Type).Fields.Where(f => f.Kind == "reference"))
                    if (references.TryGetValue(data[field.Key]?.GetValue<string>() ?? "", out var id)) links = links.SetItem(field.Key, id);
                return e with { Properties = e.Properties with { Interaction = nif with { ObjectLinks = links } } };
            }).ToArray();
            created = Document.Import("Import NIF interactions", "NIF interactions", [], elements, [], [], new Dictionary<string, ImmutableArray<string>>(), new HashSet<string>());
            SelectMany(created, recordHistory: false);
        })) ElementVersion++;
        return created;
    }
}
