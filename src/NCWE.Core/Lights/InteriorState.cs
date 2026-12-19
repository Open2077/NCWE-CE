// SPDX-License-Identifier: GPL-3.0-only
// The light channel volumes nearest the camera, as InteriorFeed chooses them, for the renderer.
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using Vector3 = System.Numerics.Vector3;
using Quaternion = System.Numerics.Quaternion;
using Vector2 = System.Numerics.Vector2;
using Vector4 = System.Numerics.Vector4;

namespace NCWE.Core;

public static class InteriorState
{
	// A volume for the GPU (LightChannels.cs): view space to node space, the outline's
	// rectangle (x min, x max, y min, y max), its bottom, height and channels, and the outline itself
	// (node space; a rectangle needs no polygon test).
	public readonly record struct ChannelVolume(Matrix4x4 InverseBoxView, Vector4 Rect, float Bottom, float Height, float Channels, Vector2[] Outline);

	// The loaded volumes nearest the camera first, refreshed by Update.
	public static ChannelVolume[] NearVolumes { get; set; } = Array.Empty<ChannelVolume>();
}
