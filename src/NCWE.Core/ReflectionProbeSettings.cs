// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using System.Numerics;

namespace NCWE.Core;

// A probe reuses a baked .envprobe from the game. Its transform's scale is the
// influence box's half extent; EdgeScale is the inner box before blending.
public sealed record ReflectionProbeSettings
{
    public Vector3 EdgeScale { get; init; } = new(.5f);
    public string AmbientMode { get; init; } = "eOVERRIDE_GI_AMBIENT";
    public string NeighborMode { get; init; } = "eONLY_SELF";
    public float EmissiveScale { get; init; } = 1;
    public float StreamingDistance { get; init; } = 50;
    public int Priority { get; init; } = 25;
    public bool AllInShadow { get; init; }
    public uint LightChannels { get; init; } = 511;
    public uint VolumeChannels { get; init; } = 511;
    public static readonly ImmutableArray<string> AmbientModes = ["eNO_AMBIENT_CONTRIBUTION", "eALLOW_AMBIENT_CONTRIBUTION", "eOVERRIDE_GI_AMBIENT"];
    public static readonly ImmutableArray<string> NeighborModes = ["eCLOSEST", "eONLY_GLOBAL", "eONLY_SELF", "eFILL_SURROUNDING"];

    public ReflectionProbeSettings Validated()
    {
        if (!float.IsFinite(EdgeScale.X) || !float.IsFinite(EdgeScale.Y) || !float.IsFinite(EdgeScale.Z)
            || EdgeScale.X < 0 || EdgeScale.Y < 0 || EdgeScale.Z < 0 || EdgeScale.X > 1 || EdgeScale.Y > 1 || EdgeScale.Z > 1)
            throw new InvalidDataException("Probe edge scales must be between 0 and 1.");
        if (!AmbientModes.Contains(AmbientMode) || !NeighborModes.Contains(NeighborMode)) throw new InvalidDataException("Unknown reflection probe mode.");
        if (!float.IsFinite(EmissiveScale) || EmissiveScale < 0 || EmissiveScale > 1000) throw new InvalidDataException("Probe emissive scale must be between 0 and 1,000.");
        if (!float.IsFinite(StreamingDistance) || StreamingDistance <= 0 || StreamingDistance > 10000) throw new InvalidDataException("Probe streaming distance must be between 0 and 10,000 m.");
        if (Priority < 0 || Priority > 255 || LightChannels > 4095 || VolumeChannels > 4095) throw new InvalidDataException("Probe priority is 0 to 255; channel masks are 0 to 4095.");
        return this;
    }
}
