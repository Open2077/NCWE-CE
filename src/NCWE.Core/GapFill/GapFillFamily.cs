// SPDX-License-Identifier: GPL-3.0-only
// The mix of kit lengths of the gap fill. Pure maths on
// System.Numerics, compiled by tools/gap-fill-check with GapFillSolver.cs.
// A kit family is the same mesh in several lengths (the game's `_l100_`, `_l200_` variants). Given the lengths and a
// span, Solve picks whole copies that add up to the span within the overhang a kit piece has (3 mm plus 5 mm a copy),
// else whole copies plus one adjusted copy, the one whose stretch is smallest (or, cropping, whose cut is smallest).
// The lengths are on a millimetre table up to the span: one pass, no search.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace NCWE.Core;

public static class FamilyMix
{
	public const int MaxSpanMm = 40000;

	// The copies along `span`, largest whole copies first, the adjusted one placed as options.StretchedAt says.
	// `lengths` holds the members' lengths in metres (member 0 is the source). False when no mix fits.
	public static bool Solve(float span, IReadOnlyList<float> lengths, FillOptions options, out List<Seg>? result, out float slack, out string text)
	{
		result = null;
		slack = 0f;
		text = "";
		int s = (int)MathF.Round(span * 1000f);
		if (s < 1 || s > MaxSpanMm || lengths.Count < 2)
		{
			return false;
		}
		var mm = new int[lengths.Count];
		for (int m = 0; m < mm.Length; m++)
		{
			mm[m] = Math.Max(1, (int)MathF.Round(lengths[m] * 1000f));
		}
		int minLength = mm.Min();
		int hi = s + 3 + 5 * (s / minLength + 1);
		hi = Math.Min(hi, s + 300);
		var count = new int[hi + 1];
		var via = new int[hi + 1];
		Array.Fill(count, -1);
		count[0] = 0;
		for (int t = 1; t <= hi; t++)
		{
			for (int m = 0; m < mm.Length; m++)
			{
				int from = t - mm[m];
				if (from >= 0 && count[from] >= 0 && (count[t] < 0 || count[from] + 1 < count[t]))
				{
					count[t] = count[from] + 1;
					via[t] = m;
				}
			}
		}
		// Whole copies only, within the overhang tolerance: fewest copies, then nearest.
		int bestExact = -1;
		for (int t = Math.Max(1, s - 3 - 5 * (s / minLength + 1)); t <= hi; t++)
		{
			if (count[t] > 0 && Math.Abs(t - s) <= 3 + 5 * count[t]
				&& (bestExact < 0 || count[t] < count[bestExact] || (count[t] == count[bestExact] && Math.Abs(t - s) < Math.Abs(bestExact - s))))
			{
				bestExact = t;
			}
		}
		if (bestExact > 0)
		{
			result = Order(Wholes(bestExact, count, via, mm, lengths), new Seg(0, false, false, -1), options.StretchedAt);
			slack = (s - bestExact) / 1000f;
			text = Describe(result);
			return true;
		}
		int pickT = -1, pickJ = -1;
		float pickScore = float.MaxValue;
		bool crop = options.Trim;
		for (int pass = 0; pass < 2 && pickT < 0; pass++)
		{
			float kmax = pass == 0 ? 2f : 4f, kmin = options.AllowShrink ? 0.25f : 1f;
			for (int t = 0; t < s; t++)
			{
				if (count[t] < 0)
				{
					continue;
				}
				int rest = s - t;
				for (int j = 0; j < mm.Length; j++)
				{
					if (crop)
					{
						// The cut piece is a member at its own scale cropped to the rest: smallest cut first, then fewest copies.
						if (rest < 5 || rest > mm[j])
						{
							continue;
						}
						float score = rest + (count[t] + 1) * 0.001f;
						if (score < pickScore || (score == pickScore && mm[j] < mm[pickJ]))
						{
							pickScore = score;
							pickT = t;
							pickJ = j;
						}
					}
					else
					{
						float k = rest / (float)mm[j];
						if (k < kmin || k > kmax)
						{
							continue;
						}
						float score = MathF.Abs(k - 1f) * 1000f + count[t] + 1;
						if (score < pickScore)
						{
							pickScore = score;
							pickT = t;
							pickJ = j;
						}
					}
				}
			}
		}
		if (pickT < 0)
		{
			return false;
		}
		var adjusted = new Seg((s - pickT) / 1000f, false, crop, pickJ);
		result = Order(Wholes(pickT, count, via, mm, lengths), adjusted, options.StretchedAt);
		text = Describe(result);
		return true;
	}

	// The whole copies that make up t, largest first.
	private static List<Seg> Wholes(int t, int[] count, int[] via, int[] mm, IReadOnlyList<float> lengths)
	{
		var list = new List<Seg>();
		while (t > 0)
		{
			int m = via[t];
			list.Add(new Seg(lengths[m], true, false, m));
			t -= mm[m];
		}
		list.Sort((x, y) => y.Length.CompareTo(x.Length));
		return list;
	}

	private static List<Seg> Order(List<Seg> wholes, Seg adjusted, StretchAt at)
	{
		if (adjusted.Member < 0)
		{
			return wholes;
		}
		int before = at == StretchAt.A ? 0 : at == StretchAt.Middle ? wholes.Count / 2 : wholes.Count;
		var result = new List<Seg>(wholes.GetRange(0, before)) { adjusted };
		result.AddRange(wholes.GetRange(before, wholes.Count - before));
		return result;
	}

	private static string Describe(List<Seg> segs) =>
		string.Join(" + ", segs.Select(s => s.Length.ToString("0.###", CultureInfo.InvariantCulture) + (s.Whole ? "" : s.Trim ? "✂" : "↔")));
}
