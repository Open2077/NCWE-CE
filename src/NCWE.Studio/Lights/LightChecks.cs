// SPDX-License-Identifier: GPL-3.0-only
// Checks of the light settings through the MCP, without the screen.
// view_settings {"check_light": {...}}: RenderSettings.Apply hands the value here, Serialize adds the
// answer under "light". Requests, each answered with the light's values after it:
//   {"get": "<element id>"}                          every field's value, the look and the changed fields
//   {"set": "<id>", "values": {"sourceRadius": 0.2}} one undo step, through Studio's own document
//   {"set": ["<id>", …], "values": {…}}              several lights, one undo step
//   {"set": …, "bulk": {"intensity": "*1.5"}}        the table's bulk forms: 400, *1.5, +50, -10, =-2
//   {"look": ["<id>", …], "name": "Wall lamp"}       a new look from the first light, applied to all
//   {"export_preview": "<id>"}                       the node fields the exporter would write
//   {"drag": "<id>", "key": "radius", "steps": [4, 5, 6]}  a draft per step, one write at the end
//   {"capture": "<name>", "tab": "Shadows", "width": 300}  the Light section on that tab (at that width), rendered to
//                                                    %TEMP%\ncwe-lights-check-<name>.bgra (two int32, width and
//                                                    height, then BGRA)
// The request runs on Studio's UI thread; the MCP thread waits for it (5 s at most).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using NCWE.Core;
using NCWE.Render;
using NCWE.Formats;
using NCWE.Studio.Session;

namespace NCWE.Studio;

public static class LightChecks
{
	private const string Part = "lights";

	internal static SynchronizationContext? Ui;

	internal static int UiThread = -1;

	internal static Func<StudioSession?>? Session;

