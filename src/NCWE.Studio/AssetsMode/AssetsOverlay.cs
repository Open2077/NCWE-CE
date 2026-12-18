// SPDX-License-Identifier: GPL-3.0-only
// The size and pivot of the selection in the Assets mode.
// Over the selection cage (Cage.cs), while the Assets mode is open: each of the box's three dimensions in a chip
// on one of its edges, in the axis colour (X red, Y green, Z blue, as the view gizmo), and the pivot's own axes from
// the pivot Studio's gizmo turns about. The edges taken are the ones nearest the viewer: the lower of the two bottom
// edges along X and along Y, the rightmost vertical edge for Z.
// Measured: the box's size along its own axes, the pivot from the centre of the box's bottom face (in the box's axes),
// and for one object its name and scale. Last holds it for the ui's panel (AssetsPanel.cs), read on its timer.
// are measured again only when the document changes.
// Entry: ModalHooks.Draw, right after the cage (ViewportController.DrawGizmo, inside Studio's ImGui overlay window).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using ImGuiNET;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;
using NCWE.Studio.Viewport;

namespace NCWE.Studio;

public static class AssetsOverlay
{
	private const string Part = "assets-overlay";
	// What the panel shows: Count objects in the box; Name and Scale only for one.
	public sealed record Measure(int Count, string Name, Vector3 Size, Vector3 PivotFromBottom, Vector3? Scale);

	// Set by the ui while the Assets mode is open.
	public static bool Active { get; set; }

	public static Measure? Last
	{
		get => _last;
		private set
		{
			if (!Equals(_last, value))
			{
				_last = value;
				MeasureChanged?.Invoke();
			}
		}
	}

	private static Measure? _last;

	public static event Action? MeasureChanged;

	private static bool _pivotDirty, _pivotHooked, _readingPivot;

	public static string[] RowIds { get; set; } = Array.Empty<string>();

	private static (Vector3 Top, string Text)[] _rowLabels = Array.Empty<(Vector3, string)>();

	private static long _rowRevision = long.MinValue;

	private static string[]? _rowFor;

	private static bool _failed;

	// Corner bits (Cage.Corners): bit 0 X, bit 1 the game's Z, bit 2 the game's Y.
	private static readonly (int A, int B)[] AlongX = { (0, 1), (4, 5) }, AlongY = { (0, 4), (1, 5) }, AlongZ = { (0, 2), (1, 3), (4, 6), (5, 7) };

	private static readonly Vector4[] AxisColours = { new(0.898f, 0.282f, 0.302f, 1f), new(0.275f, 0.655f, 0.345f, 1f), new(0.243f, 0.525f, 0.898f, 1f) };

	// Per frame: the eight corners projected into a buffer of its own, and the drawing. Everything that depends on the
	// selection (size, chip texts, pivot axes, the panel's Measure, the editable list) is built again only when the
	// cage hands a new corner array (a new selection or document revision), and the pivot when PivotPoint.Changed says
	// it moved (a pivot mode changed with the box unmoved). Nothing is allocated in a steady frame.
	// MeasureChanged tells the ui's panel that Last changed; it never polls.
	private static readonly Vector2?[] Px = new Vector2?[8];

	private static readonly string[] ChipText = new string[3];

	private static readonly Vector3[] Axes = new Vector3[3];

	private static Vector3[]? _for;

	private static Vector3 _size, _pivot, _bottom;

	private static bool _hasPivot;

	private static float _reach;


	private static uint _shade, _ground, _text, _edge;

	private static readonly uint[] AxisU32 = new uint[3];

