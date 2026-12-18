// SPDX-License-Identifier: GPL-3.0-only
// The splines, curves placed in the scene to lay objects along.
// A spline has an id, a name, its points in game metres, and is open or closed. Its curve is Studio's road curve
// (NCWE.Core.RoadSpline, Catmull-Rom through the points), so a spline and a road bend the same way.
// Where splines are kept is behind ISplineStore, set in Splines.Store. ProjectSplineStore keeps them in the
// project: ChangeSet.Splines, a member of NCWE.Core's ChangeSet (id → the spline as JSON,
// null when there are none, so a project without splines saves byte for byte as before). Each edit is one step of
// Studio's own undo (EditorDocument.Execute), so Ctrl+Z, the modified flag, save and autosave carry it. Live
// carries it through ProjectDelta.Splines (SplineSync below). A Studio build without splines skips the member on read and
// drops the splines on its next save. The objects placed along a spline are ordinary Studio objects.
// The same member also carries per-object entries of other features under their own key prefix
// (TextureScaleModes.cs, "texture-scale:<object id>"): they are not splines, so the list skips them and an
// edit of the splines leaves them as they are.
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

internal sealed record Spline(string Id, string Name, ImmutableArray<Vector3> Points, bool Closed);

internal interface ISplineStore
{
	// What keeps the splines: "project" (in the project file, Studio's undo and Live).
	string Kind { get; }

	// False when the store cannot work in this build (the reason is logged once).
	bool Ready { get; }

	// The splines, by id order. Polled every frame by the drawing, so it must be cheap when nothing changed.
	ImmutableList<Spline> All(StudioSession session);

	// One edit, one undo step named by label: change gets the splines and answers the new list.
	void Edit(StudioSession session, string label, Func<ImmutableList<Spline>, ImmutableList<Spline>> change);

	// A new id, unique in this session's splines.
	string NewId(StudioSession session);

	// Raised when the splines change, by an edit, an undo, a redo, an opened project or a Live peer.
	event Action? Changed;
}

internal sealed class ProjectSplineStore : ISplineStore
{
	private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

	private object? _raw;

	private ImmutableList<Spline> _list = ImmutableList<Spline>.Empty;

	public string Kind => "project";

	public bool Ready => true;

	public event Action? Changed;

	internal static EditorDocument Document(StudioSession session) =>
		session.Document ?? throw new InvalidOperationException("the session has no document");

	internal static ImmutableDictionary<string, JsonElement>? Raw(ChangeSet changes) => changes.Splines;

	public ImmutableList<Spline> All(StudioSession session)
	{
		if (!Ready)
		{
			return ImmutableList<Spline>.Empty;
		}
		ImmutableDictionary<string, JsonElement>? raw = Raw(Document(session).Project.Changes);
		if (ReferenceEquals(raw, _raw))
		{
			return _list;
		}
		long started = System.Diagnostics.Stopwatch.GetTimestamp();
		_raw = raw;
		_list = raw == null ? ImmutableList<Spline>.Empty : raw.Select(kv => SplineJson.Read(kv.Key, kv.Value)).OfType<Spline>().OrderBy(s => SplineJson.Order(s.Id)).ThenBy(s => s.Id, StringComparer.Ordinal).ToImmutableList();
		double ms = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
		if (ms > 5)
		{
			StudioLog.Info(SplineTool.Part, $"{_list.Count} spline(s) read from the project in {ms:F1} ms");
		}
		Notify();
		return _list;
	}

	private bool _notifying;

	// The listeners (panel, Repeat's ghosts) run after the frame that saw the change, once however many changes it
	// saw, never inside the drawing.
	private void Notify()
	{
		if (_notifying)
		{
			return;
		}
		if (System.Threading.SynchronizationContext.Current is not { } ui)
		{
			Changed?.Invoke();
			return;
		}
		_notifying = true;
		ui.Post(_ =>
		{
			_notifying = false;
			try
			{
				Changed?.Invoke();
			}
			catch (Exception ex)
			{
				StudioLog.Error(SplineTool.Part, "a spline change listener failed", ex);
			}
		}, null);
	}

