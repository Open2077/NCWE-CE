// SPDX-License-Identifier: GPL-3.0-only
// The calls Studio makes into the key strip, the cage and the typed scale.
// Draw, from ViewportController.DrawGizmo, after the gap fill's draw: the selection cage, then the key strip and the amount.
// DrawModal, from ViewportController.DrawModal, first: Studio's axis lines and pivot dot as Studio draws them, and the key strip
//    and the amount instead of Studio's box at the bottom of the view.
//    C, during S on one axis, switches between scaling from the centre and from one side.
// Anchor, from ViewportController.UpdateModal, after ModalTransform.Update: from one side, the scaled preview moves along the
//    axis so the face opposite the pointer stays where it was (the selection's box, Cage.Corners). The choice stays
//    for the next S.
// Each answers "not handled" on an error, so Studio's own code runs.
using System;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using ImGuiNET;
using NCWE.Core;
using Windows.System;
using NCWE.Render;
using NCWE.Studio.Session;
using NCWE.Studio.Viewport;

namespace NCWE.Studio;

internal static class ModalHooks
{
	private const string Part = "modal";
	private static bool _drawFailed, _modalFailed;

	// The typed operation after S: '/' or '*', its digits, and the modal it belongs to.
	private static char? _op;

	private static string _digits = "";

	private static ModalTransform? _opModal;


	// Scaling from one side (C during S), and the side that moves: +1 the axis' positive side, -1 its negative.
	private static bool _fromSide;

	private static readonly int[] Sides = { 1, 1, 1 };

	// The matrix Studio previews, moved so the fixed face stays; unchanged from the centre or on an error.
	public static Matrix4x4 Anchor(Matrix4x4 m, ViewportController controller)
	{
		try
		{
			if (!_fromSide || controller.Modal is not ModalTransform modal
				|| modal.Kind != ModalKind.Scale
				|| controller.Session is not { } session
				|| Cage.Corners(session) is not { } corners || View(controller) is not { } view)
			{
				return m;
			}
			Vector3 pivot = modal.Start.Translation;
			// Every axis the scale changes (one, the two of a plane, or all three) keeps its face opposite the
			// pointer: one axis, a side; two, an edge; three, a corner. The axes are the modal's start frame,
			// where Studio scales.
			for (int i = 0; i < 3; i++)
			{
				if (modal.Axis >= 0 && (modal.Axis == i) == modal.Plane)
				{
					continue;
				}
				Vector3 d = modal.Direction(i);
				float lo = float.PositiveInfinity, hi = float.NegativeInfinity;
				foreach (Vector3 c in corners)
				{
					float t = Vector3.Dot(Coordinates.GameToView(c) - pivot, d);
					lo = MathF.Min(lo, t);
					hi = MathF.Max(hi, t);
				}
				// The side the pointer is on, along the axis as the screen shows it; 20 px of slack so it does
				// not flicker, and an axis seen end-on keeps its last side.
				if (modal.PivotOnScreen is { } ps && ModalTransform.Project(pivot - view.Frame.Origin + d, view.Frame.ViewProjection, view.Viewport) is { } pd
					&& (pd - ps).LengthSquared() > 4f)
				{
					float along = Vector2.Dot(modal.Pointer - ps, Vector2.Normalize(pd - ps));
					Sides[i] = along > 20f ? 1 : along < -20f ? -1 : Sides[i];
				}
				float fixedAt = Sides[i] > 0 ? lo : hi;
				m.Translation += d * (fixedAt * (1f - modal.Factor));
			}
			return m;
		}
		catch (Exception ex)
		{
			_fromSide = false;
			StudioLog.Error(Part, "scale from one side off: the scale goes from the centre", ex);
			return m;
		}
	}

	private static string SideText(ModalTransform modal) =>
		modal.Axis < 0 ? L.T("from a corner") : modal.Plane ? L.T("from an edge") : L.T("from one side");

	// The frame being drawn, and one projection delegate for every frame (no closure allocated per frame).
	private static CameraFrame _frameNow;

	private static Vector2 _viewportNow;

	private static readonly Func<Vector3, Vector2?> ProjectNow = p => Project(p, _frameNow, _viewportNow);

