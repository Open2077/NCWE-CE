// SPDX-License-Identifier: GPL-3.0-only
// The volumes of baked indirect light around the camera, for the renderer (GiVolumes.cs in NCWE.Render): the game's, where
// the project left them.
using System;
using System.Collections.Immutable;
using System.Linq;
using System.Numerics;
using NCWE.Core;
using NCWE.Render;

namespace NCWE.Studio;

internal static class GiVolumeFeed
{
	private static GiVolume[] _published = Array.Empty<GiVolume>();

	// On the interior test's thread, one at a time.
	internal static void Update(SectorSnapshot[] resident, ImmutableDictionary<string, PlacementEdit> edits, object? index, Vector3 eye)
	{
		if (D3DRenderer.GlobalIlluminationLevel == 0)
		{
			return;
		}
		GiVolume[] ordered = GiVolume.Order(GameVolumes.GiNear(resident, edits, index, eye), eye, D3DRenderer.GiVolumeReach, D3DRenderer.MaxGiVolumes);
		if (ordered.Length == _published.Length && ordered.Zip(_published).All(p => Same(p.First, p.Second)))
		{
			return;
		}
		_published = ordered;
		D3DRenderer.SetGiVolumes(ordered);
	}

	private static bool Same(GiVolume a, GiVolume b) => a.Net == b.Net && a.Priority == b.Priority && a.Corners.AsSpan().SequenceEqual(b.Corners);
}
