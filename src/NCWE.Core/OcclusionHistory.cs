// SPDX-License-Identifier: GPL-3.0-only
namespace NCWE.Core;

// The last frames' share in the temporal filter of the ambient occlusion on High (NCWE.Render, AmbientOcclusion.cs).
// The pattern turns each frame, so the share decides how much of its noise is left: a share a leaves (1 - a)/(1 + a) of
// the variance. While the camera moves it stays at Moving, or the shade would trail behind the view. Once it stops, each
// frame counts as much as the ones before it, up to Still: higher would leave the shade of an edited object behind
// when the view stops drawing.
public static class OcclusionHistory
{
    public const float Moving = .8f, Still = .9f;

    // still: frames drawn since the camera last moved.
    public static float Weight(int still) => Math.Clamp(still / (still + 1f), Moving, Still);
}
