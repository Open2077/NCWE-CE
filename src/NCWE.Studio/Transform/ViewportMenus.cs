// SPDX-License-Identifier: GPL-3.0-only
// The selection's menu in the 3D view (Studio has it only in the
// Outliner), and M to move it to a folder, as in Blender.
// - A right press starts the camera look and its release stops it, so a plain right click did
//   nothing. Pointer (called first in ViewportController.OnPointerPressed and OnPointerReleased) now
//   opens the Outliner's own ObjectMenu at the pointer when the right button is released within
//   4 px and 300 ms, with a project object selected. Held or dragged, it stays the look.
// - Key (called first in MainWindow.OnPreviewKeyDown): the action MoveToFolder (key M by default,
// The menus are Studio's own (ObjectMenu, MoveMenu): same entries, same undo steps.
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;
using NCWE.Studio.Viewport;

namespace NCWE.Studio;

internal static class ViewportMenus
{
	private const string Part = "viewport-menus";

	public const string MoveAction = "MoveToFolder";

	private static WeakReference<MainWindow>? _main;

	private static Windows.Foundation.Point _pressAt;

	private static long _pressTick = -1;

	// The main window, for the code that has no other path to it.
	internal static MainWindow? Main => _main != null && _main.TryGetTarget(out MainWindow? main) ? main : null;

	// From OutlinerFix.Attach, at the end of MainWindow's constructor.
	public static void Attach(MainWindow window) => _main = new WeakReference<MainWindow>(window);

	private static bool _pickTaken;

	// The capture of a taken press was lost (released over another control): nothing is left waiting for it.
	internal static void ResetPick() => _pickTaken = false;

	// Guard of ViewportController.OnPointerPressed (phase 0) and OnPointerReleased (phase 2): true skips
	// click is read and never taken, so the look starts and stops as before.
	public static bool Pointer(ViewportController controller, PointerRoutedEventArgs args, int phase)
	{
		try
		{
			if (phase == 2 && _pickTaken)
			{
				_pickTaken = false;
				return true;
			}
			// Studio first: the AI's lock and a G/R/S modal take every press (ViewportController.OnPointerPressed).
			if (RepeatSection.ControllerBusy(controller))
			{
				return false;
			}
			if (controller._panel is not UIElement panel)
			{
				return false;
			}
			Microsoft.UI.Input.PointerPoint point = args.GetCurrentPoint(panel);
			Microsoft.UI.Input.PointerPointProperties properties = point.Properties;
			Windows.Foundation.Point at = point.Position;
			if (phase == 0 && RepeatSection.Armed && RepeatModes.AddingPoints && properties.IsLeftButtonPressed
				&& RepeatModes.AddPointFrom(controller, at))
			{
				_pickTaken = RepeatHandles.Capture(controller, args);
				return true;
			}
			if (phase == 0 && RepeatSection.Armed && RepeatModes.Picking && properties.IsLeftButtonPressed
				&& RepeatModes.PickFrom(controller.Session))
			{
				_pickTaken = RepeatHandles.Capture(controller, args);
				return true;
			}
			if (phase == 0)
			{
				_pressTick = properties.IsRightButtonPressed ? Environment.TickCount64 : -1;
				_pressAt = at;
				return false;
			}
			if (phase == 2 && _pressTick >= 0 && properties.PointerUpdateKind == Microsoft.UI.Input.PointerUpdateKind.RightButtonReleased)
			{
				bool click = Environment.TickCount64 - _pressTick <= 300 && Math.Abs(at.X - _pressAt.X) <= 4 && Math.Abs(at.Y - _pressAt.Y) <= 4;
				_pressTick = -1;
				if (click && controller.Modal == null
					&& _main != null && _main.TryGetTarget(out MainWindow? main) && System.Threading.SynchronizationContext.Current is { } ui)
				{
					// After the release has stopped the look and shown the cursor again.
					ui.Post(_ => ShowObjectMenu(main), null);
				}
			}
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "right click not read", ex);
		}
		return false;
	}

	// Called first in MainWindow.OnPreviewKeyDown(sender, e): true when the key was MoveToFolder.
	public static bool Key(MainWindow window, KeyRoutedEventArgs e)
	{
		try
		{
			if (window.ActionFor(e.Key) != MoveAction
				|| window.IsTextInputFocused()
				|| window.HomeOpen
				|| window._viewport is not { } viewport
				|| viewport.Modal != null)
			{
				return false;
			}
			if (Selection(window) is not { } selection || selection.Ids.Count == 0)
			{
				return false;
			}
			MenuFlyoutSubItem list = MainWindow.MoveMenu(selection.Session, selection.Ids, Array.Empty<string>(), null);
			var flyout = new MenuFlyout();
			MenuFlyoutItemBase[] items = list.Items.ToArray();
			list.Items.Clear();
			foreach (MenuFlyoutItemBase item in items)
			{
				flyout.Items.Add(item);
			}
			Show(window, flyout);
			e.Handled = true;
			return true;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "move to folder menu not shown", ex);
			return false;
		}
	}

	internal sealed record Picked(StudioSession Session, List<string> Ids, OutlinerRow? Row);

	// The selected project objects, as the Outliner's menu takes them, with the primary's row. The Outliner builds
	// rows only for what it shows (MainWindow.UpdateOutliner): an object in a folded folder has none, and the menu
	// then never opened for it. Such an object gets its row as the Outliner's ObjectRow fills it for the menu:
	// MainWindow.Row(id) with its kind and name, read in StudioSession.OutlinerItems().
	internal static Picked? Selection(MainWindow window)
	{
		if (window.Session is not { } session)
		{
			StudioLog.Warn(Part, "right click: no session yet");
			return null;
		}
		IReadOnlyList<string> selected = session.SelectedIds;
		Dictionary<string, OutlinerRow> rows = window._rowCache;
		var missing = selected.Where(id => !rows.ContainsKey(id)).ToHashSet(StringComparer.Ordinal);
		if (missing.Count > 0)
		{
			foreach (StudioSession.OutlinerItem item in session.OutlinerItems().Where(i => missing.Contains(i.Id)))
			{
				OutlinerRow made = window.Row(item.Id);
				made.IsFolder = false;
				made.IsGroup = false;
				made.Kind = item.Kind;
				made.Name = item.Name;
			}
		}
		var ids = selected.Where(id => rows.ContainsKey(id)).ToList();
		string? primary = session.SelectedId;
		OutlinerRow? row = primary != null && rows.TryGetValue(primary, out OutlinerRow? p) ? p : ids.Count > 0 ? rows[ids[0]] : null;
		return new Picked(session, ids, row);
	}

	private static void ShowObjectMenu(MainWindow window)
	{
		try
		{
			if (Selection(window) is not { Row: { } row } selection || selection.Ids.Count == 0)
			{
				// No project object selected: nothing, or only the game's own objects.
				StudioLog.Info(Part, "right click: no menu, no project object is selected");
				return;
			}
			Show(window, window.ObjectMenu(selection.Session, row, selection.Ids));
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "selection menu not shown", ex);
		}
	}

	private static void Show(MainWindow window, MenuFlyout flyout)
	{
		if (window.ViewportArea is FrameworkElement area)
		{
			flyout.ShowAt(area, new FlyoutShowOptions { Position = window._lastViewportPoint });
		}
	}
}
