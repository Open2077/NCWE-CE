// SPDX-License-Identifier: GPL-3.0-only
// The MCP route of the splines.
// view_settings {"check_spline": {...}}: RenderSettings.Apply hands the request here, Serialize adds the
// answer under "spline". The request, by "action":
//   list            (default) every spline: id, name, closed, points, length; and the store's kind
//   create          points [[x, y, z], ...] (two at least), closed, name; select true selects it in the tool
//   edit            id, then any of: name, closed, points (all of them), move {index, to: [x, y, z]},
//                   insert {index, at: [x, y, z]}, delete_point index. One undo step each
//   delete          id
//   undo, redo      Studio's undo and redo (the splines are in its history)
//   tool            on true or false: the Spline tool, as its button does
//   select          id (null lets go), point
//   pointer         a gesture as the pointer makes it in the 3D view: phase "press" | "move" | "release", at
//                   [x, y, z] (a game point, projected with the last frame) or pixel [x, y], button "left" | "right"
//   key             name of a key (Enter, Escape, Delete, A, C, Z with ctrl true): what the tool does with it
//   repeat          id, then Repeat's Path mode along that spline on the selection: step (metres) or count, facing
//                   "same" | "follow", place true makes the copies (else the ghosts only)
//   state           the tool: on, selected, point, adding
//   stats           the cost: the last and highest frame's drawing (ms, samples), and timed here: sampling every
//                   spline's curve and Repeat's places along each (step 2 m), in ms; reset true clears the highest
//   long            points (count), length (metres): a test spline of that many points along a winding line
// Each answer holds the splines and the tool's state after it. It runs on Studio's UI thread; the MCP thread waits
// for it (5 s at most).
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using NCWE.Core;
using NCWE.Render;

namespace NCWE.Studio;

public static class SplineChecks
{
	// Never throws.
	public static JsonObject? Handle(JsonElement request)
	{
		try
		{
			if (RepeatSection.Ui == null)
			{
				return new JsonObject { ["error"] = "Studio's UI context is not attached" };
			}
			string text = request.GetRawText();
			if (Environment.CurrentManagedThreadId == RepeatSection.UiThread)
			{
				return Run(text);
			}
			JsonObject? answer = null;
			using var done = new ManualResetEventSlim();
			RepeatSection.Ui.Post(_ =>
			{
				try
				{
					answer = Run(text);
				}
				catch (Exception ex)
				{
					StudioLog.Error(SplineTool.Part, "spline request failed", ex);
					answer = new JsonObject { ["error"] = ex.Message };
				}
				finally
				{
					done.Set();
				}
			}, null);
			return done.Wait(TimeSpan.FromSeconds(5)) ? answer : new JsonObject { ["error"] = "the UI thread did not answer in 5 s" };
		}
		catch (Exception ex)
		{
			StudioLog.Error(SplineTool.Part, "spline request failed", ex);
			return new JsonObject { ["error"] = ex.Message };
		}
	}

