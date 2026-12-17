// SPDX-License-Identifier: GPL-3.0-only
using System.Buffers.Binary;
using System.Numerics;
using NCWE.Core;
using WolvenKit.RED4.Types;
using Quaternion = System.Numerics.Quaternion;
using Vector3 = System.Numerics.Vector3;

namespace NCWE.Formats;

// The game nodes of an interior zone (InteriorSettings), set up as the game sets up its own
// rooms (read on 2.31: V's neighbours' flats, offices, stairwells):
// - worldAmbientAreaNode: an area whose outline is the square (-1..1) raised by 2, sized by the
//   node's scale; its ambience notifier carries the room tone, the reverb and amb_interior,
//   the parameter that turns the city down.
// - worldStaticFogVolumeNode: a cube of one metre sized by the node's scale, centred; absolute,
//   so its own density replaces the weather's inside it.
// - worldInteriorAreaNode: the same area with the notifier that says "interior".
// Whatever the zone leaves empty comes from its preset, written out: cooked nodes carry their
// values themselves.
public static class InteriorNodes
{
    // What each of the game's presets plays (base\sound\metadata\cooked_metadata.audio_metadata).
    private static readonly Dictionary<string, (string RoomTone, string Reverb)> PresetValues = new(StringComparer.Ordinal)
    {
        ["amb_area_int_default_corridors"] = ("amb_int_roomtone_staircase_01_start", "revb_interior_room_medium"),
        ["amb_area_int_default_elevator"] = ("amb_int_roomtone_office_small_03_aircon_quiet", "revb_interior_default_small"),
        ["amb_area_int_default_office_big"] = ("amb_int_roomtone_office_big_01_aircon", "revb_interior_room_medium"),
        ["amb_area_int_default_office_medium"] = ("amb_int_roomtone_office_med_01_aircon", "revb_interior_room_medium"),
        ["amb_area_int_default_office_small"] = ("amb_int_roomtone_office_small_02_aircon_low", "revb_interior_default_small"),
        ["amb_area_int_default_room_medium"] = ("amb_int_roomtone_appartment_med_warm_02", "revb_interior_room_medium"),
        ["amb_area_int_default_room_small"] = ("amb_int_roomtone_appartment_med_warm_03", "revb_interior_room_medium"),
        ["amb_area_int_default_staircase"] = ("amb_int_roomtone_staircase_02", "revb_interior_megabuilding_corridors_large"),
        ["amb_area_int_default_staircase_busy"] = ("amb_int_roomtone_staircase_04_busy", "revb_interior_megabuilding_corridors_large"),
        ["amb_area_int_default_staircase_04_busy"] = ("amb_int_roomtone_staircase_04_busy", "revb_interior_megabuilding_corridors_large"),
        ["amb_area_int_default_staircase_with_elevator"] = ("amb_int_roomtone_staircase_05_busy_far_elevator", "revb_interior_megabuilding_corridors_large")
    };
    public const string FallbackReverb = "revb_interior_default";

    // The room tone and the reverb a zone is heard with: its own, else its preset's.
    public static (string RoomTone, string Reverb) Heard(InteriorSettings s)
    {
        PresetValues.TryGetValue(s.Preset, out var preset);
        return (s.RoomTone.Length > 0 ? s.RoomTone : preset.RoomTone ?? "", s.Reverb.Length > 0 ? s.Reverb : preset.Reverb ?? FallbackReverb);
    }

    // The zone's nodes with their placements: ids are the element's with ":sound", ":air", ":interior".
    public static IEnumerable<PreparedNode> Create(AuthoredElement element)
    {
        var settings = element.Properties.Interior ?? throw new InvalidDataException($"{element.Name} is not an interior zone.");
        var t = element.Transform.Validated(); var size = Vector3.Abs(t.Scale);
        var up = Vector3.Transform(Vector3.UnitZ, t.Rotation);
        // The box in game space, for streaming.
        var centre = t.Position + up * (size.Z / 2);
        var box = new PlacementTransform(centre, t.Rotation, size);
        var bounds = Bounds3.From(Enumerable.Range(0, 8).Select(i => Vector3.Transform(new Vector3((i & 1) == 0 ? -.5f : .5f, (i & 2) == 0 ? -.5f : .5f, (i & 4) == 0 ? -.5f : .5f), box.GameMatrix)));
        var area = t with { Scale = size / 2 };
        foreach (var (_, part) in InteriorSettings.Parts(settings))
            yield return part switch
            {
                "sound" => new PreparedNode(element.Id + ":sound", Ambience(element.Name, settings), area, null, bounds),
                "air" => new PreparedNode(element.Id + ":air", Fog(element.Name, settings), box, null, bounds),
                _ => new PreparedNode(element.Id + ":interior", InteriorArea(element.Name), area, null, bounds)
            };
    }

