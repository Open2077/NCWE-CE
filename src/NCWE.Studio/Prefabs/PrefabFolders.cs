// SPDX-License-Identifier: GPL-3.0-only
// Folders and tags for the Prefabs panel.
// NCWE.Studio's PrefabLibrary (internal) lists only the root of %LOCALAPPDATA%\NCWE\Prefabs, so a
// prefab moved into a subfolder vanished from the panel. Now
// PrefabLibrary.List, PathOf, Rename, Delete, PrefabCard.Detail, MainWindow.RefreshPrefabs and
// MainWindow.PlacePrefabCard call these methods.
// - The panel shows the open folder: a ".." tile (except at the root), its subfolders as folder
//   tiles, then its prefabs, newest first. Double-clicking a folder tile opens it.
// - Typing in the search box searches every folder; each card then names its folder.
// - A new prefab is saved into the open folder. Renaming to "Folder / Name" moves a prefab.
//   Renaming a folder tile renames the folder; deleting one deletes it only when empty.
// - Tags: an optional top-level "tags" array in the prefab file, which Studio 1.0.0 ignores. They
//   end the description as "#tag", so the search box filters by tag.
// - Folder membership is the folder itself. Files keep the 1.0.0 format: a prefab moved back to
//   the root is listed and placed by a Studio build without prefab folders.
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NCWE.Core;
using NCWE.Studio.Session;
using NCWE.Render;

namespace NCWE.Studio;

internal static class PrefabFolders
{
	public const string Separator = " / ";

	public static string FolderLabel => L.T("Folder: ");

	private const string Part = "prefabs";

	private const string Suffix = ".ncwe-prefab.json";

	private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

	private static readonly Regex Unsafe = new Regex("[^\\w\\- ]", RegexOptions.Compiled);

	// The folder the panel shows, relative to the prefab root ("" at the root).
	public static string CurrentFolder { get; internal set; } = "";

	// The main window, bound when the panel refreshes (its search box and RefreshPrefabs).
	private static WeakReference<MainWindow>? _window;

	// The folder tiles' picture, in Studio's Assets folder.
	private static readonly string FolderPicture = Path.Combine(AppContext.BaseDirectory, "Assets", "prefab-folder.png");

	private static string Root() => PrefabLibrary.Directory;

	private static string ThumbnailOf(string path)
	{
		return path.Substring(0, path.Length - ".json".Length) + ".png";
	}

	private static bool IsFolder(string path)
	{
		return path.EndsWith(Path.DirectorySeparatorChar);
	}

	// Called first in MainWindow.RefreshPrefabs.
	public static void Bind(MainWindow window)
	{
		_window = new WeakReference<MainWindow>(window);
		PrefabPreview.Attach(window);
		PrefabGroup.Attach(window);
	}

