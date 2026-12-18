// SPDX-License-Identifier: GPL-3.0-only
// The key strip at the top of the 3D view and the amount beside the object
// While an operation runs (G, R, S, Repeat, the gap fill's face gesture), the strip names it, says
// what it acts on, and lists only the keys that act now, each as a keycap and a verb. The amount is a chip beside
// the object: the value and a line under it.
// An operation calls Show when it starts and on each change, Amount as its value moves, Hide when it ends. The strip
// draws in Studio's overlay window (ModalHooks.Draw, from ViewportController.DrawGizmo).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using ImGuiNET;
using NCWE.Core;

namespace NCWE.Render;

public static class KeyStrip
{
	private static string _mode = "", _detail = "";

	private static (string Key, string What)[] _keys = Array.Empty<(string, string)>();

	private static string? _amount, _amountDetail;

	private static Vector3? _at;

	private static uint _accent = Colour(0.91f, 0.72f, 0.38f, 1f);

	// Room kept free on each side of the strip: the tool column on the left, the view gizmo on the right.
	private const float SideRoom = 120f;

	public static bool Shown { get; private set; }

	// Who showed the strip last: an operation hides only its own.
	internal static string Owner { get; private set; } = "";

	// keys: ("X Y Z", "axis"): each word of Key is one keycap, What is the verb after them. A strip too wide for the view
	// drops groups from its end, but keeps its last two (apply and cancel): list them last. accent: the operation's
	// colour (ImGui packed), the default amber.
	public static void Show(string mode, string detail, (string Key, string What)[] keys, uint? accent = null, string owner = "")
	{
		_mode = mode;
		_detail = detail;
		_keys = keys;
		if (accent is { } a)
		{
			_accent = a;
		}
		Owner = owner;
		Shown = true;
	}

	// The amount beside the object: at, a point in game space (the pivot); none, under the strip.
	public static void Amount(string value, string detail, Vector3? at = null)
	{
		_amount = value;
		_amountDetail = detail;
		_at = at;
	}

	public static void Hide()
	{
		Shown = false;
		_amount = _amountDetail = null;
		_at = null;
		Owner = "";
	}

	internal static void Draw(ImDrawListPtr dl, Vector2 viewport, Func<Vector3, Vector2?> project)
	{
		if (!Shown)
		{
			return;
		}
		uint ground = Colour(0.06f, 0.07f, 0.08f, 0.92f), text = Colour(0.9f, 0.92f, 0.95f, 1f), dim = Colour(0.65f, 0.68f, 0.74f, 1f);
		uint cap = Colour(0.17f, 0.18f, 0.21f, 1f), capEdge = Colour(0.36f, 0.38f, 0.43f, 1f), rule = Colour(1f, 1f, 1f, 0.14f);
		const float pad = 10f, gap = 14f, capPad = 5f;
		float line = ImGui.GetTextLineHeight();
		// Measure first, so the strip is centred and drops the keys that do not fit.
		var pieces = new List<(string Text, bool Cap, uint Colour, float Width)>();
		void Add(string s, bool isCap, uint colour) => pieces.Add((s, isCap, colour, ImGui.CalcTextSize(s).X + (isCap ? capPad * 2 : 0)));
		Add(_mode, false, _accent);
		if (_detail.Length > 0)
		{
			Add("· " + _detail, false, text);
		}
		int head = pieces.Count;
		foreach ((string keys, string what) in _keys)
		{
			pieces.Add(("|", false, rule, 1f));
			foreach (string k in keys.Split(' ', StringSplitOptions.RemoveEmptyEntries))
			{
				Add(k, true, text);
			}
			Add(what, false, dim);
		}
		float Width(int count)
		{
			float w = 0;
			for (int i = 0; i < count; i++)
			{
				w += pieces[i].Width + (i > 0 ? (pieces[i].Text == "|" || pieces[i - 1].Text == "|" ? gap : (pieces[i].Cap && pieces[i - 1].Cap ? 3f : 6f)) : 0);
			}
			return w;
		}
		// Too wide: the groups before the last two go, from the end, until the strip fits.
		int[] rules = Enumerable.Range(0, pieces.Count).Where(i => pieces[i].Text == "|").ToArray();
		int drop = rules.Length - 3;
		while (drop >= 0 && Width(pieces.Count) + pad * 2 > viewport.X - 2 * SideRoom)
		{
			int from = rules[drop], to = rules[drop + 1];
			pieces.RemoveRange(from, to - from);
			drop--;
		}
		int shown = pieces.Count;
		float width = Width(shown) + pad * 2, height = line + 12f;
		var origin = new Vector2(MathF.Round((viewport.X - width) / 2), 10f);
		dl.AddRectFilled(origin, origin + new Vector2(width, height), ground, 5f);
		dl.AddRect(origin, origin + new Vector2(width, height), _accent, 5f, ImDrawFlags.None, 1.5f);
		float x = origin.X + pad, y = origin.Y + 6f;
		for (int i = 0; i < shown; i++)
		{
			(string s, bool isCap, uint colour, float w) = pieces[i];
			if (i > 0)
			{
				x += s == "|" || pieces[i - 1].Text == "|" ? gap : (isCap && pieces[i - 1].Cap ? 3f : 6f);
			}
			if (s == "|")
			{
				dl.AddLine(new Vector2(x, y + 1), new Vector2(x, y + line - 1), colour, 1f);
			}
			else if (isCap)
			{
				dl.AddRectFilled(new Vector2(x, y - 2), new Vector2(x + w, y + line + 2), cap, 3f);
				dl.AddRect(new Vector2(x, y - 2), new Vector2(x + w, y + line + 2), capEdge, 3f);
				dl.AddText(new Vector2(x + capPad, y), colour, s);
			}
			else
			{
				dl.AddText(new Vector2(x, y), colour, s);
			}
			x += w;
		}
		DrawAmount(dl, viewport, project, origin + new Vector2(width / 2, height + 8f), ground, text);
	}

	private static void DrawAmount(ImDrawListPtr dl, Vector2 viewport, Func<Vector3, Vector2?> project, Vector2 underStrip, uint ground, uint text)
	{
		if (_amount is not { Length: > 0 } value)
		{
			return;
		}
		string detail = _amountDetail ?? "";
		Vector2 v = ImGui.CalcTextSize(value), d = detail.Length > 0 ? ImGui.CalcTextSize(detail) : Vector2.Zero;
		var size = new Vector2(MathF.Max(v.X, d.X) + 20f, v.Y + (d.Y > 0 ? d.Y + 4f : 0) + 12f);
		Vector2 at = _at is { } p && project(p) is { } px ? px + new Vector2(28f, -size.Y - 18f) : underStrip - new Vector2(size.X / 2, 0);
		at = Vector2.Clamp(at, new Vector2(6, 6), viewport - size - new Vector2(6, 6));
		dl.AddRectFilled(at, at + size, ground, 5f);
		dl.AddRect(at, at + size, _accent, 5f, ImDrawFlags.None, 1.5f);
		dl.AddText(at + new Vector2(10f, 6f), text, value);
		if (detail.Length > 0)
		{
			dl.AddText(at + new Vector2(10f, 10f + v.Y), _accent, detail);
		}
	}

	internal static uint Colour(float r, float g, float b, float a) => ImGui.ColorConvertFloat4ToU32(new Vector4(r, g, b, a));
}