    public static worldAmbientAreaNode Ambience(string name, InteriorSettings s)
    {
        var (roomTone, reverb) = Heard(s);
        var settings = new audioAmbientAreaSettings
        {
            MetadataParent = s.Preset.Length > 0 ? s.Preset : CName.Empty, Priority = s.Priority, Reverb = reverb,
            GroupingSettings = new audioAmbientAreaGroupingSettings { GroupingVariant = Enums.audioAmbientGroupingVariant.AllEntities, MaxDistance = 100, GroupingVerticallimit = 3 },
            OuterDistance = 1
        };
        if (roomTone.Length > 0) settings.EventsOnActive.Add(new audioAudEventStruct { Event = roomTone });
        settings.Parameters.Add(new audioAudParameter
        {
            Name = "amb_interior", Value = s.Isolation, EnterCurveType = Enums.audioESoundCurveType.Linear, EnterCurveTime = 1,
            ExitCurveType = Enums.audioESoundCurveType.Linear, ExitCurveTime = 1
        });
        var notifier = new audioAmbientAreaNotifier
        {
            Settings = new CHandle<audioAmbientAreaSettings>(settings), ObstructionChangeTime = .2f, RolloffOverride = 1,
            IsEnabled = true, IncludeChannels = Enums.TriggerChannel.TC_SoundAmbientArea
        };
        var node = new worldAmbientAreaNode { DebugName = name, IsVisibleInGame = true, Outline = new CHandle<AreaShapeOutline>(SquareOutline()) };
        node.Notifiers.Add(new CHandle<worldITriggerAreaNotifer>(notifier));
        return node;
    }

    public static worldStaticFogVolumeNode Fog(string name, InteriorSettings s) => new()
    {
        DebugName = name, IsVisibleInGame = true, Priority = (byte)8, Absolute = true, ApplyHeightFalloff = true, DensityFactor = s.FogDensity, Absorption = -1,
        StreamingDistance = 1000, AmbientScale = 1, EnvColorGroup = Enums.EEnvColorGroup.ECG_Default, LightChannels = Enums.rendLightChannel.LC_Channel1
    };

    public static worldInteriorAreaNode InteriorArea(string name)
    {
        var node = new worldInteriorAreaNode { DebugName = name, IsVisibleInGame = true, Outline = new CHandle<AreaShapeOutline>(SquareOutline()) };
        node.Notifiers.Add(new CHandle<worldITriggerAreaNotifer>(new worldInteriorAreaNotifier { TreatAsInterior = true, IsEnabled = true, IncludeChannels = Enums.TriggerChannel.TC_Player }));
        return node;
    }

    // The outline every box-shaped area of the game has: the square -1..1 at the node's height,
    // raised by 2. Its points are also kept cooked: a count, x y z 1 per point, the height.
    public static AreaShapeOutline SquareOutline() => Outline([new(-1, -1, 0), new(1, -1, 0), new(1, 1, 0), new(-1, 1, 0)], 2);

    public static AreaShapeOutline Outline(IReadOnlyList<Vector3> points, float height)
    {
        if (points.Count < 3 || !(height > 0)) throw new InvalidDataException("An area outline needs three points and a height.");
        var cooked = new byte[4 + points.Count * 16 + 4];
        BinaryPrimitives.WriteInt32LittleEndian(cooked, points.Count);
        // (A new outline already holds the unit square: the game's own nodes keep that placeholder and
        // their real points in the cooked buffer alone. Both are written alike here.)
        var outline = new AreaShapeOutline { Height = height };
        outline.Points.Clear();
        for (int i = 0; i < points.Count; i++)
        {
            var p = points[i]; int at = 4 + i * 16;
            BinaryPrimitives.WriteSingleLittleEndian(cooked.AsSpan(at), p.X); BinaryPrimitives.WriteSingleLittleEndian(cooked.AsSpan(at + 4), p.Y);
            BinaryPrimitives.WriteSingleLittleEndian(cooked.AsSpan(at + 8), p.Z); BinaryPrimitives.WriteSingleLittleEndian(cooked.AsSpan(at + 12), 1);
            outline.Points.Add(new WolvenKit.RED4.Types.Vector3 { X = p.X, Y = p.Y, Z = p.Z });
        }
        BinaryPrimitives.WriteSingleLittleEndian(cooked.AsSpan(4 + points.Count * 16), height);
        outline.Buffer = cooked;
        return outline;
    }
}
