// SPDX-License-Identifier: GPL-3.0-only
using NCWE.Core.Fx;

namespace NCWE.Studio.Session;

// The effects made in the VFX workspace, kept for every project of this user: placed in the world
// like the game's effects (an Effect element naming ncwe\vfx\<id>\<id>.effect), played by the view
// from the library (the game index reads them there) and cooked into the archive on export.
internal sealed partial class StudioSession
{
    public VfxLibrary Vfx { get; } = new(Path.Combine(StudioSettings.StateDirectory, "Vfx"));

    // An effect of the library changed (saved again, deleted): the view plays what it now is.
    public void CustomVfxChanged()
    {
        foreach (var id in _effects.Where(e => VfxPaths.IsCustom(e.Value.Resource)).Select(e => e.Key).ToList()) _effects.Remove(id);
        if (_effectPreview is { } preview && VfxPaths.IsCustom(preview.Resource)) PreviewEffect(preview.Resource, preview.Position);
        ElementVersion++;
    }

    // Effect elements of the project that play an effect of the library.
    public int CustomVfxUses(string id) =>
        Elements.Values.Count(e => e.Properties.Kind is NCWE.Core.ElementKind.Effect or NCWE.Core.ElementKind.Particle && string.Equals(VfxPaths.IdOf(e.Properties.Resource), id, StringComparison.OrdinalIgnoreCase));
}
