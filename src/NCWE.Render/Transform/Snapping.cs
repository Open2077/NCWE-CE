// SPDX-License-Identifier: GPL-3.0-only
// Snapping as in Unreal and Blender.
// What Studio 1.0.0 does (ViewportController and Gizmo):
// - The Snap toggle hands the native gizmo one step (TranslateSnap 0.5 m, RotateSnap 15 degrees,
//   scale 0.1), and the gizmo snaps the MOVE from where the drag started: an object off the grid
//   stays off it. The steps live in Studio's settings file only; no window changes them.
// - Object snap (on, no switch; Alt held turns it off silently) pulls each world component of a
//   move onto the faces of nearby boxes.
// - V held: vertex onto vertex (works, unchanged).
// Here:
// - Steps: TranslateStep, RotateStep, ScaleStep, read by Gizmo.Manipulate
//   in place of Studio's. Steps apply when Studio's Snap toggle is on; Ctrl held inverts it, on every path (the
//   gizmo, the tools' handles), as Studio's own G, R and S already do. Shift is the precision.
// - While a drag snaps, the key strip says the step in use (GizmoAxes, ModalHooks).
// - World grid: for a move, the native gizmo snaps nothing; GizmoAxes.Constrain puts each axis the
//   handle drives on the absolute grid of TranslateStep (world mode), or moves by whole steps along
//   the object's own axis (local mode). Grid on wins over object snap for those axes.
// - ObjectSnap off: the move is the raw gizmo move (Track), without Studio's box snap.
// - Precision: Shift held slows the move to PrecisionFactor, anchored where Shift went
//   down, without a jump when it goes up.
// Switches: view_settings snap.grid, snap.objects, snap.translate_step, snap.rotate_step,
// snap.scale_step, snap.precision_factor. Studio's own Snap toggle still turns
// stepping on and off; precision works with or without it.
using System;
using System.Numerics;
using System.Runtime.InteropServices;
using NCWE.Core;

namespace NCWE.Render;

public static class Snapping
{
	// Off by default: of 389 game meshes at the city hall, none
	// sits on a 0.5 m or 1 m world grid, so a move by steps from where the object is keeps it lined
	// up with the game's set. On: for new builds laid module against module.
	public static bool Grid { get; set; } = false;

	public static bool ObjectSnap { get; set; } = true;

	// Place on surfaces: a move puts the pivot where the cursor's ray meets the first drawn object that is
	// not selected (GizmoAxes.Surface), kept on the axes the move may take: the gizmo's centre or a G move
	// on no axis lands on the point, an arrow or G on one axis slides to the point's place along it, a plane
	// handle or G on a plane to its place in the plane. No grid step applies to a landing.
	public static bool Surface { get; set; } = false;

	// How near a neighbour's face must be for object snap to take it (metres), the same at any camera
	// distance. Studio's own grows with the camera's distance (1.2 % of it, 3 cm to 1 m).
	public static float Reach { get; set; } = 0.1f;

	public static float TranslateStep { get; set; } = 0.5f;

	public static float RotateStep { get; set; } = 15f;

	public static float ScaleStep { get; set; } = 0.1f;

	public static float PrecisionFactor { get; set; } = 0.1f;

	// Studio's Snap toggle, from its toolbar button's change event (SplineHooks.Attach).
	public static bool ToggleOn { get; set; }

	// Steps apply: the toggle, inverted while Ctrl is held.
	public static bool StudioSnapOn => ToggleOn != CtrlHeld;

	public static int Operation { get; private set; }

	[DllImport("user32.dll")]
	private static extern short GetAsyncKeyState(int key);

	public static bool CtrlHeld => (GetAsyncKeyState(0x11) & 0x8000) != 0;

	public static bool ShiftHeld => (GetAsyncKeyState(0x10) & 0x8000) != 0;

	// The step Studio uses for an operation (0 move, 1 turn, 2 scale).
	public static float Step(int operation) => operation switch { 1 => RotateStep, 2 => ScaleStep, _ => TranslateStep };

	public static string StepText(int operation, float step) => operation switch
	{
		1 => step.ToString("0.#", NCWE.Core.L.Culture) + "°",
		2 => "×" + step.ToString("0.###", NCWE.Core.L.Culture),
		_ => step.ToString("0.###", NCWE.Core.L.Culture) + " m",
	};

	// Called first by Gizmo.Manipulate: the snap the native gizmo gets. Null when no step applies
	// (the toggle off, or on with Ctrl held) and for a move on the world grid (Constrain snaps it), Studio's step
	// otherwise.
	public static float? NativeStep(int operation, float? studio)
	{
		Operation = operation;
		if (!StudioSnapOn)
		{
			return null;
		}
		return operation == 0 && Grid ? null : Step(operation);
	}

	// A position on the world grid along one axis (absolute view space; a grid of step s in view
	// space is the game's grid of step s, the axes being swapped and signed only).
	public static float OnGrid(float value, float step) => MathF.Round(value / step) * step;
}