	private static string SearchText()
	{
		try
		{
			if (_window != null && _window.TryGetTarget(out MainWindow? window)
				&& window.AddSearch is { } box)
			{
				return box.Text ?? "";
			}
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "search text not read", ex);
		}
		return "";
	}

	// Replaces PrefabLibrary.List(): a List<PrefabLibrary.Entry> of the open folder (folder tiles
	// first), or of every folder while the search box holds text.
	public static IReadOnlyList<PrefabLibrary.Entry> List()
	{
		var result = new List<PrefabLibrary.Entry>();
		try
		{
			string root = Root();
			if (!Directory.Exists(root))
			{
				return result;
			}
			if (!Directory.Exists(Path.Combine(root, CurrentFolder)))
			{
				CurrentFolder = "";
			}
			bool searching = SearchText().Trim().Length > 0;
			string here = Path.Combine(root, CurrentFolder);
			IEnumerable<PrefabLibrary.Entry> folders = searching ? Enumerable.Empty<PrefabLibrary.Entry>()
				: (CurrentFolder.Length > 0 ? new[] { FolderEntry("..", Path.GetDirectoryName(here.TrimEnd(Path.DirectorySeparatorChar))!, root) } : Array.Empty<PrefabLibrary.Entry>())
					.Concat(Directory.EnumerateDirectories(here).OrderBy(d => d, StringComparer.OrdinalIgnoreCase)
						.Select(d => FolderEntry(Path.GetFileName(d), d, root)));
			IEnumerable<PrefabLibrary.Entry> prefabs = Directory.EnumerateFiles(here, "*" + Suffix, searching ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly)
				.Select(file => PrefabEntry(root, file))
				.OfType<(DateTimeOffset Saved, PrefabLibrary.Entry Entry)>()
				.OrderByDescending(e => e.Saved)
				.Select(e => e.Entry);
			folders.Concat(prefabs).ToList().ForEach(e => result.Add(e));
			// Prefabs of the open folder without a picture get one.
			if (_window != null && _window.TryGetTarget(out MainWindow? window))
			{
				PrefabThumbnails.Fill(window, here);
			}
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "prefab list failed", ex);
		}
		return result;
	}

	private static PrefabLibrary.Entry FolderEntry(string name, string directory, string root)
	{
		string path = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
		int count = Directory.Exists(directory) ? Directory.EnumerateFiles(directory, "*" + Suffix, SearchOption.AllDirectories).Count() : 0;
		string where = FolderOf(root, path + "x");
		string description = name == ".." ? L.F("Back to {0}", where.Length == 0 ? L.T("the top level") : where) : FolderLabel + (where.Length == 0 ? name : where);
		return new PrefabLibrary.Entry(name, description, default, count, path, File.Exists(FolderPicture) ? FolderPicture : null, "");
	}

	private static (DateTimeOffset, PrefabLibrary.Entry)? PrefabEntry(string root, string file)
	{
		try
		{
			JsonNode? node = JsonNode.Parse(File.ReadAllText(file));
			if (node == null)
			{
				return null;
			}
			JsonArray? items = node["prefab"]?["Items"]?.AsArray();
			string contents = items == null ? "" : string.Join(" · ", from i in items
				group i by i?["Kind"]?.GetValue<string>() ?? "?" into g
				select $"{g.Count()} {g.Key}{((g.Count() == 1) ? "" : ((g.Key == "mesh") ? "es" : "s"))}");
			DateTimeOffset.TryParse(node["saved"]?.GetValue<string>(), out DateTimeOffset saved);
			string folder = FolderOf(root, file);
			string name = node["name"]?.GetValue<string>() ?? Path.GetFileName(file);
			string tags = string.Join(" ", Tags(node).Select(t => "#" + t));
			string description = string.Join(" ", new[] { folder.Length > 0 ? FolderLabel + folder + " ·" : "", node["description"]?.GetValue<string>() ?? "", tags }.Where(s => s.Length > 0));
			string thumbnail = ThumbnailOf(file);
			return (saved, new PrefabLibrary.Entry(name, description, saved, items?.Count ?? 0, file, File.Exists(thumbnail) ? thumbnail : null, contents));
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, $"{file}: not listed", ex);
			return null;
		}
	}

	// Replaces PrefabCard.Detail: "Folder · 3 objects" for a prefab in a subfolder, "Folder · 4
	// prefabs" for a folder tile. entry is the card's PrefabLibrary.Entry.
	public static string Detail(PrefabLibrary.Entry entry)
	{
		try
		{
			int items = entry.Items;
			string path = entry.Path;
			if (IsFolder(path))
			{
				if (entry.Name == "..")
				{
					return L.T("Back to the parent folder");
				}
				return items == 1 ? L.T("Folder · 1 prefab") : L.F("Folder · {0} prefabs", items);
			}
			string count = items == 1 ? L.T("1 object") : L.F("{0} objects", items);
			string folder = FolderOf(Root(), path);
			return folder.Length == 0 ? count : folder + " · " + count;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "card detail failed", ex);
			return "";
		}
	}

	// Called first in MainWindow.PlacePrefabCard: a folder tile opens its folder and
	// refreshes the panel instead of placing anything. True when it handled the card.
	public static bool Open(PrefabCard card, MainWindow window)
	{
		try
		{
			PrefabLibrary.Entry? entry = card.Entry;
			if (entry?.Path is not string path || !IsFolder(path))
			{
				// A prefab card: placed as Studio does; PrefabGroup decides whether it is grouped.
				PrefabGroup.Arm(card);
				return false;
			}
			string root = Path.GetFullPath(Root()).TrimEnd(Path.DirectorySeparatorChar);
			string rel = Path.GetRelativePath(root, path.TrimEnd(Path.DirectorySeparatorChar));
			CurrentFolder = rel == "." || rel.StartsWith("..", StringComparison.Ordinal) ? "" : rel;
			window.RefreshPrefabs();
			return true;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "folder not opened", ex);
			return true;
		}
	}

	// Replaces PrefabLibrary.PathOf(name). "Folder / Name" names a subfolder. A bare name keeps its
	// existing file if there is one, else goes into the open folder.
	public static string PathOf(string name)
	{
		string root = Root();
		(string folder, string bare) = Split(name);
		string file = Unsafe.Replace(bare.Trim(), "_").Trim();
		if (file.Length == 0)
		{
			throw new InvalidOperationException("A prefab needs a name.");
		}
		if (folder.Length > 0)
		{
			// Save creates only the root: a new folder named here must exist before it writes.
			Directory.CreateDirectory(Path.Combine(root, folder));
			return Path.Combine(root, folder, file + Suffix);
		}
		string inOpen = Path.Combine(root, CurrentFolder, file + Suffix);
		if (File.Exists(inOpen) || !Directory.Exists(root))
		{
			return inOpen;
		}
		return Directory.EnumerateFiles(root, file + Suffix, SearchOption.AllDirectories).FirstOrDefault() ?? inOpen;
	}

	// Replaces PrefabLibrary.Rename(path, name). A prefab stays in its folder unless the new name
	// gives another one ("Folder / Name"). A folder tile renames its folder.
	public static string Rename(string path, string name)
	{
		string root = Root();
		if (IsFolder(path))
		{
			string source = path.TrimEnd(Path.DirectorySeparatorChar);
			string renamed = Unsafe.Replace(name.Trim(), "_").Trim();
			if (renamed.Length == 0 || renamed == "..")
			{
				throw new InvalidOperationException("A folder needs a name.");
			}
			string destination = Path.Combine(Path.GetDirectoryName(source)!, renamed);
			Directory.Move(source, destination);
			StudioLog.Info(Part, $"folder {source} renamed to {renamed}");
			return destination + Path.DirectorySeparatorChar;
		}
		JsonNode node = JsonNode.Parse(File.ReadAllText(path)) ?? throw new InvalidDataException("Empty prefab file.");
		(string folder, string bare) = Split(name);
		string target = Path.Combine(root, folder.Length > 0 ? folder : FolderOf(root, path).Replace(Separator, Path.DirectorySeparatorChar.ToString()), Unsafe.Replace(bare.Trim(), "_").Trim() + Suffix);
		if (bare.Trim().Length == 0)
		{
			throw new InvalidOperationException("A prefab needs a name.");
		}
		if (!string.Equals(target, path, StringComparison.OrdinalIgnoreCase) && File.Exists(target))
		{
			throw new InvalidOperationException("A prefab already has this name.");
		}
		Directory.CreateDirectory(Path.GetDirectoryName(target)!);
		node["name"] = bare.Trim();
		if (node["prefab"] is JsonObject prefab)
		{
			prefab["Name"] = bare.Trim();
		}
		File.WriteAllText(target + ".tmp", node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
		File.Move(target + ".tmp", target, overwrite: true);
		if (!string.Equals(target, path, StringComparison.OrdinalIgnoreCase))
		{
			if (File.Exists(ThumbnailOf(path)))
			{
				File.Move(ThumbnailOf(path), ThumbnailOf(target), overwrite: true);
			}
			File.Delete(path);
		}
		return target;
	}

	// Called first in PrefabLibrary.Delete: a folder tile deletes its folder when it is
	// empty. True when it handled the path.
	public static bool Delete(string path)
	{
		if (!IsFolder(path))
		{
			return false;
		}
		string folder = path.TrimEnd(Path.DirectorySeparatorChar);
		if (Directory.EnumerateFileSystemEntries(folder).Any())
		{
			throw new InvalidOperationException("This folder is not empty: move or delete its prefabs first.");
		}
		Directory.Delete(folder);
		StudioLog.Info(Part, $"empty folder {folder} deleted");
		return true;
	}

	private static string FolderOf(string root, string path)
	{
		string dir = Path.GetDirectoryName(Path.GetFullPath(path)) ?? root;
		string rel = Path.GetRelativePath(Path.GetFullPath(root), dir);
		if (rel == "." || rel.StartsWith("..", StringComparison.Ordinal))
		{
			return "";
		}
		return string.Join(Separator, rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
	}

	// "A / B / Name" -> ("A\B", "Name"); "Name" -> ("", "Name"). Folder parts are made file-safe.
	private static (string Folder, string Name) Split(string name)
	{
		string[] parts = name.Split(Separator, StringSplitOptions.None);
		if (parts.Length < 2)
		{
			return ("", name);
		}
		string[] folders = parts.Take(parts.Length - 1).Select(p => Unsafe.Replace(p.Trim(), "_").Trim()).Where(p => p.Length > 0).ToArray();
		return (Path.Combine(folders), parts[^1]);
	}

	private static string[] Tags(JsonNode node)
	{
		if (node["tags"] is not JsonArray array)
		{
			return Array.Empty<string>();
		}
		return array.Select(t => t?.GetValue<string>()?.Trim() ?? "").Where(t => t.Length > 0).Select(t => t.Replace(' ', '_')).ToArray();
	}
}