	// The selection cage, the key strip and the amount, in Studio's overlay window.
	public static void Draw(ViewportController controller)
	{
		if (_drawFailed)
		{
			return;
		}
		try
		{
			if (View(controller) is not { } view)
			{
				return;
			}
			Check(controller);
			GizmoAxes.SelfTest();
			ImDrawListPtr dl = ImGui.GetWindowDrawList();
			_frameNow = view.Frame;
			_viewportNow = view.Viewport;
			Func<Vector3, Vector2?> project = ProjectNow;
			Cage.Draw(controller, dl, view.Frame, view.Viewport, project);
			AssetsOverlay.Draw(controller, dl, project);
			SplineTool.Draw(controller, dl, view.Frame, view.Viewport, project);
			NoteHandles.Draw(controller, dl, view.Frame, view.Viewport);
			if (KeyStrip.Owner == "modal" && controller.Modal == null)
			{
				KeyStrip.Hide();
				_op = null;
				_opModal = null;
			}
			KeyStrip.Draw(dl, view.Viewport, project);
		}
		catch (Exception ex)
		{
			_drawFailed = true;
			StudioLog.Error(Part, "cage and key strip off for this run", ex);
		}
	}

	// True when drawn here (Studio's DrawModal is skipped).
	public static bool DrawModal(ViewportController controller, ImDrawListPtr draw, ModalTransform modal, CameraFrame frame, Matrix4x4 now)
	{
		if (_modalFailed)
		{
			return false;
		}
		try
		{
			Vector2 viewport = controller.ViewportPixels;
			Vector4[] colours = ViewportController.AxisColors;
			float[] sides = ViewportController.AxisSides;
			float[] reaches = ViewportController.AxisReaches;
			Matrix4x4 vp = frame.ViewProjection;
			Vector3 at = now.Translation - frame.Origin;
			uint shadow = KeyStrip.Colour(0f, 0f, 0f, 0.55f);
			// Studio's axis guides: the locked axis (or the plane's two), as long as they stay on screen.
			if (modal.Axis >= 0)
			{
				for (int i = 0; i < 3; i++)
				{
					if (i == modal.Axis == (modal.Plane && modal.Kind != ModalKind.Rotate))
					{
						continue;
					}
					Vector3 dir = modal.Direction(i);
					uint colour = ImGui.ColorConvertFloat4ToU32(colours[i]);
					foreach (float side in sides)
					{
						foreach (float reach in reaches)
						{
							if (ModalTransform.Project(at, vp, viewport) is { } a && ModalTransform.Project(at + dir * (reach * side), vp, viewport) is { } b)
							{
								draw.AddLine(a, b, shadow, 3.5f);
								draw.AddLine(a, b, colour, 1.6f);
								break;
							}
						}
					}
				}
			}
			Vector4 accent4 = modal.Axis >= 0 && (!modal.Plane || modal.Kind == ModalKind.Rotate) ? colours[modal.Axis] : new Vector4(1f, 0.78f, 0.18f, 1f);
			uint accent = ImGui.ColorConvertFloat4ToU32(accent4);
			if (ModalTransform.Project(at, vp, viewport) is { } pivot)
			{
				if (modal.Kind != ModalKind.Move && !modal.TypedValue.HasValue)
				{
					draw.AddLine(pivot, modal.Pointer, shadow, 3f);
					draw.AddLine(pivot, modal.Pointer, KeyStrip.Colour(1f, 1f, 1f, 0.75f), 1f);
				}
				draw.AddCircleFilled(pivot, 5.5f, shadow, 16);
				draw.AddCircleFilled(pivot, 4f, accent, 16);
			}
			Strip(controller, modal, accent, Coordinates.ViewToGame(now.Translation));
			return true;
		}
		catch (Exception ex)
		{
			_modalFailed = true;
			StudioLog.Error(Part, "key strip of G, R and S off for this run: Studio's own box shows", ex);
			return false;
		}
	}

