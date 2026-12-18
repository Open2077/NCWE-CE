// SPDX-License-Identifier: GPL-3.0-only
// The handles on the light in the 3D view.
// Studio's calls: ViewportController.DrawGizmo calls Draw before its ImGui.End, inside Studio's overlay window
// (Dear ImGui over the D3D11 swap chain: no render pass of ours), and the 3D view's three pointer handlers ask Pointer
// first (phase 0 pressed, 1 moved, 2 released); true means a handle took the event and Studio's handler returns.
// Handles on the first selected project light, drawn without depth so a handle behind a wall can still be grabbed:
// - every light: its reach (a ring facing the camera, dashed) with the radius handle, and the source ring;
// - a spot: the cone's end at its radius, the outer ring and its handle, the inner ring dashed and its handle, the
//   radius handle at the tip of the axis;
// - a capsule (area, ALS_Capsule): the tube along the light's local X with a length handle at its end.
// A drag scales the value by how far the pointer moved from the light's centre on screen (Shift: a tenth of that),
// previews through LightSection (drafts: the Inspector's rows and diagrams follow) and writes once on release. With
// several lights selected, the drag scales each light by the same factor. Esc during a drag gives the value back.
// The chip next to the dragged handle says the field and its value; the hint line names the handles.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Numerics;
using ImGuiNET;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Viewport;

namespace NCWE.Studio;

internal static class LightHandles
{
	private const string Part = "lights";
	private const float HitPixels = 8f;

	// A struct, and its label built only when the handle is hovered or dragged: a frame allocates nothing.
	private readonly record struct Spot(string Key, Vector2 Screen, Vector2 Centre, double Value);

	private static readonly List<Spot> Spots = new();

	private static Spot? _hover, _drag;

	private static Vector2 _pressAt;

	private static double _lastValue;

	private static bool _failed;

	// Called inside Studio's overlay window, before its ImGui.End.
	public static void Draw(ViewportController controller)
	{
		if (_failed)
		{
			return;
		}
		try
		{
			Spots.Clear();
			if (!LightSection.Shown)
			{
				return;
			}
			ScenePlacement? light = LightSection.Primary;
			if (light?.ElementProperties is not { Kind: ElementKind.Light } props || light.Element == null || !light.CanEdit || light.Deleted)
			{
				return;
			}
			props = LightDraft.Of(light.Id) ?? props;
			Vector2 viewport = controller.ViewportPixels;
			bool relative = controller.Renderer.CameraRelative;
			CameraFrame frame = controller.Session.Camera.GetFrame(viewport.X / viewport.Y, relative);
			DrawFor(light, props, frame, viewport);
		}
		catch (Exception ex)
		{
			// Once: a failure here would otherwise log at every frame.
			_failed = true;
			StudioLog.Error(Part, "3D view handles off for this run", ex);
		}
	}

