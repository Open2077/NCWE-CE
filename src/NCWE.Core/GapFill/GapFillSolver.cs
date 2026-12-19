// SPDX-License-Identifier: GPL-3.0-only
// The solver of the gap fill, pure maths on System.Numerics so that
// tools/gap-fill-check compiles this very file. Boxes are the pieces' oriented boxes in game space (metres).
// FindGaps lists the gaps between pieces: two boxes whose axes agree within 2° under any permutation and sign,
// facing each other along one box axis with their cross sections overlapping, no third piece between them.
// MakePlan turns one gap and a source box into the copies of the source that close it: whole copies plus one
// stretched, an even stretch, one stretched copy, or B moved closer; flush to A, to B, or sloped to join the two
// facing face centres. Stretching happens along the source's own box axis nearest the gap direction.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace NCWE.Core;

public readonly struct OBox
{
	public readonly Vector3 Center, U0, U1, U2, Half;

	public OBox(Vector3 center, Vector3 u0, Vector3 u1, Vector3 u2, Vector3 half)
	{
		Center = center;
		U0 = u0;
		U1 = u1;
		U2 = u2;
		Half = half;
	}

	public Vector3 Axis(int i) => i == 0 ? U0 : i == 1 ? U1 : U2;

	public float HalfOf(int i) => i == 0 ? Half.X : i == 1 ? Half.Y : Half.Z;

	// Half extent of the box along a unit direction.
	public float Reach(Vector3 n) =>
		MathF.Abs(Vector3.Dot(U0, n)) * Half.X + MathF.Abs(Vector3.Dot(U1, n)) * Half.Y + MathF.Abs(Vector3.Dot(U2, n)) * Half.Z;

	// The box of eight corners laid out as ObjectCorners gives them (bit 0 = first axis, bit 1 = second, bit 2 = third).
	public static OBox? FromCorners(IReadOnlyList<Vector3> c)
	{
		if (c.Count != 8)
		{
			return null;
		}
		Vector3 centre = Vector3.Zero;
		foreach (Vector3 p in c)
		{
			centre += p;
		}
		centre /= 8f;
		Vector3 e0 = c[1] - c[0], e1 = c[2] - c[0], e2 = c[4] - c[0];
		float l0 = e0.Length(), l1 = e1.Length(), l2 = e2.Length();
		if (l0 < 1e-6f || l1 < 1e-6f || l2 < 1e-6f)
		{
			return null;
		}
		return new OBox(centre, e0 / l0, e1 / l1, e2 / l2, new Vector3(l0, l1, l2) / 2f);
	}
}

public sealed class Gap
{
	public int A, B;

	// Unit direction from A to B, along one of the frame's box axes.
	public Vector3 Dir;

	public float Length;

	// B's centre minus A's, with the part along Dir removed.
	public Vector3 Lateral;

	public float AngleDegrees;

	public Vector3 FaceA, FaceB;

	public float ReachA, ReachB;

	// The frame of the hole: the centre of the box the pair was measured in, the start of the hole along Dir from
	// it, the two other axes of that box and the interval the pair shares on each, from the same centre.
	public Vector3 Anchor;

	public float DirLow;

	public Vector3 AxisU, AxisV;

	public Vector2 RangeU, RangeV;

	// The gaps this one stands for when it is a merged hole (0 for a plain gap).
	public int Merged;
}

// One length of a kit family: its box as the source's transform would place it, and its length along the fill axis.
public sealed class FamilyMember
{
	public object? Tag;

	public string Name = "";

	public float Length;

	public OBox Box;
}

public enum FillStyle
{
	Auto,
	Fit,
	WholePlusStretched,
	OneStretched,
	Close,
	Family,
}

public enum FillFlush
{
	A,
	B,
	Aim,
}

public enum StretchAt
{
	B,
	A,
	Middle,
}

public sealed class FillOptions
{
	public FillStyle Style = FillStyle.Auto;

	public FillFlush Flush = FillFlush.A;

	public StretchAt StretchedAt = StretchAt.B;

	// 0 lets the style choose; for Fit it is the number of equal copies.
	public int Count;

	// Under this gap, Auto moves B closer instead of filling.
	public float CloseBelow = 0.01f;

