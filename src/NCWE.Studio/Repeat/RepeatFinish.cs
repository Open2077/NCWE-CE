// SPDX-License-Identifier: GPL-3.0-only
// Randomise and Drop to of the Repeat section (every mode, after its copies).
// - Randomise: each copy moves by up to ± offset metres in X and Y and turns by up to ± yaw degrees, drawn in copy
// - Drop to Ground: each copy's lowest corner goes onto the first surface below it (StudioSession.GroundBelow,
//   from 2 m above, 600 m deep, the selection ignored). Only what is loaded around the camera counts; a copy with
//   no surface below keeps its height, and the tag says how many.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

internal static partial class RepeatModes
{
	internal static readonly StackPanel FinishPanel = new() { Spacing = 8 };

	internal static readonly NumberBox JitterOffset = NewBox(0, 100, 0.1, 0);

	internal static readonly NumberBox JitterYaw = NewBox(0, 180, 5, 0);

	internal static readonly NumberBox JitterSeed = NewBox(0, int.MaxValue, 1, 1);

	internal static bool DropGround { get; private set; }

	// Copies that found no surface below on the last drop.
	internal static int DropMisses { get; private set; }

	private static Segments? _drop;

	private static void BuildFinish(Func<string, FrameworkElement, Grid> row)
	{
		var jitter = new Grid { ColumnSpacing = 4 };
		jitter.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		jitter.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		Grid.SetColumn(JitterYaw, 1);
		jitter.Children.Add(JitterOffset);
		jitter.Children.Add(JitterYaw);
		ToolTipService.SetToolTip(JitterOffset, L.T("Each copy moves by up to this many metres, east and north"));
		ToolTipService.SetToolTip(JitterYaw, L.T("Each copy turns by up to this many degrees"));
		FinishPanel.Children.Add(row(L.T("Randomise (m · °)"), jitter));
		var seed = new Grid { ColumnSpacing = 6 };
		seed.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		seed.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		var draw = new Button { Content = L.T("New seed") };
		draw.Click += (_, _) => Guard("new draw", NewJitter);
		Grid.SetColumn(draw, 1);
		seed.Children.Add(JitterSeed);
		seed.Children.Add(draw);
		FinishPanel.Children.Add(row(L.T("Seed"), seed));
		_drop = new Segments(new[] { L.T("None"), L.T("Ground") }, i => { DropGround = i == 1; _touched?.Invoke(); });
		_drop.Set(0);
		FinishPanel.Children.Add(row(L.T("Drop to"), _drop.Root));
		foreach (NumberBox b in new[] { JitterOffset, JitterYaw, JitterSeed })
		{
			b.ValueChanged += (_, _) => Guard("field", () => _touched?.Invoke());
		}
	}

	internal static void NewJitter() => JitterSeed.Value = (double.IsFinite(JitterSeed.Value) ? JitterSeed.Value : 0) + 1;

	internal static void SetDrop(bool ground)
	{
		DropGround = ground;
		_drop?.Set(ground ? 1 : 0);
	}

	// The mode's copies, randomised then dropped.
	internal static List<PlacementTransform> Finish(StudioSession session, Vector3 pivot, IReadOnlyList<ScenePlacement> objects, List<PlacementTransform> places)
	{
		float offset = (float)Finite(JitterOffset.Value, 0), yaw = (float)Finite(JitterYaw.Value, 0);
		if (offset > 0 || yaw > 0)
		{
			var random = new Random((int)Math.Clamp(Finite(JitterSeed.Value, 1), 0, int.MaxValue));
			for (int i = 0; i < places.Count; i++)
			{
				float dx = (float)(random.NextDouble() * 2 - 1) * offset, dy = (float)(random.NextDouble() * 2 - 1) * offset;
				float dyaw = (float)(random.NextDouble() * 2 - 1) * yaw;
				PlacementTransform p = places[i];
				places[i] = p with { Position = p.Position + new Vector3(dx, dy, 0), Rotation = Quaternion.Concatenate(p.Rotation, RepeatPatterns.Rz(dyaw)) };
			}
		}
		DropMisses = 0;
		if (DropGround)
		{
			Drop(session, pivot, objects, places);
		}
		return places;
	}

	private static void Drop(StudioSession session, Vector3 pivot, IReadOnlyList<ScenePlacement> objects, List<PlacementTransform> places)
	{
		var ignore = new HashSet<string>(objects.Select(o => o.Id), StringComparer.Ordinal);
		List<Vector3> corners = objects.SelectMany(o => AnnotateMarks.ObjectCorners(session, o.Id) ?? new[] { o.Transform.Position }).ToList();
		for (int i = 0; i < places.Count; i++)
		{
			PlacementTransform p = places[i];
			float low = corners.Min(c => RepeatPatterns.Carry(p, pivot, c).Z);
			(float Z, string Id)? hit = session.GroundBelow(new Vector3(p.Position.X, p.Position.Y, low), 2f, 600f, ignore);
			if (hit is { } h)
			{
				places[i] = p with { Position = p.Position + new Vector3(0, 0, h.Z - low) };
			}
			else
			{
				DropMisses++;
			}
		}
	}
}