	public void Edit(StudioSession session, string label, Func<ImmutableList<Spline>, ImmutableList<Spline>> change)
	{
		if (!Ready)
		{
			throw new InvalidOperationException("this NCWE.Core has no ChangeSet.Splines");
		}
		ImmutableList<Spline> before = All(session);
		ImmutableList<Spline> after = change(before);
		if (ReferenceEquals(after, before))
		{
			return;
		}
		// Only the splines this edit changed are written again: the others keep their JSON, and the dictionary
		// shares its unchanged nodes with the one before, so an undo step costs the changed spline, not all.
		EditorDocument document = Document(session);
		ImmutableDictionary<string, JsonElement> raw = Raw(document.Project.Changes) ?? ImmutableDictionary<string, JsonElement>.Empty.WithComparers(StringComparer.Ordinal);
		Dictionary<string, Spline> old = before.ToDictionary(s => s.Id, StringComparer.Ordinal);
		HashSet<string> kept = after.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
		// Only splines leave: the store also holds per-object entries that are not splines (TextureScaleModes).
		raw = raw.RemoveRange(raw.Keys.Where(id => old.ContainsKey(id) && !kept.Contains(id)).ToList());
		foreach (Spline s in after)
		{
			if (!old.TryGetValue(s.Id, out Spline? was) || !ReferenceEquals(was, s))
			{
				raw = raw.SetItem(s.Id, SplineJson.Write(s));
			}
		}
		ChangeSet next = SplineJson.With(document.Project.Changes, raw.Count == 0 ? null : raw);
		document.Execute(label, next, false);
		All(session);
	}

	public string NewId(StudioSession session)
	{
		ImmutableList<Spline> all = All(session);
		int next = all.Count == 0 ? 1 : all.Max(s => SplineJson.Order(s.Id) is int n and < int.MaxValue ? n : 0) + 1;
		return "spline-" + next.ToString(CultureInfo.InvariantCulture);
	}
}

// The spline as JSON in ChangeSet.Splines and ProjectDelta.Splines: {"Name", "Closed", "Points": [[x, y, z], ...]}.
internal static class SplineJson
{
	internal static JsonElement Write(Spline s) => JsonSerializer.SerializeToElement(new JsonObject
	{
		["Name"] = s.Name,
		["Closed"] = s.Closed,
		["Points"] = new JsonArray(s.Points.Select(p => (JsonNode?)new JsonArray(p.X, p.Y, p.Z)).ToArray()),
	});

	// Null for a value that is not a spline (a peer's newer shape, a hand-edited file): it is skipped, not thrown.
	internal static Spline? Read(string id, JsonElement e)
	{
		try
		{
			if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("Points", out JsonElement points) || points.ValueKind != JsonValueKind.Array)
			{
				return null;
			}
			ImmutableArray<Vector3> pts = points.EnumerateArray()
				.Where(p => p.ValueKind == JsonValueKind.Array && p.GetArrayLength() >= 3)
				.Select(p => new Vector3(p[0].GetSingle(), p[1].GetSingle(), p[2].GetSingle())).ToImmutableArray();
			string name = e.TryGetProperty("Name", out JsonElement n) && n.ValueKind == JsonValueKind.String ? n.GetString()! : id;
			bool closed = e.TryGetProperty("Closed", out JsonElement c) && c.ValueKind == JsonValueKind.True;
			return new Spline(id, name, pts, closed);
		}
		catch (Exception ex)
		{
			StudioLog.Warn(SplineTool.Part, $"spline “{id}” not read: {ex.Message}");
			return null;
		}
	}

	internal static int Order(string id) => id.StartsWith("spline-", StringComparison.Ordinal) && int.TryParse(id.AsSpan(7), NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : int.MaxValue;

	// A copy of the change set (its record copy, which keeps every other member) with these splines.
	internal static ChangeSet With(ChangeSet changes, ImmutableDictionary<string, JsonElement>? splines)
	{
		return changes with { Splines = splines };
	}

	internal static bool Same(JsonElement a, JsonElement b) => a.ValueKind == b.ValueKind && a.GetRawText() == b.GetRawText();
}

// Live: the three delegates of NCWE.Core.ProjectSplineHooks, set once at startup.
internal static class SplineSync
{
	private static readonly JsonElement Removed = JsonDocument.Parse("null").RootElement.Clone();

	internal static bool Register()
	{
		ProjectSplineHooks.Between = Between;
		ProjectSplineHooks.ApplyTo = ApplyTo;
		ProjectSplineHooks.Split = Split;
		return true;
	}

	private static ImmutableDictionary<string, JsonElement>? Of(ProjectDelta d) => d.Splines;

	private static ProjectDelta With(ProjectDelta d, ImmutableDictionary<string, JsonElement>? splines)
	{
		return d with { Splines = splines };
	}

