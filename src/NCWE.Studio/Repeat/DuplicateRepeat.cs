// SPDX-License-Identifier: GPL-3.0-only
// Ctrl+D repeats the last copy's offset.
// Studio's StudioSession.DuplicateSelected copies the selection in place and selects the copies.
// Laying a row (a fence, chairs, lamps) then needs a move after every copy. Here, as in Blender
// and Unreal: copy, move the copies, Ctrl+D again on them, and the new copies land at the same
// offset; again and again.
// - Handle is called first in DuplicateSelected: it does Studio's copy itself
//   (EditorDocument.DuplicateMany inside StudioSession.Apply, the copies selected without a
//   history step), and returns true; false leaves Studio's own code to run (an elevator, an error).
// - It keeps the last copy: the sources' positions and the copies' ids. When the selection is
//   exactly those copies and they moved, the new copies are moved by the same offset inside the
//   same Apply: one undo step.
// - The offset is the first copy's move; every copy takes it (a group moved together).
// Switch: none (Ctrl+D without moving copies in place, as before).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

internal static class DuplicateRepeat
{
	private const string Part = "duplicate";
	private static string[] _sources = Array.Empty<string>();

	private static Vector3[] _sourcePositions = Array.Empty<Vector3>();

	private static string[] _copies = Array.Empty<string>();

	public static bool Handle(StudioSession session, bool carryAttachedCollisions = false)
	{
		try
		{
			if (session.SelectedElevator != null)
			{
				return false;
			}
			var selected = (IReadOnlyList<ScenePlacement>)session.SelectedObjects()!;
			ScenePlacement[] targets = selected.Where(o => o.CanEdit && !o.Deleted).ToArray();
			if (targets.Length == 0)
			{
				return true;
			}
			string[] ids = targets.Select(o => o.Id).ToArray();
			Vector3 offset = Vector3.Zero;
			if (ids.SequenceEqual(_copies) && _sourcePositions.Length == ids.Length)
			{
				offset = targets[0].Transform.Position - _sourcePositions[0];
			}
			var document = (EditorDocument)session.Document!;
			IReadOnlyList<string> created = Array.Empty<string>();
			var groups = LinkedGroups.WholeSelected(session).Select(g => g.Group).ToList();
			Action copy = () =>
			{
				created = document.DuplicateMany(ids, carryAttachedCollisions);
				if (groups.Count > 0 && created.Count == ids.Length)
				{
					// Copies of whole linked groups go into new linked groups beside them.
					document.UpdateOutliner(o => LinkedGroups.Regroup(o, ids, created, groups), L.T("New linked group"));
				}
				if (offset.LengthSquared() > 1e-8f && created.Count == targets.Length)
				{
					var moves = new Dictionary<string, PlacementTransform>();
					for (int i = 0; i < created.Count; i++)
					{
						moves[created[i]] = targets[i].Transform with { Position = targets[i].Transform.Position + offset };
					}
					document.TransformMany(moves);
				}
			};
			int depth = LinkedGroups.UndoDepth(document);
			bool applied = (bool)session.Apply(copy)!;
			if (!applied)
			{
				return true;
			}
			// The copy, its move and its new linked groups are separate document steps: one undo removes them all.
			if (depth >= 0 && !LinkedGroups.MergeDown(document, depth + 1))
			{
				StudioLog.Warn(Part, "the copy stays several undo steps");
			}
			try
			{
				session.SelectMany(created, false);
			}
			catch (Exception ex)
			{
				// The copy is made: never let Studio's own copy run a second time.
				StudioLog.Error(Part, "copies made but not selected", ex);
			}
			_sources = ids;
			_sourcePositions = targets.Select(o => o.Transform.Position).ToArray();
			_copies = created.ToArray();
			if (offset != Vector3.Zero)
			{
				StudioLog.Info(Part, $"{created.Count} copies at the last offset {offset.X:F3}, {offset.Y:F3}, {offset.Z:F3}");
			}
			return true;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "repeat copy failed: Studio's own copy runs", ex);
			return false;
		}
	}
}
