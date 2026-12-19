// SPDX-License-Identifier: GPL-3.0-only
// Studio's state folder (StudioSettings.StateDirectory): %LOCALAPPDATA%\NCWE, or the folder a copy was started with
// through --state-dir. A file kept there follows the copy, so a test Studio started with its own --state-dir
// keeps its own settings, caches and log.
// Names follow Studio's own: studio-<name>.json for a setting beside studio-settings.json, Cache\<Kind>-v<N> for
// what can be rebuilt, studio.log beside exceptions.log.
// Moved renames, once, a file a pre-release build wrote under a "local-patch-" name: the new name is
// absent and the old one exists, so it is moved, never copied, and no setting, layout or cache is lost.
using System;
using System.IO;
using System.Linq;

namespace NCWE.Core;

internal static class StudioState
{
	private const string Part = "state";

	// The prefix the pre-release builds gave their files, and the one that replaces it.
	private const string OldPrefix = "local-patch-", NewPrefix = "studio-";

	private static string? _folder;

	// StudioSettings.StateDirectory, set by Studio at the start of Main (HookSetup.InstallEarly).
	internal static Func<string>? StateDirectory { get; set; }

	internal static string Folder => _folder ?? Find();

	internal static string File(string name) => System.IO.Path.Combine(Folder, name);

	// A rebuildable file or folder under Cache\.
	internal static string Cache(string name) => System.IO.Path.Combine(Folder, "Cache", name);

	// A file under its current name (relative to the state folder), after renaming once the file the pre-release
	// builds kept as oldName at the root of the folder. A move that fails (another Studio holds the file) leaves the
	// old file in place and returns its path, so this run still reads it.
	internal static string Moved(string name, string oldName)
	{
		string path = File(name);
		string before = File(oldName);
		try
		{
			if (System.IO.File.Exists(path) || !System.IO.File.Exists(before))
			{
				return path;
			}
			Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
			System.IO.File.Move(before, path);
			StudioLog.Info(Part, $"{oldName} renamed to {name}");
			return path;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			if (System.IO.File.Exists(path))
			{
				return path;
			}
			StudioLog.Warn(Part, $"{oldName} not renamed to {name} ({ex.Message}): this run reads it under its old name");
			return before;
		}
	}

	// Moved for a setting named studio-<rest>: its old name is local-patch-<rest>.
	internal static string Setting(string name) => Moved(name, name.StartsWith(NewPrefix, StringComparison.Ordinal) ? OldPrefix + name[NewPrefix.Length..] : name);

	private static string Find()
	{
		string fallback = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NCWE");
		if (StateDirectory?.Invoke() is { Length: > 0 } state)
		{
			return _folder = state;
		}
		// Set before the warning: the log's own path reads Folder.
		_folder = fallback;
		StudioLog.Warn(Part, $"StudioSettings.StateDirectory not found: the state files stay in {fallback}");
		return fallback;
	}
}
