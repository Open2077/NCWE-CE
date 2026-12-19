// SPDX-License-Identifier: GPL-3.0-only
// The calls Studio makes into the Repeat section.
// Show, from MainWindow.OnShowArrange: Repeat opened and armed instead of Arrange (the Edit menu item, the radial).
// Overlays, from StudioSession.BuildOverlays at every return: the ghosts and the linked groups' brackets appended to
// Studio's overlay lists.
// Key, from MainWindow.OnPreviewKeyDown: Enter places and Esc cancels while the ghosts show; F9 folds the Adjust panel
// or opens Repeat again.
// Each answers "not handled" on an error, so Studio's own code runs.
using System;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

internal static class RepeatHooks
{
	private const string Part = "repeat";

	// True when Repeat opened (Studio's OnShowArrange is skipped).
	public static bool Show(MainWindow window)
	{
		try
		{
			return RepeatSection.Show(window);
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "repeat not opened from the menu: Studio's Arrange opens", ex);
			return false;
		}
	}

	// Appends the Repeat, linked group and game volume overlays to Studio's lists.
	public static void Overlays(StudioSession session)
	{
		RepeatGhosts.Overlays(session);
		LinkedGroupViews.Overlays(session);
		GameVolumes.Overlays(session);
	}

	// True when the key was taken (e.Handled set).
	public static bool Key(MainWindow window, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs args)
	{
		try
		{
			Windows.System.VirtualKey key = args.Key;
			if (!RepeatSection.Armed && key != Windows.System.VirtualKey.F9)
			{
				return false;
			}
			if (!RepeatSection.Key(window, key, fromKeyboard: true))
			{
				return false;
			}
			args.Handled = true;
			return true;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "repeat key not handled: Studio's own key runs", ex);
			return false;
		}
	}
}