	// A stretched remainder shorter than this share of the source's length is absorbed by the last whole copy.
	public float Sliver = 0.25f;

	// False (default): the remainder is always absorbed, so no copy is squashed below its own length (a squashed
	// copy cannot keep its texture scale). True: the remainder is its own copy, shorter than the source.
	public bool AllowShrink;

	// A remainder shorter than the source is the source cropped to it, not stretched.
	public bool Trim;

	// A gap wider than the source on a second axis is filled in rows: a grid of copies.
	public bool Region;
}

public sealed class FillPiece
{
	// Distance of its start from A's face, along the fill direction.
	public float Start;

	public float Length;

	// Stretch of the source along its fill axis.
	public float K;

	// Where the copy's box centre goes.
	public Vector3 Center;

	public bool Whole;

	// The same on the second axis of a region.
	public float StartG, LengthG;

	public float K2 = 1f;

	// Where the copy's uncropped box goes: Center, or further out when the copy is cropped.
	public Vector3 Place;

	// The kit family member the copy is made of (an index into FillPlan.Members; 0 is the source).
	public int Member;

	// Cropped along the fill axis (and along the second axis) to Length (LengthG) instead of stretched.
	public bool Trim, TrimG;
}

public sealed class FillPlan
{
	// "fill", "move_b" or "refused".
	public string Action = "refused";

	public string? Refused;

	public int FillAxis;

	// The source's extent along its fill axis.
	public float SourceLength;

	// The length to cover: the gap, or the distance between the two face centres when sloped.
	public float Span;

	public Quaternion Turn = Quaternion.Identity;

	public float SlopeDegrees;

	public Vector3 MoveB;

	public List<FillPiece> Pieces = new();

	public List<string> Warnings = new();

	// The second axis of a region, -1 for a row of copies. Along and Across count the copies on each axis.
	public int SecondAxis = -1;

	public Vector3 SecondDir;

	public float SecondSpan;

	public int Along, Across;

	// The family members the copies come from (null: every copy is the source). Member 0 is the source.
	public IReadOnlyList<FamilyMember>? Members;

	// A short description of the family mix, empty when there is none.
	public string Mix = "";

	public bool Cropped => Pieces.Any(p => p.Trim || p.TrimG);
}

public static class GapSolver
{
	public const float SameAxis = 0.9994f;

	public const float Touch = 0.001f;

	// Kit pieces overhang their module by up to 5 mm: an overlap under this is two pieces side by side.
	public const float Overhang = 0.012f;

	public const int MaxPieces = 500;

	// Gaps between the boxes: pairs whose axes agree, with a clear view of each other along one axis.
	public static List<Gap> FindGaps(IReadOnlyList<OBox> boxes, float maxGap, List<string>? notes = null)
	{
		var gaps = new List<Gap>();
		for (int p = 0; p < boxes.Count; p++)
		{
			for (int q = p + 1; q < boxes.Count; q++)
			{
				if (TryGap(boxes, p, q, maxGap, notes) is { } gap)
				{
					gaps.Add(gap);
				}
			}
		}
		return gaps;
	}

