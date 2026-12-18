// SPDX-License-Identifier: GPL-3.0-only
// The MCP route of the gap fill.
// view_settings {"check_fill": {...}}: RenderSettings.Apply hands the request here, Serialize adds the answer
// under "fill". The request:
//   action        "find" (the gaps with their default plan), "preview" (the plans), "apply" (places them)
//   dry_run       true: "apply" answers the plans and changes nothing
//   ids           the pieces; the selection when absent
//   between       [idA, idB]: only the gap between these two
//   source        "a" (default), "b", or the id of an object holding the asset to copy
//   style         "auto" (default: fit, or B moved closer under close_below), "fit", "whole_plus_stretched",
//                 "one_stretched", "close"
//   cut           "trim": the remainder of "whole_plus_stretched" or "family" is a copy cut to length; region true: a
//                 hole wider than the piece (or bounded on two axes) is filled in rows of copies; style "family"
//                 mixes the kit's lengths (the source's `_l100_`, `_l200_` siblings)
//   count         copies for "fit"; stretched_at "b" | "a" | "middle"; flush "a" | "b" | "aim"
//   close_below   metres under which "auto" moves B instead of filling (0.01); sliver (0.25); max_gap (60)
//   allow_shrink  true: the remainder of "whole_plus_stretched" may be a copy shorter than the source
//   gaps          indices to apply (all when absent)
//   action "gesture" drives the face gesture (GapFillGesture.cs) without the keyboard or the pointer; "op" is
//                 begin (id or ids, face "+0" to "-2" = side and box axis, mode copy|tile|stretch), move (distance
//                 metres along the normal, as a pointer would give it, with the detent; or target = rail index),
//                 mode, tab (step), apply, cancel, state (the default), handles (the face handles drawn in the last
//                 frame, with the Scale tool), handle (index: a press on that handle). Each answer holds the state: mode,
//                 distance, count, factor, warnings, the rail, the plan's copies, the status text.
// The answer: gaps (index, ids, axis, length, lateral, angle, plan with each copy's start, length, stretch, centre,
// position, yaw, scale), notes, and after an apply the ids created and the undo steps made. It runs on Studio's
// UI thread; the MCP thread waits for it (5 s at most).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

