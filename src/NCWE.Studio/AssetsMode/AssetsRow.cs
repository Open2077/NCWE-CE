// SPDX-License-Identifier: GPL-3.0-only
// (its box's bottom at z = 0), in their order along X, with a gap of a fifth of the widest piece (30 cm at least),
// lined up on the group's middle in Y. The overlay then names each piece with its size (AssetsOverlay.cs).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

public static partial class RenderMenu
{
	internal static partial class AssetsMode
	{
		private static Dictionary<string, PlacementTransform>? _assembled;

		internal static bool InRow => _assembled != null;

		internal static void SetRow(bool row)
		{
			if (Session() is not { } session || row == InRow)
			{
				return;
			}
			if (!row)
			{
				Dictionary<string, PlacementTransform> back = _assembled!;
				ForgetRow();
				session.TransformBatch(back);
				StudioLog.Info(Part, $"assembled again: {back.Count} piece(s)");
				return;
			}
			IReadOnlyList<ScenePlacement> objects = RepeatSection.Editable(session);
			var pieces = objects
				.Select(o => (Object: o, Corners: AnnotateMarks.ObjectCorners(session, o.Id)))
				.Where(p => p.Corners != null)
				.Select(p => (p.Object, Lo: p.Corners!.Aggregate(Vector3.Min), Hi: p.Corners!.Aggregate(Vector3.Max)))
				.OrderBy(p => p.Lo.X)
				.ToArray();
			if (pieces.Length < 2)
			{
				StudioLog.Info(Part, $"row refused: {pieces.Length} measured piece(s) in the selection");
				return;
			}
			float gap = MathF.Max(0.3f, 0.2f * pieces.Max(p => p.Hi.X - p.Lo.X));
			float middleY = pieces.Average(p => (p.Lo.Y + p.Hi.Y) / 2f);
			float cursor = pieces[0].Lo.X;
			var moves = new Dictionary<string, PlacementTransform>();
			foreach (var p in pieces)
			{
				var shift = new Vector3(cursor - p.Lo.X, middleY - (p.Lo.Y + p.Hi.Y) / 2f, -p.Lo.Z);
				moves[p.Object.Id] = p.Object.Transform with { Position = p.Object.Transform.Position + shift };
				cursor += p.Hi.X - p.Lo.X + gap;
			}
			_assembled = pieces.ToDictionary(p => p.Object.Id, p => p.Object.Transform);
			if (!session.TransformBatch(moves))
			{
				_assembled = null;
				StudioLog.Warn(Part, "row refused by Studio (a piece locked by another collaborator?)");
				return;
			}
			_rowSelection = SelectionVersion(session);
			AssetsOverlay.RowIds = moves.Keys.ToArray();
			StudioLog.Info(Part, $"in a row: {moves.Count} piece(s), gap {gap:0.00} m");
		}

		private static long _rowSelection;

		private static long SelectionVersion(StudioSession session) => session.SelectionVersion;

		// Called by the panel's timer: a new selection ends the row without moving anything.
		private static void CheckRowSelection()
		{
			if (InRow && Session() is { } session && SelectionVersion(session) != _rowSelection)
			{
				ForgetRow();
			}
		}

		private static void ForgetRow()
		{
			_assembled = null;
			AssetsOverlay.RowIds = Array.Empty<string>();
		}
	}
}
