// SPDX-License-Identifier: GPL-3.0-only
// A multilayer bake whose mask is not in the archives.
// The terrain tiles of the world (base\worlds\03_night_city\sectors\_global\terrain\*.mesh, 21,615
// of the 170,257 multilayer masks the game's meshes name) carry a MultilayerMask path that no archive
// holds: the tile's mask is generated with the terrain, which Studio reads through its own terrain
// path. GameArchiveIndex.BakeMultilayer threw "Unreadable multilayer mask." for each of them,
// TryBake caught it and returned null. TryBake asks MaskMissing first and
// return null at once, which is the same result without the exception.
using System.Collections.Concurrent;
using NCWE.Formats;
using NCWE.Core;

namespace NCWE.Formats;

public static class BakeGuard
{
	private const int LoggedLimit = 20;

	private static readonly ConcurrentDictionary<ulong, byte> Logged = new ConcurrentDictionary<ulong, byte>();

	public static bool MaskMissing(GameArchiveIndex index, ulong maskHash)
	{
		if (index.Find(maskHash) != null)
		{
			return false;
		}
		if (Logged.Count < LoggedLimit && Logged.TryAdd(maskHash, 0))
		{
			StudioLog.Debug("surface", $"multilayer mask {maskHash:x16} is not in the archives: the surface is left unbaked (terrain tiles carry such masks)");
		}
		return true;
	}
}
