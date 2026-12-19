// SPDX-License-Identifier: GPL-3.0-only
// Linked groups, next to Studio's folders.
// A folder is storage: each of its objects is taken alone, Ctrl+click on the folder takes them all. A linked
// group is one object: a click on any member, in the 3D view or the Outliner, takes every object of its
// subtree, so the gizmo and G/R/S move, turn and scale them together in one undo step. A second click on the
// same member takes that member alone, to move it without unlinking; any other click starts over at the group.
// - Storage: a linked group is an Outliner folder whose id starts with "f:g-". It passes Studio's folder
//   check ("f:"), is saved, undone and sent to collaborators as any folder, and a Studio build without linked
//   groups shows a plain folder and keeps the id. Linking and unlinking re-key the folder in one EditOutliner step.
// - Selection: StudioSession.SelectionChanged (every way a selection changes: 3D pick, Outliner rows,
//   Ctrl, marquee, MCP) first calls Expand, which completes each touched group. ToggleSelect
//   (Ctrl-click, 3D and Outliner) first asks Toggle, which adds or drops a member's whole group at once.
// - Nested groups: the outermost linked folder above an object is its group.
// Cost: the object-to-group map is rebuilt once per Outliner change (one pass over its entries); each
// selection change is one lookup per selected object. No GPU work.
// Switch: NCWE_GROUPS=0 leaves selections as Studio makes them (linked folders behave as folders).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Microsoft.UI.Xaml.Controls;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

internal static class LinkedGroups
{
	private const string Part = "groups";

	private const string Prefix = "f:g-";

	internal const string Glyph = "";

	private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

	internal static readonly bool On = Environment.GetEnvironmentVariable("NCWE_GROUPS") != "0";


	// The map of the last Outliner seen: object id -> its outermost linked group, group -> its members.
	private static ProjectOutliner? _mapped;

	private static Dictionary<string, string> _groupOf = new(StringComparer.Ordinal);

	private static Dictionary<string, List<string>> _members = new(StringComparer.Ordinal);

	// The member whose first click took its group (a second click on it takes it alone), and the member now selected alone.
	private static string? _groupClicked, _single;

	public static bool IsGroup(string? folderId) => folderId != null && folderId.StartsWith(Prefix, StringComparison.Ordinal);

