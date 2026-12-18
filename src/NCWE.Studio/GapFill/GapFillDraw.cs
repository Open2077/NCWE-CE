// SPDX-License-Identifier: GPL-3.0-only
// What the gap fill gesture shows in the 3D view.
// - Build (on a change of the face, the target or the mode) computes two lists once: the grabbed face outlined in
//   amber at its current place, the target face outlined and filled in cyan, the ghost of each copy (or of the
//   stretched piece), and the rail with a cross at each stop. Overlays (StudioSession.BuildOverlays) only appends them to Studio's overlay lists.
// - Draw (ViewportController.DrawGizmo, inside Studio's overlay window) draws the grabbed point, the readout chip
//   with its warnings and the hint line, and, with the Scale tool and one piece selected, a handle
//   on each of the box's camera-facing faces. Nothing runs when no gesture is active and no piece is selected.
using System;
using System.Collections.Generic;
using System.Numerics;
using ImGuiNET;
using Microsoft.UI.Xaml;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;
using NCWE.Studio.Viewport;

namespace NCWE.Studio;

// The 3D view's camera as the overlay code needs it: game point to pixel, pixel to game ray.
internal sealed class GapFillView
{
	public CameraFrame Frame;

	public Vector2 Viewport;

	internal static GapFillView? Of(ViewportController controller)
	{
		Vector2 viewport = controller.ViewportPixels;
		if (viewport.X <= 0)
		{
			return null;
		}
		bool relative = controller.Renderer.CameraRelative;
		return new GapFillView { Frame = controller.Session.Camera.GetFrame(viewport.X / viewport.Y, relative), Viewport = viewport };
	}

	// Studio's projection (StudioSession.Project): game point to viewport pixels, null behind the camera.
	internal Vector2? Project(Vector3 game)
	{
		Vector4 v = Vector4.Transform(new Vector4(Coordinates.GameToView(game) - Frame.Origin, 1f), Frame.ViewProjection);
		if (v.W <= 0.0001f)
		{
			return null;
		}
		return new Vector2((v.X / v.W * 0.5f + 0.5f) * Viewport.X, (0.5f - v.Y / v.W * 0.5f) * Viewport.Y);
	}

	// The cursor's ray in game space.
	internal (Vector3 Origin, Vector3 Dir) Ray(Vector2 pixel)
	{
		Ray3 ray = ScenePicking.ViewRay(pixel, Viewport, Frame.View, Frame.Projection);
		return (Coordinates.ViewToGame(ray.Origin + Frame.Origin), Vector3.Normalize(Coordinates.ViewToGame(ray.Direction)));
	}

	internal Vector3 CameraGame => Coordinates.ViewToGame(Frame.Origin);

	internal static UIElement? Panel(ViewportController controller) => controller._panel;

	// The pointer of an event in view pixels, as Studio's own pick takes it (ViewportController.ToPixels).
	internal static Vector2? Pixel(ViewportController controller, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs args)
	{
		if (Panel(controller) is not UIElement panel)
		{
			return null;
		}
		return controller.ToPixels(args.GetCurrentPoint(panel).Position);
	}

	internal static bool LeftPressed(ViewportController controller, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs args) =>
		Panel(controller) is UIElement panel && args.GetCurrentPoint(panel).Properties.IsLeftButtonPressed;

	internal static bool RightPressed(ViewportController controller, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs args) =>
		Panel(controller) is UIElement panel && args.GetCurrentPoint(panel).Properties.IsRightButtonPressed;
}

internal static class GapFillDraw
{
	private const string Part = "gap-fill";
	private const int MaxGhosts = 200;

	private const float GrabPx = 12f;

	private static readonly Vector4 Amber = new(1f, 0.72f, 0.10f, 1f);

	private static readonly Vector4 Cyan = new(0.133f, 0.890f, 0.949f, 1f);

	private static readonly Vector4 Grey = new(0.75f, 0.78f, 0.85f, 1f);

	private static readonly Vector4 CyanFill = new(0.133f, 0.890f, 0.949f, 0.25f);

	private static readonly Vector4 GhostFill = new(0.133f, 0.890f, 0.949f, 0.14f);

	private static readonly int[] Edges = { 0, 1, 2, 3, 4, 5, 6, 7, 0, 2, 1, 3, 4, 6, 5, 7, 0, 4, 1, 5, 2, 6, 3, 7 };

	private static readonly int[] Faces = { 0, 2, 6, 4, 1, 3, 7, 5, 0, 1, 5, 4, 2, 3, 7, 6, 0, 1, 3, 2, 4, 5, 7, 6 };

	private sealed record Cache(DebugLine[] Lines, DebugTriangle[] Fills);