	public static Gap? TryGap(IReadOnlyList<OBox> boxes, int p, int q, float maxGap, List<string>? notes = null)
	{
		OBox bp = boxes[p], bq = boxes[q];
		if (!Parallel(bp, bq, out float cosMin))
		{
			return null;
		}
		Vector3 d = bq.Center - bp.Center;
		Span<float> c = stackalloc float[3], hp = stackalloc float[3], hq = stackalloc float[3];
		for (int i = 0; i < 3; i++)
		{
			Vector3 u = bp.Axis(i);
			c[i] = Vector3.Dot(d, u);
			hp[i] = bp.HalfOf(i);
			hq[i] = bq.Reach(u);
		}
		int axis = -1;
		float best = float.MaxValue;
		for (int i = 0; i < 3; i++)
		{
			float g = MathF.Abs(c[i]) - hp[i] - hq[i];
			int j = (i + 1) % 3, k = (i + 2) % 3;
			bool facing = hp[j] + hq[j] - MathF.Abs(c[j]) > Overhang && hp[k] + hq[k] - MathF.Abs(c[k]) > Overhang;
			if (g > Touch && facing && g < best)
			{
				best = g;
				axis = i;
			}
		}
		if (axis < 0)
		{
			if (notes != null && hp[0] + hq[0] - MathF.Abs(c[0]) > Overhang && hp[1] + hq[1] - MathF.Abs(c[1]) > Overhang && hp[2] + hq[2] - MathF.Abs(c[2]) > Overhang)
			{
				notes.Add($"pieces {p} and {q} overlap");
			}
			return null;
		}
		if (best > maxGap)
		{
			notes?.Add($"pieces {p} and {q}: gap {best:0.###} m is over the {maxGap:0.###} m limit");
			return null;
		}
		Vector3 ui = bp.Axis(axis);
		bool pFirst = c[axis] > 0;
		// Coordinates along the axis from p's centre: p spans ±hp, q spans c ± hq.
		float low = pFirst ? hp[axis] : c[axis] + hq[axis], high = pFirst ? c[axis] - hq[axis] : -hp[axis];
		if (Shadowed(boxes, p, q, bp, ui, axis, c, hp, hq, low, high))
		{
			return null;
		}
		int a = pFirst ? p : q, b = pFirst ? q : p;
		OBox ba = boxes[a], bb = boxes[b];
		Vector3 centres = bb.Center - ba.Center;
		var gap = new Gap
		{
			A = a,
			B = b,
			Dir = ui,
			Length = best,
			Lateral = centres - ui * Vector3.Dot(centres, ui),
			AngleDegrees = MathF.Acos(Math.Clamp(cosMin, -1f, 1f)) * 180f / MathF.PI,
			ReachA = ba.Reach(ui),
			ReachB = bb.Reach(ui),
		};
		gap.FaceA = ba.Center + ui * gap.ReachA;
		gap.FaceB = bb.Center - ui * gap.ReachB;
		int ju = (axis + 1) % 3, kv = (axis + 2) % 3;
		gap.Anchor = bp.Center;
		gap.DirLow = low;
		gap.AxisU = bp.Axis(ju);
		gap.AxisV = bp.Axis(kv);
		gap.RangeU = new Vector2(MathF.Max(-hp[ju], c[ju] - hq[ju]), MathF.Min(hp[ju], c[ju] + hq[ju]));
		gap.RangeV = new Vector2(MathF.Max(-hp[kv], c[kv] - hq[kv]), MathF.Min(hp[kv], c[kv] + hq[kv]));
		return gap;
	}

	// True when every axis of b matches one distinct axis of a within 2°; cosMin is the worst match.
	public static bool Parallel(in OBox a, in OBox b, out float cosMin)
	{
		cosMin = 1f;
		int used = 0;
		for (int j = 0; j < 3; j++)
		{
			Vector3 v = b.Axis(j);
			int hit = -1;
			float bestCos = 0;
			for (int i = 0; i < 3; i++)
			{
				float cos = MathF.Abs(Vector3.Dot(a.Axis(i), v));
				if (cos > SameAxis && cos > bestCos)
				{
					bestCos = cos;
					hit = i;
				}
			}
			if (hit < 0 || (used & (1 << hit)) != 0)
			{
				return false;
			}
			used |= 1 << hit;
			cosMin = MathF.Min(cosMin, bestCos);
		}
		return true;
	}

	// How far b's axes are from a's: the worst angle, in degrees, between an axis of b and its nearest axis of a.
	public static float MisalignDegrees(in OBox a, in OBox b)
	{
		float worst = 1f;
		for (int j = 0; j < 3; j++)
		{
			float best = 0f;
			for (int i = 0; i < 3; i++)
			{
				best = MathF.Max(best, MathF.Abs(Vector3.Dot(a.Axis(i), b.Axis(j))));
			}
			worst = MathF.Min(worst, best);
		}
		return MathF.Acos(Math.Clamp(worst, -1f, 1f)) * 180f / MathF.PI;
	}

