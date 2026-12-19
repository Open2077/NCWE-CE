// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using NCWE.Core;

namespace NCWE.Studio.Session;

// Plant clearings (ElementKind.PlantClearing): boxes whose game plants, litter and debris the
// export leaves out (PlantClearings). Drawn and picked in the Interiors layer, with the interior
// zones; the plants inside them are hidden from the view as soon as a clearing changes.
internal sealed partial class StudioSession
{
    public static readonly Vector4 PlantClearingColor = new(.62f, .86f, .32f, 1);

    public IEnumerable<AuthoredElement> PlantClearingZones { get { _ = ElementList; return _plantClearingList; } }
    // Every box of the Interiors layer: interior zones and plant clearings.
    private IEnumerable<AuthoredElement> InteriorBoxes { get { _ = ElementList; return _interiorList.Concat(_plantClearingList); } }

    // Read by BuildSector (on the sector workers): replaced whole, never changed in place.
    private PlantClearings.Box[] _plantClearingBoxes = [];
    private AuthoredElement[]? _plantClearingsOf;

    // The boxes made again when the clearings changed. True when they did: the sectors with plants
    // are drawn again.
    private bool RefreshPlantClearings()
    {
        _ = ElementList;
        var now = _plantClearingList;
        if (ReferenceEquals(now, _plantClearingsOf)) return false;
        var before = _plantClearingsOf ?? [];
        _plantClearingsOf = now;
        if (before.Length == now.Length && before.Zip(now).All(p => p.First.Id == p.Second.Id && p.First.Transform == p.Second.Transform)) return false;
        _plantClearingBoxes = [.. now.Select(e => PlantClearings.Box.Of(e.Transform))];
        return true;
    }

    // A new clearing standing on a point of the ground (game space).
    public string? AddPlantClearingAt(Vector3 point, Vector3? size = null)
    {
        var element = new AuthoredElement(AuthoredElement.NewId(), UniqueName(Loc.T("Plant clearing")),
            ElementProperties.Preset(ElementKind.PlantClearing), PlacementTransform.Identity with { Position = point, Scale = size ?? PlantClearings.DefaultSize });
        string? id = null;
        if (Apply(() => id = Document.AddElement(element))) { Select(id, recordHistory: false); ElementVersion++; Status = Loc.F("{0} added: size it with the Scale tool (4). The game's plants, litter and debris inside it are left out at export.", element.Name); }
        return id;
    }

    // What a clearing says of itself (outliner, panel).
    public static string DescribePlantClearing(Vector3 size) =>
        Loc.F("Plant clearing · {0:0.#} × {1:0.#} × {2:0.#} m", MathF.Abs(size.X), MathF.Abs(size.Y), MathF.Abs(size.Z));
}