	private static Cache? _cache;

	private static bool _failed;

	// ---- The overlay lists ----

	// Cost counters for the checks: the last build, the slowest append of the lists to Studio's.
	internal static double BuildMs, AppendMsMax;

	internal static int LineCount => _cache?.Lines.Length ?? 0;

	internal static int FillCount => _cache?.Fills.Length ?? 0;

	internal static void Build(GestureState s)
	{
		long start = System.Diagnostics.Stopwatch.GetTimestamp();
		var lines = new List<DebugLine>();
		var fills = new List<DebugTriangle>();
		OBox box = s.Source.Box;
		if (s.Valid && s.Mode == FaceFillMode.Stretch)
		{
			float half = (s.Length + s.Dist) / 2f;
			AddBox(lines, fills, box.Center + s.N * (s.Dist / 2f), box, s.Axis, half);
		}
		else if (s.Valid && s.Plan != null)
		{
			int shown = Math.Min(s.Plan.Pieces.Count, MaxGhosts);
			for (int i = 0; i < shown; i++)
			{
				FillPiece piece = s.Plan.Pieces[i];
				AddBox(lines, fills, piece.Center, box, s.Plan.FillAxis, piece.Length / 2f);
			}
		}
		// The grabbed face where it is now: outlined twice, so it reads against the ghosts.
		Vector3[] grabbed = GapFillAdapters.Face(box, s.Axis, s.Sign).Quad;
		Vector3 shift = s.N * s.Dist;
		AddOutline(lines, grabbed, shift, Amber);
		AddOutline(lines, grabbed, shift - s.N * 0.004f, Amber);
		AddRail(lines, s, box);
		if (s.TargetStop is { Tick: false, Box: { } target })
		{
			FaceInfo best = default;
			float bestDot = float.NegativeInfinity;
			foreach (FaceInfo f in GapFillAdapters.Faces(target))
			{
				float dot = Vector3.Dot(f.Normal, -s.N);
				if (dot > bestDot)
				{
					bestDot = dot;
					best = f;
				}
			}
			Vector3[] q = best.Quad;
			Vector3 off = -s.N * 0.003f;
			AddOutline(lines, q, off, Cyan);
			fills.Add(new DebugTriangle(V(q[0] + off), V(q[1] + off), V(q[2] + off), CyanFill));
			fills.Add(new DebugTriangle(V(q[0] + off), V(q[2] + off), V(q[3] + off), CyanFill));
		}
		_cache = new Cache(lines.ToArray(), fills.ToArray());
		PanelOwned = false;
		BuildMs = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
		D3DRenderer.Touch();
	}

	// The rail: a line along the normal from the face to the last stop, a cross at each stop (cyan on a neighbour's
	// face, grey on a whole multiple of the piece's length, amber on the captured one).
	private static void AddRail(List<DebugLine> lines, GestureState s, in OBox box)
	{
		float far = s.Dist;
		foreach (RailStop stop in s.Rail)
		{
			far = Math.Max(far, stop.D);
		}
		lines.Add(new DebugLine(V(s.FaceCentre), V(s.FaceCentre + s.N * far), Grey));
		float h = Math.Clamp(far * 0.02f, 0.03f, 0.25f);
		Vector3 u = box.Axis((s.Axis + 1) % 3), w = box.Axis((s.Axis + 2) % 3);
		for (int i = 0; i < s.Rail.Count; i++)
		{
			RailStop stop = s.Rail[i];
			Vector3 at = s.FaceCentre + s.N * stop.D;
			Vector4 color = i == s.Target ? Amber : stop.Tick ? Grey : Cyan;
			float size = stop.Tick ? h : h * 1.6f;
			lines.Add(new DebugLine(V(at - u * size), V(at + u * size), color));
			lines.Add(new DebugLine(V(at - w * size), V(at + w * size), color));
		}
	}

	internal static void Clear()
	{
		_cache = null;
		PanelOwned = false;
		_boxKey = null;
		D3DRenderer.Touch();
	}

	private static Vector3 V(Vector3 game) => Coordinates.GameToView(game);

	private static void AddOutline(List<DebugLine> lines, Vector3[] quad, Vector3 shift, Vector4 color)
	{
		for (int i = 0; i < 4; i++)
		{
			lines.Add(new DebugLine(V(quad[i] + shift), V(quad[(i + 1) % 4] + shift), color));
		}
	}