	// The strip for a G, R or S modal: Studio's readout split in mode, detail and amount, and the keys of that kind.
	private static void Strip(ViewportController controller, ModalTransform modal, uint accent, Vector3 pivot)
	{
		string readout = controller._modalReadout ?? "";
		string[] parts = readout.Split(" · ");
		string mode = parts.Length > 0 && parts[0].Length > 0 ? parts[0] : modal.Kind.ToString();
		string detail = parts.Length > 2 ? parts[1] : "";
		string amount = parts.Length > 1 ? parts[^1] : "";
		// Most useful first: a narrow view drops the groups from the end, before Enter and Esc.
		// Studio's own rule for G, R, S: steps when the toggle differs from Ctrl. Ctrl comes second, so a narrow view
		// keeps it.
		bool steps = Snapping.StudioSnapOn;
		var keys = new System.Collections.Generic.List<(string, string)>
		{
			("X Y Z", modal.Kind == ModalKind.Scale ? L.T("axis, then all") : L.T("axis, then its own")),
			("Ctrl", steps ? L.T("no steps") : L.T("steps")),
		};
		if (modal.Kind == ModalKind.Scale)
		{
			keys.Add(("C", _fromSide ? L.T("from the centre") : SideText(modal)));
			detail = (detail.Length > 0 ? detail + " · " : "") + (_fromSide ? SideText(modal) : L.T("from the centre"));
		}
		keys.Add(("0-9", L.T("exact amount")));
		if (modal.Kind == ModalKind.Scale)
		{
			keys.Add(("/ *", L.T("divide, multiply")));
		}
		if (modal.Kind != ModalKind.Rotate)
		{
			keys.Add(("Shift+X", L.T("plane")));
		}
		keys.Add(("Shift", L.T("finer")));
		string step = modal.Kind switch
		{
			ModalKind.Rotate => Snapping.StepText(1, controller.RotateSnap),
			ModalKind.Scale => Snapping.StepText(2, 0.1f),
			_ => Snapping.StepText(0, controller.TranslateSnap),
		};
		detail = (detail.Length > 0 ? detail + " · " : "") + (steps ? L.F("step {0}", step) : L.T("no steps"));
		keys.Add((L.T("Enter"), L.T("keep")));
		keys.Add((L.T("Esc"), L.T("cancel")));
		KeyStrip.Show(mode, detail, keys.ToArray(), accent, "modal");
		string typed = _op is { } op && ReferenceEquals(_opModal, modal) ? op + _digits : modal.Typed;
		KeyStrip.Amount(amount, typed.Length > 0 ? L.F("typed: {0}", typed) : "", pivot);
	}

	private static string RotateSnap(ViewportController controller) =>
		controller.RotateSnap.ToString("0.#", L.Culture);