	// The splines added, changed (whole) or removed (a JSON null) between two states of the project.
	private static ProjectDelta Between(ProjectDelta delta, ProjectData before, ProjectData after)
	{
		try
		{
			ImmutableDictionary<string, JsonElement>? b = ProjectSplineStore.Raw(before.Changes), a = ProjectSplineStore.Raw(after.Changes);
			if (ReferenceEquals(a, b))
			{
				return delta;
			}
			ImmutableDictionary<string, JsonElement>.Builder diff = ImmutableDictionary.CreateBuilder<string, JsonElement>(StringComparer.Ordinal);
			foreach ((string id, JsonElement value) in a ?? ImmutableDictionary<string, JsonElement>.Empty)
			{
				if (b == null || !b.TryGetValue(id, out JsonElement old) || !SplineJson.Same(old, value))
				{
					diff[id] = value;
				}
			}
			foreach (string id in (b ?? ImmutableDictionary<string, JsonElement>.Empty).Keys)
			{
				if (a == null || !a.ContainsKey(id))
				{
					diff[id] = Removed;
				}
			}
			return diff.Count == 0 ? delta : With(delta, diff.ToImmutable());
		}
		catch (Exception ex)
		{
			StudioLog.Error(SplineTool.Part, "spline diff failed: this change's splines do not travel", ex);
			return delta;
		}
	}

	// The delta's splines on a change set; a spline the skip delta holds (this peer's pending edit) is left.
	private static ChangeSet ApplyTo(ChangeSet result, ProjectDelta delta, ProjectDelta? skip)
	{
		try
		{
			if (Of(delta) is not { Count: > 0 } incoming)
			{
				return result;
			}
			ImmutableDictionary<string, JsonElement>? pending = skip == null ? null : Of(skip);
			ImmutableDictionary<string, JsonElement> now = ProjectSplineStore.Raw(result) ?? ImmutableDictionary<string, JsonElement>.Empty.WithComparers(StringComparer.Ordinal);
			foreach ((string id, JsonElement value) in incoming)
			{
				if (pending?.ContainsKey(id) == true)
				{
					continue;
				}
				now = value.ValueKind == JsonValueKind.Null ? now.Remove(id) : now.SetItem(id, value.Clone());
			}
			return SplineJson.With(result, now.Count == 0 ? null : now);
		}
		catch (Exception ex)
		{
			StudioLog.Error(SplineTool.Part, "a peer's splines not applied", ex);
			return result;
		}
	}

	// Studio's Split builds its pieces from its own members: a big delta's splines go in a piece of their own.
	private static IReadOnlyList<ProjectDelta> Split(IReadOnlyList<ProjectDelta> pieces, ProjectDelta whole)
	{
		if (Of(whole) is not { Count: > 0 } splines || pieces.Any(p => ReferenceEquals(Of(p), splines)))
		{
			return pieces;
		}
		return pieces.Append(With(new ProjectDelta(), splines)).ToList();
	}
}

// The store in use, and what the tool, the drawing, Repeat and the MCP route ask of splines.
internal static class Splines
{
	public static ISplineStore Store { get; set; } = new ProjectSplineStore();

	public static Spline? Get(StudioSession session, string? id) => id == null ? null : Store.All(session).FirstOrDefault(s => s.Id == id);

	// A new spline from points, as one undo step; its id.
	public static string Create(StudioSession session, IEnumerable<Vector3> points, bool closed = false, string? name = null)
	{
		string id = Store.NewId(session);
		string shown = string.IsNullOrWhiteSpace(name) ? L.F("Spline {0}", id["spline-".Length..]) : name.Trim();
		Store.Edit(session, L.T("New spline"), list => list.Add(new Spline(id, shown, points.ToImmutableArray(), closed)));
		return id;
	}

	// Replaces one spline, as one undo step.
	public static void Change(StudioSession session, string id, string label, Func<Spline, Spline> change) =>
		Store.Edit(session, label, list =>
		{
			int i = list.FindIndex(s => s.Id == id);
			if (i < 0)
			{
				return list;
			}
			Spline next = change(list[i]);
			return next == list[i] ? list : list.SetItem(i, next);
		});

	public static void Delete(StudioSession session, string id) =>
		Store.Edit(session, L.T("Delete spline"), list => list.Any(s => s.Id == id) ? list.RemoveAll(s => s.Id == id) : list);

	// Studio's undo and redo (the splines are in its history).
	public static bool Undo(StudioSession session)
	{
		if (!ProjectSplineStore.Document(session).CanUndo)
		{
			return false;
		}
		session.Undo();
		return true;
	}

	public static bool Redo(StudioSession session)
	{
		if (!ProjectSplineStore.Document(session).CanRedo)
		{
			return false;
		}
		session.Redo();
		return true;
	}

