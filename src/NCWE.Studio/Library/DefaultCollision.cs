// SPDX-License-Identifier: GPL-3.0-only
// A collision box on every mesh placed from the Library.
// A mesh added in NCWE has no collision in the game: the player walks through it unless someone
// remembers "Fit collision". Studio's FitCollisionToSelection fits a box to the mesh's bounds and
// attaches it (it follows the mesh), but only on demand, and it selects the new boxes.
// - Placed (StudioSession.AddMesh calls it before each return) queues the mesh
//   Studio just added and selected.
// - Fit runs when StudioSession stores mesh assets (StudioEvents.MeshAssetsChanged, raised after
//   SetWorldAssets and SetWorldAssetsDelta) and once right after a placement, never per frame. It fits the
//   box as Studio does, once the mesh's geometry has streamed in: its bounds in game space, attached to the
//   mesh, added through StudioSession.Apply (its own undo step, "Default collision"). The selection is left
//   alone, so the placed mesh stays selected for the gizmo. A mesh still not loaded after 30 s is
//   dropped from the queue at the next assets change (logged).
// - Per object: delete its box. For everything: view_settings place.default_collision (default on).
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Numerics;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

internal static class DefaultCollision
{
	private const string Part = "collision";
	public static bool Enabled { get; set; } = true;

	private const long WaitMs = 30000;

	private static readonly List<(string Id, long Since)> Pending = new();

	private static StudioSession? _session;

	private static bool _subscribed;

	// Called before each return of StudioSession.AddMesh: the added mesh is the selection.
	public static void Placed(StudioSession session)
	{
		try
		{
			if (!Enabled)
			{
				return;
			}
			var selected = (IReadOnlyList<ScenePlacement>)session.SelectedObjects()!;
			if (selected.Count == 1 && selected[0].Added != null && selected[0].Mesh != null && !Pending.Exists(p => p.Id == selected[0].Id))
			{
				Pending.Add((selected[0].Id, Environment.TickCount64));
				_session = session;
				if (!_subscribed)
				{
					_subscribed = true;
					StudioEvents.MeshAssetsChanged += Fit;
				}
				// The mesh may be loaded already: one pass after this placement returns.
				StudioEvents.RecheckMeshes();
			}
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "placed mesh not queued for its collision", ex);
		}
	}

	// UI thread, from StudioEvents.MeshAssetsChanged: fits the boxes whose meshes have loaded.
	private static void Fit()
	{
		if (Pending.Count == 0 || _session is not { } session)
		{
			return;
		}
		try
		{
			EditorDocument document = session.Document;
			IReadOnlyDictionary<ulong, MeshAsset> assets = session.Assets;
			foreach ((string id, long since) in Pending.ToArray())
			{
				ScenePlacement? item = document.TryGetObject(id);
				if (item == null || item.Deleted || item.Mesh == null)
				{
					Pending.RemoveAll(p => p.Id == id);
					continue;
				}
				if (!assets.TryGetValue(session.MeshKeyFor(id, item.Mesh), out MeshAsset? asset))
				{
					if (Environment.TickCount64 - since > WaitMs)
					{
						Pending.RemoveAll(p => p.Id == id);
						StudioLog.Warn(Part, $"{item.Name}: geometry not loaded after {WaitMs / 1000} s, no default collision");
					}
					continue;
				}
				Pending.RemoveAll(p => p.Id == id);
				Vector3 a = Coordinates.ViewToGame(asset.Bounds.Min), b = Coordinates.ViewToGame(asset.Bounds.Max);
				Vector3 low = Vector3.Min(a, b), high = Vector3.Max(a, b);
				var collision = new AuthoredCollision(AuthoredCollision.NewId(), item.Name + " collision", item.Transform,
					ImmutableArray.Create(CollisionShape.Box(Vector3.Max((high - low) / 2f, new Vector3(0.02f)), (high + low) / 2f)))
				{
					AttachedTo = item.Id,
				};
				session.Apply(() => document.AddCollision(collision, L.T("Default collision")));
				StudioLog.Info(Part, $"{item.Name}: default collision box {high.X - low.X:F2} x {high.Y - low.Y:F2} x {high.Z - low.Z:F2} m");
			}
		}
		catch (Exception ex)
		{
			Pending.Clear();
			StudioLog.Error(Part, "default collision not added", ex);
		}
	}
}