	// A third box inside the gap's slab, over the pair's shared cross section.
	private static bool Shadowed(IReadOnlyList<OBox> boxes, int p, int q, in OBox bp, Vector3 ui, int axis, ReadOnlySpan<float> c, ReadOnlySpan<float> hp, ReadOnlySpan<float> hq, float low, float high)
	{
		int j = (axis + 1) % 3, k = (axis + 2) % 3;
		for (int r = 0; r < boxes.Count; r++)
		{
			if (r == p || r == q)
			{
				continue;
			}
			Vector3 d = boxes[r].Center - bp.Center;
			float along = Vector3.Dot(d, ui), reach = boxes[r].Reach(ui);
			if (MathF.Min(high, along + reach) - MathF.Max(low, along - reach) <= Touch)
			{
				continue;
			}
			if (Overlap(bp, boxes[r], d, j, hp[j], c[j], hq[j]) && Overlap(bp, boxes[r], d, k, hp[k], c[k], hq[k]))
			{
				return true;
			}
		}
		return false;
	}

	// The third box overlaps the pair's shared interval on the axis of p's frame.
	private static bool Overlap(in OBox bp, in OBox br, Vector3 d, int axis, float hp, float cq, float hq)
	{
		Vector3 u = bp.Axis(axis);
		float lo = MathF.Max(-hp, cq - hq), hi = MathF.Min(hp, cq + hq);
		float cr = Vector3.Dot(d, u), hr = br.Reach(u);
		return MathF.Min(hi, cr + hr) - MathF.Max(lo, cr - hr) > Overhang;
	}

	// The box axis nearest a direction, and the cosine between them.
	public static int AxisNear(in OBox box, Vector3 dir, out float cos)
	{
		int best = 0;
		cos = -1;
		for (int i = 0; i < 3; i++)
		{
			float c = MathF.Abs(Vector3.Dot(box.Axis(i), dir));
			if (c > cos)
			{
				cos = c;
				best = i;
			}
		}
		return best;
	}

