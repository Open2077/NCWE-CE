// SPDX-License-Identifier: GPL-3.0-only
// Place a prefab in a group of its own, or loose.
// Studio 1.0.0 places a prefab's objects one by one into the active Outliner folder. A check box
// under the Prefabs panel's search, "Place in a group", always visible, chooses: on, the objects of
// a prefab placed from the panel go into a new Outliner folder named after it (inside the active
// folder, or at the root), in the same undo step, as an import does; off, as before.
// - PrefabFolders.Open (MainWindow.PlacePrefabCard) calls Arm(card) for a prefab card.
// - StudioSession.PlacePrefabs starts with Begin(prefab): when the prefab is the armed one, the
//   group name goes into EditorDocument.PendingGroup, which the
//   document's AddBatch takes as its groupName and clears.
// Paste, duplicate in series and the MCP tools stay loose: they do not arm. The Repeat section
// arms its own folder name for its one PlacePrefabs call (ArmGroup), whatever the check box says.
// Linked groups: a prefab placed in a group arrives as a linked group, and a paste of one whole linked
// group (LinkedGroups.CopiedGroup, the clipboard prefab "Clipboard") arrives as a new linked group of that name.
// EditorDocument.PendingGroupLinked makes AddBatch give the group folder the "f:g-" prefix.
// The choice is kept in studio-prefabs.json in the state folder; default on.
using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

internal static class PrefabGroup
{
	private const string Part = "prefab-group";
	private static readonly string SettingsPath = StudioState.Setting("studio-prefabs.json");

	private static readonly ConditionalWeakTable<object, CheckBox> Boxes = new();

	private static bool? _enabled;

	// A folder name for the next PlacePrefabs only (RepeatSection.Place), then cleared.
	private static string? _once;

	// The name of the prefab card last chosen in the panel while the box was on.
	private static string? _armed;

	public static bool Enabled
	{
		get => _enabled ??= Load();
		set
		{
			_enabled = value;
			Save(value);
		}
	}

	// Called by PrefabFolders.Open for a prefab card (a double-click, Enter, or a click-to-place).
	public static void Arm(PrefabCard card)
	{
		try
		{
			_armed = Enabled ? card.Name : null;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "prefab not armed", ex);
			_armed = null;
		}
	}

	// The next PlacePrefabs puts its objects in a new folder of this name; null clears it.
	public static void ArmGroup(string? folder) => _once = folder;

	// Called first in StudioSession.PlacePrefabs(prefab, places, undoName, select).
	public static void Begin(StudioSession.Prefab prefab)
	{
		try
		{
			string? name = prefab.Name;
			bool fromCard = _once == null && _armed != null && Enabled && name != null && string.Equals(name, _armed, StringComparison.OrdinalIgnoreCase);
			string? pasted = _once == null && name == "Clipboard" ? LinkedGroups.CopiedGroup : null;
			string? group = _once ?? (fromCard ? name : pasted);
			bool linked = LinkedGroups.On && (fromCard || pasted != null);
			_once = null;
			EditorDocument.PendingGroup = group;
			EditorDocument.PendingGroupLinked = group != null && linked;
			if (group != null)
			{
				StudioLog.Info(Part, $"{group}: placed in a {(linked ? "linked group" : "group")} of its own");
			}
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "group not prepared", ex);
		}
	}

	// At every return of StudioSession.PlacePrefabs, and after a Repeat: the group name and the linked flag
	// are cleared, so a placement that stopped before AddBatch leaves nothing for the next one.
	public static void End()
	{
		try
		{
			EditorDocument.PendingGroup = null;
			EditorDocument.PendingGroupLinked = false;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "group flags not cleared", ex);
		}
	}

	// Called by PrefabFolders.Bind (each panel refresh): the check box, once per window.
	public static void Attach(MainWindow window)
	{
		try
		{
			if (Boxes.TryGetValue(window, out CheckBox? known))
			{
				known.IsChecked = Enabled;
				return;
			}
			if (window.PrefabPane is not Grid pane)
			{
				StudioLog.Warn(Part, "MainWindow.PrefabPane not found: no group check box");
				return;
			}
			// A row under the pane's first one (the Save button), every later child one row down.
			pane.RowDefinitions.Insert(1, new RowDefinition { Height = GridLength.Auto });
			foreach (UIElement child in pane.Children)
			{
				int row = Grid.GetRow((FrameworkElement)child);
				if (row >= 1)
				{
					Grid.SetRow((FrameworkElement)child, row + 1);
				}
			}
			var box = new CheckBox
			{
				Content = L.T("Place as a linked group"),
				IsChecked = Enabled,
				Margin = new Thickness(10, 0, 8, 6),
				MinHeight = 28,
			};
			ToolTipService.SetToolTip(box, L.T("The prefab's objects arrive as a new linked group named after it, selected and moved as one"));
			box.Checked += (_, _) => Enabled = true;
			box.Unchecked += (_, _) => Enabled = false;
			Grid.SetRow(box, 1);
			pane.Children.Add(box);
			Boxes.Add(window, box);
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "group check box not added", ex);
		}
	}

	private static bool Load()
	{
		try
		{
			return !File.Exists(SettingsPath) || JsonNode.Parse(File.ReadAllText(SettingsPath))?["placeInGroup"]?.GetValue<bool>() != false;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, $"{SettingsPath} not read", ex);
			return true;
		}
	}

	private static void Save(bool value)
	{
		try
		{
			Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
			File.WriteAllText(SettingsPath + ".tmp", new JsonObject { ["placeInGroup"] = value }.ToJsonString());
			File.Move(SettingsPath + ".tmp", SettingsPath, overwrite: true);
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, $"{SettingsPath} not written", ex);
		}
	}
}