	internal static void Draw(ViewportController controller, ImDrawListPtr dl, Func<Vector3, Vector2?> project)
	{
		if (_failed)
		{
			return;
		}
		try
		{
			if (!Active || !Cage.Shown || controller.Session is not { } session || Cage.Corners(session) is not { } c)
			{
				Last = null;
				_for = null;
				return;
			}
			if (!ReferenceEquals(c, _for))
			{
				Rebuild(session, c);
			}
			else if (_pivotDirty)
			{
				_pivotDirty = false;
				if (ReadPivot(session))
				{
					Measured(session, c);
				}
			}
			Vector2 sum = Vector2.Zero;
			int seen = 0;
			for (int i = 0; i < 8; i++)
			{
				Px[i] = project(c[i]);
				if (Px[i] is { } v)
				{
					sum += v;
					seen++;
				}
			}
			Vector2 centre = sum / Math.Max(1, seen);
			Chip(dl, Pick(AlongX, false), 0, centre);
			Chip(dl, Pick(AlongY, false), 1, centre);
			Chip(dl, Pick(AlongZ, true), 2, centre);
			// Over the size chips: a row piece's label is read first.
			RowLabels(dl, session, project);
			if (_hasPivot && project(_pivot) is { } pp)
			{
				for (int i = 0; i < 3; i++)
				{
					if (project(_pivot + Axes[i] * _reach) is { } tip)
					{
						dl.AddLine(pp, tip, _shade, 4f);
						dl.AddLine(pp, tip, AxisU32[i], 2f);
					}
				}
			}
		}
		catch (Exception ex)
		{
			// Once: a failure here would otherwise log at every frame.
			_failed = true;
			Last = null;
			StudioLog.Error(Part, "Assets mode size chips off for this run", ex);
		}
	}

	private static void Rebuild(StudioSession session, Vector3[] c)
	{
		_for = c;
		if (!_pivotHooked)
		{
			_pivotHooked = true;
			// Studio's own GizmoPivot calls from our read are not news.
			PivotPoint.Changed += () => _pivotDirty |= !_readingPivot;
		}
		if (_shade == 0)
		{
			_shade = KeyStrip.Colour(0f, 0f, 0f, 0.5f);
			_ground = KeyStrip.Colour(0.07f, 0.08f, 0.1f, 0.88f);
			_text = KeyStrip.Colour(0.95f, 0.96f, 0.98f, 1f);
			_edge = KeyStrip.Colour(0.6f, 0.62f, 0.66f, 0.9f);
			for (int i = 0; i < 3; i++)
			{
				AxisU32[i] = ImGui.ColorConvertFloat4ToU32(AxisColours[i]);
			}
		}
		Vector3 ex = c[1] - c[0], ey = c[4] - c[0], ez = c[2] - c[0];
		_size = new Vector3(ex.Length(), ey.Length(), ez.Length());
		Axes[0] = Unit(ex, Vector3.UnitX);
		Axes[1] = Unit(ey, Vector3.UnitY);
		Axes[2] = Unit(ez, Vector3.UnitZ);
		_reach = Math.Clamp(MathF.Max(_size.X, MathF.Max(_size.Y, _size.Z)) * 0.3f, 0.1f, 1.5f);
		_bottom = (c[0] + c[1] + c[4] + c[5]) / 4f;
		ChipText[0] = _size.X.ToString("0.00", L.Culture) + " m";
		ChipText[1] = _size.Y.ToString("0.00", L.Culture) + " m";
		ChipText[2] = _size.Z.ToString("0.00", L.Culture) + " m";
		ReadPivot(session);
		Measured(session, c);
	}

	// True when the pivot moved since the last read.
	private static bool ReadPivot(StudioSession session)
	{
		Vector3 before = _pivot;
		bool had = _hasPivot;
		_readingPivot = true;
		Matrix4x4? read;
		try
		{
			read = session.GizmoPivot(true);
		}
		finally
		{
			_readingPivot = false;
		}
		if (read is Matrix4x4 m)
		{
			_hasPivot = true;
			_pivot = Coordinates.ViewToGame(m.Translation);
		}
		else
		{
			_hasPivot = false;
			_pivot = _bottom;
		}
		return had != _hasPivot || before != _pivot;
	}