	// The curves already sampled, by spline (a record never changed in place) and step: the drawing asks every frame.
	private static readonly ConditionalWeakTable<Spline, Dictionary<float, List<(int, Vector3)>>> Sampled = new();

	// The curve through the points, each sample with the index of the point its segment starts from. A closed
	// spline's curve goes back to its first point, with the tangents of a loop. Cached: never change the list.
	public static List<(int Segment, Vector3 Point)> Curve(Spline s, float step = 0.25f)
	{
		Dictionary<float, List<(int, Vector3)>> bySteps = Sampled.GetValue(s, _ => new Dictionary<float, List<(int, Vector3)>>());
		lock (bySteps)
		{
			if (!bySteps.TryGetValue(step, out List<(int, Vector3)>? curve))
			{
				bySteps[step] = curve = Sample(s, step);
			}
			return curve;
		}
	}

	// A step that keeps a spline under `samples` points: the control polygon's length bounds the curve's.
	public static float StepFor(Spline s, int samples, float finest)
	{
		float chord = 0;
		for (int i = 1; i < s.Points.Length; i++)
		{
			chord += Vector3.Distance(s.Points[i - 1], s.Points[i]);
		}
		if (s.Closed && s.Points.Length > 2)
		{
			chord += Vector3.Distance(s.Points[^1], s.Points[0]);
		}
		// Rounded up to a power of two of the finest step, so a growing spline does not resample every frame.
		float step = finest;
		while (chord * 1.2f / step > samples)
		{
			step *= 2f;
		}
		return step;
	}

	private static List<(int Segment, Vector3 Point)> Sample(Spline s, float step)
	{
		ImmutableArray<Vector3> p = s.Points;
		if (p.Length < 2)
		{
			return p.Select(x => (0, x)).ToList();
		}
		if (!s.Closed || p.Length < 3)
		{
			return RoadSpline.SampleSegments(p, step);
		}
		int n = p.Length;
		ImmutableArray<Vector3>.Builder loop = ImmutableArray.CreateBuilder<Vector3>(n + 3);
		loop.Add(p[n - 1]);
		loop.AddRange(p);
		loop.Add(p[0]);
		loop.Add(p[1]);
		var curve = new List<(int, Vector3)> { (0, p[0]) };
		foreach ((int segment, Vector3 point) in RoadSpline.SampleSegments(loop.MoveToImmutable(), step))
		{
			if (segment >= 1 && segment <= n)
			{
				curve.Add((segment - 1, point));
			}
		}
		return curve;
	}

	public static float Length(Spline s) => RoadSpline.Length(Curve(s).Select(c => c.Point).ToList());

	// Places along the curve from its start: by step, one every `amount` metres, the first on the start; by count,
	// `amount` places from the start to the end (an open spline) or spread around the loop (a closed one). Each place
	// has the curve's heading there, in degrees (RepeatPatterns.YawToward). At most `max` places.
	public static List<(Vector3 At, float Heading)> Along(Spline s, bool byCount, float amount, int max)
	{
		var places = new List<(Vector3, float)>();
		List<Vector3> pts = Curve(s, StepFor(s, 4000, 0.25f)).Select(c => c.Point).ToList();
		if (pts.Count < 2)
		{
			return places;
		}
		var lengths = new float[pts.Count - 1];
		float total = 0;
		for (int i = 0; i < lengths.Length; i++)
		{
			lengths[i] = Vector3.Distance(pts[i], pts[i + 1]);
			total += lengths[i];
		}
		if (total < 1e-4f)
		{
			return places;
		}
		int n;
		float step;
		if (byCount)
		{
			n = Math.Clamp((int)amount, 1, max);
			step = n == 1 ? 0 : s.Closed ? total / n : total / (n - 1);
		}
		else
		{
			step = MathF.Max(amount, 0.01f);
			n = Math.Min((int)MathF.Floor(total / step + 1e-4f) + 1, max);
			if (s.Closed && n > 1 && (n - 1) * step >= total - 1e-4f)
			{
				n--;
			}
		}
		int segment = 0;
		float start = 0;
		for (int k = 0; k < n; k++)
		{
			float d = step * k;
			while (segment < lengths.Length - 1 && d > start + lengths[segment] + 1e-4f)
			{
				start += lengths[segment];
				segment++;
			}
			float t = lengths[segment] > 0 ? Math.Clamp((d - start) / lengths[segment], 0, 1) : 0;
			places.Add((Vector3.Lerp(pts[segment], pts[segment + 1], t), RepeatPatterns.YawToward(pts[segment + 1] - pts[segment])));
		}
		return places;
	}
}
