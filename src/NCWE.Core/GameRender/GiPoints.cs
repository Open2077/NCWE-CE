// SPDX-License-Identifier: GPL-3.0-only
// The points the game's baked indirect light is lit at. A cell's bricks are 4 m cubes of one facing each; a brick holds up to a
// few hundred points of the surfaces in it, 0.25 m apart, each with its own colour (2.5, the shader m_giLitBrickLights and the
// buffer it reads). Light leaves a point toward the probes that see its brick, and what those probes gathered comes back to it:
// the light goes round until it settles.
using System;
using System.Collections.Generic;
using System.Numerics;

namespace NCWE.Core;

public static class GiPoints
{
	public const float Step = .25f;

	// The ambient's own: multiBouceScale, which the master environment leaves at the class's 1, and its multiBouceSaturation.
	public const float BounceScale = 1f, BounceSaturation = .5f;

	// The place in the brick in the file's 12 bits (x, y and z in steps of 0.25 m), then the colour's top 7, 7 and 6 bits.
	public static uint Pack(uint place, byte r, byte g, byte b) => (place & 0xFFF) | ((uint)(r >> 1) << 12) | ((uint)(g >> 1) << 19) | ((uint)(b >> 2) << 26);

	// From the brick's corner, in metres: the point stands half a step off its cell along the brick's facing.
	public static Vector3 Place(uint point, Vector3 facing) => new Vector3(point & 15, (point >> 4) & 15, (point >> 8) & 15) * Step + facing * (Step / 2f);

	// The game squares the stored colour.
	public static Vector3 Colour(uint point)
	{
		var stored = new Vector3((point >> 12) & 127, (point >> 19) & 127, 0f) / 127f + new Vector3(0f, 0f, (point >> 26) / 63f);
		return stored * stored;
	}

	// The share of a probe's light a point of this colour sends back.
	public static Vector3 Returned(Vector3 colour) => Vector3.Lerp(Vector3.One, colour, BounceSaturation) * BounceScale;

	// Which of the probes that see a brick each of its points takes the light that comes back from (the nearest), and the share
	// of the brick's light that makes, one row a probe. The game names a probe for each point as it loads the cell, by a rule
	// that was not read: the nearest that sees it is ours.
	public static void Bounces(ReadOnlySpan<uint> points, Vector3 corner, Vector3 facing, IReadOnlyList<int> seenBy, Vector3[] probes, List<(int Probe, Vector3 Share)> into)
	{
		into.Clear();
		if (points.Length == 0 || seenBy.Count == 0)
		{
			return;
		}
		Span<int> nearest = stackalloc int[64];
		nearest.Fill(-1);
		foreach (uint point in points)
		{
			// One choice for each cubic metre of the brick.
			int metre = (int)((point >> 2 & 3) | (point >> 6 & 3) << 2 | (point >> 10 & 3) << 4);
			if (nearest[metre] < 0)
			{
				Vector3 at = corner + new Vector3((metre & 3) + .5f, (metre >> 2 & 3) + .5f, (metre >> 4) + .5f);
				float best = float.MaxValue;
				foreach (int probe in seenBy)
				{
					float d = Vector3.DistanceSquared(probes[probe], at);
					if (d < best)
					{
						best = d;
						nearest[metre] = probe;
					}
				}
			}
			int chosen = nearest[metre], row = into.FindIndex(b => b.Probe == chosen);
			Vector3 share = Returned(Colour(point)) / points.Length;
			if (row < 0)
			{
				into.Add((chosen, share));
			}
			else
			{
				into[row] = (chosen, into[row].Share + share);
			}
		}
	}
}
