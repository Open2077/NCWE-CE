// SPDX-License-Identifier: GPL-3.0-only
// The frame-rate limit of the render menu.
// Studio draws one frame per screen refresh (CompositionTarget.Rendering, Present with vsync): 165 a
// second on a 165 Hz screen, even when nothing moves. ViewportController.OnRendering
// returns at once when Skip() answers true, so a skipped tick costs nothing but this test.
// - Limit: frames are due every 1/limit s. A tick renders when it reaches the due time minus half a
//   tick, then the due time moves on by one period, so the mean rate is the limit, not a divisor of
//   the screen's rate. A due time left far behind (a stall) restarts from now.
// - Background: while the window is hidden or minimised, Pause draws nothing, Ten draws 10 a second,
//   Same keeps the limit. A window only out of focus is not in the background: the user may watch
//   Studio while an agent drives it from another window.
// - Hold: work that needs frames while the window is in the background (a wait for the scene to be ready, a
//   screenshot, a camera move) takes a hold; while any hold is open, a hidden window draws as if shown. The holds
//   are counted, with no timer: disposing the last one gives the background rate back.
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using NCWE.Core;
using NCWE.Render;

namespace NCWE.Studio;

public enum BackgroundRate { Pause, Ten, Same }

public static class FramePacer
{
	public static bool LimitOn { get; set; } = true;

	public static int LimitFps { get; set; } = 60;

	public static BackgroundRate Background { get; set; } = BackgroundRate.Pause;

	// Run at each tick until it answers true: the menu's start, once the 3D view exists.
	public static Func<bool>? Startup { get; set; }

	// Studio's main window: hidden or minimised is the background.
	public static IntPtr Window { get; set; }

	// The window is minimised or hidden: set by Windows' minimise events for Studio's window (a WinEvent hook, called
	// on the UI thread) and by the window's VisibilityChanged. WinUI raises VisibilityChanged on minimise but not on
	// restore, so the restore comes from the hook.
	private static bool _hidden;

	// The first frame drawn after the window came back is logged once.
	private static bool _resumeLogged = true;

	private delegate void WinEventProc(IntPtr hook, uint eventType, IntPtr window, int objectId, int childId, uint thread, uint time);

	// Kept alive for as long as the hook: Windows calls it.
	private static WinEventProc? _onMinimise;

	private const uint MinimiseStart = 0x0016, MinimiseEnd = 0x0017, OutOfContext = 0x0000;