public static class GapFillChecks
{
	private const string Part = "gap-fill";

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
					StudioLog.Error(Part, "gap fill request failed", ex);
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
			StudioLog.Error(Part, "gap fill request failed", ex);
			return new JsonObject { ["error"] = ex.Message };
		}
	}

	private static JsonObject Run(string text)
	{
		var watch = Stopwatch.StartNew();
		using JsonDocument json = JsonDocument.Parse(text);
		JsonElement r = json.RootElement;
		if (RepeatSection.Session is not { } session
			|| session.Document is not EditorDocument document)
		{
			return new JsonObject { ["error"] = "no session" };
		}
		string action = Str(r, "action") ?? "find";
		if (action == "panel")
		{
			return GapFillPanel.Route(session, document, r, watch);
		}
		if (action == "gesture")
		{
			return Gesture(session, document, r, watch);
		}
		if (action == "meshedits")
		{
			return MeshEdited(document, r, watch);
		}
		var notes = new List<string>();
		var settings = new GapFill.Settings { Source = Str(r, "source") ?? "a" };
		FillOptions o = settings.Options;
		o.Style = Str(r, "style") switch
		{
			"fit" => FillStyle.Fit,
			"whole_plus_stretched" => FillStyle.WholePlusStretched,
			"one_stretched" => FillStyle.OneStretched,
			"family" => FillStyle.Family,
			"close" => FillStyle.Close,
			_ => FillStyle.Auto,
		};
		o.Flush = Str(r, "flush") switch { "b" => FillFlush.B, "aim" => FillFlush.Aim, _ => FillFlush.A };
		o.Trim = Str(r, "cut") == "trim";
		o.Region = r.TryGetProperty("region", out JsonElement regionOn) && regionOn.ValueKind == JsonValueKind.True;
		o.StretchedAt = Str(r, "stretched_at") switch { "a" => StretchAt.A, "middle" => StretchAt.Middle, _ => StretchAt.B };
		if (Num(r, "count") is { } count)
		{
			o.Count = (int)count;
		}
		if (Num(r, "close_below") is { } close)
		{
			o.CloseBelow = (float)close;
		}
		if (r.TryGetProperty("allow_shrink", out JsonElement shrink) && shrink.ValueKind == JsonValueKind.True)
		{
			o.AllowShrink = true;
		}
		if (Num(r, "sliver") is { } sliver)
		{
			o.Sliver = (float)sliver;
		}
		if (Num(r, "max_gap") is { } maxGap)
		{
			settings.MaxGap = (float)maxGap;
		}
		(string, string)? only = null;
		List<string> ids;
		if (r.TryGetProperty("between", out JsonElement between) && between.ValueKind == JsonValueKind.Array && between.GetArrayLength() == 2)
		{
			only = (between[0].GetString() ?? "", between[1].GetString() ?? "");
			ids = new List<string> { only.Value.Item1, only.Value.Item2 };
		}
		else if (r.TryGetProperty("ids", out JsonElement idArray) && idArray.ValueKind == JsonValueKind.Array)
		{
			ids = idArray.EnumerateArray().Select(e => e.GetString() ?? "").ToList();
		}
		else
		{
			ids = (session.SelectedObjects() as IReadOnlyList<ScenePlacement>)
				?.Select(p => p.Id).ToList() ?? new List<string>();
		}
		List<GapFill.Entry> entries = GapFill.Collect(session, ids, notes);
		List<GapFill.Found> found = GapFill.Analyse(session, entries, settings, notes, only);
		var answer = new JsonObject { ["action"] = action, ["pieces"] = entries.Count };
		bool apply = action == "apply" && !(r.TryGetProperty("dry_run", out JsonElement dry) && dry.ValueKind == JsonValueKind.True);
		HashSet<int>? chosenIndices = r.TryGetProperty("gaps", out JsonElement picks) && picks.ValueKind == JsonValueKind.Array
			? picks.EnumerateArray().Select(e => e.GetInt32()).ToHashSet() : null;
		if (apply)
		{
			List<GapFill.Found> chosen = found.Where((f, i) => (chosenIndices?.Contains(i) ?? true) && (f.Plan.Action == "fill" || f.Plan.Action == "move_b")).ToList();
			int depth = LinkedGroups.UndoDepth(document);
			int steps = chosen.Count == 0 ? 0 : GapFill.Apply(session, document, chosen);
			answer["steps_made"] = steps;
			answer["undo_depth_before"] = depth;
			answer["undo_depth_after"] = LinkedGroups.UndoDepth(document);
			answer["undo_top"] = new JsonArray(GapFill.UndoNames(document, 6).Select(n => (JsonNode?)n).ToArray());
			answer["created"] = new JsonArray(found.SelectMany(f => f.Created).Select(id => (JsonNode?)id).ToArray());
		}
		var gaps = new JsonArray();
		for (int i = 0; i < found.Count; i++)
		{
			gaps.Add(Describe(i, found[i], action != "find", chosenIndices?.Contains(i) ?? true));
		}
		answer["gaps"] = gaps;
		answer["notes"] = new JsonArray(notes.Select(n => (JsonNode?)n).ToArray());
		answer["ms"] = Math.Round(watch.Elapsed.TotalMilliseconds, 2);
		return answer;
	}

	private static JsonObject Gesture(StudioSession session, EditorDocument document, JsonElement r, Stopwatch watch)
	{
		string op = Str(r, "op") ?? "state";
		var answer = new JsonObject { ["op"] = op };
		int depth = LinkedGroups.UndoDepth(document);
		switch (op)
		{
			case "begin":
				List<string>? ids = r.TryGetProperty("ids", out JsonElement idArray) && idArray.ValueKind == JsonValueKind.Array
					? idArray.EnumerateArray().Select(e => e.GetString() ?? "").ToList()
					: Str(r, "id") is { } one ? new List<string> { one } : null;
				answer["ok"] = GapFillGesture.Begin(session, null, null, Str(r, "face"), ids, Str(r, "mode"));
				break;
			case "handles":
				answer["handles"] = new JsonArray(GapFillDraw.Handles.Select(h => (JsonNode?)new JsonObject { ["face"] = (h.Sign > 0 ? "+" : "-") + h.Axis, ["pixel"] = new JsonArray(Math.Round(h.Pixel.X), Math.Round(h.Pixel.Y)) }).ToArray());
				break;
			case "handle":
				// A press on handle `index` of the last frame's handles, as the pointer guard does it.
				if (Num(r, "index") is { } at && at >= 0 && at < GapFillDraw.Handles.Count)
				{
					GapFillDraw.Handle h = GapFillDraw.Handles[(int)at];
					answer["ok"] = GapFillGesture.Begin(session, null, null, (h.Sign > 0 ? "+" : "-") + h.Axis, null, null, fromHandle: true);
				}
				break;
			case "move":
				if (GapFillGesture.Cur is { } s)
				{
					if (Num(r, "distance") is { } distance)
					{
						GapFillGesture.SetRaw(s, (float)distance, (float)(Num(r, "capture") ?? 0.14));
					}
					else if (Num(r, "target") is { } index && index >= 0 && index < s.Rail.Count)
					{
						s.Target = (int)index;
						GapFillGesture.SetRaw(s, s.Rail[(int)index].D, 0.001f);
					}
				}
				break;
			case "mode":
				GapFillGesture.SetMode(Str(r, "mode") switch { "copy" => FaceFillMode.Copy, "stretch" => FaceFillMode.Stretch, _ => FaceFillMode.Tile });
				break;
			case "tab":
				GapFillGesture.NextTarget((int)(Num(r, "step") ?? 1));
				break;
			case "apply":
				answer["ok"] = GapFillGesture.Apply();
				answer["created"] = new JsonArray(GapFillGesture.LastCreated.Select(id => (JsonNode?)id).ToArray());
				answer["undo_depth_before"] = depth;
				answer["undo_depth_after"] = LinkedGroups.UndoDepth(document);
				answer["undo_top"] = new JsonArray(GapFill.UndoNames(document, 4).Select(n => (JsonNode?)n).ToArray());
				break;
			case "cancel":
				GapFillGesture.Cancel();
				break;
		}
		answer["status"] = session.Status;
		answer["active"] = GapFillGesture.Active;
		if (GapFillGesture.Cur is { } c)
		{
			answer["mode"] = c.Mode.ToString();
			answer["valid"] = c.Valid;
			answer["distance"] = Round(c.Dist);
			answer["length"] = Round(c.Length);
			answer["factor"] = Round(c.Factor);
			answer["count"] = c.Mode == FaceFillMode.Stretch ? 1 : c.Plan?.Pieces.Count ?? 0;
			answer["detail"] = GapFillGesture.Detail(c);
			answer["overlay"] = new JsonObject { ["lines"] = GapFillDraw.LineCount, ["fills"] = GapFillDraw.FillCount, ["build_ms"] = Math.Round(GapFillDraw.BuildMs, 3), ["append_ms_max"] = Math.Round(GapFillDraw.AppendMsMax, 4) };
			answer["normal"] = V(c.N);
			answer["face"] = (c.Sign > 0 ? "+" : "-") + c.Axis;
			answer["target"] = c.Target;
			answer["warnings"] = new JsonArray(c.Warnings.Select(w => (JsonNode?)w).ToArray());
			answer["rail"] = new JsonArray(c.Rail.Select(x => (JsonNode?)new JsonObject { ["d"] = Round(x.D), ["name"] = x.Name, ["tick"] = x.Tick, ["angle"] = Round(x.Angle), ["offset"] = Round(x.Offset) }).ToArray());
			if (c.StretchTo is { } to)
			{
				answer["stretch_to"] = new JsonObject { ["position"] = V(to.Position), ["scale"] = V(to.Scale) };
			}
			if (c.Plan is { Action: "fill" } plan)
			{
				answer["pieces"] = new JsonArray(plan.Pieces.Select(p => (JsonNode?)new JsonObject { ["start"] = Round(p.Start), ["length"] = Round(p.Length), ["k"] = Round(p.K), ["centre"] = V(p.Center) }).ToArray());
			}
		}
		answer["ms"] = Math.Round(watch.Elapsed.TotalMilliseconds, 2);
		return answer;
	}

	// action "meshedits": the edited meshes of the given objects (ids), each with the content signature and the file the
	// export would write it to. Objects with the same signature share one cooked mesh at export.
	private static JsonObject MeshEdited(EditorDocument document, JsonElement r, Stopwatch watch)
	{
		var ids = r.TryGetProperty("ids", out JsonElement list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().Select(e => e.GetString() ?? "").ToList() : new List<string>();
		var rows = new JsonArray();
		var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (string id in ids)
		{
			if (!document.Project.Changes.Added.TryGetValue(id, out NCWE.Core.AuthoredPlacement? placed) || placed.MeshEdit is not { } edit)
			{
				rows.Add(new JsonObject { ["id"] = id, ["edited"] = false });
				continue;
			}
			string path = NCWE.Core.MeshEditing.MeshEdits.ExportPath(document.Project.Id, edit, edit.Source.Path);
			paths.Add(path);
			rows.Add(new JsonObject
			{
				["id"] = id, ["edited"] = true, ["signature"] = NCWE.Core.MeshEditing.MeshEdits.Signature(edit), ["export_path"] = path,
				["edit_id"] = edit.Id, ["ops"] = new JsonArray(NCWE.Core.MeshEditing.MeshEdits.Ops(edit).Select(op => (JsonNode?)op.Describe()).ToArray()),
			});
		}
		return new JsonObject { ["op"] = "meshedits", ["objects"] = rows, ["distinct_export_files"] = paths.Count, ["ms"] = Math.Round(watch.Elapsed.TotalMilliseconds, 2) };
	}

	private static JsonObject Describe(int index, GapFill.Found f, bool withPieces, bool chosen)
	{
		Gap g = f.Gap;
		FillPlan p = f.Plan;
		var plan = new JsonObject { ["action"] = p.Action };
		if (p.Refused != null)
		{
			plan["refused"] = p.Refused;
		}
		if (p.Action == "move_b")
		{
			plan["move_b"] = V(p.MoveB);
		}
		if (p.Action == "fill")
		{
			plan["fill_axis"] = p.FillAxis;
			plan["source_length"] = Round(p.SourceLength);
			plan["span"] = Round(p.Span);
			plan["count"] = p.Pieces.Count;
			plan["slope_deg"] = Round(p.SlopeDegrees);
			plan["along"] = p.Along;
			plan["across"] = p.Across;
			plan["second_span"] = Round(p.SecondSpan);
			plan["merged"] = g.Merged;
			plan["mix"] = p.Mix;
			plan["cropped"] = p.Cropped;
			plan["max_stretch"] = Round(p.Pieces.Max(x => x.K));
			plan["min_stretch"] = Round(p.Pieces.Min(x => x.K));
			if (withPieces && f.Source != null)
			{
				plan["pieces"] = new JsonArray(p.Pieces.Select(piece =>
				{
					PlacementTransform t = GapFill.CopyTransform(f.Source, p, piece);
					return (JsonNode?)new JsonObject
					{
						["start"] = Round(piece.Start),
						["length"] = Round(piece.Length),
						["stretch"] = Round(piece.K),
						["stretch2"] = Round(piece.K2),
						["length2"] = Round(piece.LengthG),
						["trim"] = piece.Trim || piece.TrimG,
						["member"] = p.Members != null && piece.Member > 0 ? p.Members[piece.Member].Name : "",
						["whole"] = piece.Whole,
						["centre"] = V(piece.Center),
						["position"] = V(t.Position),
						["yaw"] = Round(RepeatPatterns.YawOf(Quaternion.Concatenate(f.Source.Item.Transform.Rotation, t.Rotation))),
						["scale_factors"] = V(t.Scale),
					};
				}).ToArray());
			}
		}
		plan["warnings"] = new JsonArray(p.Warnings.Select(w => (JsonNode?)w).ToArray());
		var answer = new JsonObject
		{
			["index"] = index,
			["a"] = f.A.Id,
			["b"] = f.B.Id,
			["source"] = f.Source?.Id,
			["axis"] = V(g.Dir),
			["length"] = Round(g.Length),
			["lateral"] = V(g.Lateral),
			["angle_deg"] = Round(g.AngleDegrees),
			["plan"] = plan,
			["chosen"] = chosen,
		};
		if (f.Skipped != null)
		{
			answer["skipped"] = f.Skipped;
		}
		if (f.Applied)
		{
			answer["created"] = new JsonArray(f.Created.Select(id => (JsonNode?)id).ToArray());
		}
		return answer;
	}

	private static string? Str(JsonElement r, string name) => r.TryGetProperty(name, out JsonElement e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;

	private static double? Num(JsonElement r, string name) => r.TryGetProperty(name, out JsonElement e) && e.ValueKind == JsonValueKind.Number ? e.GetDouble() : null;

	private static double Round(float v) => Math.Round(v, 4);

	private static JsonArray V(Vector3 v) => new(Math.Round(v.X, 4), Math.Round(v.Y, 4), Math.Round(v.Z, 4));
}
