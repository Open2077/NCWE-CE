// SPDX-License-Identifier: GPL-3.0-only
// One log for the parts of Studio that write to it (StudioLog).
// File: studio.log in the state folder (StudioState), next to exceptions.log. Each line carries
// the time, the level, the part, and the message (an exception with its type).
// A repeated message is written once a minute at most, with the number of repeats.
// The in-app console reads the last lines from memory: Snapshot for what is there,
// Written for each new line (raised on the writing thread: marshal to the UI thread).
// Debug lines (per sector, per item, per settings change) go to the file only, never to the console.
// A file over 8 MB at the first line of a run moves to studio.log.old, replacing the previous one.
// The repeat filter forgets a message a minute after it was last written (no unbounded memory).
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.IO;

namespace NCWE.Core;

public static class StudioLog
{
	public static string Path => StudioState.File("studio.log");

	private static readonly object Gate = new object();

	// Several Studios share this file: each line carries the writing process id.
	private static readonly int Pid = Environment.ProcessId;

	private static readonly ConcurrentDictionary<string, (long At, int Repeats)> Recent = new ConcurrentDictionary<string, (long, int)>();

	public readonly record struct Entry(DateTime At, string Level, string Part, string Message);

	// The last lines written, oldest first (the console's backlog).
	private const int Keep = 2000;

	private static readonly Queue<Entry> Lines = new();

	private static long _pruned;

	public static event Action<Entry>? Written;

	public static Entry[] Snapshot()
	{
		lock (Gate)
		{
			return Lines.ToArray();
		}
	}

	public static void Info(string part, string message)
	{
		Write("INF", part, message);
	}

	public static void Debug(string part, string message)
	{
		Write("DBG", part, message);
	}

	private static bool _rotated;

	private static void RotateOnce()
	{
		if (_rotated)
		{
			return;
		}
		_rotated = true;
		var file = new FileInfo(Path);
		if (file.Exists && file.Length > 8L * 1024 * 1024)
		{
			File.Move(Path, Path + ".old", overwrite: true);
		}
	}

	public static void Warn(string part, string message)
	{
		Write("WRN", part, message);
	}

	public static void Error(string part, string message, Exception? ex = null)
	{
		// A call made by reflection wraps the real failure: the inner one is the one that tells.
		ex = (ex as System.Reflection.TargetInvocationException)?.InnerException ?? ex;
		Write("ERR", part, ex == null ? message : $"{message}: {ex.GetType().Name}: {ex.Message} at {ex.TargetSite?.DeclaringType?.Name}.{ex.TargetSite?.Name}");
	}

	private static void Write(string level, string part, string message)
	{
		try
		{
			long now = Environment.TickCount64;
			string key = level + part + message;
			int repeats = 0;
			if (Recent.TryGetValue(key, out var last))
			{
				if (now - last.At < 60000)
				{
					Recent[key] = (last.At, last.Repeats + 1);
					return;
				}
				repeats = last.Repeats;
			}
			Recent[key] = (now, 0);
			if (now - _pruned > 60000)
			{
				_pruned = now;
				foreach (string stale in Recent.Where(r => now - r.Value.At > 60000).Select(r => r.Key).ToArray())
				{
					Recent.TryRemove(stale, out _);
				}
			}
			var entry = new Entry(DateTime.Now, level, part, message + (repeats > 0 ? $" (repeated {repeats} times)" : ""));
			string line = $"{entry.At:yyyy-MM-dd HH:mm:ss.fff} {Pid} {level} [{part}] {entry.Message}{Environment.NewLine}";
			lock (Gate)
			{
				Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
				RotateOnce();
				File.AppendAllText(Path, line);
				if (level == "DBG")
				{
					return;
				}
				Lines.Enqueue(entry);
				if (Lines.Count > Keep)
				{
					Lines.Dequeue();
				}
			}
			Written?.Invoke(entry);
		}
		catch (Exception)
		{
			// The log itself failing must never stop Studio.
		}
	}
}