	private static JsonObject Run(string text)
	{
		using JsonDocument json = JsonDocument.Parse(text);
		JsonElement r = json.RootElement;
		if (SplineTool.Session is not { } session)
		{
			return new JsonObject { ["error"] = "no session" };
		}
		string action = Str(r, "action") ?? "list";
		var answer = new JsonObject { ["action"] = action };
		switch (action)
		{
			case "list":
			case "state":
				break;
			case "stats":
			{
				var watch = System.Diagnostics.Stopwatch.StartNew();
				int samples = 0, places = 0;
				foreach (Spline s in Splines.Store.All(session))
				{
					samples += Splines.Curve(s, Splines.StepFor(s, 600, 0.5f)).Count;
				}
				double curveMs = watch.Elapsed.TotalMilliseconds;
				watch.Restart();
				foreach (Spline s in Splines.Store.All(session))
				{
					places += Splines.Along(s, false, 2f, RepeatPatterns.MaxCopies).Count;
				}
				answer["draw_ms_last"] = Math.Round(SplineTool.LastDrawMs, 3);
				answer["draw_ms_max"] = Math.Round(SplineTool.MaxDrawMs, 3);
				answer["draw_samples"] = SplineTool.LastSamples;
				answer["curve_ms"] = Math.Round(curveMs, 3);
				answer["curve_samples"] = samples;
				answer["along_ms"] = Math.Round(watch.Elapsed.TotalMilliseconds, 3);
				answer["along_places"] = places;
				if (Bool(r, "reset") == true)
				{
					SplineTool.ResetStats();
				}
				break;
			}
			case "notes":
			{
				// Checks of NoteHandles.cs: draw {start, end, height}, drag {handle, delta}, card {index, value}.
				Vector3 V(JsonElement e) => new(e[0].GetSingle(), e[1].GetSingle(), e[2].GetSingle());
				if (r.TryGetProperty("draw", out JsonElement draw))
				{
					answer["drawn"] = NoteHandles.CheckDraw(session, V(draw.GetProperty("start")), V(draw.GetProperty("end")), draw.GetProperty("height").GetSingle());
				}
				if (r.TryGetProperty("drag", out JsonElement drag))
				{
					NoteHandles.CheckDrag(session, drag.GetProperty("handle").GetInt32(), V(drag.GetProperty("delta")));
				}
				if (r.TryGetProperty("card", out JsonElement card))
				{
					NoteHandles.CheckCard(card.GetProperty("index").GetInt32(), card.GetProperty("value").GetDouble());
				}
				if (Bool(r, "follow") == true)
				{
					answer["follow"] = NoteHandles.CheckFollow(session);
				}
				if (Bool(r, "undo") == true)
				{
					session.Undo();
				}
				answer["note"] = NoteHandles.State(session);
				break;
			}
			case "texture_row":
				// The texture-scale row of the Inspector.
				TextureScaleRow.Check(r, answer);
				break;
			case "space":
				// Checks of SpaceMode.cs: see SpaceMode.Check.
				SpaceMode.Check(r, answer, session);
				break;
			case "rectangle":
			{
				// Checks of SelectionTools.cs: rect [x0, y0, x1, y1] in view pixels, xray and
				// decals set the toggles first; Studio's own SelectInRectangle runs, as Shift + drag does.
				if (!r.TryGetProperty("rect", out JsonElement rect) || rect.GetArrayLength() != 4 || SplineTool.Controller is not { } rc)
				{
					return Error("rectangle needs rect [x0, y0, x1, y1] and a frame drawn");
				}
				SelectionTools.SetForCheck(Bool(r, "xray"), Bool(r, "decals"));
				Vector2 viewportPixels = rc.ViewportPixels;
				int count = session.SelectInRectangle(new Vector2(rect[0].GetSingle(), rect[1].GetSingle()), new Vector2(rect[2].GetSingle(), rect[3].GetSingle()), viewportPixels, false);
				IReadOnlyList<string> ids = session.SelectedIds;
				answer["selected"] = count;
				answer["selection"] = ids.Count;
				answer["decals_selected"] = ids.Count(id => SelectionTools.IsDecal(session, id));
				answer["xray"] = SelectionTools.XRay;
				answer["decals"] = SelectionTools.Decals;
				break;
			}
			case "long":
			{
				int count = Math.Clamp(Int(r, "points") ?? 200, 2, 5000);
				float length = Num(r, "length") ?? 2000f;
				Vector3 from = Vec(r, "from") ?? new Vector3(-1771, -942, 7.62f);
				var points = Enumerable.Range(0, count).Select(i =>
				{
					float t = i / (float)(count - 1);
					return from + new Vector3(t * length, MathF.Sin(t * 40f) * 30f, 0);
				});
				answer["id"] = Splines.Create(session, points, false, "Long test");
				break;
			}
			case "create":
			{
				List<Vector3> points = Points(r, "points");
				if (points.Count < 2)
				{
					return Error("create needs two points at least");
				}
				string id = Splines.Create(session, points, Bool(r, "closed") ?? false, Str(r, "name"));
				if (Bool(r, "select") == true)
				{
					SplineTool.SetActive(true);
					SplineTool.Select(id);
				}
				answer["id"] = id;
				break;
			}
			case "edit":
			{
				if (Str(r, "id") is not { } id || Splines.Get(session, id) is null)
				{
					return Error("edit needs the id of a spline");
				}
				if (Str(r, "name") is { Length: > 0 } name)
				{
					Splines.Change(session, id, "rename", s => s with { Name = name.Trim() });
				}
				if (Bool(r, "closed") is bool closed)
				{
					Splines.Change(session, id, "close", s => s with { Closed = closed });
				}
				if (r.TryGetProperty("points", out _))
				{
					List<Vector3> points = Points(r, "points");
					if (points.Count < 2)
					{
						return Error("points needs two points at least");
					}
					Splines.Change(session, id, "points", s => s with { Points = points.ToImmutableArray() });
				}
				if (r.TryGetProperty("move", out JsonElement move) && Int(move, "index") is int mi && Vec(move, "to") is { } to)
				{
					Splines.Change(session, id, "move a point", s => mi >= 0 && mi < s.Points.Length ? s with { Points = s.Points.SetItem(mi, to) } : s);
				}
				if (r.TryGetProperty("insert", out JsonElement insert) && Int(insert, "index") is int ii && Vec(insert, "at") is { } at)
				{
					Splines.Change(session, id, "insert a point", s => s with { Points = s.Points.Insert(Math.Clamp(ii, 0, s.Points.Length), at) });
				}
				if (Int(r, "delete_point") is int di)
				{
					Splines.Change(session, id, "delete a point", s => di >= 0 && di < s.Points.Length && s.Points.Length > 2 ? s with { Points = s.Points.RemoveAt(di) } : s);
				}
				break;
			}
			case "delete":
				if (Str(r, "id") is not { } deleted || Splines.Get(session, deleted) is null)
				{
					return Error("delete needs the id of a spline");
				}
				Splines.Delete(session, deleted);
				if (SplineTool.SelectedId == deleted)
				{
					SplineTool.Select(null);
				}
				break;
			case "undo":
				answer["done"] = Splines.Undo(session);
				SplineTool.Follow();
				break;
			case "redo":
				answer["done"] = Splines.Redo(session);
				SplineTool.Follow();
				break;
			case "tool":
				SplineTool.SetActive(Bool(r, "on") ?? true);
				break;
			case "select":
				SplineTool.SetActive(true);
				SplineTool.Select(Str(r, "id"), Int(r, "point"));
				break;
			case "pointer":
			{
				if (SplineTool.Controller is not { } controller)
				{
					return Error("no frame drawn yet");
				}
				Vector2? pixel = Vec(r, "at") is { } game ? SplineTool.Project(game) : r.TryGetProperty("pixel", out JsonElement px) && px.GetArrayLength() >= 2 ? new Vector2(px[0].GetSingle(), px[1].GetSingle()) : null;
				if (pixel is not { } p)
				{
					return Error("pointer needs at (in front of the camera) or pixel");
				}
				int phase = Str(r, "phase") switch { "move" => 1, "release" => 2, _ => 0 };
				bool right = Str(r, "button") == "right";
				answer["pixel"] = new JsonArray(p.X, p.Y);
				answer["taken"] = SplineTool.Pointer(controller, p, phase, left: !right && phase != 2, right: right && phase == 0);
				break;
			}
			case "key":
			{
				if (Str(r, "name") is not { } name || !Enum.TryParse(name, true, out Windows.System.VirtualKey key))
				{
					return Error("key needs a name (Enter, Escape, Delete, A, C, Z)");
				}
				answer["taken"] = Bool(r, "ctrl") == true ? CtrlKey(key) : SplineTool.Key(key);
				break;
			}
			case "repeat":
				if (Str(r, "id") is not { } along || Splines.Get(session, along) is null)
				{
					return Error("repeat needs the id of a spline");
				}
			{
				// Repeat's own MCP route does the rest, as a request to it would: the Path mode set along the spline.
				RepeatModes.SetAlong(along);
				var set = new JsonObject { ["mode"] = "path" };
				if (Num(r, "count") is float count)
				{
					set["path_spacing"] = "count";
					set["path_count"] = count;
				}
				else
				{
					set["path_spacing"] = "step";
					set["path_step"] = Num(r, "step") ?? 2f;
				}
				set["path_facing"] = Str(r, "facing") == "same" ? "same" : "follow";
				var request = new JsonObject { ["set"] = set };
				if (Bool(r, "place") == true)
				{
					request["place"] = true;
				}
				using JsonDocument repeatRequest = JsonDocument.Parse(request.ToJsonString());
				answer["repeat"] = RepeatChecks.Handle(repeatRequest.RootElement);
				break;
			}
			default:
				return Error($"unknown action “{action}”");
		}
		answer["store"] = Splines.Store.Kind;
		answer["splines"] = new JsonArray(Splines.Store.All(session).Select(Describe).ToArray<JsonNode?>());
		answer["tool"] = new JsonObject
		{
			["on"] = SplineTool.Active, ["selected"] = SplineTool.SelectedId, ["point"] = SplineTool.SelectedPoint, ["adding"] = SplineTool.Adding,
		};
		return answer;
	}

