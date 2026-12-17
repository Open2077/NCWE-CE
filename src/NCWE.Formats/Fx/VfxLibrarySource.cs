// SPDX-License-Identifier: GPL-3.0-only
using NCWE.Core;
using NCWE.Core.Fx;
using NCWE.Formats.CustomMeshes;

namespace NCWE.Formats.Fx;

// Effects the game index does not hold but can play and export (the user's VFX library): their
// .effect and .particle paths (ncwe\vfx\<id>\...) read from the library as the editor plays them,
// their pictures (ncwe\vfx\textures\<name>.xbm) from its PNGs, and their game files cooked on export.
public interface ICustomVfxSource
{
    bool Has(string path);
    FxEffect? ReadEffect(string path);
    FxSystem? ReadParticleSystem(string path);
    TextureData? Texture(ulong hash, int maximumSize);
    // The game files an export packs for an effect path (its .effect, .particle and pictures).
    IReadOnlyList<CookedFile> Cook(string path, List<string>? notes = null);
}

public sealed class VfxLibrarySource(VfxLibrary library) : ICustomVfxSource
{
    public VfxLibrary Library => library;

    public bool Has(string path) => VfxPaths.IdOf(path) is { } id && library.Contains(id);

    // Not cached: an effect edited in the workspace plays its new version in the world at once.
    public FxEffect? ReadEffect(string path) =>
        path.EndsWith(".effect", StringComparison.OrdinalIgnoreCase) && VfxPaths.IdOf(path) is { } id && library.Get(id) is { } asset ? VfxCompiler.ToEffect(asset) : null;

    public FxSystem? ReadParticleSystem(string path) =>
        path.EndsWith(".particle", StringComparison.OrdinalIgnoreCase) && VfxPaths.IdOf(path) is { } id && library.Get(id) is { } asset ? VfxCompiler.ToSystem(asset) : null;

    public TextureData? Texture(ulong hash, int maximumSize)
    {
        if (library.TextureFileByHash(hash) is not { } file) return null;
        try { return VfxTextureFiles.Load(file, maximumSize); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException
            or SixLabors.ImageSharp.UnknownImageFormatException or SixLabors.ImageSharp.InvalidImageContentException) { return null; }
    }

    public IReadOnlyList<CookedFile> Cook(string path, List<string>? notes = null)
    {
        var asset = (VfxPaths.IdOf(path) is { } id ? library.Get(id) : null) ?? throw new FileNotFoundException("This effect is no longer in your VFX library: " + path);
        // Two modules of one kind cannot be cooked: joined into one that does what the pair does.
        asset.Emitters = asset.Emitters.Select(e => VfxMerge.MergeDuplicates(e, notes)).ToList();
        return VfxResourceWriter.Cook(asset, name => File.Exists(library.TextureFile(name)) ? File.ReadAllBytes(library.TextureFile(name)) : null, notes);
    }
}
