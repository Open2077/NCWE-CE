// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Concurrent;
using WolvenKit.RED4.Types;

namespace NCWE.Formats;

public sealed partial class GameArchiveIndex
{
    // The appearance names of each mesh asked for, read once per mesh.
    private readonly ConcurrentDictionary<ulong, string[]> _meshAppearanceNames = new();

    // The name of one of a mesh's appearances, from the hash a cooked sector entry keeps (null: the mesh has none
    // of that hash, or cannot be read). Reading the mesh also lets every later name of the same hash read as text.
    internal string? MeshAppearanceName(ulong mesh, ulong appearance)
    {
        var names = _meshAppearanceNames.GetOrAdd(mesh, ReadAppearanceNames);
        return names.FirstOrDefault(name => CName.CalculateHash(name) == appearance);
    }

    // The colours and finishes a mesh comes in, as the game names them.
    public IReadOnlyList<string> MeshAppearances(ulong mesh) => _meshAppearanceNames.GetOrAdd(mesh, ReadAppearanceNames);

    private string[] ReadAppearanceNames(ulong mesh)
    {
        try
        {
            return WithResource(mesh, file => file.RootChunk is CMesh cooked
                ? cooked.Appearances.Select(a => a.Chunk is meshMeshAppearance drawn ? drawn.Name.GetResolvedText() : null).OfType<string>().Where(n => n.Length > 0).ToArray()
                : null) ?? [];
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or IOException or InvalidCastException)
        {
            SurfaceErrors.Enqueue($"{mesh:x16}: appearance names not read: {ex.GetType().Name}: {ex.Message}");
            return [];
        }
    }
}