	// The tool's Ctrl keys, as Ctrl held would make them.
	private static bool CtrlKey(Windows.System.VirtualKey key)
	{
		if (SplineTool.Session is not { } session)
		{
			return false;
		}
		return key switch
		{
			Windows.System.VirtualKey.Z => Splines.Undo(session),
			Windows.System.VirtualKey.Y => Splines.Redo(session),
			_ => false,
		};
	}

	internal static JsonObject Describe(Spline s) => new()
	{
		["id"] = s.Id,
		["name"] = s.Name,
		["closed"] = s.Closed,
		["length"] = Math.Round(Splines.Length(s), 3),
		["points"] = new JsonArray(s.Points.Select(p => (JsonNode?)new JsonArray(Math.Round(p.X, 3), Math.Round(p.Y, 3), Math.Round(p.Z, 3))).ToArray()),
	};

	private static JsonObject Error(string text) => new() { ["error"] = text };

	internal static string? Str(JsonElement r, string name) => r.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

	internal static bool? Bool(JsonElement r, string name) => r.TryGetProperty(name, out JsonElement v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;

	internal static int? Int(JsonElement r, string name) => r.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;

	internal static float? Num(JsonElement r, string name) => r.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Number ? v.GetSingle() : null;

	internal static Vector3? Vec(JsonElement r, string name) =>
		r.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Array && v.GetArrayLength() >= 2
			? new Vector3(v[0].GetSingle(), v[1].GetSingle(), v.GetArrayLength() >= 3 ? v[2].GetSingle() : 0f)
			: null;

	private static List<Vector3> Points(JsonElement r, string name)
	{
		var points = new List<Vector3>();
		if (r.TryGetProperty(name, out JsonElement list) && list.ValueKind == JsonValueKind.Array)
		{
			foreach (JsonElement p in list.EnumerateArray())
			{
				if (p.ValueKind == JsonValueKind.Array && p.GetArrayLength() >= 2)
				{
					points.Add(new Vector3(p[0].GetSingle(), p[1].GetSingle(), p.GetArrayLength() >= 3 ? p[2].GetSingle() : 0f));
				}
			}
		}
		return points;
	}
}
