// SPDX-License-Identifier: GPL-3.0-only
// The Outliner's active folder can be let go of.
// Studio keeps one "active folder" (StudioSession.ActiveFolder, new objects go into it), set by a
// plain click on a folder row. Only the small x of the "New objects go into ..." bar cleared it:
// clicking the folder again, clicking an object row, Esc or a click on the empty list did not, so
// new objects kept landing in a folder clicked long before. Now:
// - MainWindow.ClickRow first calls Click: a plain click on the active folder clears it; a plain
//   click on an object row clears it too, then selects the object as before.
// - MainWindow.OnOutlinerKey first calls Key: Esc clears the active folder.
// - MainWindow() ends with Attach: a click on the Outliner's empty space clears it.
// Duplicates still go into their original's folder, as in Unreal; a collaborator's new objects go
// into the folder that collaborator chose.
using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

public static class OutlinerFix
{
	private const string Part = "outliner";
	// Called first in MainWindow.ClickRow(row, control, shift): true when the click was handled here.
	public static bool Click(MainWindow window, OutlinerRow row, bool control, bool shift)
	{
		try
		{
			if (control || shift || Session(window) is not { } session)
			{
				return false;
			}
			bool folder = row.IsFolder is true;
			bool obj = row.IsObject is true;
			string? id = row.Id;
			string? active = ActiveOf(session);
			if (active == null)
			{
				return false;
			}
			if (folder && id == active)
			{
				Clear(session, "the active folder clicked again");
				return true;
			}
			if (obj)
			{
				Clear(session, "an object row clicked");
			}
			return false;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "folder click not handled", ex);
			return false;
		}
	}

	// Called first in MainWindow.OnOutlinerKey(sender, e): Esc lets go of the active folder.
	public static bool Key(MainWindow window, KeyRoutedEventArgs e)
	{
		try
		{
			if (e.Key != VirtualKey.Escape || Session(window) is not { } session || ActiveOf(session) == null)
			{
				return false;
			}
			Clear(session, "Esc");
			e.Handled = true;
			return true;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "Esc not handled", ex);
			return false;
		}
	}

	// Called at the end of MainWindow(): a click on the Outliner's empty space lets go of the folder.
	public static void Attach(MainWindow window)
	{
		ReadyState.Attach(window);
		ViewportMenus.Attach(window);
		RepeatSection.Attach(window);
		LinkedGroupViews.Attach(window);
		try
		{
			if (window.OutlinerList is not ListView list)
			{
				StudioLog.Warn(Part, "MainWindow.OutlinerList not found: no click on empty space");
				return;
			}
			list.AddHandler(UIElement.TappedEvent, new TappedEventHandler((_, e) => OnListTapped(window, list, e)), handledEventsToo: true);
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "Outliner not wired", ex);
		}
	}

	private static void OnListTapped(MainWindow window, ListView list, TappedRoutedEventArgs e)
	{
		try
		{
			if (OnRow(e.OriginalSource as DependencyObject, list) || Session(window) is not { } session || ActiveOf(session) == null)
			{
				return;
			}
			Clear(session, "a click on the Outliner's empty space");
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "empty-space click not handled", ex);
		}
	}

	// True when the tap landed inside a row: an element up the tree, below the list, carries an
	// OutlinerRow in its Tag (the row template's root does).
	private static bool OnRow(DependencyObject? node, ListView list)
	{
		return node != null && node != list
			&& ((node as FrameworkElement)?.Tag?.GetType().Name == "OutlinerRow" || node is ListViewItem || OnRow(VisualTreeHelper.GetParent(node), list));
	}

	private static StudioSession? Session(MainWindow window)
	{
		return window.Session;
	}

	private static string? ActiveOf(StudioSession session)
	{
		return session.ActiveFolder;
	}

	// As MainWindow.OnClearActiveFolder: no active folder, and the Outliner redraws.
	private static void Clear(StudioSession session, string why)
	{
		session.ActiveFolder = null;
		session.OutlinerVersion++;
		StudioLog.Info(Part, $"active folder let go: {why}");
	}
}
