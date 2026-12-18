// SPDX-License-Identifier: GPL-3.0-only
// The Outliner tree stays where the user left it: folders open
// only for the selection, open fast, and the list does not jump to the bottom. Causes, in Studio
// 1.0.0
// - Scroll to the bottom: SyncOutlinerSelection remembers the row it scrolled to only when it
//   scrolls itself. After a click in the Outliner the remembered row is stale, so the next rebuild
//   (a chevron, a rename, a drop) scrolls to the selected row, often at the bottom. BeforeSync now
//   remembers the clicked selection too.
// - Slow folders: Sync turned the old row list into the new one by moving every following row one
//   by one (IndexOf plus Move, one list notification each): closing a folder near the top of a long
//   tree cost O(n²) work and n notifications. Sync here removes the rows that left and inserts the
//   ones that came, and moves only rows that really changed order.
// - Folders opening: a folder never seen was open, and a selection in the 3D view opened every
//   folder above the object for good. A folder now starts closed; a folder opened only to show a
//   selection closes again when the selection leaves it; a folder the user opens or closes keeps
//   that choice.
using System;
using System.Collections;
using System.Collections.ObjectModel;
using System.Collections.Generic;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

internal static class OutlinerTree
{
	private const string Part = "outliner";
	// Folders the tree has shown once: a folder not in it starts closed.
	private static readonly HashSet<string> Seen = new(StringComparer.Ordinal);

	// Folders opened by Studio to show a 3D selection, closed again when the selection leaves them.
	private static readonly HashSet<string> AutoOpened = new(StringComparer.Ordinal);


	// Called first in MainWindow.UpdateOutliner(): new folders start closed; auto-opened folders the
	// selection left close again. Runs before Studio's own reveal, which then opens what it needs.
	public static void BeforeUpdate(MainWindow window)
	{
		try
		{
			if (window.Session is not { } session
				|| window._collapsedFolders is not HashSet<string> collapsed
				|| session.Outliner is not { } outliner
				|| outliner.Folders is not { } folders)
			{
				return;
			}
			bool changed = false;
			foreach (string key in folders.Keys)
			{
				if (key is string id && Seen.Add(id) && collapsed.Add(id))
				{
					changed = true;
				}
			}
			// The selection's folders, as Studio's reveal walks them.
			var keep = new HashSet<string>(StringComparer.Ordinal);
			string? selected = session.SelectedId
				?? session.SelectedRoadId
				?? session.SelectedElevatorId;
			for (string? f = selected == null ? null : outliner.FolderOf(selected); f != null;
				f = folders.TryGetValue(f, out OutlinerFolder? folder) ? folder.Parent : null)
			{
				if (!keep.Add(f))
				{
					break;
				}
				if (collapsed.Contains(f))
				{
					// Studio's reveal will open it: remember it was not the user's choice.
					AutoOpened.Add(f);
				}
			}
			foreach (string f in new List<string>(AutoOpened))
			{
				if (!keep.Contains(f))
				{
					AutoOpened.Remove(f);
					changed |= collapsed.Add(f);
				}
			}
			if (changed)
			{
				window._outlinerShown = null;
			}
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "folder open state not kept", ex);
		}
	}

	// Called first in MainWindow.Toggle(row): the user's own open or close wins over the auto state.
	public static void Toggled(OutlinerRow row)
	{
		try
		{
			if (row.Id is string id)
			{
				AutoOpened.Remove(id);
			}
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "folder toggle not noted", ex);
		}
	}

	// Called first in MainWindow.SyncOutlinerSelection(session): a selection clicked in the Outliner is
	// remembered as already shown, so a later rebuild does not scroll to it.
	public static void BeforeSync(MainWindow window, StudioSession session)
	{
		try
		{
			if (window._outlinerClicked is not true)
			{
				return;
			}
			string? primary = session.SelectedId
				?? session.SelectedRoadId
				?? session.SelectedElevatorId;
			if (primary != null)
			{
				window._outlinerScrollFor = primary;
			}
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "outliner scroll memory not kept", ex);
		}
	}

	// Replaces MainWindow.Sync(rows): true when done here. The shown list becomes rows with the
	// fewest notifications: rows that left are removed, new rows inserted, rows out of order moved.
	public static bool Sync(MainWindow window, IList rows)
	{
		try
		{
			ObservableCollection<OutlinerRow> shown = window._outlinerRows;
			var wanted = new HashSet<object>(ReferenceEqualityComparer.Instance);
			foreach (OutlinerRow row in rows)
			{
				wanted.Add(row);
				if (row is OutlinerRow marked)
				{
					LinkedGroups.MarkRow(marked);
				}
			}
			for (int i = shown.Count - 1; i >= 0; i--)
			{
				if (!wanted.Contains(shown[i]!))
				{
					shown.RemoveAt(i);
				}
			}
			var present = new HashSet<object>(ReferenceEqualityComparer.Instance);
			foreach (OutlinerRow row in shown)
			{
				present.Add(row);
			}
			for (int i = 0; i < rows.Count; i++)
			{
				object row = rows[i]!;
				if (i < shown.Count && ReferenceEquals(shown[i], row))
				{
					continue;
				}
				if (present.Contains(row))
				{
					// Rare: a row that changed order (a rename, a sort); the only IndexOf left.
					shown.Move(shown.IndexOf((OutlinerRow)row), i);
				}
				else
				{
					shown.Insert(i, (OutlinerRow)row);
					present.Add(row);
				}
			}
			return true;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "outliner rows not synced, Studio's own sync runs", ex);
			return false;
		}
	}
}