	private static void DrawFor(ScenePlacement light, ElementProperties p, CameraFrame frame, Vector2 viewport)
	{
		ImDrawListPtr dl = ImGui.GetWindowDrawList();
		LightCarrier c = LightStore.Peek(p);
		PlacementTransform t = light.Transform;
		Vector3 pos = t.Position;
		// The camera's right and up in game space, from the view matrix (view space: X right, Y up).
		Matrix4x4.Invert(frame.View, out Matrix4x4 inv);
		Vector3 right = Coordinates.ViewToGame(Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitX, inv)));
		Vector3 up = Coordinates.ViewToGame(Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitY, inv)));
		Vector2? centre = Project(pos, frame, viewport);
		if (centre is not { } cs)
		{
			return;
		}
		uint line = Colour(0.88f, 0.9f, 0.92f, 0.85f), reach = Colour(0.35f, 0.59f, 0.87f, 0.95f), amber = Colour(0.91f, 0.72f, 0.38f, 1f);
		string type = LightStore.Text(p, c, "type");
		double radius = p.Radius, source = LightStore.Number(p, c, "sourceRadius");
		if (type == "LT_Spot")
		{
			Vector3 axis = Vector3.Normalize(Vector3.Transform(Vector3.UnitY, t.Rotation));
			// A direction across the axis that faces the camera's right, for the rings' handles.
			Vector3 across = Vector3.Normalize(right - Vector3.Dot(right, axis) * axis);
			if (float.IsNaN(across.X))
			{
				across = Vector3.Normalize(Vector3.Cross(axis, up));
			}
			Vector3 side = Vector3.Cross(axis, across);
			float len = (float)radius;
			Vector3 end = pos + axis * len;
			float ro = len * MathF.Tan(MathF.Min(p.OuterAngle, 170f) * MathF.PI / 360f), ri = len * MathF.Tan(MathF.Min(p.InnerAngle, 170f) * MathF.PI / 360f);
			Ring(dl, end, across, side, ro, frame, viewport, line, dashed: false);
			Ring(dl, end, across, side, ri, frame, viewport, line, dashed: true);
			Segment(dl, pos, pos + axis * len + across * ro, frame, viewport, line);
			Segment(dl, pos, pos + axis * len - across * ro, frame, viewport, line);
			Segment(dl, pos, end, frame, viewport, reach, dashed: true);
			Add(dl, "outerAngle", end + across * ro, Project(end, frame, viewport) ?? cs, p.OuterAngle, frame, viewport);
			Add(dl, "innerAngle", end - across * ri, Project(end, frame, viewport) ?? cs, p.InnerAngle, frame, viewport);
			Add(dl, "radius", end, cs, radius, frame, viewport);
		}
		else
		{
			float half = type == "LT_Area" && LightStore.Text(p, c, "areaShape") == "ALS_Capsule" ? (float)LightStore.Number(p, c, "capsuleLength") / 2 : 0;
			Ring(dl, pos, right, up, (float)radius + half, frame, viewport, reach, dashed: true);
			Add(dl, "radius", pos + right * ((float)radius + half), cs, radius, frame, viewport);
			if (half > 0)
			{
				Vector3 axis = Vector3.Normalize(Vector3.Transform(Vector3.UnitX, t.Rotation));
				Segment(dl, pos - axis * half, pos + axis * half, frame, viewport, amber, thickness: 3f);
				Add(dl, "capsuleLength", pos + axis * half, cs, half * 2, frame, viewport);
			}
		}
		// The source ring: at least 10 px on screen, so it can be grabbed; its handle scales the source radius.
		float px = PixelsPerMetre(pos, right, frame, viewport);
		float shown = MathF.Max((float)source, px > 0 ? 10f / px : (float)source);
		Ring(dl, pos, right, up, shown, frame, viewport, amber, dashed: false);
		Add(dl, "sourceRadius", pos - right * shown, cs, source, frame, viewport);
		// The hint line, at the bottom left of the view (above Studio's status line).
		string hint = type == "LT_Spot"
			? L.T("Drag a handle: outer and inner cone, radius at the tip, the small ring: source radius · Shift fine · Esc cancels")
			: L.T("Drag the ring's handle: radius · the small ring: source radius · Shift fine · Esc cancels");
		Chip(dl, new Vector2(14, viewport.Y - 30), hint, Colour(0.85f, 0.86f, 0.88f, 1f));
	}

	// The chip's text, built again only when its handle, value or drag state changes.
	private static string? _labelKey, _labelText;

	private static double _labelValue;

	private static bool _labelActive;

	private static string Label(string key, double value, bool active)
	{
		if (key != _labelKey || value != _labelValue || active != _labelActive || _labelText == null)
		{
			string text = key switch
			{
				"outerAngle" => L.F("Outer {0}°", value.ToString("0", L.Culture)),
				"innerAngle" => L.F("Inner {0}°", value.ToString("0", L.Culture)),
				"capsuleLength" => L.F("Length {0} m", value.ToString("0.00", L.Culture)),
				"sourceRadius" => L.F("Source radius {0} m", value.ToString("0.00", L.Culture)),
				_ => L.F("Radius {0} m", value.ToString("0.00", L.Culture)),
			};
			(_labelKey, _labelValue, _labelActive, _labelText) = (key, value, active, active ? text + L.T(" · Shift fine") : text);
		}
		return _labelText;
	}

	private static void Add(ImDrawListPtr dl, string key, Vector3 at, Vector2 centre, double value, CameraFrame frame, Vector2 viewport)
	{
		if (Project(at, frame, viewport) is not { } s)
		{
			return;
		}
		// Too small to grab: a handle that would sit on the centre is left out.
		if (key != "sourceRadius" && Vector2.Distance(s, centre) < 12f && key != "radius")
		{
			return;
		}
		Spots.Add(new Spot(key, s, centre, value));
		bool active = _drag?.Key == key, hover = _hover?.Key == key && _drag == null;
		float r = active ? 7f : hover ? 7f : 5.5f;
		dl.AddCircleFilled(s, r + 2.5f, Colour(0f, 0f, 0f, 0.6f));
		dl.AddCircleFilled(s, r, active ? Colour(0.45f, 0.66f, 0.9f, 1f) : Colour(1f, 1f, 1f, 1f));
		if (active)
		{
			dl.AddCircle(s, r + 5f, Colour(0.45f, 0.66f, 0.9f, 1f), 24, 1.5f);
		}
		if (active || hover)
		{
			Chip(dl, s + new Vector2(14, -26), Label(key, value, active), Colour(1f, 1f, 1f, 1f));
		}
	}

	private static void Chip(ImDrawListPtr dl, Vector2 at, string text, uint ink)
	{
		Vector2 size = ImGui.CalcTextSize(text);
		dl.AddRectFilled(at - new Vector2(6, 4), at + size + new Vector2(6, 4), Colour(0.09f, 0.094f, 0.106f, 0.92f), 4f);
		dl.AddText(at, ink, text);
	}

	private static void Ring(ImDrawListPtr dl, Vector3 centre, Vector3 a, Vector3 b, float radius, CameraFrame frame, Vector2 viewport, uint colour, bool dashed)
	{
		const int n = 64;
		Vector2? last = null;
		for (int i = 0; i <= n; i++)
		{
			float t = i * MathF.Tau / n;
			Vector2? s = Project(centre + (a * MathF.Cos(t) + b * MathF.Sin(t)) * radius, frame, viewport);
			if (s != null && last != null && (!dashed || i % 2 == 0))
			{
				dl.AddLine(last.Value, s.Value, colour, 1.4f);
			}
			last = s;
		}
	}

	private static void Segment(ImDrawListPtr dl, Vector3 a, Vector3 b, CameraFrame frame, Vector2 viewport, uint colour, bool dashed = false, float thickness = 1.4f)
	{
		if (Project(a, frame, viewport) is not { } sa || Project(b, frame, viewport) is not { } sb)
		{
			return;
		}
		if (!dashed)
		{
			dl.AddLine(sa, sb, colour, thickness);
			return;
		}
		for (int i = 0; i < 16; i += 2)
		{
			dl.AddLine(Vector2.Lerp(sa, sb, i / 16f), Vector2.Lerp(sa, sb, (i + 1) / 16f), colour, thickness);
		}
	}

	private static float PixelsPerMetre(Vector3 at, Vector3 right, CameraFrame frame, Vector2 viewport) =>
		Project(at, frame, viewport) is { } a && Project(at + right, frame, viewport) is { } b ? Vector2.Distance(a, b) : 0f;

	// Studio's own projection (StudioSession.Project, 1.0.0): game point to viewport pixels, null behind the camera.
	private static Vector2? Project(Vector3 game, CameraFrame frame, Vector2 viewport)
	{
		Vector4 v = Vector4.Transform(new Vector4(Coordinates.GameToView(game) - frame.Origin, 1f), frame.ViewProjection);
		if (v.W <= 0.0001f)
		{
			return null;
		}
		return new Vector2((v.X / v.W * 0.5f + 0.5f) * viewport.X, (0.5f - v.Y / v.W * 0.5f) * viewport.Y);
	}

	private static uint Colour(float r, float g, float b, float a) => ImGui.ColorConvertFloat4ToU32(new Vector4(r, g, b, a));

	// ---- Pointer (called by the 3D view's pointer handlers): phase 0 pressed, 1 moved, 2 released ----

	public static bool Pointer(ViewportController controller, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs args, int phase)
	{
		if (_failed || args is not PointerRoutedEventArgs e)
		{
			return false;
		}
		try
		{
			if (e.OriginalSource is not UIElement panel)
			{
				return false;
			}
			var dip = LightUi.PositionIn(e, panel);
			var px = (Vector2)controller.ToPixels(dip)!;
			switch (phase)
			{
				case 0:
					if (Hit(px) is not { } hit)
					{
						return false;
					}
					_drag = hit;
					_pressAt = px;
					_lastValue = hit.Value;
					panel.CapturePointer(e.Pointer);
					e.Handled = true;
					return true;
				case 1:
					if (_drag == null)
					{
						_hover = Hit(px);
						return false;
					}
					if (LightUi.KeyDown(Windows.System.VirtualKey.Escape))
					{
						Cancel();
						e.Handled = true;
						return true;
					}
					_lastValue = ValueAt(_drag.Value, px);
					LightSection.HandleEdit(_drag.Value.Key, _lastValue, false);
					e.Handled = true;
					return true;
				default:
					if (_drag == null)
					{
						return false;
					}
					Spot done = _drag.Value;
					_drag = null;
					panel.ReleasePointerCapture(e.Pointer);
					LightSection.HandleEdit(done.Key, ValueAt(done, px), true);
					e.Handled = true;
					return true;
			}
		}
		catch (Exception ex)
		{
			_drag = null;
			StudioLog.Error(Part, "3D view handle drag failed", ex);
			return false;
		}
	}

	// For the checks: the handles drawn last frame, and a drag simulated by a pixel move from a handle (steps, then the
	// release), through the same path as the pointer.
	internal static System.Text.Json.Nodes.JsonArray Describe() =>
		new(Spots.Select(s => (System.Text.Json.Nodes.JsonNode?)new System.Text.Json.Nodes.JsonObject
		{
			["key"] = s.Key, ["x"] = Math.Round(s.Screen.X, 1), ["y"] = Math.Round(s.Screen.Y, 1), ["value"] = Math.Round(s.Value, 3),
		}).ToArray());

	internal static double? SimulateDrag(string key, float dx, float dy, int steps)
	{
		int at = Spots.FindIndex(x => x.Key == key);
		if (at < 0)
		{
			return null;
		}
		Spot s = Spots[at];
		_drag = s;
		_pressAt = s.Screen;
		double v = s.Value;
		for (int i = 1; i <= steps; i++)
		{
			v = ValueAt(s, s.Screen + new Vector2(dx, dy) * i / steps);
			LightSection.HandleEdit(key, v, i == steps);
		}
		_drag = null;
		return v;
	}

	private static void Cancel()
	{
		if (_drag != null)
		{
			LightSection.HandleEdit(_drag.Value.Key, _drag.Value.Value, true);
			_drag = null;
		}
	}

	private static Spot? Hit(Vector2 px)
	{
		Spot? best = null;
		float bestDistance = HitPixels;
		foreach (Spot s in Spots)
		{
			float d = Vector2.Distance(s.Screen, px);
			if (d <= bestDistance)
			{
				best = s;
				bestDistance = d;
			}
		}
		return best;
	}

	// The handle's value from the pointer: scaled by the distance to the light's centre on screen (an angle by its
	// tangent), Shift: a tenth of the move.
	private static double ValueAt(Spot s, Vector2 px)
	{
		bool fine = LightUi.KeyDown(Windows.System.VirtualKey.Shift);
		Vector2 at = fine ? s.Screen + (px - _pressAt) * 0.1f : s.Screen + (px - _pressAt);
		float d0 = Vector2.Distance(s.Screen, s.Centre), d1 = Vector2.Distance(at, s.Centre);
		if (d0 < 1f)
		{
			return s.Value;
		}
		double ratio = d1 / d0;
		LightField f = LightStore.Field(s.Key);
		double v = s.Key is "outerAngle" or "innerAngle"
			? Math.Atan(Math.Tan(s.Value * Math.PI / 360) * ratio) * 360 / Math.PI
			: s.Value * ratio;
		v = Math.Clamp(v, f.Min, f.Max);
		return s.Key is "outerAngle" or "innerAngle" ? Math.Round(v) : Math.Round(v, 2);
	}
}
