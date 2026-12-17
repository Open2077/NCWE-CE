// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using System.Numerics;

namespace NCWE.Core;

// An interior zone: a box that tells the game "this is inside". The element's transform is the
// centre of the box's base, its rotation, and its size in metres (scale: width, depth, height).
// Without one, a room built where the game had none sounds like the street it stands on, and
// takes the weather's fog (a sand storm fills a basement).
// Each part is one game node at export, set up as the game's own interiors are:
// - Sound: a worldAmbientAreaNode. While the listener is in the box the city's ambience is
//   turned down (the amb_interior parameter: Isolation), a room tone plays, and voices, steps
//   and shots take the room's reverb. Preset names one of the game's own ambience presets,
//   which gives whatever is left empty here.
// - Air: a worldStaticFogVolumeNode marked absolute: the box has its own fog (FogDensity)
//   whatever the weather's is outside.
// - Interior: a worldInteriorAreaNode the game treats as an interior.
public sealed record InteriorSettings
{
    public bool Sound { get; init; } = true;
    // One of the game's ambience presets (audio metadata), "" for none.
    public string Preset { get; init; } = DefaultPreset;
    // The loop heard inside (a game sound event), "" for the preset's.
    public string RoomTone { get; init; } = "";
    // The room's reverb (audio metadata), "" for the preset's.
    public string Reverb { get; init; } = "";
    // How much of the city's ambience is shut out: 0 none (a porch), 1 all of it (a sealed room).
    public float Isolation { get; init; } = .98f;
    // Among zones holding the listener, the highest priority is heard (the game's rooms use 10 and 11).
    public int Priority { get; init; } = 11;
    public bool Air { get; init; } = true;
    // The fog inside, as the game's density factor: its interiors use 0.002 to 0.03 (clear air).
    public float FogDensity { get; init; } = .01f;
    public bool Interior { get; init; } = true;

    public const string DefaultPreset = "amb_area_int_default_room_medium";

    // The game's ambience presets (base\sound\metadata), with what each plays and how it sounds.
    public static readonly ImmutableArray<(string Id, string Label)> Presets =
    [
        ("amb_area_int_default_room_small", "Small room"), ("amb_area_int_default_room_medium", "Room"),
        ("amb_area_int_default_office_small", "Small office (quiet air conditioning)"), ("amb_area_int_default_office_medium", "Office (air conditioning)"),
        ("amb_area_int_default_office_big", "Large office (air conditioning)"), ("amb_area_int_default_corridors", "Corridor"),
        ("amb_area_int_default_staircase", "Stairwell (echoing)"), ("amb_area_int_default_staircase_busy", "Stairwell, busy building"),
        ("amb_area_int_default_staircase_with_elevator", "Stairwell with a lift nearby"), ("amb_area_int_default_elevator", "Lift cabin")
    ];

    // The game's reverbs, from the driest to the most resonant.
    public static readonly ImmutableArray<(string Id, string Label)> Reverbs =
    [
        ("revb_interior_room_small", "Small room"), ("revb_interior_default_small", "Small interior"), ("revb_interior_elevator_small", "Lift cabin"),
        ("revb_interior_room_medium", "Room"), ("revb_interior_default", "Interior"), ("revb_interior_room_conference", "Meeting room"),
        ("revb_interior_factory_office", "Workshop office"), ("revb_interior_bright", "Bright, hard walls"), ("revb_interior_tent", "Tent (muffled)"),
        ("revb_interior_room_large", "Large room"), ("revb_interior_megabuilding_corridors_large", "Long corridors, stairwell"),
        ("revb_interior_factory_medium", "Workshop"), ("revb_interior_warehouse", "Warehouse"), ("revb_interior_factory_large", "Large hall, factory"),
        ("revb_interior_metro_station_large_loud", "Underground station, cave (very resonant)"),
        ("revb_exterior_slight_echo", "Outside, slight echo"), ("revb_exterior_late_echo", "Outside, late echo (canyon)")
    ];

    public InteriorSettings Validated()
    {
        if (!Sound && !Air && !Interior) throw new InvalidDataException("An interior zone needs at least one part: sound, air or interior.");
        if (!IsName(Preset) || !IsName(RoomTone) || !IsName(Reverb)) throw new InvalidDataException("Preset, room tone and reverb are game names: letters, digits and underscores.");
        if (!float.IsFinite(Isolation) || Isolation < 0 || Isolation > 1) throw new InvalidDataException("Isolation goes from 0 (open) to 1 (sealed).");
        if (Priority < 0 || Priority > 100) throw new InvalidDataException("Zone priority goes from 0 to 100.");
        if (!float.IsFinite(FogDensity) || FogDensity < 0 || FogDensity > 100) throw new InvalidDataException("Fog density goes from 0 to 100.");
        return this;
    }

    private static bool IsName(string name) => name is not null && name.Length <= 96 && name.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_');

    // The box of a zone in its own axes: the base centred on the origin, one unit wide, deep and high.
    public static readonly Bounds3 UnitBox = new(new(-.5f, -.5f, 0), new(.5f, .5f, 1));
    public const float MinSize = .2f, MaxSize = 2000;

    // What a zone exports, in this order: the node type and what distinguishes its identity.
    public static IEnumerable<(string NodeType, string Part)> Parts(InteriorSettings settings)
    {
        if (settings.Sound) yield return ("worldAmbientAreaNode", "sound");
        if (settings.Air) yield return ("worldStaticFogVolumeNode", "air");
        if (settings.Interior) yield return ("worldInteriorAreaNode", "interior");
    }
}
