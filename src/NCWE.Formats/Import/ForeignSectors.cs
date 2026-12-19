// SPDX-License-Identifier: GPL-3.0-only
using NCWE.Core;
using WolvenKit.RED4.Archive.CR2W;
using WolvenKit.RED4.Types;

namespace NCWE.Formats;

public sealed partial class GameArchiveIndex
{
    // A sector that is not the game's (a mod's, read from its archive or from a file), turned into
    // placements the way the game's own are: its meshes, entities and plants resolve against the
    // game's archives, so what only the mod has stays a path.
    public SectorSnapshot ConvertForeignSector(CR2WFile file, worldStreamingSector sector, ulong hash, string path, string fingerprint)
        => SectorReader.Convert(sector, new(hash, path, fingerprint), Find, default, foliage: FoliageOf(file), template: BendedTemplate, entity: ResolveEntity, appearanceOf: MeshAppearanceName);
}
