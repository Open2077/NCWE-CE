// SPDX-License-Identifier: GPL-3.0-only
// The face gesture of the gap fill.
// A piece is selected, E is pressed with the pointer toward the gap (or a face handle is dragged): the face towards
// the pointer is grabbed and slides along its normal, stopping on the neighbours' facing faces and on whole
// multiples of the piece's length (the rail). Copy and Tile place copies of the piece through GapFillSolver and
// GapFill.Apply (one undo step, the texture hand-off included); Stretch scales the piece itself, its opposite face
// fixed. Two selected pieces take their facing faces without aiming. Enter applies, Esc cancels.
// This file holds the state and the maths; GapFillDraw.cs draws it, GapFillHooks.cs is what Studio calls.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;
using NCWE.Studio.Viewport;

namespace NCWE.Studio;

public enum FaceFillMode
{
	Copy,
	Tile,
	Stretch,
}

// One place the face can stop: a neighbour's facing face, or a whole multiple of the piece's length.
internal sealed class RailStop
{
	// Distance from the grabbed face's own plane, along its normal.
	public float D;

	public string? Id;

	public string Name = "";

	public OBox? Box;

	// Degrees between the neighbour's face and the grabbed one (0 when parallel).
	public float Angle;

	// The largest lateral offset of the neighbour's centre on the grabbed face's two other axes, metres.
	public float Offset;

	public int Offset_Axis;

	public int Multiple;

	public bool Tick => Id == null;
}

internal sealed class GestureState
{
	public StudioSession Session = null!;

	public EditorDocument Document = null!;

	public ViewportController? Controller;

	public GapFill.Entry Source = null!;

	public GapFill.Entry? Other;

	public int SelectedCount = 1;

	public int Axis, Sign;

	public Vector3 N, FaceCentre;

	// The piece's length along the grabbed axis.
	public float Length;

	public List<RailStop> Rail = new();

	public int Target = -1;

	public float Dist;

	public FaceFillMode Mode = FaceFillMode.Tile;

	public bool ModeChosen;

	// Set after Recompute.
	public FillPlan? Plan;

	public Gap? Gap;

	public bool Valid;

	public string? Refusal;

	public float Factor = 1f;

	public List<string> Warnings = new();

	// For Stretch: the transform the piece ends in.
	public PlacementTransform? StretchTo;

	// A pointer drag of a face handle started the gesture: the release applies.
	public bool FromHandle;

	// Started without a pointer (the MCP route): the real pointer does not move the face.
	public bool Scripted;

	public RailStop? TargetStop => Target >= 0 && Target < Rail.Count ? Rail[Target] : null;
}

public static class GapFillGesture
{
	private const string Part = "gap-fill";

	private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

	// Neighbours farther than this along the normal are not targets.
	private const float Reach = 30f;

	// The capture of a detent: 14 px, in metres between 2 cm and 25 cm.
	private const float CapturePx = 14f;

	private const float MinCapture = 0.02f, MaxCapture = 0.25f;

	private const float MinGap = 0.01f;

	private const float TileFrom = 0.75f;

	private const int MaxTicks = 8;

	internal static GestureState? Cur { get; private set; }

	// The ids the last applied Copy or Tile created.
	internal static IReadOnlyList<string> LastCreated { get; private set; } = Array.Empty<string>();

	public static bool Active => Cur != null;

	// The gesture ended (applied or cancelled), raised on the UI thread after its overlay is cleared.
	internal static event Action? Ended;

	// ---- Begin ----