	// The plan for one gap. `family` lists the lengths of the source's kit (member 0 is the source) for the Family
	// style; without it that style falls back to whole copies plus one adjusted.
	public static FillPlan MakePlan(Gap gap, in OBox a, in OBox b, in OBox source, FillOptions options, IReadOnlyList<FamilyMember>? family = null)
	{
		var plan = new FillPlan();
		Vector3 dir = gap.Dir;
		if (options.Style == FillStyle.Close || (options.Style == FillStyle.Auto && gap.Length <= options.CloseBelow))
		{
			plan.Action = "move_b";
			plan.MoveB = -dir * gap.Length;
			return plan;
		}
		int f = AxisNear(source, dir, out float bestCos);
		if (bestCos < SameAxis)
		{
			plan.Refused = "the source's axes do not line up with the gap";
			return plan;
		}
		float length = 2f * source.HalfOf(f);
		if (length < 1e-4f)
		{
			plan.Refused = "the source has no length along the gap";
			return plan;
		}
		plan.FillAxis = f;
		plan.SourceLength = length;
		bool framed = gap.AxisU.LengthSquared() > 0.5f && gap.AxisV.LengthSquared() > 0.5f;
		Vector3 along = dir;
		float span = gap.Length;
		Vector3 baseCentre = options.Flush == FillFlush.B ? a.Center + gap.Lateral : a.Center;
		float offset = gap.ReachA;
		// The cross axes: the second axis of a region and the thin one, with the line the fill follows on the thin one.
		int g = -1;
		Vector3 second = Vector3.Zero, thin = Vector3.Zero;
		Vector2 range = default;
		float thinOffset = 0f, lengthG = 0f;
		if (options.Flush == FillFlush.Aim)
		{
			Vector3 v = gap.FaceB - gap.FaceA;
			span = v.Length();
			along = v / span;
			float cosTilt = Math.Clamp(Vector3.Dot(dir, along), -1f, 1f);
			plan.SlopeDegrees = MathF.Acos(cosTilt) * 180f / MathF.PI;
			if (plan.SlopeDegrees > 45f)
			{
				plan.Refused = "the faces are too far out of line to slope";
				return plan;
			}
			plan.Turn = FromTo(dir, along);
			baseCentre = gap.FaceA;
			offset = 0f;
		}
		else if (framed)
		{
			Vector3 line = (options.Flush == FillFlush.B ? b.Center : a.Center) - gap.Anchor;
			float uOff = Vector3.Dot(line, gap.AxisU), vOff = Vector3.Dot(line, gap.AxisV);
			offset = gap.DirLow;
			baseCentre = gap.Anchor + gap.AxisU * uOff + gap.AxisV * vOff;
			if (options.Region)
			{
				float bestRatio = 1.5f - 1e-3f;
				for (int t = 0; t < 2; t++)
				{
					Vector3 axis = t == 0 ? gap.AxisU : gap.AxisV;
					Vector2 r = t == 0 ? gap.RangeU : gap.RangeV;
					int gi = AxisNear(source, axis, out float cos2);
					float width = r.Y - r.X, d = 2f * source.HalfOf(gi);
					if (cos2 < SameAxis || gi == f || width <= 0f || d < 1e-4f || width / d <= bestRatio)
					{
						continue;
					}
					bestRatio = width / d;
					g = gi;
					second = axis;
					thin = t == 0 ? gap.AxisV : gap.AxisU;
					range = r;
					lengthG = d;
					thinOffset = t == 0 ? vOff : uOff;
				}
			}
		}
		plan.Span = span;
		var warnings = plan.Warnings;
		FillOptions rowOptions = options.Style == FillStyle.Family ? CopyOf(options, FillStyle.WholePlusStretched) : options;
		List<Seg> alongSegs;
		float slack = 0f;
		if (options.Style == FillStyle.Family && family != null && family.Count > 1
			&& FamilyMix.Solve(span, family.Select(m => m.Length).ToList(), options, out List<Seg>? mix, out slack, out string text) && mix != null)
		{
			alongSegs = mix;
			plan.Members = family;
			plan.Mix = text;
		}
		else
		{
			if (options.Style == FillStyle.Family)
			{
				warnings.Add(family == null || family.Count < 2 ? "the kit has no other length" : "no mix of the kit's lengths fits");
			}
			alongSegs = Lengths(span, length, rowOptions, warnings);
		}
		List<Seg> acrossSegs = g >= 0 ? Lengths(range.Y - range.X, lengthG, rowOptions, warnings) : new List<Seg> { new(0f, true, false, 0) };
		long total = (long)alongSegs.Count * acrossSegs.Count;
		if (alongSegs.Count == 0 || acrossSegs.Count == 0 || total > MaxPieces)
		{
			plan.Refused = total > MaxPieces ? $"{total} pieces is over the {MaxPieces} limit" : "nothing to place";
			return plan;
		}
		plan.Along = alongSegs.Count;
		plan.Across = g >= 0 ? acrossSegs.Count : 1;
		if (g >= 0)
		{
			plan.SecondAxis = g;
			plan.SecondDir = second;
			plan.SecondSpan = range.Y - range.X;
		}
		float startG = 0f;
		foreach (Seg sg in acrossSegs)
		{
			float k2 = g < 0 || sg.Trim ? 1f : sg.Length / lengthG;
			float placeG = g >= 0 && sg.Trim ? lengthG : sg.Length;
			Vector3 cross = baseCentre;
			if (g >= 0)
			{
				cross = gap.Anchor + thin * thinOffset + second * (range.X + startG + sg.Length / 2f);
			}
			float start = 0f;
			for (int i = 0; i < alongSegs.Count; i++)
			{
				Seg sf = alongSegs[i];
				float memberLength = sf.Member > 0 && plan.Members != null ? plan.Members[sf.Member].Length : length;
				float k = sf.Trim ? 1f : sf.Length / memberLength;
				float placeF = sf.Trim ? memberLength : sf.Length;
				float shift = slack * (i + 0.5f) / alongSegs.Count;
				Vector3 centre = cross + along * (offset + start + shift + sf.Length / 2f);
				var piece = new FillPiece
				{
					Start = start + shift, Length = sf.Length, K = k, Whole = sf.Whole && (g < 0 || sg.Whole), Center = centre, Member = sf.Member, Trim = sf.Trim,
					StartG = startG, LengthG = sg.Length, K2 = k2, TrimG = g >= 0 && sg.Trim,
				};
				piece.Place = centre + along * ((placeF - sf.Length) / 2f) + (g >= 0 ? second * ((placeG - sg.Length) / 2f) : Vector3.Zero);
				plan.Pieces.Add(piece);
				if (k < 0.5f || k > 2f || k2 < 0.5f || k2 > 2f)
				{
					warnings.Add($"stretch ×{(k < 0.5f || k > 2f ? k : k2):0.###} is outside ×0.5 to ×2");
				}
				start += sf.Length;
			}
			startG += sg.Length;
		}
		plan.Warnings = warnings.Distinct().ToList();
		plan.Action = "fill";
		return plan;
	}