	private static void Measured(StudioSession session, Vector3[] c)
	{
		Vector3 d = _pivot - _bottom;
		var fromBottom = new Vector3(Vector3.Dot(d, Axes[0]), Vector3.Dot(d, Axes[1]), Vector3.Dot(d, Axes[2]));
		IReadOnlyList<ScenePlacement> objects = RepeatSection.Editable(session);
		Last = objects.Count == 1
			? new Measure(1, objects[0].Name, _size, fromBottom, objects[0].Transform.Scale)
			: new Measure(objects.Count, "", _size, fromBottom, null);
	}

	private static void RowLabels(ImDrawListPtr dl, StudioSession session, Func<Vector3, Vector2?> project)
	{
		string[] ids = RowIds;
		if (ids.Length == 0)
		{
			return;
		}
		long revision = (session.Document)?.Revision ?? 0;
		if (revision != _rowRevision || !ReferenceEquals(ids, _rowFor))
		{
			_rowRevision = revision;
			_rowFor = ids;
			var document = session.Document;
			_rowLabels = ids
				.Select(id => (Id: id, Corners: AnnotateMarks.ObjectCorners(session, id)))
				.Where(p => p.Corners != null)
				.Select(p =>
				{
					Vector3 lo = p.Corners!.Aggregate(Vector3.Min), hi = p.Corners!.Aggregate(Vector3.Max), s = hi - lo;
					string name = document?.TryGetObject(p.Id) is ScenePlacement o ? o.Name : p.Id;
					string size = string.Join(" × ", new[] { s.X, s.Y, s.Z }.Select(v => v.ToString("0.00", L.Culture)));
					return (new Vector3((lo.X + hi.X) / 2f, (lo.Y + hi.Y) / 2f, hi.Z), $"{name}\n{size} m");
				})
				.ToArray();
		}
		foreach ((Vector3 top, string label) in _rowLabels)
		{
			if (project(top) is not { } p)
			{
				continue;
			}
			Vector2 t = ImGui.CalcTextSize(label), box = t + new Vector2(14f, 8f), at = p - new Vector2(box.X / 2f, box.Y + 10f);
			dl.AddRectFilled(at, at + box, _ground, 4f);
			dl.AddRect(at, at + box, _edge, 4f, ImDrawFlags.None, 1f);
			dl.AddText(at + new Vector2(7f, 4f), _text, label);
		}
	}

	private static Vector3 Unit(Vector3 v, Vector3 fallback) => v.LengthSquared() > 1e-10f ? Vector3.Normalize(v) : fallback;

	// The candidate edge whose middle scores highest on screen: the lowest (Y grows down), or the rightmost.
	private static int Pick((int A, int B)[] edges, bool rightmost)
	{
		int best = -1;
		float bestScore = float.NegativeInfinity;
		for (int i = 0; i < edges.Length; i++)
		{
			if (Px[edges[i].A] is { } a && Px[edges[i].B] is { } b)
			{
				float score = rightmost ? (a.X + b.X) / 2f : (a.Y + b.Y) / 2f;
				if (score > bestScore)
				{
					bestScore = score;
					best = i;
				}
			}
		}
		return best;
	}

	private static void Chip(ImDrawListPtr dl, int pick, int axis, Vector2 centre)
	{
		(int A, int B)[] edges = axis == 0 ? AlongX : axis == 1 ? AlongY : AlongZ;
		if (pick < 0 || Px[edges[pick].A] is not { } a || Px[edges[pick].B] is not { } b)
		{
			return;
		}
		dl.AddLine(a, b, AxisU32[axis], 2f);
		string text = ChipText[axis];
		Vector2 t = ImGui.CalcTextSize(text), mid = (a + b) / 2f, away = mid - centre;
		away = away.LengthSquared() > 1f ? Vector2.Normalize(away) : new Vector2(0f, 1f);
		Vector2 box = t + new Vector2(14f, 6f), at = mid + away * (box.Length() / 2f + 6f) - box / 2f;
		dl.AddRectFilled(at, at + box, _ground, 4f);
		dl.AddRect(at, at + box, AxisU32[axis], 4f, ImDrawFlags.None, 1.5f);
		dl.AddText(at + new Vector2(7f, 3f), _text, text);
	}
}
