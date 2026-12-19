// SPDX-License-Identifier: GPL-3.0-only
// The calls Studio makes into the gap fill gesture.
// Key: MainWindow.OnPreviewKeyDown, before the other guards. E starts the gesture while the pointer is over the 3D
// view and no text field has the focus; while it runs, Enter applies, Esc cancels, C, T and S pick the mode, Tab
// the next target.
// Pointer: ViewportController.OnPointerPressed, OnPointerMoved and OnPointerReleased. While the gesture runs the
// pointer slides the face, a left click applies, a right click cancels. With the Scale tool a press on a face
// handle starts it and the release applies.
// Draw: ViewportController.DrawGizmo, after the Repeat handles. Overlays: StudioSession.BuildOverlays.
// Each answers "not handled" on an error, so Studio's own code runs.
using System;
using System.Linq;
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;
using NCWE.Studio.Viewport;

namespace NCWE.Studio;

internal static class GapFillHooks
{
	private const string Part = "gap-fill";
	private static bool _taken, _dragging;

	// True when the key was taken (e.Handled set).
	public static bool Key(MainWindow window, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs args)
	{
		try
		{
			Windows.System.VirtualKey key = args.Key;
			bool active = GapFillGesture.Active;
			bool panelKey = !active && GapFillPanel.IsOpen && key is Windows.System.VirtualKey.Enter or Windows.System.VirtualKey.Escape;
			if ((!active && !panelKey && key != Windows.System.VirtualKey.E) || GapFillAdapters.CtrlHeld || GapFillAdapters.AltHeld)
			{
				return false;
			}
			if (args.KeyStatus is { } status && status.WasKeyDown is true && !active)
			{
				return false;
			}
			if (KeysBusy(window) || window._viewport is not { } controller)
			{
				return false;
			}
			bool taken = active ? Running(key)
				: panelKey ? GapFillPanel.Key(key)
				: Snapping.ShiftHeld ? OpenPanel(window)
				: Start(window, controller, key);
			if (taken)
			{
				args.Handled = true;
			}
			return taken;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "fill key not handled: Studio's own key runs", ex);
			GapFillGesture.Cancel(quiet: true);
			return false;
		}
	}

	private static bool Start(MainWindow window, ViewportController controller, Windows.System.VirtualKey key)
	{
		if (RepeatSection.Armed || controller.PointerOverViewport is not true
			|| window.Session is not { } session
			|| session.SelectedIds is not System.Collections.Generic.IReadOnlyList<string> { Count: > 0 })
		{
			return false;
		}
		Vector2? pixel = controller.PointerPixels;
		GapFillGesture.Begin(session, controller, pixel);
		return true;
	}

	// Shift+E: the Fill panel, with two pieces selected or a pair picked.
	private static bool OpenPanel(MainWindow window) =>
		window.Session is { } session && GapFillPanel.Open(session);

	private static bool Running(Windows.System.VirtualKey key)
	{
		switch (key)
		{
			case Windows.System.VirtualKey.Enter:
				GapFillGesture.Apply();
				return true;
			case Windows.System.VirtualKey.Escape:
				GapFillGesture.Cancel();
				return true;
			case Windows.System.VirtualKey.C:
				GapFillGesture.SetMode(FaceFillMode.Copy);
				return true;
			case Windows.System.VirtualKey.T:
				GapFillGesture.SetMode(FaceFillMode.Tile);
				return true;
			case Windows.System.VirtualKey.S:
				GapFillGesture.SetMode(FaceFillMode.Stretch);
				return true;
			case Windows.System.VirtualKey.Tab:
				GapFillGesture.NextTarget(Snapping.ShiftHeld ? -1 : 1);
				return true;
			case Windows.System.VirtualKey.E:
				return true;
			default:
				return false;
		}
	}

	// Studio's own exits of MainWindow.OnPreviewKeyDown: a focused text field (and the panels' sliders and number
	// boxes), Home, the VFX and animation editors, then the AI lock and a G/R/S modal.
	private static bool KeysBusy(MainWindow window)
	{
		if (window.IsTextInputFocused() is true
			|| window.HomeOpen is true
			|| window.VfxOpen is true
			|| window.AnimationOpen is true)
		{
			return true;
		}
		if (window is Window win && win.Content?.XamlRoot is { } root
			&& Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(root) is DependencyObject focused
			&& (focused is TextBox || focused is NumberBox || focused is Slider || Within<NumberBox>(focused)))
		{
			return true;
		}
		return window._viewport is { } viewport && RepeatSection.ControllerBusy(viewport);
	}

	private static bool Within<T>(DependencyObject? node) where T : class
	{
		while (node != null)
		{
			if (node is T)
			{
				return true;
			}
			node = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(node);
		}
		return false;
	}

	// Guard of ViewportController.OnPointerPressed (0), OnPointerMoved (1) and OnPointerReleased (2): true skips
	// Studio's handler.
	public static bool Pointer(ViewportController controller, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs args, int phase)
	{
		try
		{
			if (phase == 2 && _taken)
			{
				bool apply = _dragging && GapFillGesture.Active;
				_taken = _dragging = false;
				if (apply)
				{
					GapFillGesture.Apply();
				}
				return true;
			}
			if (GapFillPanel.Picking && phase == 0 && GapFillView.LeftPressed(controller, args)
				&& controller.Session is { } pickSession)
			{
				return GapFillPanel.PickFrom(pickSession);
			}
			if (GapFillGesture.Cur is { } s)
			{
				return Running(controller, args, phase, s);
			}
			if (phase == 0 && GapFillDraw.Handles.Count > 0 && !RepeatSection.ControllerBusy(controller) && GapFillView.LeftPressed(controller, args)
				&& controller.GizmoHot is not true
				&& GapFillView.Pixel(controller, args) is { } pixel && GapFillDraw.HandleAt(pixel) is { } handle
				&& controller.Session is { } session)
			{
				string face = (handle.Sign > 0 ? "+" : "-") + handle.Axis;
				if (GapFillGesture.Begin(session, controller, pixel, face, fromHandle: true))
				{
					_dragging = true;
					_taken = RepeatHandles.Capture(controller, args);
					return true;
				}
			}
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "fill pointer not handled", ex);
			GapFillGesture.Cancel(quiet: true);
			_taken = _dragging = false;
		}
		return false;
	}

	private static bool Running(ViewportController controller, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs args, int phase, GestureState s)
	{
		if (RepeatSection.ControllerBusy(controller))
		{
			GapFillGesture.Cancel();
			_taken = _dragging = false;
			return false;
		}
		if (s.Scripted)
		{
			return false;
		}
		s.Controller = controller;
		Vector2? pixel = GapFillView.Pixel(controller, args);
		if (phase == 1)
		{
			if (_dragging && !GapFillView.LeftPressed(controller, args))
			{
				GapFillGesture.Cancel();
				_taken = _dragging = false;
				return false;
			}
			if (pixel is { } at)
			{
				GapFillGesture.Move(at);
			}
			return _dragging;
		}
		if (phase != 0)
		{
			return false;
		}
		if (GapFillView.RightPressed(controller, args))
		{
			GapFillGesture.Cancel();
			return true;
		}
		if (GapFillView.LeftPressed(controller, args))
		{
			if (pixel is { } at)
			{
				GapFillGesture.Move(at);
			}
			if (!_dragging)
			{
				GapFillGesture.Apply();
			}
			_taken = RepeatHandles.Capture(controller, args);
			return true;
		}
		return false;
	}

	// ViewportController.DrawGizmo, inside Studio's overlay window.
	public static void Draw(ViewportController controller)
	{
		GapFillPanel.Ensure();
		GapFillDraw.Draw(controller);
	}

	// StudioSession.BuildOverlays, at every return.
	public static void Overlays(StudioSession session) => GapFillDraw.Overlays(session);
}
