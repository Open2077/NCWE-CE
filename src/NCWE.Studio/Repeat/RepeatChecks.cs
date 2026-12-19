// SPDX-License-Identifier: GPL-3.0-only
// Checks of the Repeat section through the MCP, without the screen.
// view_settings {"check_repeat": {...}}: RenderSettings.Apply hands the value here, Serialize adds the answer
// under "repeat". Requests, each answered with the section's state after it:
// {"state": true} nothing done
//   {"set": {"count": 4, "step": [2,0,0], "turn": 15}}     the fields set as typing would; arms the ghosts
//   {"fit": true}                                          the fit button
//   {"place": true} / {"cancel": true}                     the buttons
//   {"key": "Enter" | "Escape"}                            the keys while armed (no focus or modal test)
//   {"menu": true}                                         MainWindow.OnShowArrange, through RepeatHooks.Show
//   {"stats": true}                                        ghost timings; {"stats": "reset"} clears the maximum
// The request runs on Studio's UI thread; the MCP thread waits for it (5 s at most).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Viewport;

namespace NCWE.Studio;

public static class RepeatChecks
{
	private const string Part = "repeat";
	// Never throws.
	public static JsonObject? Handle(JsonElement request)
	{
		try
		{
			if (RepeatSection.Ui == null || RepeatSection.Section == null)
			{
				return new JsonObject { ["error"] = RepeatSection.On ? "the repeat section is not attached" : "repeat off (NCWE_REPEAT=0)", ["series_panel"] = SeriesShown() };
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
					StudioLog.Error(Part, "repeat check failed", ex);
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
			StudioLog.Error(Part, "repeat check failed", ex);
			return new JsonObject { ["error"] = ex.Message };
		}
	}

	private static JsonObject Run(string text)
	{
		using JsonDocument json = JsonDocument.Parse(text);
		JsonElement r = json.RootElement;
		var answer = new JsonObject();
		MainWindow? window = ViewportMenus.Main;
		if (r.TryGetProperty("set", out JsonElement set))
		{
			NumberBox Box(string name) => name switch { "CountBox" => RepeatSection.CountBox, "StepX" => RepeatSection.StepX, "StepY" => RepeatSection.StepY, "StepZ" => RepeatSection.StepZ, "Turn" => RepeatSection.Turn, _ => throw new ArgumentException(name) };
			if (set.TryGetProperty("mode", out JsonElement mode))
			{
				RepeatModes.SetMode(mode.GetString() switch { "grid" => RepeatModes.Kind.Grid, "circle" => RepeatModes.Kind.Circle, "path" => RepeatModes.Kind.Path, "zone" => RepeatModes.Kind.Zone, _ => RepeatModes.Kind.Line });
			}
			if (set.TryGetProperty("columns", out JsonElement columns))
			{
				RepeatModes.Columns.Box.Value = columns.GetDouble();
			}
			if (set.TryGetProperty("rows", out JsonElement rows))
			{
				RepeatModes.Rows.Box.Value = rows.GetDouble();
			}
			if (set.TryGetProperty("items", out JsonElement items))
			{
				RepeatModes.Items.Box.Value = items.GetDouble();
			}
			if (set.TryGetProperty("spacing", out JsonElement spacing))
			{
				RepeatModes.SetSpacing(spacing.GetString() != "fixed");
			}
			if (set.TryGetProperty("gap", out JsonElement gap))
			{
				RepeatModes.GapX.Value = gap[0].GetDouble();
				RepeatModes.GapY.Value = gap[1].GetDouble();
			}
			if (set.TryGetProperty("radius", out JsonElement radius))
			{
				RepeatModes.Radius.Value = radius.GetDouble();
			}
			if (set.TryGetProperty("sweep", out JsonElement sweep))
			{
				RepeatModes.Sweep.Value = sweep.GetDouble();
			}
			if (set.TryGetProperty("facing", out JsonElement facing))
			{
				RepeatModes.SetFacing(facing.GetString() switch { "same" => RepeatPatterns.Facing.Same, "to_centre" => RepeatPatterns.Facing.ToCentre, _ => RepeatPatterns.Facing.Follow });
			}
			if (set.TryGetProperty("points", out JsonElement points))
			{
				RepeatModes.PathPoints.Text = string.Join("\r", points.EnumerateArray().Select(p => string.Join(" ",
					p.EnumerateArray().Select(v => v.GetDouble().ToString(System.Globalization.CultureInfo.InvariantCulture)))));
			}
			if (set.TryGetProperty("closed", out JsonElement closed))
			{
				RepeatModes.PathClosed.IsChecked = closed.GetBoolean();
			}
			if (set.TryGetProperty("path_spacing", out JsonElement pathSpacing))
			{
				RepeatModes.SetPathSpacing(pathSpacing.GetString() == "count");
			}
			if (set.TryGetProperty("path_step", out JsonElement pathStep))
			{
				RepeatModes.PathStep.Value = pathStep.GetDouble();
			}
			if (set.TryGetProperty("path_count", out JsonElement pathCount))
			{
				RepeatModes.PathCount.Box.Value = pathCount.GetDouble();
			}
			if (set.TryGetProperty("path_facing", out JsonElement pathFacing))
			{
				RepeatModes.SetPathFacing(pathFacing.GetString() != "same");
			}
			if (set.TryGetProperty("zone_shape", out JsonElement zoneShape))
			{
				RepeatModes.SetZoneShape(zoneShape.GetString() != "box");
			}
			if (set.TryGetProperty("zone_radius", out JsonElement zoneRadius))
			{
				RepeatModes.ZoneRadius.Value = zoneRadius.GetDouble();
			}
			if (set.TryGetProperty("zone_size", out JsonElement zoneSize))
			{
				RepeatModes.ZoneWidth.Value = zoneSize[0].GetDouble();
				RepeatModes.ZoneDepth.Value = zoneSize[1].GetDouble();
			}
			if (set.TryGetProperty("zone_count", out JsonElement zoneCount))
			{
				RepeatModes.ZoneCount.Box.Value = zoneCount.GetDouble();
			}
			if (set.TryGetProperty("min_distance", out JsonElement minDistance))
			{
				RepeatModes.ZoneMinimum.Value = minDistance.GetDouble();
			}
			if (set.TryGetProperty("seed", out JsonElement seed))
			{
				RepeatModes.ZoneSeed.Value = seed.GetDouble();
			}
			if (set.TryGetProperty("new_draw", out _))
			{
				RepeatModes.NewDraw();
			}
			if (set.TryGetProperty("jitter", out JsonElement jitter))
			{
				RepeatModes.JitterOffset.Value = jitter[0].GetDouble();
				RepeatModes.JitterYaw.Value = jitter[1].GetDouble();
			}
			if (set.TryGetProperty("jitter_seed", out JsonElement jitterSeed))
			{
				RepeatModes.JitterSeed.Value = jitterSeed.GetDouble();
			}
			if (set.TryGetProperty("new_jitter", out _))
			{
				RepeatModes.NewJitter();
			}
			if (set.TryGetProperty("drop", out JsonElement drop))
			{
				RepeatModes.SetDrop(drop.GetString() == "ground");
			}
			if (set.TryGetProperty("frame", out JsonElement frame))
			{
				string? picked = set.TryGetProperty("frame_id", out JsonElement fid) ? fid.GetString() : null;
				RepeatModes.SetFrame(frame.GetString() switch { "selection" => RepeatModes.FrameKind.Selection, "pick" => RepeatModes.FrameKind.Pick, _ => RepeatModes.FrameKind.World }, picked);
			}
			if (set.TryGetProperty("count", out JsonElement count))
			{
				Box("CountBox").Value = count.GetDouble();
			}
			if (set.TryGetProperty("step", out JsonElement step))
			{
				Box("StepX").Value = step[0].GetDouble();
				Box("StepY").Value = step[1].GetDouble();
				Box("StepZ").Value = step[2].GetDouble();
			}
			if (set.TryGetProperty("turn", out JsonElement turn))
			{
				Box("Turn").Value = turn.GetDouble();
			}
			RepeatSection.Arm();
		}
		if (r.TryGetProperty("add_point_px", out JsonElement px) && window != null)
		{
			ViewportController? controller = window._viewport;
			if (controller != null && RepeatModes.SurfaceAt(controller, new Vector2(px[0].GetSingle(), px[1].GetSingle())) is { } point)
			{
				RepeatModes.AddPoint(point);
				answer["added"] = true;
			}
			answer["points"] = RepeatModes.PathPoints.Text;
		}
		if (r.TryGetProperty("drag", out JsonElement drag))
		{
			// A handle moved to a game point, one write at the end, as a drag's last move does.
			JsonElement to = drag.GetProperty("to");
			answer["dragged"] = RepeatHandles.DragTo(drag.GetProperty("handle").GetString()!, new Vector3(to[0].GetSingle(), to[1].GetSingle(), to[2].GetSingle()));
		}
		if (r.TryGetProperty("step", out JsonElement stepBy))
		{
			RepeatHandles.Step(stepBy.GetInt32());
		}
		if (r.TryGetProperty("handles", out _))
		{
			answer["handles"] = new JsonArray(RepeatHandles.Describe().Select(h => (JsonNode?)new JsonObject
			{
				["id"] = h.Id,
				["at"] = new JsonArray(Math.Round(h.At.X, 3), Math.Round(h.At.Y, 3), Math.Round(h.At.Z, 3)),
				["px"] = new JsonArray(Math.Round(h.Pixel.X, 1), Math.Round(h.Pixel.Y, 1)),
			}).ToArray());
		}
		if (r.TryGetProperty("fit", out _))
		{
			RepeatSection.Fit();
		}
		if (r.TryGetProperty("menu", out _))
		{
			if (window == null)
			{
				return new JsonObject { ["error"] = "no main window" };
			}
			window.OnShowArrange(window, new RoutedEventArgs());
		}
		if (r.TryGetProperty("key", out JsonElement key))
		{
			var vk = key.GetString() == "Enter" ? Windows.System.VirtualKey.Enter : Windows.System.VirtualKey.Escape;
			answer["key_taken"] = window != null && RepeatSection.Key(window, vk, fromKeyboard: false);
		}
		if (r.TryGetProperty("place", out _))
		{
			IReadOnlyList<string>? created = RepeatSection.Place();
			answer["created"] = created == null ? null : new JsonArray(created.Select(id => (JsonNode?)id).ToArray());
		}
		if (r.TryGetProperty("cancel", out _))
		{
			RepeatSection.Disarm();
		}
		if (r.TryGetProperty("stats", out JsonElement stats))
		{
			answer["append_ms_max"] = Math.Round(RepeatGhosts.AppendMsMax, 3);
			answer["rebuild_ms_last"] = Math.Round(RepeatGhosts.RebuildMs, 3);
			if (stats.ValueKind == JsonValueKind.String && stats.GetString() == "reset")
			{
				RepeatGhosts.ResetStats();
			}
		}
		if (RepeatSection.LastPlaced is { } last)
		{
			answer["last_placed"] = new JsonObject { ["count"] = last.Ids.Count, ["folder"] = last.Folder, ["undo_name"] = last.Undo };
		}
		answer["state"] = State(window);
		return answer;
	}

	private static JsonObject State(MainWindow? window)
	{
		StackPanel? section = RepeatSection.Section;
		var state = new JsonObject
		{
			["section"] = section?.Visibility.ToString(),
			["expanded"] = (section as PanelSection)?.IsExpanded,
			["arrange_shown"] = RepeatSection.Arrange is { } a && a.Visibility == Visibility.Visible && a.MaxHeight > 0,
			["series_panel"] = SeriesShown(),
			["menu_text"] = RepeatSection.MenuItem?.Text,
			["slider"] = RepeatSection.SliderValue,
			["count"] = RepeatSection.Count,
			["step"] = new JsonArray(RepeatSection.Step.X, RepeatSection.Step.Y, RepeatSection.Step.Z),
			["turn"] = RepeatSection.TurnDegrees,
			["button"] = RepeatSection.PlaceLabel,
			["tag"] = RepeatSection.TagText,
			["armed"] = RepeatSection.Armed,
			["boxes"] = RepeatGhosts.Boxes,
			["lines"] = RepeatGhosts.LineCount,
			["fills"] = RepeatGhosts.FillCount,
			["dashed"] = RepeatGhosts.Dashed,
			["mode"] = RepeatModes.Mode.ToString(),
			["frame"] = RepeatModes.Frame.ToString(),
			["picking"] = RepeatModes.Picking,
			["frame_text"] = RepeatModes.FrameText(RepeatSection.Session),
			["last_count"] = RepeatModes.LastCount,
			["drop_misses"] = RepeatModes.DropMisses,
			["no_room"] = RepeatModes.NoRoom is { } nr ? $"{nr.Placed}/{nr.Wanted}" : null,
		};
		if (RepeatSection.Armed && window?.Session is { } session
			&& session.SelectedObjects() is IReadOnlyList<ScenePlacement> all)
		{
			List<ScenePlacement> objects = all.Where(o => o.CanEdit && !o.Deleted).ToList();
			Vector3 pivot = RepeatPatterns.Pivot(objects.Select(o => o.Transform.Position).ToList());
			var ghosts = new JsonArray();
			foreach (PlacementTransform copy in RepeatSection.Copies(pivot))
			{
				foreach (ScenePlacement o in objects)
				{
					Vector3 p = RepeatPatterns.Carry(copy, pivot, o.Transform.Position);
					Quaternion q = Quaternion.Concatenate(o.Transform.Rotation, copy.Rotation);
					Vector3 forward = Vector3.Transform(Vector3.UnitY, q);
					double yaw = Math.Atan2(-forward.X, forward.Y) * 180 / Math.PI;
					ghosts.Add(new JsonObject
					{
						["source"] = o.Id,
						["position"] = new JsonArray(Math.Round(p.X, 3), Math.Round(p.Y, 3), Math.Round(p.Z, 3)),
						["yaw"] = Math.Round(yaw, 2),
					});
				}
			}
			state["pivot"] = new JsonArray(Math.Round(pivot.X, 3), Math.Round(pivot.Y, 3), Math.Round(pivot.Z, 3));
			state["ghosts"] = ghosts;
		}
		return state;
	}

	private static string? SeriesShown() => RepeatSection.SeriesPanel?.Visibility.ToString();
}