	// Called at the head of StudioSession.SelectionChanged(primary, recordHistory, syncDocument): the selection completed
	// with every member of each touched group; returns the primary to use (null when its group was dropped).
	public static string? Expand(StudioSession session, string? primary)
	{
		StudioEvents.SelectionMoved();
		if (!On)
		{
			return primary;
		}
		try
		{
			List<string> selection = session._selection;
			HashSet<string> set = session._selectionSet;
			if (session.Outliner is not ProjectOutliner outliner)
			{
				return primary;
			}
			Map(outliner);
			if (selection.Count == 0)
			{
				_single = _groupClicked = null;
			}
			if (_groupOf.Count == 0 || selection.Count == 0)
			{
				return primary;
			}
			if (selection.Count == 1 && _groupOf.TryGetValue(selection[0], out string? clickedGroup))
			{
				string only = selection[0];
				if (_single == only)
				{
					return only;
				}
				if (_groupClicked == only)
				{
					_single = only;
					_groupClicked = null;
					if (outliner.Folders.TryGetValue(clickedGroup, out OutlinerFolder? owner))
					{
						session.Status = L.F("{0}: one member of linked group {1}, moved alone.", only, owner.Name);
					}
					return only;
				}
				_single = null;
				_groupClicked = only;
			}
			else if (selection.Count == 1)
			{
				_single = _groupClicked = null;
			}
			else
			{
				_single = null;
				if (_groupClicked != null && !set.Contains(_groupClicked))
				{
					_groupClicked = null;
				}
			}
			var touched = new HashSet<string>(StringComparer.Ordinal);
			foreach (string id in selection)
			{
				if (_groupOf.TryGetValue(id, out string? group))
				{
					touched.Add(group);
				}
			}
			string? added = null;
			foreach (string group in touched)
			{
				List<string> members = _members[group];
				if (members.All(set.Contains))
				{
					continue;
				}
				foreach (string id in members)
				{
					if (set.Add(id))
					{
						selection.Add(id);
					}
				}
				added = group;
			}
			// The primary stays the clicked object, last in the list as Studio keeps it.
			if (primary != null && set.Contains(primary))
			{
				selection.Remove(primary);
				selection.Add(primary);
			}
			else
			{
				primary = selection.LastOrDefault();
			}
			if (added != null && outliner.Folders.TryGetValue(added, out OutlinerFolder? folder))
			{
				session.Status = L.F("Linked group {0}: {1} objects, moved as one.", folder.Name, _members[added].Count);
			}
			return primary;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "selection not completed with its linked groups", ex);
			return primary;
		}
	}

	// Called at the head of StudioSession.ToggleSelect(id): a member's whole group is added or dropped at once.
	// False leaves Studio's own toggle (an object outside any linked group).
	public static bool Toggle(StudioSession session, string id)
	{
		if (!On)
		{
			return false;
		}
		try
		{
			if (session.Outliner is not ProjectOutliner outliner)
			{
				return false;
			}
			Map(outliner);
			if (!_groupOf.TryGetValue(id, out string? group))
			{
				return false;
			}
			List<string> selection = session._selection;
			HashSet<string> set = session._selectionSet;
			List<string> members = _members[group];
			if (set.Contains(id))
			{
				foreach (string m in members)
				{
					if (set.Remove(m))
					{
						selection.Remove(m);
					}
				}
			}
			else
			{
				foreach (string m in members)
				{
					if (set.Add(m))
					{
						selection.Add(m);
					}
				}
				selection.Remove(id);
				selection.Add(id);
			}
			try
			{
				session.SelectionChanged(selection.LastOrDefault(), true, true);
			}
			catch (Exception ex)
			{
				// The selection already changed: Studio's own toggle must not run on it again.
				StudioLog.Error(Part, "linked group toggled, Studio not told", ex);
			}
			return true;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "linked group not toggled: Studio's own toggle runs", ex);
			return false;
		}
	}

	// The linked group of the one member selected alone by a second click; null otherwise.
	internal static (string Group, string Name, IReadOnlyList<string> Members)? SingleMember(StudioSession session)
	{
		if (!On || _single == null || session.Outliner is not ProjectOutliner outliner
			|| session.SelectedIds is not IReadOnlyList<string> selected || selected.Count != 1 || selected[0] != _single)
		{
			return null;
		}
		Map(outliner);
		return _groupOf.TryGetValue(_single, out string? group) && outliner.Folders.TryGetValue(group, out OutlinerFolder? folder)
			? (group, folder.Name, _members[group]) : null;
	}

	private static void Map(ProjectOutliner outliner)
	{
		if (ReferenceEquals(outliner, _mapped))
		{
			return;
		}
		_mapped = outliner;
		var outer = new Dictionary<string, string?>(StringComparer.Ordinal);
		string? Outermost(string folder)
		{
			if (outer.TryGetValue(folder, out string? known))
			{
				return known;
			}
			string? parent = outliner.Folders.TryGetValue(folder, out OutlinerFolder? f) ? f.Parent : null;
			string? above = parent != null && parent != folder && outliner.Folders.ContainsKey(parent) ? Outermost(parent) : null;
			string? result = above ?? (IsGroup(folder) ? folder : null);
			outer[folder] = result;
			return result;
		}
		var groupOf = new Dictionary<string, string>(StringComparer.Ordinal);
		var members = new Dictionary<string, List<string>>(StringComparer.Ordinal);
		foreach (KeyValuePair<string, OutlinerEntry> entry in outliner.Entries)
		{
			if (entry.Value.Folder is { } folder && outliner.Folders.ContainsKey(folder) && Outermost(folder) is { } group)
			{
				groupOf[entry.Key] = group;
				if (!members.TryGetValue(group, out List<string>? list))
				{
					members[group] = list = new List<string>();
				}
				list.Add(entry.Key);
			}
		}
		_groupOf = groupOf;
		_members = members;
	}

	// ---- Linking ----

	// The folder re-keyed between "f:<guid>" and "f:g-<guid>": the folder, its child folders' parent, its objects'
	// entries. One EditOutliner call, so one undo step, saved and sent as any Outliner edit.
	internal static bool SetLinked(StudioSession session, string folderId, bool linked)
	{
		if (IsGroup(folderId) == linked)
		{
			return false;
		}
		string newId = linked ? Prefix + folderId["f:".Length..] : "f:" + folderId[Prefix.Length..];
		bool done = session.EditOutliner(o => Rekey(o, folderId, newId), linked ? L.T("Link as group") : L.T("Unlink group"));
		if (done && session.Document is EditorDocument document && document.DefaultFolder == folderId)
		{
			document.DefaultFolder = newId;
		}
		StudioLog.Info(Part, $"{folderId} -> {newId} ({(linked ? "linked" : "unlinked")}): {(done ? "done" : "no change")}");
		if (done && linked)
		{
			Reselect(session);
		}
		return done;
	}

	internal static ProjectOutliner Rekey(ProjectOutliner o, string oldId, string newId)
	{
		if (!o.Folders.TryGetValue(oldId, out OutlinerFolder? folder) || o.Folders.ContainsKey(newId))
		{
			return o;
		}
		var folders = o.Folders.Remove(oldId).SetItem(newId, folder with { Id = newId });
		foreach (OutlinerFolder child in o.Folders.Values.Where(f => f.Parent == oldId))
		{
			folders = folders.SetItem(child.Id, child with { Parent = newId });
		}
		var entries = o.Entries;
		foreach (KeyValuePair<string, OutlinerEntry> e in o.Entries.Where(e => e.Value.Folder == oldId))
		{
			entries = entries.SetItem(e.Key, e.Value with { Folder = newId });
		}
		return o with { Folders = folders, Entries = entries };
	}

	// A new linked group holding these objects, inside the first one's folder: one undo step.
	internal static bool NewGroup(StudioSession session, IReadOnlyList<string> ids)
	{
		if (ids.Count == 0 || session.Outliner is not ProjectOutliner outliner)
		{
			return false;
		}
		string id = Prefix + Guid.NewGuid().ToString("N");
		string? parent = outliner.FolderOf(ids[0]);
		string name = L.T("Linked group");
		bool done = session.EditOutliner(o => o.AddFolder(id, name, parent).MoveObjects(ids, id), L.T("New linked group"));
		StudioLog.Info(Part, $"new linked group {id} with {ids.Count} object(s): {(done ? "done" : "no change")}");
		if (done)
		{
			Reselect(session);
		}
		return done;
	}

	// The current selection completed with the groups just linked, without a history step.
	private static void Reselect(StudioSession session)
	{
		session.SelectionChanged(session.SelectedId, false, true);
	}

	// The name of the linked group last copied whole (Ctrl+C), for the paste (PrefabGroup.Begin); null when the copy
	// was anything else.
	public static string? CopiedGroup { get; private set; }

	// Called by StudioSession.CopySelection.
	public static void Copied(StudioSession session)
	{
		try
		{
			List<(string Group, string Name, IReadOnlyList<string> Members)> whole = WholeSelected(session);
			int selected = (session.SelectedIds)?.Count ?? 0;
			CopiedGroup = whole.Count == 1 && whole[0].Members.Count == selected ? whole[0].Name : null;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "copy: linked group not noted, the paste arrives loose", ex);
			CopiedGroup = null;
		}
	}

	// Called from StudioSession.PivotTransforms(start, now, individual) takes its last argument from here. A selection made
	public static bool Individual(StudioSession session, bool individual)
	{
		if (!individual || !On)
		{
			return individual;
		}
		try
		{
			int inGroups = WholeSelected(session).Sum(g => g.Members.Count);
			int selected = (session.SelectedIds)?.Count ?? 0;
			return !(inGroups > 0 && inGroups == selected);
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "pivot: Studio's own mode kept", ex);
			return individual;
		}
	}

	// Ctrl+D (DuplicateRepeat): the copies of each whole linked group go into a new linked group beside it,
	internal static ProjectOutliner Regroup(ProjectOutliner o, IReadOnlyList<string> sources, IReadOnlyList<string> copies, IReadOnlyCollection<string> groups)
	{
		Map(o);
		foreach (string group in groups)
		{
			if (!o.Folders.TryGetValue(group, out OutlinerFolder? folder))
			{
				continue;
			}
			var moved = new List<string>();
			for (int i = 0; i < sources.Count && i < copies.Count; i++)
			{
				if (_groupOf.GetValueOrDefault(sources[i]) == group)
				{
					moved.Add(copies[i]);
				}
			}
			string id = Prefix + Guid.NewGuid().ToString("N");
			System.Text.RegularExpressions.Match numbered = System.Text.RegularExpressions.Regex.Match(folder.Name, @"^(.*) (\d+)$");
			string stem = numbered.Success ? numbered.Groups[1].Value : folder.Name;
			int next = numbered.Success ? int.Parse(numbered.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture) + 1 : 2;
			string name = $"{stem} {next}";
			for (; o.Folders.Values.Any(f => f.Parent == folder.Parent && f.Name == name); next++)
			{
				name = $"{stem} {next + 1}";
			}
			o = o.AddFolder(id, name, folder.Parent).MoveObjects(moved, id);
		}
		return o;
	}

	// The document's undo stack depth (EditorDocument._undo), to tell how many steps an action pushed.
	internal static int UndoDepth(EditorDocument document) => document._undo.Count;

	// The last two undo steps made one, as EditorDocument.AmendAdded folds a move into the add before it: the first
	// step's name, Before and selection before, the second's After and selection after.
	internal static bool MergeLastTwo(EditorDocument document)
	{
		Stack<EditorDocument.EditCommand> stack = document._undo;
		if (stack.Count < 2)
		{
			return false;
		}
		EditorDocument.EditCommand second = stack.Pop();
		EditorDocument.EditCommand first = stack.Pop();
		stack.Push(first with { After = second.After, SourcesAfter = second.SourcesAfter, SelectionAfter = second.SelectionAfter });
		return true;
	}

	// Every undo step above `depth` folded into one: true when there is one step or fewer above it at the end.
	internal static bool MergeDown(EditorDocument document, int depth)
	{
		for (int guard = 0; UndoDepth(document) > depth && guard < 16; guard++)
		{
			if (!MergeLastTwo(document))
			{
				return false;
			}
		}
		return UndoDepth(document) <= depth;
	}

	// The outermost linked group above a folder, the folder itself included; null outside any group.
	internal static string? OuterGroup(ProjectOutliner outliner, string? folder)
	{
		string? group = null;
		for (int guard = 0; folder != null && guard < 64 && outliner.Folders.TryGetValue(folder, out OutlinerFolder? f); guard++)
		{
			if (IsGroup(folder))
			{
				group = folder;
			}
			folder = f.Parent;
		}
		return group;
	}

	// A Repeat of objects that belong to linked groups: in the copies' folder, each copy of each group becomes its
	// meshes copy by copy, in the prefab's order); null when some source was left out. True when the outliner changed.
	internal static bool RegroupCopies(StudioSession session, EditorDocument document, IReadOnlyList<string> sources, IReadOnlyList<string>? created, int copies)
	{
		if (!On || created == null || session.Outliner is not ProjectOutliner outliner)
		{
			return false;
		}
		Map(outliner);
		string?[] groupOf = sources.Select(id => _groupOf.GetValueOrDefault(id)).ToArray();
		if (groupOf.All(g => g == null) || created.Count < copies * sources.Count)
		{
			return false;
		}
		string? parent = outliner.FolderOf(created[0]);
		document.UpdateOutliner(o =>
		{
			for (int k = 0; k < copies; k++)
			{
				foreach (string group in groupOf.OfType<string>().Distinct())
				{
					string id = Prefix + Guid.NewGuid().ToString("N");
					string name = $"{(o.Folders.TryGetValue(group, out OutlinerFolder? f) ? f.Name : L.T("Linked group"))} {k + 2}";
					var members = Enumerable.Range(0, sources.Count).Where(i => groupOf[i] == group).Select(i => created[k * sources.Count + i]).ToList();
					o = o.AddFolder(id, name, parent).MoveObjects(members, id);
				}
			}
			return o;
		}, L.T("New linked group"));
		session.OutlinerVersion++;
		return true;
	}

	// The linked groups whose every member is selected: id, name, members.
	internal static List<(string Group, string Name, IReadOnlyList<string> Members)> WholeSelected(StudioSession session)
	{
		var result = new List<(string, string, IReadOnlyList<string>)>();
		if (!On || session.Outliner is not ProjectOutliner outliner
			|| session.SelectedIds is not IReadOnlyList<string> selected || selected.Count == 0)
		{
			return result;
		}
		Map(outliner);
		var set = new HashSet<string>(selected, StringComparer.Ordinal);
		foreach (string group in selected.Select(id => _groupOf.GetValueOrDefault(id)).OfType<string>().Distinct())
		{
			List<string> members = _members[group];
			if (members.All(set.Contains) && outliner.Folders.TryGetValue(group, out OutlinerFolder? folder))
			{
				result.Add((group, folder.Name, members));
			}
		}
		return result;
	}

	// ---- Menus (the MenuFlyout that MainWindow.FolderMenu and ObjectMenu return passes through here) ----

	public static MenuFlyout FolderMenu(MenuFlyout menu, OutlinerRow row, StudioSession session)
	{
		try
		{
			if (!On || row.Id is not string id || !id.StartsWith("f:", StringComparison.Ordinal))
			{
				return menu;
			}
			bool linked = IsGroup(id);
			menu.Items.Insert(0, StudioItem(linked ? L.T("Unlink group") : L.T("Link as group"), Glyph,
				() => Guard("link", () => SetLinked(session, id, !linked))));
			menu.Items.Insert(1, new MenuFlyoutSeparator());
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "folder menu: link entry not added", ex);
		}
		return menu;
	}

	public static MenuFlyout ObjectMenu(MenuFlyout menu, StudioSession session)
	{
		// Save as prefab (LibraryPrefabs.cs) is offered whether or not linked groups are on.
		LibraryPrefabs.SelectionMenu(menu, session);
		try
		{
			if (!On || session.SelectedObjects() is not IReadOnlyList<ScenePlacement> selected || selected.Count == 0)
			{
				return menu;
			}
			List<string> ids = selected.Where(o => !o.Deleted).Select(o => o.Id).ToList();
			menu.Items.Add(new MenuFlyoutSeparator());
			menu.Items.Add(StudioItem(L.T("New linked group with the selection"), Glyph, () => Guard("new group", () => NewGroup(session, ids))));
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "object menu: linked group entry not added", ex);
		}
		return menu;
	}

	// Studio's own menu item look (MainWindow.Item: icon, text, action).
	private static MenuFlyoutItemBase StudioItem(string text, string glyph, Action action)
	{
		return MainWindow.Item(text, glyph, action);
	}

	internal static void MarkRow(OutlinerRow row)
	{
		if (!On)
		{
			return;
		}
		if (!IsGroup(row.Id))
		{
			return;
		}
		if (row.Glyph != Glyph)
		{
			row.Glyph = Glyph;
		}
		string detail = L.T("linked group");
		if (row.Detail != detail)
		{
			row.Detail = detail;
		}
	}

	private static void Guard(string what, Action action)
	{
		try
		{
			action();
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, $"{what} failed", ex);
		}
	}
}
