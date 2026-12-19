// SPDX-License-Identifier: GPL-3.0-only
// What tells the light settings to look again, as events, never a poll.
// NCWE.Studio.StudioEvents: DocumentChanged(remote) (an edit, an undo, a redo, a collaboration edit),
// SelectionChanged, and NodesRead (a game light node read in full, raised on the read thread). Each queues one
// Changed on the UI thread per burst.
using System;
using System.Threading;
using NCWE.Core;
using NCWE.Render;

namespace NCWE.Studio;

internal static class LightEvents
{
	private const string Part = "lights";

	// The UI thread's context, taken at Attach (called on the UI thread).
	private static SynchronizationContext? _ui;

	private static int _queued;

	private static bool _attached;

	// Raised on the UI thread, once per burst of changes.
	internal static event Action? Changed;

	internal static void Attach()
	{
		if (_attached)
		{
			return;
		}
		_attached = true;
		_ui = SynchronizationContext.Current;
		if (_ui == null)
		{
			StudioLog.Warn(Part, "light settings attached off the UI thread: they will not follow changes");
		}
		StudioEvents.DocumentChanged += _ => Queue();
		StudioEvents.SelectionChanged += Queue;
		StudioEvents.NodesRead += Queue;
	}

	// Any thread: one Changed on the UI thread for the whole burst.
	internal static void Queue()
	{
		if (_ui == null || Interlocked.Exchange(ref _queued, 1) == 1)
		{
			return;
		}
		_ui.Post(Run, null);
	}

	private static void Run(object? state)
	{
		Interlocked.Exchange(ref _queued, 0);
		try
		{
			Changed?.Invoke();
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "light settings refresh failed", ex);
		}
	}
}
