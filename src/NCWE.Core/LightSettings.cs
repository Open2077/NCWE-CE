// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace NCWE.Core;

// Light node settings beyond the modelled ones (type, color, intensity, radius, angles, shadows).
// A null field keeps what the node already has: the copied game light's own value, or the
// shipping default of a new light (lumen, a spot capsule off, every channel, GI at 100%, seen
// from afar). Projects without these settings export exactly as before.
public sealed record LightSettings
{
    // ELightUnit name (LU_Lumen, LU_Watt, LU_Lux, LU_Nit, LU_EV100): how the game reads Intensity.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Unit { get; init; }
    // An area light shaped as a capsule lights a cone (InnerAngle/OuterAngle) instead of all around.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? SpotCapsule { get; init; }
    // rendLightChannel mask. A light on LC_Channel1 alone no longer lights added meshes.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public uint? Channels { get; init; }
    // Share of global illumination, 0 to 255 (100 = as the game).
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? ScaleGI { get; init; }
    // Whether the light is drawn as a distant light far from the camera.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? AllowDistantLight { get; init; }

    public static readonly ImmutableArray<string> Units = ["LU_Lumen", "LU_Watt", "LU_Lux", "LU_Nit", "LU_EV100"];
    // LC_Channel1..8, LC_ChannelWorld, LC_Character, LC_Player and LC_Automated.
    public const uint AllChannels = 0x87FF;

    [JsonIgnore] public bool IsEmpty => Unit is null && SpotCapsule is null && Channels is null && ScaleGI is null && AllowDistantLight is null;

    public LightSettings Validated()
    {
        if (Unit is not null && !Units.Contains(Unit)) throw new InvalidDataException($"Unknown light unit {Unit}; use one of {string.Join(", ", Units)}.");
        if (Channels is { } channels && (channels == 0 || (channels & ~AllChannels) != 0)) throw new InvalidDataException("Light channels must be a non-empty mask of the game's channels (0x87FF for all).");
        if (ScaleGI is < 0 or > 255) throw new InvalidDataException("Light GI scale must be between 0 and 255.");
        return this;
    }
}