	// Called by RenderSettings.Apply. Never throws.
	public static JsonObject? Handle(JsonElement request)
	{
		try
		{
			if (Ui == null || Session == null)
			{
				return new JsonObject { ["error"] = "the light settings are not attached" };
			}
			string text = request.GetRawText();
			if (Environment.CurrentManagedThreadId == UiThread)
			{
				return Run(text);
			}
			JsonObject? answer = null;
			using var done = new ManualResetEventSlim();
			Ui.Post(_ =>
			{
				try
				{
					answer = Run(text);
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
			StudioLog.Error(Part, "light check failed", ex);
			return new JsonObject { ["error"] = ex.Message };
		}
	}

	private static JsonObject Run(string text)
	{
		StudioSession s = Session!() ?? throw new InvalidOperationException("no 3D view yet");
		using JsonDocument json = JsonDocument.Parse(text);
		JsonElement r = json.RootElement;
		if (r.TryGetProperty("get", out JsonElement get))
		{
			return Describe(s, get.GetString()!);
		}
		if (r.TryGetProperty("capture", out JsonElement capture))
		{
			string tab = r.TryGetProperty("tab", out JsonElement t) ? t.GetString() ?? "" : "";
			string file = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"ncwe-lights-check-{capture.GetString()}.bgra");
			_ = LightSection.Capture(file, tab, r.TryGetProperty("width", out JsonElement sw) ? sw.GetDouble() : double.NaN);
			return new JsonObject { ["capture"] = file, ["note"] = "written when the next frame is drawn" };
		}
		if (r.TryGetProperty("handles", out _))
		{
			return new JsonObject { ["handles"] = LightHandles.Describe() };
		}
		if (r.TryGetProperty("handle_drag", out JsonElement hd))
		{
			// {"handle_drag": {"key": "radius", "dx": 40, "dy": 0, "steps": 5}}: a drag from that handle, in pixels.
			double? v = LightHandles.SimulateDrag(hd.GetProperty("key").GetString()!, hd.GetProperty("dx").GetSingle(), hd.GetProperty("dy").GetSingle(),
				hd.TryGetProperty("steps", out JsonElement st) ? st.GetInt32() : 5);
			return new JsonObject { ["value"] = v, ["handles"] = LightHandles.Describe() };
		}
		if (r.TryGetProperty("table_apply", out JsonElement apply))
		{
			// The table's bulk edit on Studio's selection, as a typed cell does it.
			LightTable.ApplySelected(s, apply.GetProperty("key").GetString()!, apply.GetProperty("typed").GetString()!);
			return new JsonObject { ["applied"] = true };
		}
		if (r.TryGetProperty("table_capture", out JsonElement table))
		{
			string file = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"ncwe-lights-check-{table.GetString()}.bgra");
			_ = LightTable.Capture(file, r.TryGetProperty("width", out JsonElement tw) ? tw.GetDouble() : double.NaN);
			return new JsonObject { ["capture"] = file, ["note"] = "written when the next frame is drawn" };
		}
		if (r.TryGetProperty("export_preview", out JsonElement ex))
		{
			AuthoredElement e = MaterialStudio.Document(s).Project.Changes.Elements[ex.GetString()!];
			return new JsonObject { ["export"] = Values(LightExport.Preview(e)) };
		}
		if (r.TryGetProperty("set", out JsonElement set))
		{
			string[] ids = set.ValueKind == JsonValueKind.Array ? set.EnumerateArray().Select(i => i.GetString()!).ToArray() : new[] { set.GetString()! };
			var byId = new Dictionary<string, ElementProperties>(StringComparer.Ordinal);
			foreach (string id in ids)
			{
				ElementProperties p = Props(s, id);
				if (r.TryGetProperty("values", out JsonElement values))
				{
					foreach (JsonProperty v in values.EnumerateObject())
					{
						p = LightStore.Set(p, v.Name, Value(v.Value));
					}
				}
				if (r.TryGetProperty("bulk", out JsonElement bulk))
				{
					foreach (JsonProperty v in bulk.EnumerateObject())
					{
						double now = LightStore.Number(p, LightStore.Peek(p), v.Name);
						if (!Bulk.TryApply(v.Value.GetString() ?? "", now, out double next))
						{
							return new JsonObject { ["error"] = $"not a bulk form: {v.Value.GetString()}" };
						}
						p = LightStore.Set(p, v.Name, next);
					}
				}
				byId[id] = p;
			}
			int written = LightEdit.CommitMany(s, byId, L.T("Light settings"));
			var answer = new JsonObject { ["written"] = written };
			if (ids.Length == 1)
			{
				answer["light"] = Describe(s, ids[0]);
			}
			return answer;
		}
		if (r.TryGetProperty("look", out JsonElement lookIds))
		{
			string[] ids = lookIds.EnumerateArray().Select(i => i.GetString()!).ToArray();
			var look = new LightLook("look:" + Guid.NewGuid().ToString("N")[..8], r.TryGetProperty("name", out JsonElement n) ? n.GetString()! : "Look", LightStore.Snapshot(Props(s, ids[0])));
			int written = LightEdit.CommitMany(s, ids.ToDictionary(id => id, id => LightStore.ApplyLook(Props(s, id), look)), L.T("Apply a preset"));
			return new JsonObject { ["written"] = written, ["look"] = look.Id };
		}
		if (r.TryGetProperty("drag", out JsonElement drag))
		{
			string id = drag.GetString()!;
			string key = r.GetProperty("key").GetString()!;
			ElementProperties p = Props(s, id);
			foreach (JsonElement step in r.GetProperty("steps").EnumerateArray())
			{
				p = LightStore.Set(p, key, step.GetDouble());
				LightDraft.Set(id, p);
			}
			int written = LightEdit.CommitMany(s, new Dictionary<string, ElementProperties> { [id] = p }, L.T("Light settings"));
			return new JsonObject { ["written"] = written, ["light"] = Describe(s, id) };
		}
		return new JsonObject { ["error"] = "unknown request: get, set, look, drag or export_preview" };
	}

	private static ElementProperties Props(StudioSession s, string id) =>
		MaterialStudio.Document(s).Project.Changes.Elements.TryGetValue(id, out AuthoredElement? e) ? e.Properties
			: LightEdit.Find(s, id)?.ElementProperties ?? throw new InvalidOperationException($"no light {id}");

	private static JsonObject Describe(StudioSession s, string id)
	{
		ElementProperties p = Props(s, id);
		LightLook? look = LightStore.LookOf(p);
		return new JsonObject
		{
			["id"] = id,
			["values"] = Values(LightStore.Effective(p)),
			["studio_intensity_lm"] = p.Intensity,
			["carrier"] = p.Appearance,
			["look"] = look == null ? null : new JsonObject { ["id"] = look.Id, ["name"] = look.Name },
			["changed"] = new JsonArray(LightStore.Changed(p).Select(k => (JsonNode?)JsonValue.Create(k)).ToArray()),
		};
	}

	private static JsonObject Values(Dictionary<string, object> values) =>
		new(values.Select(kv => new KeyValuePair<string, JsonNode?>(kv.Key, kv.Value switch
		{
			double d => JsonValue.Create(Math.Round(d, 6)),
			float f => JsonValue.Create(Math.Round(f, 6)),
			bool b => JsonValue.Create(b),
			string t => JsonValue.Create(t),
			_ => null,
		})));

	private static object Value(JsonElement v) => v.ValueKind switch
	{
		JsonValueKind.Number => v.GetDouble(),
		JsonValueKind.True => true,
		JsonValueKind.False => false,
		_ => v.GetString() ?? "",
	};
}

// The table's typed forms: a number or =k sets (=-2 for a negative value), *k and /k scale, +k and -k
// add. Numbers in the invariant culture or Studio's.
internal static class Bulk
{
	public static bool TryApply(string text, double now, out double result)
	{
		string t = text.Trim().Replace(" ", "").Replace(" ", "").Replace(" ", "");
		result = now;
		if (t.Length == 0)
		{
			return false;
		}
		char op = t[0];
		bool form = op is '*' or '×' or 'x' or '/' or '+' or '-' or '=';
		if (!TryNumber(form ? t[1..] : t, out double k))
		{
			return false;
		}
		result = op switch
		{
			'*' or '×' or 'x' => now * k,
			'/' => k == 0 ? now : now / k,
			'+' => now + k,
			'-' => now - k,
			_ => k,
		};
		return double.IsFinite(result);
	}

	public static bool TryNumber(string text, out double value) =>
		double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
		|| double.TryParse(text, NumberStyles.Float, L.Culture, out value);
}
