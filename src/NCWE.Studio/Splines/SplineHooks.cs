// SPDX-License-Identifier: GPL-3.0-only
// The calls Studio makes into the Spline tool.
// Attach, from MainWindow(), at its end: puts the tool's button in the tool column.
// Pointer, from ViewportController.OnPointerPressed (0), OnPointerMoved (1), OnPointerReleased (2), before the other guards:
//    true skips Studio's handler. Only while the Spline tool is on, never during the AI's lock or a G/R/S modal.
// Key, from MainWindow.OnPreviewKeyDown, before the other guards: true when the key was taken (e.Handled set). Only while
//    the tool is on and no text field has the focus.
// The drawing needs no hook of its own: ModalHooks.Draw calls SplineTool.Draw.
// Each answers "not handled" on an error, so Studio's own code runs.
using System;
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Viewport;

namespace NCWE.Studio;

internal static class SplineHooks
{
	// Puts the Spline tool's button in the tool column.
	public static void Attach(MainWindow window)
	{
		try
		{
			SplineTool.Attach(window);
		}
		catch (Exception ex)
		{
			StudioLog.Error(SplineTool.Part, "spline tool not attached: no Spline tool this run", ex);
		}
		// Studio's Snap toggle for the steps: its toolbar button mirrors the 3D view's Snap,
		// so its change event says each change; nothing reads it on frames.
		try
		{
			if (window.SnapButton is Microsoft.UI.Xaml.Controls.Primitives.ToggleButton snap)
			{
				Snapping.ToggleOn = snap.IsChecked == true;
				snap.RegisterPropertyChangedCallback(Microsoft.UI.Xaml.Controls.Primitives.ToggleButton.IsCheckedProperty, (_, _) => Snapping.ToggleOn = snap.IsChecked == true);
			}
			else
			{
				StudioLog.Warn("snap", "MainWindow.SnapButton not found: steps count as off unless Ctrl is held");
			}
		}
		catch (Exception ex)
		{
			StudioLog.Error("snap", "Snap toggle not followed", ex);
		}
		// The Decals and X-ray toggles under the Select tool.
		try
		{
			SelectionTools.Attach(window);
		}
		catch (Exception ex)
		{
			StudioLog.Error("selection", "Decals and X-ray toggles not attached", ex);
		}
		// The Local / World switch for the Transform panel and Distribution.
		try
		{
			SpaceMode.Attach(window);
		}
		catch (Exception ex)
		{
			StudioLog.Error("space", "Local / World switch not followed by the Transform panel and Distribution", ex);
		}
		// The texture-scale row under the Transform panel's Scale.
		try
		{
			TextureScaleRow.Attach(window);
		}
		catch (Exception ex)
		{
			StudioLog.Error("texture-scale-row", "texture-scale row not attached", ex);
		}
		// Studio's notes: the Box gesture, handles and the card.
		try
		{
			NoteHandles.Attach(window);
		}
		catch (Exception ex)
		{
			StudioLog.Error(NoteHandles.Part, "note handles not attached", ex);
		}
	}

	// Phase 0 pressed, 1 moved, 2 released.
	public static bool Pointer(ViewportController controller, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs args, int phase)
	{
		try
		{
			// Studio's selection rectangle: its key strip (SelectionTools.cs), on pointer events only.
			SelectionTools.Pointer(controller, phase);
			// Studio's notes (NoteHandles.cs) take the pointer while a Box note is drawn or a note is selected.
			bool notes = !SplineTool.Active && NoteHandles.Wants(controller);
			if ((!SplineTool.Active && !notes) || (phase == 0 && RepeatSection.ControllerBusy(controller)))
			{
				return false;
			}
			if (controller._panel is not UIElement panel)
			{
				return false;
			}
			Microsoft.UI.Input.PointerPoint point = args.GetCurrentPoint(panel);
			Microsoft.UI.Input.PointerPointProperties props = point.Properties;
			Vector2 pixel = controller.ToPixels(point.Position);
			bool left = props.IsLeftButtonPressed;
			bool right = props.IsRightButtonPressed is true;
			bool taken = notes ? NoteHandles.Pointer(controller, pixel, phase, left, right) : SplineTool.Pointer(controller, pixel, phase, left, right);
			if (taken && phase == 0)
			{
				RepeatHandles.Capture(controller, args);
			}
			return taken;
		}
		catch (Exception ex)
		{
			StudioLog.Error(SplineTool.Part, "spline pointer not handled: Studio's own runs", ex);
			return false;
		}
	}

	// True when the key was taken.
	public static bool Key(MainWindow window, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs args)
	{
		try
		{
			Windows.System.VirtualKey key = args.Key;
			// Esc, Enter and the digits while a Box note is drawn (NoteHandles.cs).
			if (NoteHandles.Key(key))
			{
				args.Handled = true;
				return true;
			}
			// X while the selection rectangle is drawn flips X-ray (SelectionTools.cs).
			if (key == Windows.System.VirtualKey.X && window._viewport is { } viewport && SelectionTools.Key(viewport, key))
			{
				args.Handled = true;
				return true;
			}
			if (!SplineTool.Active || KeysBusy(window))
			{
				return false;
			}
			if (!SplineTool.Key(key))
			{
				return false;
			}
			args.Handled = true;
			return true;
		}
		catch (Exception ex)
		{
			StudioLog.Error(SplineTool.Part, "spline key not handled: Studio's own runs", ex);
			return false;
		}
	}

	// Studio's own exits of OnPreviewKeyDown: a focused text field (and the panels' number boxes and sliders), Home,
	// the VFX and animation editors, the AI lock and a G/R/S modal.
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
			&& Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(root) is DependencyObject focused && Typing(focused))
		{
			return true;
		}
		return window._viewport is { } viewport && RepeatSection.ControllerBusy(viewport);
	}

	private static bool Typing(DependencyObject? node)
	{
		for (; node != null; node = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(node))
		{
			if (node is TextBox or NumberBox or Slider)
			{
				return true;
			}
		}
		return false;
	}
}
