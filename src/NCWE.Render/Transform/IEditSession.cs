// SPDX-License-Identifier: GPL-3.0-only
// What the object tools of this project (box snap, gizmo axes, repeat ghosts, gap fill readout) read from Studio's
// session. NCWE.Render cannot name StudioSession, which implements this interface (StudioSession.EditSession.cs).
using System;
using System.Collections.Generic;
using NCWE.Core;

namespace NCWE.Render;

internal interface IEditSession
{
	D3DRenderer Renderer { get; }

	// The loaded meshes, by key.
	Dictionary<ulong, MeshAsset> MeshAssets { get; }

	// The selected ids.
	HashSet<string> SelectionSet { get; }

	// The status bar text.
	string Status { get; set; }

	// Studio's own picking, as a click: the nearest drawn object along the ray that accept lets through.
	(DrawnPlacement Item, float Distance)? NearestDrawn(Ray3 ray, CameraFrame frame, Func<DrawnPlacement, bool>? accept, bool lights);

	IReadOnlyList<ScenePlacement> SelectedObjects();

	bool IsLocked(string id);
}
