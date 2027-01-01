// SPDX-License-Identifier: GPL-3.0-only
// The faces of a cube map an object is seen from: a shadow cube draws each of its six faces with the objects in that face's pyramid
// only. Most objects near a lamp fall in one or two.
using System;
using System.Numerics;

namespace NCWE.Core;

public static class CubeFaces
{
	// Bit n: the face n (+X, -X, +Y, -Y, +Z, -Z) can see some of the box, given by its centre from the cube's and its half sizes. An object
	// on the seam of two faces counts in both; one around the cube's centre in all.
	public static int Seen(Vector3 centre, Vector3 half)
	{
		Vector3 near = Vector3.Abs(centre) - half;
		int seen = 0;
		seen |= Side(half.X, near.Y, near.Z, centre.X);
		seen |= Side(half.Y, near.X, near.Z, centre.Y) << 2;
		seen |= Side(half.Z, near.X, near.Y, centre.Z) << 4;
		return seen;
	}

	// Along one axis: how far the box goes each way, against how near it comes to the axis across it.
	private static int Side(float half, float across, float over, float along)
	{
		float least = Math.Max(0f, Math.Max(across, over));
		return (along + half >= least ? 1 : 0) | (half - along >= least ? 2 : 0);
	}
}
