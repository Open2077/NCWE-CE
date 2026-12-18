// SPDX-License-Identifier: GPL-3.0-only
// Checks of the linked groups through the MCP, without the screen.
// view_settings {"check_groups": {...}}: RenderSettings.Apply hands the value here, Serialize adds the answer
// under "groups". Requests, each answered with the selection and the linked groups after it:
// {"state": true} nothing done
// The request runs on Studio's UI thread; the MCP thread waits for it (5 s at most).
using System;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

public static class GroupChecks
{
	private const string Part = "groups";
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
					StudioLog.Error(Part, "group check failed", ex);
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
			StudioLog.Error(Part, "group check failed", ex);
			return new JsonObject { ["error"] = ex.Message };
		}
	}

	private static JsonObject Run(string text)
	{
		using JsonDocument json = JsonDocument.Parse(text);
		JsonElement r = json.RootElement;
		StudioSession session = ViewportMenus.Main?.Session
			?? throw new InvalidOperationException("no session");
		var answer = new JsonObject();
		if (r.TryGetProperty("new", out JsonElement ids))
		{
			answer["done"] = LinkedGroups.NewGroup(session, ids.EnumerateArray().Select(i => i.GetString()!).ToList());
		}
		if (r.TryGetProperty("link", out JsonElement link))
		{
			answer["done"] = LinkedGroups.SetLinked(session, link.GetString()!, true);
		}
		if (r.TryGetProperty("unlink", out JsonElement unlink))
		{
			answer["done"] = LinkedGroups.SetLinked(session, unlink.GetString()!, false);
		}
		if (session.SelectedIds is System.Collections.Generic.IReadOnlyList<string> selected)
		{
			answer["selected"] = new JsonArray(selected.Select(s => (JsonNode?)s).ToArray());
			answer["primary"] = session.SelectedId;
		}
		answer["bracket_lines"] = LinkedGroupViews.BracketLines;
		answer["labels"] = new JsonArray(LinkedGroupViews.Labels.Select(l => (JsonNode?)l).ToArray());
		if (session.Outliner is ProjectOutliner outliner)
		{
			answer["folders"] = new JsonArray(outliner.Folders.Values.Select(f => (JsonNode?)new JsonObject
			{
				["id"] = f.Id, ["name"] = f.Name, ["parent"] = f.Parent, ["linked"] = LinkedGroups.IsGroup(f.Id),
				["objects"] = outliner.Entries.Count(e => e.Value.Folder == f.Id),
			}).ToArray());
		}
		return answer;
	}
}
