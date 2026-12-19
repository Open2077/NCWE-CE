// SPDX-License-Identifier: GPL-3.0-only
// The box cage of the selection and its pivot.
// With the Select, Move, Rotate or Scale tool and no transform running, the selection gets a thin outline of its box
// (one object: its own box, turned with it; several: the box around them all, along the world's axes) and an orange
// diamond on the pivot Studio's gizmo turns about.
// Faces() gives the box's six faces, for the handles another feature draws on them (the gap fill's face gesture):
// each face's axis and sign, its centre and plane in game space, and its four corners on screen this frame.
// Changed fires when the box or the view moves. The box is measured again only when the selection or the document
// changes, never per frame; the screen corners are projected per frame.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using ImGuiNET;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;
using NCWE.Studio.Viewport;

namespace NCWE.Studio;

public static class Cage
{
	private const string Part = "cage";
	// One face: axis 0, 1, 2 is the box's own X, Y (north), Z (up); sign +1 or -1; Centre and Plane in game space,
	// the plane's normal pointing out of the box; Quad, the face's corners in view pixels (null when behind the camera).
	public readonly record struct Face(int Axis, int Sign, Vector3 Centre, Plane Plane, Vector2[]? Quad);

	private static Vector3[]? _corners;

	private static long _selection = long.MinValue, _revision = long.MinValue;

	private static Matrix4x4 _lastView;

	private static Face[] _faces = Array.Empty<Face>();

	private static bool _failed;

	public static bool Shown { get; private set; }

	// The faces of the box drawn this frame; empty when no cage shows.
	public static IReadOnlyList<Face> Faces() => _faces;

	public static event Action? Changed;

	// Corner i of a box: bit 0 picks X, bit 1 Y, bit 2 Z (min or max), the order AnnotateMarks.ObjectCorners gives.
	private static readonly (int A, int B)[] Edges = Enumerable.Range(0, 8)
		.SelectMany(a => new[] { 1, 2, 4 }.Where(bit => (a & bit) == 0).Select(bit => (a, a | bit))).ToArray();

	// ObjectCorners' bits follow the box's view axes (X, up, south-north): bit 1 is the game's Z, bit 2 its Y.
	private static readonly int[] BitOfAxis = { 1, 4, 2 };

	internal static void Draw(ViewportController controller, ImDrawListPtr dl, CameraFrame frame, Vector2 viewport, Func<Vector3, Vector2?> project)
	{
		if (_failed)
		{
			return;
		}
		try
		{
			Shown = false;
			if (!Wanted(controller, out StudioSession? session) || Corners(session!) is not { } c)
			{
				Clear();
				return;
			}
			Shown = true;
			Vector2?[] px = c.Select(project).ToArray();
			uint under = KeyStrip.Colour(0f, 0f, 0f, 0.45f), line = KeyStrip.Colour(0.92f, 0.94f, 0.97f, 0.7f);
			foreach ((int a, int b) in Edges)
			{
				if (px[a] is { } pa && px[b] is { } pb)
				{
					dl.AddLine(pa, pb, under, 3f);
					dl.AddLine(pa, pb, line, 1.2f);
				}
			}
			Faces(c, px);
			if (Pivot(session!) is { } pivot && project(pivot) is { } pp)
			{
				uint orange = KeyStrip.Colour(0.96f, 0.6f, 0.13f, 1f);
				Vector2[] d = { pp + new Vector2(0, -7), pp + new Vector2(7, 0), pp + new Vector2(0, 7), pp + new Vector2(-7, 0) };
				dl.AddQuadFilled(d[0], d[1], d[2], d[3], under);
				dl.AddQuadFilled(d[0] * 0.8f + pp * 0.2f, d[1] * 0.8f + pp * 0.2f, d[2] * 0.8f + pp * 0.2f, d[3] * 0.8f + pp * 0.2f, orange);
			}
			if (frame.ViewProjection != _lastView)
			{
				_lastView = frame.ViewProjection;
				Changed?.Invoke();
			}
		}
		catch (Exception ex)
		{
			// Once: a failure here would otherwise log at every frame.
			_failed = true;
			StudioLog.Error(Part, "selection cage off for this run", ex);
		}
	}