	private static FillOptions CopyOf(FillOptions o, FillStyle style) => new()
	{
		Style = style, Flush = o.Flush, StretchedAt = o.StretchedAt, Count = o.Count, CloseBelow = o.CloseBelow, Sliver = o.Sliver,
		AllowShrink = o.AllowShrink, Trim = o.Trim, Region = o.Region,
	};

	// The copies along one axis: lengths and whether each stays whole, is cropped, or is stretched.
	private static List<Seg> Lengths(float span, float length, FillOptions o, List<string> warnings)
	{
		var result = new List<Seg>();
		FillStyle style = o.Style == FillStyle.Auto ? FillStyle.Fit : o.Style;
		if (style == FillStyle.OneStretched)
		{
			result.Add(new Seg(span, false, false, 0));
		}
		else if (style == FillStyle.Fit)
		{
			int n = o.Count > 0 ? Math.Min(o.Count, MaxPieces + 1) : Math.Max(1, (int)MathF.Round(span / length));
			for (int i = 0; i < n; i++)
			{
				result.Add(new Seg(span / n, false, false, 0));
			}
		}
		else
		{
			int whole = (int)MathF.Floor(span / length + 1e-4f);
			float rest = span - whole * length;
			float stretched = rest;
			bool trim = false;
			if (rest < Touch)
			{
				stretched = 0;
			}
			else if (o.Trim)
			{
				trim = true;
			}
			else if ((!o.AllowShrink || rest < o.Sliver * length) && whole >= 1)
			{
				whole--;
				stretched = length + rest;
				warnings.Add("the remainder is absorbed by the stretched copy");
			}
			var wholes = new List<Seg>();
			for (int i = 0; i < whole; i++)
			{
				wholes.Add(new Seg(length, true, false, 0));
			}
			if (stretched <= 0)
			{
				result.AddRange(wholes);
			}
			else
			{
				int before = o.StretchedAt == StretchAt.A ? 0 : o.StretchedAt == StretchAt.Middle ? wholes.Count / 2 : wholes.Count;
				result.AddRange(wholes.GetRange(0, before));
				result.Add(new Seg(stretched, false, trim, 0));
				result.AddRange(wholes.GetRange(before, wholes.Count - before));
			}
		}
		return result;
	}

	public static Quaternion FromTo(Vector3 from, Vector3 to)
	{
		float dot = Math.Clamp(Vector3.Dot(from, to), -1f, 1f);
		Vector3 axis = Vector3.Cross(from, to);
		float len = axis.Length();
		if (len < 1e-6f)
		{
			return Quaternion.Identity;
		}
		return Quaternion.CreateFromAxisAngle(axis / len, MathF.Acos(dot));
	}

	// The object origin of a copy of the source whose box lands at `centre` with the box axis `f` stretched by k and
	// the copy turned by `turn`: the origin sits at centre − turn·(d + u_f·(k − 1)·(d·u_f)), d the source's box
	// centre relative to its origin.
	public static Vector3 Origin(in OBox source, Vector3 sourcePosition, int f, float k, Quaternion turn, Vector3 centre) =>
		Origin(source, sourcePosition, f, k, -1, 1f, turn, centre);

	// The same with a second axis g stretched by k2 (a region's copy).
	public static Vector3 Origin(in OBox source, Vector3 sourcePosition, int f, float k, int g, float k2, Quaternion turn, Vector3 centre)
	{
		Vector3 d = source.Center - sourcePosition;
		Vector3 u = source.Axis(f);
		Vector3 stretched = d + u * ((k - 1f) * Vector3.Dot(d, u));
		if (g >= 0)
		{
			Vector3 w = source.Axis(g);
			stretched += w * ((k2 - 1f) * Vector3.Dot(d, w));
		}
		return centre - Vector3.Transform(stretched, turn);
	}
}

// One copy along an axis: its length, whole at the member's own length or not, cropped instead of stretched, and the
// kit family member it is made of (0 is the source).
public readonly record struct Seg(float Length, bool Whole, bool Trim, int Member);