	[DllImport("user32.dll")]
	private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr module, WinEventProc callback, uint process, uint thread, uint flags);

	[DllImport("user32.dll")]
	private static extern bool IsIconic(IntPtr window);

	// Raised at each tick that draws, before Studio's frame: a part that follows the view (ViewGizmo.cs) reads
	// it here instead of a compositor subscription of its own. A listener must not throw.
	public static event Action? FrameDrawn;

	private static bool _listenerFailed;

	// Follows the window's visibility from now on.
	public static void Watch(Microsoft.UI.Xaml.Window window)
	{
		_hidden = !window.Visible || (Window != IntPtr.Zero && IsIconic(Window));
		window.VisibilityChanged += (_, e) => SetHidden(!e.Visible, "visibility");
		_onMinimise = (_, eventType, hwnd, objectId, _, _, _) =>
		{
			if (hwnd == Window && objectId == 0)
			{
				SetHidden(eventType == MinimiseStart, "minimise");
			}
		};
		if (SetWinEventHook(MinimiseStart, MinimiseEnd, IntPtr.Zero, _onMinimise, (uint)Environment.ProcessId, 0, OutOfContext) == IntPtr.Zero)
		{
			NCWE.Core.StudioLog.Warn("menu", "minimise events not hooked: a restored window may stay paused until it is shown again");
		}
		if (int.TryParse(Environment.GetEnvironmentVariable("NCWE_FRAME_HOLD_CHECK"), out int seconds) && seconds > 0)
		{
			CheckHold(seconds);
		}
	}

	// NCWE_FRAME_HOLD_CHECK=<seconds>: the first time the window is hidden, wait 5 s (frames paused), then hold
	// it awake for that long; the release line counts the ticks and frames of the hold.
	private static void CheckHold(int seconds)
	{
		var ui = System.Threading.SynchronizationContext.Current;
		Action<bool>? onHidden = null;
		onHidden = hidden =>
		{
			if (!hidden)
			{
				return;
			}
			HiddenChanged -= onHidden;
			long pausedTicks = Ticks;
			System.Threading.Timer? later = null;
			later = new System.Threading.Timer(_ => ui?.Post(_ =>
			{
				later?.Dispose();
				NCWE.Core.StudioLog.Info("menu", $"frame hold check: {Ticks - pausedTicks} ticks in 5 s while hidden and paused");
				IDisposable hold = Hold("frame hold check");
				System.Threading.Timer? end = null;
				end = new System.Threading.Timer(_ => ui.Post(_ =>
				{
					end?.Dispose();
					hold.Dispose();
				}, null), null, seconds * 1000, System.Threading.Timeout.Infinite);
			}, null), null, 5000, System.Threading.Timeout.Infinite);
		};
		HiddenChanged += onHidden;
	}

	private static void SetHidden(bool hidden, string how)
	{
		if (hidden == _hidden)
		{
			return;
		}
		_hidden = hidden;
		_resumeLogged = hidden ? false : _resumeLogged;
		NCWE.Core.StudioLog.Info("menu", hidden ? $"window hidden ({how}): frames {Background}" : $"window shown ({how}): frames as in front");
		try
		{
			HiddenChanged?.Invoke(hidden);
		}
		catch (Exception ex)
		{
			NCWE.Core.StudioLog.Error("menu", "a listener of the window's visibility failed", ex);
		}
	}

	// The window is minimised or hidden, and its change: raised on the UI thread with the new value.
	public static bool Hidden => _hidden;

	public static event Action<bool>? HiddenChanged;

	// Open holds; read and changed on the UI thread only.
	private static int _holds;

	// Ticks and frames seen since the first hold opened while hidden: the release line tells whether the frame loop
	// still ticks in the background.
	private static long _holdTicks, _holdFrames;

	// Keeps a hidden window drawing as if shown until the returned object is disposed. Call it and dispose it on
	// the UI thread; disposing twice releases once.
	public static IDisposable Hold(string why)
	{
		if (_holds++ == 0)
		{
			_holdTicks = Ticks;
			_holdFrames = _drawn;
		}
		NCWE.Core.StudioLog.Debug("menu", $"frame hold taken: {why} ({_holds} open, window {(_hidden ? "hidden" : "shown")})");
		return new FrameHold(why);
	}

	private sealed class FrameHold : IDisposable
	{
		private readonly string _why;

		private bool _released;

		public FrameHold(string why) => _why = why;

		public void Dispose()
		{
			if (_released)
			{
				return;
			}
			_released = true;
			_holds = Math.Max(0, _holds - 1);
			NCWE.Core.StudioLog.Debug("menu", _holds > 0
				? $"frame hold released: {_why} ({_holds} open)"
				: $"frame hold released: {_why}, last one: {Ticks - _holdTicks} ticks and {_drawn - _holdFrames} frames during the holds, window {(_hidden ? $"hidden, back to {Background}" : "shown")}");
		}
	}

	// Frames drawn since the start.
	private static long _drawn;

	// Frames drawn in the last whole second, and the mean time between them (the menu's readout).
	public static int MeasuredFps { get; private set; }

	public static double MeasuredMs { get; private set; }

	private static readonly double TickSeconds = 1.0 / Stopwatch.Frequency;

	private static long _due, _lastTick, _windowStart;

	private static double _tick = 1.0 / 60.0;

	private static int _framesInWindow;

	private static bool _failed;

	// Ticks seen (each one a wake of Studio's frame loop), for the measurements (PollingGates.cs).
	public static long Ticks { get; private set; }

	// Called at the head of ViewportController.OnRendering. True: skip this tick.
	// It never throws: an exception escaping a CompositionTarget.Rendering handler ends the process
	// (stowed exception). On error it logs once and lets every frame draw.
	public static bool Skip()
	{
		if (_failed)
		{
			return false;
		}
		try
		{
			return SkipTick();
		}
		catch (Exception ex)
		{
			_failed = true;
			NCWE.Core.StudioLog.Error("menu", "frame pacer stopped: every frame draws from now on", ex);
			return false;
		}
	}

	private static bool SkipTick()
	{
		if (Startup is { } startup && startup())
		{
			Startup = null;
		}
		long now = Stopwatch.GetTimestamp();
		Ticks++;
		if (_lastTick != 0)
		{
			// The screen's tick, smoothed: the tolerance of half a tick below.
			_tick += (Math.Clamp((now - _lastTick) * TickSeconds, 0.002, 0.1) - _tick) * 0.1;
		}
		_lastTick = now;
		double period = _hidden && _holds == 0
			? Background switch { BackgroundRate.Pause => double.PositiveInfinity, BackgroundRate.Ten => 0.1, _ => LimitPeriod }
			: LimitPeriod;
		if (double.IsPositiveInfinity(period))
		{
			return true;
		}
		if (period > 0)
		{
			long periodTicks = (long)(period * Stopwatch.Frequency);
			long slack = (long)(_tick * 0.5 * Stopwatch.Frequency);
			if (now < _due - slack)
			{
				return true;
			}
			_due = now - _due > 2 * periodTicks ? now + periodTicks : _due + periodTicks;
		}
		Count(now);
		_drawn++;
		if (!_resumeLogged && !_hidden)
		{
			_resumeLogged = true;
			NCWE.Core.StudioLog.Info("menu", "frames drawn again after the window came back");
		}
		if (FrameDrawn != null && !_listenerFailed)
		{
			try
			{
				FrameDrawn();
			}
			catch (Exception ex)
			{
				_listenerFailed = true;
				NCWE.Core.StudioLog.Error("menu", "a frame listener failed: frame listeners stopped", ex);
			}
		}
		return false;
	}

	private static double LimitPeriod => LimitOn && LimitFps > 0 ? 1.0 / Math.Clamp(LimitFps, 10, 240) : 0;

	private static void Count(long now)
	{
		_framesInWindow++;
		double elapsed = (now - _windowStart) * TickSeconds;
		if (elapsed >= 1.0)
		{
			MeasuredFps = (int)Math.Round(_framesInWindow / elapsed);
			MeasuredMs = elapsed * 1000.0 / _framesInWindow;
			_framesInWindow = 0;
			_windowStart = now;
		}
	}
}