	// Key: true when the key was taken (Studio's ModalKey answers true without running).
	public static bool Key(ViewportController controller, VirtualKey key, bool shift)
	{
		try
		{
			if (controller.Modal is not ModalTransform modal)
			{
				return false;
			}
			if (!ReferenceEquals(_opModal, modal) || modal.Kind != ModalKind.Scale)
			{
				_op = null;
				_opModal = null;
			}
			if (modal.Kind != ModalKind.Scale)
			{
				return false;
			}
			if (key == VirtualKey.C)
			{
				_fromSide = !_fromSide;
				StudioLog.Info(Part, _fromSide ? "scale from one side" : "scale from the centre");
				return true;
			}
			char? c = Char(key, shift);
			if (c is '/' or '*')
			{
				_op = c;
				_opModal = modal;
				_digits = "";
				SetTyped(modal, "");
				return true;
			}
			if (_op == null)
			{
				return false;
			}
			if (key == VirtualKey.Back)
			{
				if (_digits.Length == 0)
				{
					_op = null;
				}
				else
				{
					_digits = _digits[..^1];
				}
				Apply(modal);
				return true;
			}
			if (c is { } ch && (char.IsAsciiDigit(ch) || ch is '.' or ','))
			{
				if (ch is '.' or ',' && _digits.Contains('.'))
				{
					return true;
				}
				_digits += ch == ',' ? '.' : ch;
				Apply(modal);
				return true;
			}
			// Enter, Esc, the axes and the other kinds stay Studio's; G or R ends the operation.
			if (key is VirtualKey.G or VirtualKey.R)
			{
				_op = null;
			}
			return false;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "typed scale key failed: Studio's own key runs", ex);
			_op = null;
			return false;
		}
	}

	private static void Apply(ModalTransform modal)
	{
		string value = "";
		if (_op is { } op && double.TryParse(_digits, NumberStyles.Float, CultureInfo.InvariantCulture, out double n) && n > 0)
		{
			value = (op == '/' ? 1 / n : n).ToString("0.######", CultureInfo.InvariantCulture);
		}
		SetTyped(modal, value);
	}

	private static void SetTyped(ModalTransform modal, string value)
	{
		modal.Typed = value;
	}

	// The character a key types with the keyboard's layout and Shift: the numeric keypad's / and * as well.
	private static char? Char(VirtualKey key, bool shift)
	{
		switch (key)
		{
			case VirtualKey.Divide:
				return '/';
			case VirtualKey.Multiply:
				return '*';
			case >= VirtualKey.NumberPad0 and <= VirtualKey.NumberPad9:
				return (char)('0' + (key - VirtualKey.NumberPad0));
			case VirtualKey.Decimal:
				return '.';
		}
		var state = new byte[256];
		if (shift)
		{
			state[0x10] = 0x80;
		}
		var buffer = new char[4];
		int n = ToUnicode((uint)key, 0, state, buffer, buffer.Length, 4);
		return n == 1 ? buffer[0] : null;
	}

	[DllImport("user32.dll")]
	private static extern int ToUnicode(uint virtualKey, uint scanCode, byte[] keyState, [Out, MarshalAs(UnmanagedType.LPArray)] char[] buffer, int size, uint flags);

	private static DateTime? _checkAt;

	private static bool _checkDone;

	// NCWE_MODAL_CHECK="<Move|Rotate|Scale>[,<keys>]": 8 s after an object is selected, Studio's modal starts
	// (simulated: the mouse does not move it) and the keys are typed through ModalKey, this hook included; the modal
	// stays open for a capture. Keys: digits, '.', '/', '*', 'x' 'y' 'z' for an axis, 'X' 'Y' 'Z' for the plane without it (Shift), 'c', '>' for the pointer.
	private static void Check(ViewportController controller)
	{
		if (_checkDone || Environment.GetEnvironmentVariable("NCWE_MODAL_CHECK") is not { Length: > 0 } check)
		{
			return;
		}
		Type ct = controller.GetType();
		StudioSession? session = controller.Session;
		if (session?.Selected == null)
		{
			return;
		}
		_checkAt ??= DateTime.UtcNow.AddSeconds(int.TryParse(Environment.GetEnvironmentVariable("NCWE_MODAL_CHECK_DELAY"), out int wait) ? wait : 8);
		if (DateTime.UtcNow < _checkAt)
		{
			return;
		}
		_checkDone = true;
		string[] parts = check.Split(',', 2);
		var kind = Enum.Parse<ModalKind>(parts[0]);
		bool begun = controller.BeginModal(kind, true) is true;
		foreach (char c in parts.Length > 1 ? parts[1] : "")
		{
			// '>' moves the simulated pointer 200 px right and 150 px up.
			if (c == '>')
			{
				controller.SimulateModalPointer(new Vector2(200, -150));
				continue;
			}
			VirtualKey vk = char.ToLowerInvariant(c) switch
			{
				'/' => VirtualKey.Divide,
				'*' => VirtualKey.Multiply,
				'.' => VirtualKey.Decimal,
				'x' => VirtualKey.X,
				'y' => VirtualKey.Y,
				'z' => VirtualKey.Z,
				'c' => VirtualKey.C,
				_ => VirtualKey.NumberPad0 + (c - '0'),
			};
			controller.ModalKey(vk, char.IsUpper(c));
		}
		var modal = controller.Modal;
		// One frame later the preview holds the anchored transform.
		RenderMenu.Later(() =>
		{
			object? preview = session.Preview;
			string before = session.Selected is ScenePlacement sel ? $"{sel.Transform.Position} scale {sel.Transform.Scale}" : "?";
			string after = preview is PlacementTransform t ? $"{t.Position} scale {t.Scale}" : "none";
			StudioLog.Info(Part, $"modal check ready: {kind} begun {begun}, typed “{modal?.Typed}”, op “{_op}{_digits}”, axis {modal?.Axis}, from one side {_fromSide} (sides {string.Join(' ', Sides)}), object {before}, preview {after}");
		}, TimeSpan.FromSeconds(1));
	}

	// The camera this frame, as the Repeat handles read it.
	private static (CameraFrame Frame, Vector2 Viewport)? View(ViewportController controller)
	{
		StudioSession s = controller.Session;
		Vector2 viewport = controller.ViewportPixels;
		if (viewport.X <= 0)
		{
			return null;
		}
		bool relative = controller.Renderer.CameraRelative;
		SceneCamera camera = s.Camera;
		CameraFrame frame = camera.GetFrame(viewport.X / viewport.Y, relative);
		return (frame, viewport);
	}

	private static Vector2? Project(Vector3 game, CameraFrame frame, Vector2 viewport)
	{
		Vector4 v = Vector4.Transform(new Vector4(Coordinates.GameToView(game) - frame.Origin, 1f), frame.ViewProjection);
		if (v.W <= 0.0001f)
		{
			return null;
		}
		return new Vector2((v.X / v.W * 0.5f + 0.5f) * viewport.X, (0.5f - v.Y / v.W * 0.5f) * viewport.Y);
	}
}
