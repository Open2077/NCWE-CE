// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using NCWE.Formats.Puppets;
using WolvenKit.Common.FNV1A;

namespace NCWE.Formats;

public sealed partial class GameArchiveIndex
{
    // The same template/appearance selection as the static entity preview, restricted to skin
    // components. Body, face and deformation rigs are combined by PuppetReader by bone name.
    public PuppetModelSource? CharacterPuppet(string path, string appearance)
    {
        if (TemplateOf(FNV1A64HashAlgorithm.HashString(path)) is not { } template) return null;
        string requested = appearance is "" or "default" ? template.DefaultAppearance : appearance;
        var chosen = template.Appearances.FirstOrDefault(a => a.Name == requested);
        if (chosen.Name is null) chosen = template.Appearances.FirstOrDefault(a => a.Name == template.DefaultAppearance);
        if (chosen.Name is null && template.Appearances.Length > 0) chosen = template.Appearances[0];
        var components = new List<ComponentInfo>(template.Components);
        if (chosen.App != 0 && AppearanceComponents(chosen.App) is { } definitions
            && (definitions.TryGetValue(chosen.AppName, out var list) || (definitions.Count == 1 && (list = definitions.Values.First()) is not null)))
            components.AddRange(list);
        string[] rigs = [.. components.Where(c => c.Rig != 0).Select(c => Find(c.Rig)?.Path).OfType<string>().Distinct(StringComparer.Ordinal)
            .OrderBy(path => path.EndsWith("_base.rig", StringComparison.Ordinal) ? 0 : 1)];
        PuppetMeshSource[] meshes = [.. components.Where(c => c.Skinned && c.Enabled && c.ChunkMask != 0 && c.Mesh is not null).Select(c => {
            string mesh = c.Mesh!.Path;
            Vector4 color = mesh.Contains(@"\base_bodies\", StringComparison.Ordinal) || mesh.Contains(@"\head\", StringComparison.Ordinal)
                ? new(.55f, .69f, .73f, 1) : new(.23f, .36f, .43f, 1);
            return new PuppetMeshSource(mesh, color) { ChunkMask = c.ChunkMask };
        })];
        return rigs.Length > 0 && meshes.Length > 0 ? new(chosen.Name ?? requested, rigs, meshes) : null;
    }
}
