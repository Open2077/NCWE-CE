// SPDX-License-Identifier: GPL-3.0-only
using NCWE.Core;

namespace NCWE.Studio.Session;

internal sealed partial class StudioSession
{
    // What the user's catalog keeps of objects of the scene, the game's or the project's: the mesh or the
    // entity each is, with its appearance. Objects made of neither (lights, collision) are left out.
    public IReadOnlyList<(string Path, string Look, float[]? Box)> CatalogPieces(IEnumerable<string> ids)
    {
        var found = new List<(string Path, string Look, float[]? Box)>();
        foreach (string id in ids)
        {
            if (Document.TryGetObject(id) is not { IsCollision: false } item) continue;
            string path, look; float[]? box = null;
            if (item.ElementProperties is { Resource: { } resource } element && resource.EndsWith(".ent", StringComparison.OrdinalIgnoreCase)) (path, look) = (resource, element.Appearance);
            else if (item.Original?.Entity is { Template.Length: > 0 } entity) (path, look) = (entity.Template, entity.Appearance);
            else if (item.Mesh is { } mesh)
            {
                (path, look) = (mesh.Path, mesh.Appearance);
                if (MeshBox(mesh) is { } b) box = [b.Min.X, b.Min.Y, b.Min.Z, b.Max.X, b.Max.Y, b.Max.Z];
            }
            else continue;
            if (look == "default") look = "";
            if (Resource(path) is not null && !found.Any(f => f.Look == look && string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase))) found.Add((path, look, box));
        }
        return found;
    }
}