	// The source's box moved to `centre`, its axis `axis` half as long as `half` (and `axis2` as `half2`), in the ghost colour.
	internal static void AddBox(List<DebugLine> lines, List<DebugTriangle> fills, Vector3 centre, in OBox source, int axis, float half, Vector4? color = null, int axis2 = -1, float half2 = 0f)
	{
		Vector4 line = color ?? Cyan;
		var fill = new Vector4(line.X, line.Y, line.Z, GhostFill.W);
		Span<Vector3> v = stackalloc Vector3[8];
		for (int i = 0; i < 8; i++)
		{
			Vector3 p = centre;
			for (int a = 0; a < 3; a++)
			{
				float h = a == axis ? half : a == axis2 ? half2 : source.HalfOf(a);
				p += source.Axis(a) * (((i >> a) & 1) == 0 ? -h : h);
			}
			v[i] = V(p);
		}
		for (int e = 0; e < Edges.Length; e += 2)
		{
			lines.Add(new DebugLine(v[Edges[e]], v[Edges[e + 1]], line));
		}
		for (int q = 0; q < Faces.Length; q += 4)
		{
			fills.Add(new DebugTriangle(v[Faces[q]], v[Faces[q + 1]], v[Faces[q + 2]], fill));
			fills.Add(new DebugTriangle(v[Faces[q]], v[Faces[q + 2]], v[Faces[q + 3]], fill));
		}
	}

	internal static void AddLine(List<DebugLine> lines, Vector3 from, Vector3 to, Vector4 color) => lines.Add(new DebugLine(V(from), V(to), color));

	internal static Vector4 CyanColor => Cyan;

	internal static Vector4 AmberColor => Amber;

	internal static Vector4 GreyColor => Grey;

	// True while the lists are the Fill panel's ghosts (a gesture's Build or a Clear takes them over).
	internal static bool PanelOwned { get; private set; }

	// The Fill panel's ghosts replace the lists.
	internal static void Publish(List<DebugLine> lines, List<DebugTriangle> fills)
	{
		long start = System.Diagnostics.Stopwatch.GetTimestamp();
		_cache = new Cache(lines.ToArray(), fills.ToArray());
		PanelOwned = true;
		BuildMs = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
		D3DRenderer.Touch();
	}