	private static void Clear()
	{
		if (_faces.Length > 0)
		{
			_faces = Array.Empty<Face>();
			Changed?.Invoke();
		}
	}

	// A cage with the four transform tools and a selection, out of a G/R/S modal, a gizmo drag and mesh editing.
	private static bool Wanted(ViewportController controller, out StudioSession? session)
	{
		session = controller.Session;
		if (session == null || controller.Modal != null)
		{
			return false;
		}
		int tool = (int)controller.Tool;
		return tool is >= 0 and <= 3
			&& session.Selected != null
			&& session.Previews == null
			&& session.MeshEditing is not true;
	}

	// The selection's box in game space, measured again on a new selection or a document change.
	internal static Vector3[]? Corners(StudioSession session)
	{
		long selection = session.SelectionVersion;
		long revision = (session.Document)?.Revision ?? 0;
		if (selection == _selection && revision == _revision && _corners != null)
		{
			return _corners;
		}
		IReadOnlyList<ScenePlacement> objects = RepeatSection.Editable(session);
		Vector3[][] boxes = objects.Select(o => AnnotateMarks.ObjectCorners(session, o.Id)).OfType<Vector3[]>().ToArray();
		if (boxes.Length == 0)
		{
			// Bounds not loaded yet: measured again next frame.
			_corners = null;
			return null;
		}
		_selection = selection;
		_revision = revision;
		if (boxes.Length == 1)
		{
			_corners = boxes[0];
		}
		else
		{
			Vector3 lo = boxes.SelectMany(b => b).Aggregate(Vector3.Min), hi = boxes.SelectMany(b => b).Aggregate(Vector3.Max);
			// Same bit order as ObjectCorners: bit 0 X, bit 1 the game's Z, bit 2 the game's Y.
			_corners = Enumerable.Range(0, 8).Select(i => new Vector3((i & 1) == 0 ? lo.X : hi.X, (i & 4) == 0 ? lo.Y : hi.Y, (i & 2) == 0 ? lo.Z : hi.Z)).ToArray();
		}
		Changed?.Invoke();
		return _corners;
	}

	private static void Faces(Vector3[] c, Vector2?[] px)
	{
		Vector3 centre = c.Aggregate(Vector3.Zero, (a, b) => a + b) / 8f;
		var faces = new Face[6];
		int n = 0;
		for (int axis = 0; axis < 3; axis++)
		{
			int bit = BitOfAxis[axis];
			foreach (int sign in new[] { -1, 1 })
			{
				int[] ids = Enumerable.Range(0, 8).Where(i => ((i & bit) != 0) == (sign > 0)).ToArray();
				// Around the face: the two other bits walked as a loop (00, 01, 11, 10).
				int[] others = new[] { 1, 2, 4 }.Where(b => b != bit).ToArray();
				int baseId = sign > 0 ? bit : 0;
				int[] loop = { baseId, baseId | others[0], baseId | others[0] | others[1], baseId | others[1] };
				Vector3 fc = ids.Aggregate(Vector3.Zero, (a, i) => a + c[i]) / 4f;
				Vector3 normal = Vector3.Normalize(fc - centre);
				if (!float.IsFinite(normal.X))
				{
					normal = Vector3.UnitZ;
				}
				Vector2[]? quad = loop.All(i => px[i].HasValue) ? loop.Select(i => px[i]!.Value).ToArray() : null;
				faces[n++] = new Face(axis, sign, fc, new Plane(normal, -Vector3.Dot(normal, fc)), quad);
			}
		}
		_faces = faces;
	}

	// The pivot Studio's gizmo turns about, in game space.
	private static Vector3? Pivot(StudioSession session)
	{
		object? m = session.GizmoPivot(true);
		return m is Matrix4x4 pivot ? Coordinates.ViewToGame(pivot.Translation) : null;
	}
}