	// Starts the gesture on the selection (`ids`, else the session's). With `faceSpec` ("+0", "-1", axis index and
	// sign of the piece's box) that face is grabbed; with two pieces their facing faces; otherwise the face under
	// or toward `pixel`. Answers false, with the reason in the status bar, when nothing starts.
	internal static bool Begin(StudioSession session, ViewportController? controller, Vector2? pixel, string? faceSpec = null, IReadOnlyList<string>? ids = null, string? mode = null, bool fromHandle = false)
	{
		try
		{
			Cancel(quiet: true);
			LastCreated = Array.Empty<string>();
			if (session.Document is not EditorDocument document)
			{
				return false;
			}
			ids ??= session.SelectedIds ?? Array.Empty<string>();
			List<GapFill.Entry> entries = ids.Distinct().Select(id => GapFill.EntryOf(session, id)).OfType<GapFill.Entry>().ToList();
			if (entries.Count == 0)
			{
				Say(session, L.T("Fill: select a piece, or two pieces facing each other."));
				return false;
			}
			GapFillAdapters.Attach(session);
			var state = new GestureState { Session = session, Document = document, Controller = controller, SelectedCount = ids.Count, Scripted = controller == null && pixel == null };
			string? primary = session.SelectedId;
			if (entries.Count == 2 && faceSpec == null)
			{
				if (!BeginPair(state, entries, primary))
				{
					Say(session, L.T("Fill: no gap between the two pieces."));
					return false;
				}
			}
			else
			{
				state.Source = entries.FirstOrDefault(e => e.Id == primary) ?? entries[0];
				if (!state.Source.Item.CanEdit)
				{
					Say(session, L.T("Fill: this piece cannot be edited."));
					return false;
				}
				if (!ChooseFace(state, faceSpec, pixel))
				{
					Say(session, L.T("Fill: point at the gap side of the piece, then press E."));
					return false;
				}
			}
			SetFace(state);
			FillRail(state);
			state.Target = state.Rail.FindIndex(s => !s.Tick);
			if (state.Target < 0 && state.Rail.Count > 0)
			{
				state.Target = 0;
			}
			state.Dist = state.TargetStop?.D ?? state.Length;
			if (fromHandle)
			{
				// The press is on the face itself: it slides from there.
				state.FromHandle = true;
				state.Target = -1;
				state.Dist = 0.001f;
			}
			if (mode != null)
			{
				state.Mode = ParseMode(mode);
				state.ModeChosen = true;
			}
			Cur = state;
			GapFillAdapters.Show(L.T("Fill"), "", Hints());
			Recompute(state);
			return true;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "fill gesture not started", ex);
			Cur = null;
			return false;
		}
	}

	private static (string, string)[] Hints() => new[]
	{
		("E", L.T("fill")), ("C", L.T("copy")), ("T", L.T("tile")), ("S", L.T("stretch")), ("Tab", L.T("next target")), ("Enter", L.T("apply")), ("Esc", L.T("cancel")),
	};

	private static FaceFillMode ParseMode(string mode) => mode.ToLowerInvariant() switch { "copy" => FaceFillMode.Copy, "stretch" => FaceFillMode.Stretch, _ => FaceFillMode.Tile };

	private static bool BeginPair(GestureState state, List<GapFill.Entry> pair, string? primary)
	{
		GapFill.Entry source = pair.FirstOrDefault(e => e.Id == primary) ?? pair[0];
		GapFill.Entry other = pair.First(e => e != source);
		var boxes = new List<OBox> { source.Box, other.Box };
		if (GapSolver.TryGap(boxes, 0, 1, 60f) is not { } gap)
		{
			return false;
		}
		// Dir runs from A to B: the source's outward normal is Dir when it is A.
		Vector3 n = gap.A == 0 ? gap.Dir : -gap.Dir;
		int axis = 0;
		float best = -1f;
		for (int i = 0; i < 3; i++)
		{
			float c = MathF.Abs(Vector3.Dot(source.Box.Axis(i), n));
			if (c > best)
			{
				best = c;
				axis = i;
			}
		}
		state.Source = source;
		state.Other = other;
		state.Axis = axis;
		state.Sign = Vector3.Dot(source.Box.Axis(axis), n) >= 0 ? 1 : -1;
		state.Mode = FaceFillMode.Tile;
		state.ModeChosen = true;
		return source.Item.CanEdit;
	}

	private static bool ChooseFace(GestureState state, string? spec, Vector2? pixel)
	{
		OBox box = state.Source.Box;
		if (spec is { Length: 2 } && (spec[0] == '+' || spec[0] == '-') && spec[1] is >= '0' and <= '2')
		{
			state.Axis = spec[1] - '0';
			state.Sign = spec[0] == '+' ? 1 : -1;
			return true;
		}
		if (pixel is not { } cursor || state.Controller == null || GapFillView.Of(state.Controller) is not { } view)
		{
			return false;
		}
		(Vector3 origin, Vector3 dir) = view.Ray(cursor);
		if (HitFace(box, origin, dir) is { } hit)
		{
			state.Axis = hit.Axis;
			state.Sign = hit.Sign;
			return true;
		}
		// No hit: the face whose direction on the screen matches the pointer's, from the box's centre.
		if (view.Project(box.Center) is not { } centre)
		{
			return false;
		}
		Vector2 want = cursor - centre;
		if (want.LengthSquared() < 1f)
		{
			return false;
		}
		want = Vector2.Normalize(want);
		float best = 0.2f;
		bool found = false;
		foreach (FaceInfo face in GapFillAdapters.Faces(box))
		{
			if (view.Project(face.Centre) is not { } at || (at - centre).LengthSquared() < 1f)
			{
				continue;
			}
			float score = Vector2.Dot(Vector2.Normalize(at - centre), want);
			if (score > best)
			{
				best = score;
				state.Axis = face.Axis;
				state.Sign = face.Sign;
				found = true;
			}
		}
		return found;
	}

	// The face of the box a ray enters, or null.
	private static (int Axis, int Sign)? HitFace(in OBox box, Vector3 origin, Vector3 dir)
	{
		float near = float.NegativeInfinity, far = float.PositiveInfinity;
		int axis = -1, sign = 1;
		for (int i = 0; i < 3; i++)
		{
			float o = Vector3.Dot(origin - box.Center, box.Axis(i)), d = Vector3.Dot(dir, box.Axis(i)), h = box.HalfOf(i);
			if (MathF.Abs(d) < 1e-6f)
			{
				if (MathF.Abs(o) > h)
				{
					return null;
				}
				continue;
			}
			float t0 = (-h - o) / d, t1 = (h - o) / d;
			int enter = d > 0 ? -1 : 1;
			if (t0 > t1)
			{
				(t0, t1) = (t1, t0);
			}
			if (t0 > near)
			{
				near = t0;
				axis = i;
				sign = enter;
			}
			far = MathF.Min(far, t1);
		}
		return axis >= 0 && near <= far && far > 0 ? (axis, sign) : null;
	}

	private static void SetFace(GestureState state)
	{
		OBox box = state.Source.Box;
		state.N = box.Axis(state.Axis) * state.Sign;
		state.FaceCentre = box.Center + state.N * box.HalfOf(state.Axis);
		state.Length = 2f * box.HalfOf(state.Axis);
	}

	// ---- The rail ----

	private static void FillRail(GestureState s)
	{
		OBox src = s.Source.Box;
		var stops = new List<RailStop>();
		foreach ((string id, OBox box) in Neighbours(s))
		{
			if (Stop(s, src, id, box) is { } stop)
			{
				stops.Add(stop);
			}
		}
		if (s.Other != null)
		{
			stops.RemoveAll(x => x.Id == s.Other.Id);
			if (Stop(s, src, s.Other.Id, s.Other.Box, s.Other.Item.Name) is { } pair)
			{
				stops.Add(pair);
			}
		}
		stops.Sort((a, b) => a.D.CompareTo(b.D));
		// Two neighbours within a centimetre are one stop: a project object wins over a game object.
		var kept = new List<RailStop>();
		foreach (RailStop stop in stops)
		{
			if (kept.Count > 0 && stop.D - kept[^1].D < 0.01f)
			{
				if (s.Document.TryGetObject(stop.Id!) != null && s.Document.TryGetObject(kept[^1].Id!) == null)
				{
					kept[^1] = stop;
				}
				continue;
			}
			kept.Add(stop);
		}
		float limit = kept.Count > 0 ? kept[^1].D + s.Length : s.Length * 3f;
		for (int m = 1; m <= MaxTicks && m * s.Length <= MathF.Min(limit, Reach); m++)
		{
			float d = m * s.Length;
			if (!kept.Any(k => MathF.Abs(k.D - d) < 0.01f))
			{
				kept.Add(new RailStop { D = d, Multiple = m, Name = $"{m}L" });
			}
		}
		kept.Sort((a, b) => a.D.CompareTo(b.D));
		s.Rail = kept;
	}

	// The candidate for one neighbour, or null when it is not in front of the face.
	private static RailStop? Stop(GestureState s, in OBox src, string id, in OBox box, string? name = null)
	{
		Vector3 n = s.N;
		Vector3 d = box.Center - src.Center;
		float offset = 0f;
		int offsetAxis = 0;
		for (int j = 0; j < 3; j++)
		{
			if (j == s.Axis)
			{
				continue;
			}
			Vector3 u = src.Axis(j);
			float along = MathF.Abs(Vector3.Dot(d, u));
			if (src.HalfOf(j) + box.Reach(u) - along < MinGap)
			{
				return null;
			}
			if (along > offset)
			{
				offset = along;
				offsetAxis = j;
			}
		}
		float dist = Vector3.Dot(d, n) - box.Reach(n) - src.HalfOf(s.Axis);
		if (dist < 0.001f || dist > Reach)
		{
			return null;
		}
		float best = 0f;
		for (int i = 0; i < 3; i++)
		{
			best = MathF.Max(best, MathF.Abs(Vector3.Dot(box.Axis(i), n)));
		}
		float angle = best >= GapSolver.SameAxis ? 0f : MathF.Acos(Math.Clamp(best, -1f, 1f)) * 180f / MathF.PI;
		string label = name ?? (s.Document.TryGetObject(id) is { } item ? item.Name : L.T("game object"));
		return new RailStop { D = dist, Id = id, Name = label, Box = box, Angle = angle, Offset = offset, Offset_Axis = offsetAxis };
	}

	// The drawn meshes around the piece as oriented boxes in game space, the piece itself left out. Terrain and
	// whole buildings (a box over 80 m) are no target.
	private static IEnumerable<(string, OBox)> Neighbours(GestureState s)
	{
		if (s.Session._renderer is not D3DRenderer renderer
			|| s.Session._assets is not Dictionary<ulong, MeshAsset> assets
			|| renderer.RenderedWorldCamera is not CameraFrame frame)
		{
			StudioLog.Warn(Part, "no drawn scene to read the neighbours from");
			yield break;
		}
		OBox src = s.Source.Box;
		float radius = src.Half.Length() + Reach + 40f;
		foreach (DrawnPlacement item in renderer.DrawnPlacements)
		{
			if (item.Id == s.Source.Id || !assets.TryGetValue(item.MeshHash, out MeshAsset? mesh))
			{
				continue;
			}
			OBox box = ToGame(mesh.Bounds, item.RelativeModel, frame.Origin);
			if (Vector3.Distance(box.Center, src.Center) > radius || box.Reach(Vector3.UnitX) > 40f || box.Reach(Vector3.UnitY) > 40f || box.Reach(Vector3.UnitZ) > 40f)
			{
				continue;
			}
			yield return (item.Id, box);
		}
	}

	private static OBox ToGame(Bounds3 local, Matrix4x4 model, Vector3 origin)
	{
		Vector3 r0 = new(model.M11, model.M12, model.M13), r1 = new(model.M21, model.M22, model.M23), r2 = new(model.M31, model.M32, model.M33);
		Vector3 scale = new(r0.Length(), r1.Length(), r2.Length());
		Vector3 half = Vector3.Abs((local.Max - local.Min) * 0.5f * scale);
		Vector3 centreView = Vector3.Transform((local.Min + local.Max) * 0.5f, model) + origin;
		Vector3 centre = Coordinates.ViewToGame(centreView);
		Vector3 Axis(Vector3 r, float length) => Vector3.Normalize(Coordinates.ViewToGame(centreView + (length > 1e-6f ? r / length : Vector3.UnitX)) - centre);
		return new OBox(centre, Axis(r0, scale.X), Axis(r1, scale.Y), Axis(r2, scale.Z), half);
	}

	// ---- Moving the face ----

	// The pointer at `pixel`: the face follows the cursor along its normal and stops on a rail stop within the
	// capture. Alt held: no stop.
	internal static void Move(Vector2 pixel)
	{
		if (Cur is not { } s || s.Controller == null || GapFillView.Of(s.Controller) is not { } view)
		{
			return;
		}
		(Vector3 o, Vector3 d) = view.Ray(pixel);
		Vector3 w = s.FaceCentre - o;
		float b = Vector3.Dot(s.N, d), de = Vector3.Dot(s.N, w), e = Vector3.Dot(d, w);
		float denom = 1f - b * b;
		if (denom < 1e-5f)
		{
			return;
		}
		float raw = (b * e - de) / denom;
		float capture = MaxCapture;
		if (view.Project(s.FaceCentre + s.N * raw) is { } p0 && view.Project(s.FaceCentre + s.N * (raw + 0.1f)) is { } p1 && Vector2.Distance(p0, p1) > 0.5f)
		{
			capture = Math.Clamp(CapturePx * 0.1f / Vector2.Distance(p0, p1), MinCapture, MaxCapture);
		}
		SetRaw(s, raw, GapFillAdapters.AltHeld ? 0f : capture);
	}

	// A raw distance, with the stop it falls in when within `capture` metres.
	internal static void SetRaw(GestureState s, float raw, float capture)
	{
		int hit = -1;
		float best = capture;
		for (int i = 0; i < s.Rail.Count; i++)
		{
			float gap = MathF.Abs(s.Rail[i].D - raw);
			if (gap <= best)
			{
				best = gap;
				hit = i;
			}
		}
		if (hit >= 0)
		{
			s.Target = hit;
			s.Dist = s.Rail[hit].D;
		}
		else
		{
			s.Target = -1;
			s.Dist = MathF.Max(0.001f, Snapping.StudioSnapOn ? Snapping.OnGrid(raw, Snapping.Step(0)) : raw);
		}
		Recompute(s);
	}

	internal static void NextTarget(int step)
	{
		if (Cur is not { } s || s.Rail.Count == 0)
		{
			return;
		}
		s.Target = s.Target < 0 ? (step > 0 ? 0 : s.Rail.Count - 1) : (s.Target + step + s.Rail.Count) % s.Rail.Count;
		s.Dist = s.Rail[s.Target].D;
		Recompute(s);
	}

	internal static void SetMode(FaceFillMode mode)
	{
		if (Cur is not { } s)
		{
			return;
		}
		s.Mode = mode;
		s.ModeChosen = true;
		Recompute(s);
	}

	// ---- The result ----

	private static void Recompute(GestureState s)
	{
		try
		{
			if (!s.ModeChosen)
			{
				s.Mode = s.Dist >= TileFrom * s.Length ? FaceFillMode.Tile : FaceFillMode.Stretch;
			}
			s.Warnings = new List<string>();
			s.Plan = null;
			s.StretchTo = null;
			s.Valid = false;
			s.Refusal = null;
			s.Factor = 1f;
			OBox box = s.Source.Box;
			RailStop? stop = s.TargetStop;
			if (stop is { Tick: false })
			{
				if (stop.Angle > 0.1f)
				{
					s.Warnings.Add(L.F("not parallel {0}°", stop.Angle.ToString("0")));
				}
				if (stop.Offset > 0.01f && stop.Box is { } target && LateralOffset(s, target) > 0.01f)
				{
					s.Warnings.Add(L.F("offset {0} cm on {1}", (LateralOffset(s, target) * 100f).ToString("0"), "XYZ"[stop.Offset_Axis].ToString()));
				}
			}
			if (s.SelectedCount > 1 && s.Other == null)
			{
				s.Warnings.Add(L.F("1 of {0}", s.SelectedCount));
			}
			if (s.Mode == FaceFillMode.Stretch)
			{
				float k = (s.Length + s.Dist) / s.Length;
				if (s.Dist < 0.001f || k > 20f)
				{
					s.Refusal = L.T("stretch out of range");
				}
				else
				{
					s.Factor = k;
					Vector3 centre = box.Center + s.N * (s.Dist / 2f);
					PlacementTransform t = s.Source.Item.Transform;
					Vector3 origin = GapSolver.Origin(box, t.Position, s.Axis, k, Quaternion.Identity, centre);
					int component = GapFill.ScaleComponent(s.Source, s.Axis);
					Vector3 scale = t.Scale;
					scale = component == 0 ? new Vector3(scale.X * k, scale.Y, scale.Z) : component == 1 ? new Vector3(scale.X, scale.Y * k, scale.Z) : new Vector3(scale.X, scale.Y, scale.Z * k);
					s.StretchTo = new PlacementTransform(origin, t.Rotation, scale);
					s.Valid = true;
				}
			}
			else if (s.Dist < MinGap)
			{
				s.Refusal = L.T("gap too small");
			}
			else
			{
				var gap = new Gap
				{
					A = 0,
					B = 1,
					Dir = s.N,
					Length = s.Dist,
					Lateral = Vector3.Zero,
					AngleDegrees = stop?.Angle ?? 0f,
					ReachA = box.HalfOf(s.Axis),
					ReachB = stop?.Box?.Reach(s.N) ?? 0f,
					FaceA = s.FaceCentre,
					FaceB = s.FaceCentre + s.N * s.Dist,
				};
				s.Gap = gap;
				var options = new FillOptions { Style = s.Mode == FaceFillMode.Copy ? FillStyle.OneStretched : FillStyle.Fit, Flush = FillFlush.A };
				FillPlan plan = GapSolver.MakePlan(gap, box, stop?.Box ?? box, box, options);
				s.Plan = plan;
				if (plan.Action != "fill")
				{
					s.Refusal = plan.Refused ?? plan.Action;
				}
				else
				{
					s.Valid = true;
					s.Factor = plan.Pieces.Max(p => p.K);
					s.Warnings.AddRange(plan.Warnings.Where(w => w.StartsWith("stretch ×", StringComparison.Ordinal)));
				}
			}
			if (s.Valid)
			{
				float tex = MathF.Max(s.Factor, 1f / MathF.Max(s.Factor, 1e-3f));
				if (tex > 1.1f)
				{
					s.Warnings.Add(L.F("texture ×{0}", s.Factor.ToString("0.00")));
				}
			}
			if (s.Refusal != null)
			{
				s.Warnings.Add(s.Refusal);
			}
			GapFillAdapters.Show(ModeName(s.Mode), Detail(s), Hints());
			GapFillDraw.Build(s);
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "fill result not computed", ex);
			s.Valid = false;
		}
	}

	// How far the target's centre lies off the grabbed face's centre line, on the face's own two axes.
	private static float LateralOffset(GestureState s, in OBox target)
	{
		Vector3 d = target.Center - s.Source.Box.Center;
		float worst = 0f;
		for (int j = 0; j < 3; j++)
		{
			if (j != s.Axis)
			{
				worst = MathF.Max(worst, MathF.Abs(Vector3.Dot(d, s.Source.Box.Axis(j))));
			}
		}
		return worst;
	}

	internal static string ModeName(FaceFillMode mode) => mode switch { FaceFillMode.Copy => L.T("Copy"), FaceFillMode.Stretch => L.T("Stretch"), _ => L.T("Tile") };

	internal static string Detail(GestureState s)
	{
		int count = s.Mode == FaceFillMode.Stretch ? 1 : s.Plan?.Pieces.Count ?? 0;
		string target = s.TargetStop is { } t ? t.Name : L.T("no target");
		return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{count} · {s.Dist:0.000} m · ×{s.Factor:0.00} · → {target}");
	}

	// ---- Apply and cancel ----

	internal static bool Apply()
	{
		if (Cur is not { } s)
		{
			return false;
		}
		try
		{
			if (!s.Valid)
			{
				GapFillAdapters.Show(ModeName(s.Mode), s.Refusal ?? L.T("nothing to apply"), Hints());
				return false;
			}
			string name = s.Source.Item.Name;
			if (s.Mode == FaceFillMode.Stretch)
			{
				GapFill.ApplyStretch(s.Session, s.Document, s.Source, s.StretchTo!.Value);
				End();
				Say(s.Session, L.F("Stretched {0} to {1} m (×{2})", name, (s.Length * s.Factor).ToString("0.000"), s.Factor.ToString("0.00")));
				return true;
			}
			var found = new GapFill.Found { Gap = s.Gap!, A = s.Source, B = s.Source, Source = s.Source, Plan = s.Plan! };
			int copies = s.Plan!.Pieces.Count;
			float span = s.Dist;
			float factor = s.Factor;
			int steps = GapFill.Apply(s.Session, s.Document, new List<GapFill.Found> { found });
			LastCreated = found.Created;
			End();
			Say(s.Session, found.Applied
				? L.F("Filled {0} m with {1} copies of {2} (×{3})", span.ToString("0.000"), copies, name, factor.ToString("0.00"))
				: L.F("Nothing placed: {0}", found.Skipped ?? steps.ToString()));
			return found.Applied;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "fill gesture not applied", ex);
			End();
			return false;
		}
	}

	internal static void Cancel(bool quiet = false)
	{
		if (Cur is not { } s)
		{
			return;
		}
		End();
		if (!quiet)
		{
			Say(s.Session, L.T("Fill cancelled."));
		}
	}

	private static void End()
	{
		Cur = null;
		GapFillAdapters.Hide();
		GapFillDraw.Clear();
		try
		{
			Ended?.Invoke();
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "a listener of the fill gesture's end failed", ex);
		}
	}

	private static void Say(StudioSession session, string text) => session.Status = text;
}