	// at every return of StudioSession.BuildOverlays, after Studio refilled its lists.
	internal static void Overlays(StudioSession session)
	{
		if (_cache is not { } cache)
		{
			return;
		}
		try
		{
			long start = System.Diagnostics.Stopwatch.GetTimestamp();
			if (session._renderer is D3DRenderer renderer)
			{
				renderer.OverlayLines.AddRange(cache.Lines);
				renderer.OverlayFills.AddRange(cache.Fills);
			}
			AppendMsMax = Math.Max(AppendMsMax, System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds);
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "fill overlay not drawn, cleared", ex);
			_cache = null;
		}
	}

	// ---- ImGui (inside DrawGizmo's window) ----

	internal sealed record Handle(int Axis, int Sign, Vector2 Pixel);

	private static readonly List<Handle> _handles = new();

	private static object? _scaleTool;

	// The pixel where the gesture's chip sits, for the checks.
	internal static List<Handle> Handles => _handles;

	private static (string Id, Transform3 Key)? _boxKey;

	private readonly record struct Transform3(PlacementTransform T);

	private static OBox? _handleBox;

	private static long _boxTry;

	internal static void Draw(ViewportController controller)
	{
		_handles.Clear();
		if (_failed)
		{
			return;
		}
		try
		{
			if (GapFillGesture.Cur is { } s)
			{
				DrawGesture(controller, s);
			}
			else
			{
				DrawHandles(controller);
			}
		}
		catch (Exception ex)
		{
			_failed = true;
			StudioLog.Error(Part, "fill drawing off for this run", ex);
		}
	}

	private static void DrawGesture(ViewportController controller, GestureState s)
	{
		if (GapFillView.Of(controller) is not { } view)
		{
			return;
		}
		ImDrawListPtr dl = ImGui.GetWindowDrawList();
		uint amber = ImGui.ColorConvertFloat4ToU32(Amber);
		uint white = ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 1f));
		uint panel = ImGui.ColorConvertFloat4ToU32(new Vector4(0.106f, 0.110f, 0.122f, 0.95f));
		if (view.Project(s.FaceCentre + s.N * s.Dist) is { } now)
		{
			dl.AddCircleFilled(now, 6f, amber);
			dl.AddCircle(now, 6f, white, 0, 1.5f);
			DrawChip(dl, s, now + new Vector2(16f, -44f), panel, white, amber);
		}
	}

	private static void DrawChip(ImDrawListPtr dl, GestureState s, Vector2 at, uint panel, uint white, uint amber)
	{
		string head = GapFillGesture.ModeName(s.Mode) + " · " + GapFillGesture.Detail(s);
		float w = ImGui.CalcTextSize(head).X;
		float lineH = ImGui.GetTextLineHeight() + 2f;
		foreach (string warning in s.Warnings)
		{
			w = Math.Max(w, ImGui.CalcTextSize(warning).X);
		}
		float h = lineH * (1 + s.Warnings.Count) + 8f;
		dl.AddRectFilled(at, at + new Vector2(w + 16f, h), panel, 6f);
		dl.AddRect(at, at + new Vector2(w + 16f, h), s.Valid ? white : amber, 6f);
		dl.AddText(at + new Vector2(8f, 4f), white, head);
		for (int i = 0; i < s.Warnings.Count; i++)
		{
			dl.AddText(at + new Vector2(8f, 4f + lineH * (i + 1)), amber, s.Warnings[i]);
		}
	}

	// A handle on each camera-facing face of the one selected piece, with the Scale tool.
	private static void DrawHandles(ViewportController controller)
	{
		object? tool = controller.Tool;
		_scaleTool ??= tool == null ? null : Enum.Parse(tool.GetType(), "Scale");
		if (tool == null || !tool.Equals(_scaleTool))
		{
			_handleBox = null;
			return;
		}
		if (controller.Session is not { } session
			|| session.SelectedIds is not IReadOnlyList<string> { Count: 1 } ids
			|| RepeatSection.ControllerBusy(controller))
		{
			_handleBox = null;
			return;
		}
		if (HandleBox(session, ids[0]) is not { } box || GapFillView.Of(controller) is not { } view)
		{
			return;
		}
		Vector3 camera = view.CameraGame;
		Vector2? pointer = controller.PointerOverViewport is true
			&& controller.PointerPixels is Vector2 p ? p : null;
		bool gizmo = controller.GizmoHot is true;
		ImDrawListPtr dl = ImGui.GetWindowDrawList();
		uint white = ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 1f));
		uint amber = ImGui.ColorConvertFloat4ToU32(Amber);
		foreach (FaceInfo face in GapFillAdapters.Faces(box))
		{
			if (Vector3.Dot(camera - face.Centre, face.Normal) <= 0 || view.Project(face.Centre) is not { } px)
			{
				continue;
			}
			bool hot = !gizmo && pointer is { } at && Vector2.Distance(at, px) <= GrabPx;
			float radius = hot ? 7f : 5f;
			Vector4 axisColor = face.Axis == 0 ? new Vector4(0.90f, 0.25f, 0.25f, 1f) : face.Axis == 1 ? new Vector4(0.30f, 0.80f, 0.35f, 1f) : new Vector4(0.30f, 0.50f, 0.95f, 1f);
			dl.AddRectFilled(px - new Vector2(radius), px + new Vector2(radius), ImGui.ColorConvertFloat4ToU32(axisColor), 3f);
			dl.AddRect(px - new Vector2(radius), px + new Vector2(radius), hot ? amber : white, 3f, ImDrawFlags.None, 1.5f);
			if (hot)
			{
				for (int i = 0; i < 4; i++)
				{
					if (view.Project(face.Quad[i]) is { } a && view.Project(face.Quad[(i + 1) % 4]) is { } b)
					{
						dl.AddLine(a, b, amber, 2f);
					}
				}
			}
			_handles.Add(new Handle(face.Axis, face.Sign, px));
		}
	}

	// The selected piece's box, recomputed when its transform changed (and at most twice a second while its mesh
	// is not loaded).
	private static OBox? HandleBox(StudioSession session, string id)
	{
		if (session.Document is not EditorDocument document
			|| document.TryGetObject(id) is not { Deleted: false, Mesh: not null, CanEdit: true } item)
		{
			_boxKey = null;
			_handleBox = null;
			return null;
		}
		var key = (id, new Transform3(item.Transform));
		if (_boxKey is { } known && known.Equals(key) && _handleBox != null)
		{
			return _handleBox;
		}
		long now = Environment.TickCount64;
		if (_handleBox == null && now - _boxTry < 500 && _boxKey is { } last && last.Equals(key))
		{
			return null;
		}
		_boxTry = now;
		_boxKey = key;
		_handleBox = GapFill.EntryOf(session, id)?.Box;
		return _handleBox;
	}

	// The handle under a pixel, for the press.
	internal static Handle? HandleAt(Vector2 pixel)
	{
		Handle? best = null;
		float bestD = GrabPx;
		foreach (Handle h in _handles)
		{
			float d = Vector2.Distance(h.Pixel, pixel);
			if (d <= bestD)
			{
				bestD = d;
				best = h;
			}
		}
		return best;
	}
}
