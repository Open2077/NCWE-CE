// SPDX-License-Identifier: GPL-3.0-only
// A safeguard on the game's volumes, so that no one, AI included, removes or
// moves by mistake a volume that carries the game's optimisation or look.
// Tiers, read from the fields Studio's SourcePlacement already holds:
// - protected: GI spaces and shapes, fog volumes, light channel volumes and shapes, performance areas, environment
//   areas and reflection probes (SourceAnchor.NodeType; an environment area is a trigger area GameVolumeEdit.cs
//   marks), streaming proxies and LODs (ProxyOwner);
// - warning: occluder nodes (OccluderNode); a prop whose mesh carries an occluder type stays free;
// - free: the rest, collision included.
// Check runs first in EditorDocument.Execute, the method every edit command ends in.
// Undo, redo and a Live peer's edit do not pass there: undo always works. A newly deleted or moved guarded game
// placement makes it throw InvalidDataException, Studio's own refusal, so nothing changes:
//   occluders alone, a box silences the question until Studio closes;
// - from MCP (Automation.Execute marks the request, G2), the refusal says what to ask: a grant through view_settings
//   volume_guard {"allow": [ids], "reason", "protected": true}, valid two minutes for the next edit of those
//   ids. An occluder needs only a reason. Each grant used is logged with its reason.
// Report (G3, before an export) logs the guarded volumes the project moved or deleted; Mark (G4) puts a lock on their
// Outliner rows. Nothing polls: each runs on its command. NCWE_VOLUME_GUARD=0 before Studio starts turns it
// off for that run.
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NCWE.Core;
using NCWE.Render;
using NCWE.Formats;
using NCWE.Studio.Session;

namespace NCWE.Studio;

internal static class VolumeGuard
{
	internal const string Part = "volume-guard";

	private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

	internal enum Kind { Fog, Channel, Gi, Performance, Env, Probe, Proxy, Occluder }

	internal sealed record Hit(string Id, string Name, Kind Kind, bool Deleted)
	{
		public bool Protected => Kind != Kind.Occluder;
	}

	private static MainWindow? _window;

	// The change a confirmation lets through, once.
	private static ChangeSet? _allowed;

	private static bool _occludersSilenced;

	private static bool _asking;

	// The open confirmation, and the answer a test request gives it (true: the primary button).
	private static ContentDialog? _dialog;

	private static bool? _testAnswer;

	private static bool _testSilence;

	private static readonly AsyncLocal<string?> FromMcp = new();

	private static readonly Dictionary<string, string> Picks = new(StringComparer.Ordinal);

	// The kind and name of each guarded placement met this session: Studio finds a game placement only while its sector
	// is resident, and a deleted or far one still needs its mark and its line in the export's list.
	private static readonly Dictionary<string, (Kind Kind, string Name)> Known = new(StringComparer.Ordinal);

	private static string Resolve(string id) => id.StartsWith('$') && Picks.TryGetValue(id[1..], out string? picked) ? picked : id;

	private static readonly Dictionary<string, (bool Protected, string Reason, long Until)> Grants = new(StringComparer.Ordinal);

	internal static IReadOnlyList<Hit> LastReport { get; private set; } = Array.Empty<Hit>();

	private static bool _on;

	// ---- G0: the check set in NCWE.Core ----

	public static void Attach(MainWindow window)
	{
		try
		{
			_window = window;
			// NCWE_VOLUME_GUARD=0 turns it off for this run.
			if (Environment.GetEnvironmentVariable("NCWE_VOLUME_GUARD") == "0")
			{
				StudioLog.Info(Part, "volume guard off (NCWE_VOLUME_GUARD=0)");
				return;
			}
			_on = true;
			DocumentEditGuard.Check = Check;
			StudioLog.Info(Part, "volume guard on: protected volumes ask before a move or a delete, occluders warn");
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "volume guard not attached: the game's volumes are not guarded", ex);
		}
	}

	// ---- G2: an MCP request ----

	public static void Request(JsonElement command)
	{
		if (!_on)
		{
			return;
		}
		FromMcp.Value = command.ValueKind == JsonValueKind.Object && command.TryGetProperty("op", out JsonElement op) ? op.GetString() ?? "mcp" : "mcp";
	}

	// ---- G1 ----

	private static void Check(EditorDocument document, string name, ChangeSet after, bool placeNew)
	{
		if (_allowed != null && ReferenceEquals(_allowed, after))
		{
			_allowed = null;
			return;
		}
		List<Hit> hits;
		try
		{
			hits = Hits(document, document.Project.Changes.Modified, after.Modified);
		}
		catch (Exception ex)
		{
			// The guard must never stop Studio's own edits: a failure here lets the edit through.
			StudioLog.Error(Part, $"“{name}” not checked: the edit goes through", ex);
			return;
		}
		if (hits.Count == 0)
		{
			return;
		}
		if (FromMcp.Value is { } op)
		{
			Granted(hits, op);
			return;
		}
		if (hits.All(h => !h.Protected) && _occludersSilenced)
		{
			StudioLog.Info(Part, $"“{name}”: {hits.Count} occluder(s) {Verb(hits)} without asking (silenced for this session)");
			return;
		}
		Ask(document, name, after, placeNew, hits);
		StudioLog.Info(Part, $"“{name}” waits for a confirmation: {Describe(hits)}");
		throw new GuardRefusal(L.F("“{0}” waits for your confirmation: it touches {1}.", name, Describe(hits)));
	}

	// The guard's refusal: a type Studio's session catches as a refusal (it shows it, MCP answers it), and an expected one, so
	// Studio's exception trace leaves it out (ExceptionNoise.Expected) and one INF line says it.
	public sealed class GuardRefusal(string message) : InvalidOperationException(message);

	// The guarded game placements this change newly deletes or moves.
	private static List<Hit> Hits(EditorDocument document, ImmutableDictionary<string, PlacementEdit> before, ImmutableDictionary<string, PlacementEdit> after)
	{
		var hits = new List<Hit>();
		if (ReferenceEquals(before, after))
		{
			return hits;
		}
		foreach ((string id, PlacementEdit edit) in after)
		{
			before.TryGetValue(id, out PlacementEdit? old);
			if (ReferenceEquals(old, edit))
			{
				continue;
			}
			bool deleted = edit.Deleted && old?.Deleted != true;
			// Moved: the transform differs from the one before the change (the earlier edit's, else the game's own). An
			// edit that changes something else (a material, a field) carries the same transform, or none.
			bool moved = false;
			if (!edit.Deleted && edit.Transform is { } now)
			{
				PlacementTransform? was = old?.Transform ?? document.TryGetObject(id)?.Original?.Transform;
				moved = was is { } w ? !Equals(w, now) : old != null;
			}
			if ((deleted || moved) && Identify(document, id, edit) is { } known)
			{
				hits.Add(new Hit(id, known.Name, known.Kind, deleted));
			}
		}
		return hits;
	}

	// The placement's kind: read on it while its sector is resident (and remembered), else remembered, else from the
	// node type its edit carries (the volume types; a mesh that holds an occluder is known only once seen).
	private static (Kind Kind, string Name)? Identify(EditorDocument document, string id, PlacementEdit? edit)
	{
		if (document.TryGetObject(id) is { } placement)
		{
			if (KindOf(placement.Original) is not { } kind)
			{
				return null;
			}
			return Known[id] = (kind, placement.Name);
		}
		if (Known.TryGetValue(id, out var remembered))
		{
			return remembered;
		}
		string? nodeType = edit?.Source.NodeType;
		Kind? byType = nodeType switch
		{
			"worldStaticFogVolumeNode" => Kind.Fog,
			"worldLightChannelVolumeNode" or "worldLightChannelShapeNode" => Kind.Channel,
			"worldGISpaceNode" or "worldGIShapeNode" => Kind.Gi,
			"worldPerformanceAreaNode" => Kind.Performance,
			"worldReflectionProbeNode" => Kind.Probe,
			not null when nodeType.Contains("Occluder", StringComparison.Ordinal) => Kind.Occluder,
			not null when nodeType.Contains("Proxy", StringComparison.Ordinal) => Kind.Proxy,
			_ => null,
		};
		return byType is { } k ? (k, $"{nodeType} #{edit!.Source.NodeIndex}") : null;
	}

	internal static Kind? KindOf(SourcePlacement? p)
	{
		if (p == null)
		{
			return null;
		}
		// The node type (SourceAnchor.NodeType); a trigger area is guarded only when it carries an environment notifier,
		// which GameVolumeEdit's marker says.
		Kind? kind = p.Source.NodeType switch
		{
			"worldStaticFogVolumeNode" => Kind.Fog,
			"worldLightChannelVolumeNode" or "worldLightChannelShapeNode" => Kind.Channel,
			"worldGISpaceNode" or "worldGIShapeNode" => Kind.Gi,
			"worldPerformanceAreaNode" => Kind.Performance,
			"worldTriggerAreaNode" when p.Marker?.Kind == "worldTriggerAreaNode" => Kind.Env,
			"worldReflectionProbeNode" => Kind.Probe,
			_ => null,
		};
		if (kind != null)
		{
			return kind;
		}
		if (p.ProxyOwner != 0)
		{
			return Kind.Proxy;
		}
		// Only an occluder node (static occluder mesh, instanced occluders). A prop whose mesh node carries an occluder
		// type (SourcePlacement.Occluder: worldMeshNode, cooked mesh nodes) is a prop, free like any other.
		return p.OccluderNode ? Kind.Occluder : null;
	}

	// ---- MCP: grants ----

	private static void Granted(List<Hit> hits, string op)
	{
		long now = Environment.TickCount64;
		var missing = new List<Hit>();
		foreach (Hit h in hits)
		{
			if (!Grants.TryGetValue(h.Id, out var grant) || grant.Until < now || (h.Protected && !grant.Protected))
			{
				missing.Add(h);
			}
		}
		if (missing.Count > 0)
		{
			bool anyProtected = missing.Any(h => h.Protected);
			string ids = string.Join(", ", missing.Select(h => $"\"{h.Id}\""));
			StudioLog.Info(Part, $"MCP {op} refused without a grant: {Describe(missing)}");
			throw new GuardRefusal(
				$"Refused:{Describe(missing)}. {string.Join(" ", missing.Select(h => h.Kind).Distinct().Select(Loss))} "
				+ (anyProtected
					? $"These are protected game volumes: ask the user first, then send view_settings {{\"volume_guard\": {{\"allow\": [{ids}], \"protected\": true, \"reason\": \"…\"}}}} and repeat the edit."
					: $"Send view_settings {{\"volume_guard\": {{\"allow\": [{ids}], \"reason\": \"…\"}}}} and repeat the edit."));
		}
		foreach (Hit h in hits)
		{
			StudioLog.Info(Part, $"MCP {op}: {h.Kind} “{h.Name}” ({h.Id}) {(h.Deleted ? "deleted" : "moved")}, reason: {Grants[h.Id].Reason}");
			Grants.Remove(h.Id);
		}
	}

	// ---- Studio: the confirmation ----

	private static void Ask(EditorDocument document, string name, ChangeSet after, bool placeNew, List<Hit> hits)
	{
		if (_asking || _window is not Window window || window.Content?.XamlRoot is not { } root || RepeatSection.Ui is not { } ui)
		{
			return;
		}
		_asking = true;
		ui.Post(async _ =>
		{
			try
			{
				bool occludersOnly = hits.All(h => !h.Protected);
				var body = new StackPanel { Spacing = 10, MaxWidth = 460 };
				body.Children.Add(new TextBlock { Text = L.F("“{0}” touches {1}:", name, Describe(hits)), TextWrapping = TextWrapping.Wrap });
				foreach (Kind kind in hits.Select(h => h.Kind).Distinct())
				{
					body.Children.Add(new TextBlock { Text = "• " + Loss(kind), TextWrapping = TextWrapping.Wrap, Opacity = 0.85 });
				}
				var silence = new CheckBox { Content = L.T("Do not ask again for occluders until Studio closes") };
				if (occludersOnly)
				{
					body.Children.Add(silence);
				}
				body.Children.Add(new TextBlock { Text = L.T("Ctrl+Z undoes it, as any edit."), Opacity = 0.65, FontSize = 12 });
				bool deletes = hits.Any(h => h.Deleted);
				var dialog = new ContentDialog
				{
					XamlRoot = root,
					Title = occludersOnly ? L.T("Occluder") : L.T("Protected game volume"),
					Content = body,
					PrimaryButtonText = deletes ? L.T("Delete anyway") : L.T("Move anyway"),
					CloseButtonText = L.T("Cancel"),
					DefaultButton = ContentDialogButton.Close,
				};
				_dialog = dialog;
				ContentDialogResult result = await dialog.ShowAsync();
				_dialog = null;
				if (_testAnswer is bool answer)
				{
					result = answer ? ContentDialogResult.Primary : ContentDialogResult.None;
					_testAnswer = null;
				}
				if (occludersOnly && (silence.IsChecked == true || _testSilence))
				{
					_occludersSilenced = true;
				}
				if (result != ContentDialogResult.Primary)
				{
					StudioLog.Info(Part, $"“{name}” cancelled: {Describe(hits)}");
					return;
				}
				Apply(document, name, after, placeNew);
				StudioLog.Info(Part, $"“{name}” confirmed: {Describe(hits)}");
			}
			catch (Exception ex)
			{
				StudioLog.Error(Part, $"“{name}”: confirmation failed, nothing changed", ex);
			}
			finally
			{
				_asking = false;
			}
		}, null);
	}

	// The confirmed change, through the session's own Apply (its error text, its scene refresh), as one undo step.
	private static void Apply(EditorDocument document, string name, ChangeSet after, bool placeNew)
	{
		StudioSession? session = _window?.Session;
		Action run = () =>
		{
			_allowed = after;
			try
			{
				document.Execute(name, after, placeNew);
			}
			finally
			{
				_allowed = null;
			}
		};
		if (session != null)
		{
			session.Apply(run);
		}
		else
		{
			run();
		}
	}

	// ---- G3: the export's list ----

	public static void Report(StudioSession session)
	{
		try
		{
			if (!_on || session.Document is not EditorDocument document)
			{
				return;
			}
			LastReport = Hits(document, ImmutableDictionary<string, PlacementEdit>.Empty, document.Project.Changes.Modified);
			if (LastReport.Count == 0)
			{
				return;
			}
			int protectedCount = LastReport.Count(h => h.Protected);
			StudioLog.Warn(Part, $"export: {protectedCount} protected volume(s) and {LastReport.Count - protectedCount} occluder(s) moved or deleted: "
				+ string.Join("; ", LastReport.Select(h => $"{h.Kind} “{h.Name}” {(h.Deleted ? "deleted" : "moved")}")));
			session.Status =
				L.F("Export: {0} protected volume(s) and {1} occluder(s) moved or deleted (list in the output log).", protectedCount, LastReport.Count - protectedCount);
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "export list not made", ex);
		}
	}

	// ---- G4: the Outliner row ----

	public static object Mark(OutlinerRow row)
	{
		if (!_on)
		{
			return row;
		}
		try
		{
			if (row.Key is string id && id.StartsWith("s:", StringComparison.Ordinal) && Document() is { } document
				&& Identify(document, id, document.Project.Changes.Modified.GetValueOrDefault(id)) is { } known)
			{
				Kind kind = known.Kind;
				string trailing = row.Trailing ?? "";
				string mark = kind == Kind.Occluder ? L.T("occluder") : "\U0001F512 " + L.T("protected");
				if (!trailing.Contains(mark, StringComparison.Ordinal))
				{
					row.Trailing = trailing.Length == 0 ? mark : mark + " · " + trailing;
				}
			}
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "Outliner mark failed", ex);
		}
		return row;
	}

	private static EditorDocument? Document()
	{
		StudioSession? session = _window?.Session;
		return session?.Document;
	}

	// ---- Texts ----

	internal static string Loss(Kind kind) => kind switch
	{
		Kind.Channel => L.T("The lights of this room will spill out: this volume separates its light channels."),
		Kind.Fog => L.T("The fog of this area changes: this volume bounds it."),
		Kind.Gi => L.T("The indirect lighting of this interior changes: this volume bounds it."),
		Kind.Performance => L.T("The draw distances and object budget of this district change."),
		Kind.Env => L.T("The light, fog and exposure of this area change."),
		Kind.Probe => L.T("The reflections of this room change: this probe captures them."),
		Kind.Proxy => L.T("The game shows these objects from afar without their simplified version."),
		_ => L.T("The game will draw more behind it: this occluder hides what it covers."),
	};

	private static string KindName(Kind kind) => kind switch
	{
		Kind.Channel => L.T("light channel volume"),
		Kind.Fog => L.T("fog volume"),
		Kind.Gi => L.T("GI space"),
		Kind.Performance => L.T("performance area"),
		Kind.Env => L.T("environment area"),
		Kind.Probe => L.T("reflection probe"),
		Kind.Proxy => L.T("streaming proxy"),
		_ => L.T("occluder"),
	};

	internal static string Describe(IReadOnlyList<Hit> hits)
	{
		string shown = string.Join(", ", hits.Take(4).Select(h => $"{KindName(h.Kind)} “{h.Name}”"));
		return hits.Count > 4 ? L.F("{0} and {1} more", shown, hits.Count - 4) : shown;
	}

	private static string Verb(IReadOnlyList<Hit> hits) => hits.Any(h => h.Deleted) ? "deleted" : "moved";

	// ---- The MCP route: view_settings {"volume_guard": {...}} ----

	// Never throws. allow [ids] + reason (+ protected true): a grant for two minutes; report: the guarded volumes the
	// project moved or deleted; tier [ids]: each id's kind and tier.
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
			StudioLog.Error(Part, "guard request failed", ex);
			return new JsonObject { ["error"] = ex.Message };
		}
	}

	private static JsonObject Run(string text)
	{
		using JsonDocument json = JsonDocument.Parse(text);
		JsonElement r = json.RootElement;
		EditorDocument? document = Document();
		var answer = new JsonObject();
		if (r.TryGetProperty("allow", out JsonElement allow) && allow.ValueKind == JsonValueKind.Array)
		{
			string reason = r.TryGetProperty("reason", out JsonElement why) && why.ValueKind == JsonValueKind.String ? why.GetString()!.Trim() : "";
			if (reason.Length == 0)
			{
				return new JsonObject { ["error"] = "a grant needs a reason" };
			}
			bool isProtected = r.TryGetProperty("protected", out JsonElement p) && p.ValueKind == JsonValueKind.True;
			var granted = new JsonArray();
			foreach (JsonElement id in allow.EnumerateArray())
			{
				if (id.GetString() is { Length: > 0 } raw && Resolve(raw) is { } s)
				{
					Grants[s] = (isProtected, reason, Environment.TickCount64 + 120_000);
					granted.Add(s);
				}
			}
			StudioLog.Info(Part, $"MCP grant for {granted.Count} id(s){(isProtected ? ", protected" : "")}, two minutes: {reason}");
			answer["granted"] = granted;
			answer["protected"] = isProtected;
		}
		if (r.TryGetProperty("tier", out JsonElement tier) && tier.ValueKind == JsonValueKind.Array && document != null)
		{
			var tiers = new JsonObject();
			foreach (JsonElement id in tier.EnumerateArray())
			{
				if (id.GetString() is { } raw && Resolve(raw) is { } s)
				{
					Kind? kind = KindOf(document.TryGetObject(s)?.Original);
					tiers[s] = kind == null ? "free" : kind == Kind.Occluder ? "warning: occluder" : "protected: " + kind.Value.ToString().ToLowerInvariant();
				}
			}
			answer["tiers"] = tiers;
		}
		if (r.TryGetProperty("report", out JsonElement report) && report.ValueKind == JsonValueKind.True && document != null)
		{
			List<Hit> hits = Hits(document, ImmutableDictionary<string, PlacementEdit>.Empty, document.Project.Changes.Modified);
			answer["report"] = new JsonArray(hits.Select(h => (JsonNode?)new JsonObject
			{
				["id"] = h.Id, ["name"] = h.Name, ["kind"] = h.Kind.ToString().ToLowerInvariant(), ["protected"] = h.Protected, ["deleted"] = h.Deleted,
			}).ToArray());
		}
		// Checks: mcp_delete <id> deletes it as an MCP request does (the session's own delete, inside the request), and
		// answers the session's error, empty when it was deleted.
		if (r.TryGetProperty("mcp_delete", out JsonElement mcpDelete) && mcpDelete.GetString() is { } rawMcp && Resolve(rawMcp) is { } mcpTarget)
		{
			FromMcp.Value ??= "check";
			StudioSession? session = _window?.Session;
			session?.Select(mcpTarget, true);
			session?.DeleteSelected();
			answer["mcp_delete"] = new JsonObject
			{
				["id"] = mcpTarget,
				["error"] = session?.Error,
				["deleted"] = document?.Project.Changes.Modified.TryGetValue(mcpTarget, out PlacementEdit? e) == true && e.Deleted,
			};
		}
		// ui_move [id, dz]: a gizmo drag's preview, then its commit at the release (outside the MCP request).
		if (r.TryGetProperty("ui_move", out JsonElement uiMove) && uiMove.ValueKind == JsonValueKind.Array && uiMove.GetArrayLength() == 2
			&& uiMove[0].GetString() is { } rawMove && Resolve(rawMove) is { } moveTarget && RepeatSection.Ui is { } moveUi && document != null)
		{
			float dz = uiMove[1].GetSingle();
			moveUi.Post(_ =>
			{
				FromMcp.Value = null;
				StudioSession? session = _window?.Session;
				if (session == null || document.TryGetObject(moveTarget) is not { } placement)
				{
					StudioLog.Warn(Part, $"check: {moveTarget} not resident, no move");
					return;
				}
				session.Select(moveTarget, true);
				PlacementTransform moved = placement.Transform with { Position = placement.Transform.Position + new System.Numerics.Vector3(0, 0, dz) };
				session.PreviewTransform(moved);
				session.CommitPreview();
				StudioLog.Info(Part, $"check: {moveTarget} moved by {dz} m as a gizmo release does, error “{session.Error}”, now at z {document.TryGetObject(moveTarget)?.Transform.Position.Z:0.##}");
			}, null);
			answer["ui_move"] = moveTarget;
		}
		if (r.TryGetProperty("where", out JsonElement where) && where.GetString() is { } rawWhere && Resolve(rawWhere) is { } whereId && document != null)
		{
			answer["where"] = document.TryGetObject(whereId) is { } at ? new JsonArray(Math.Round(at.Transform.Position.X, 2), Math.Round(at.Transform.Position.Y, 2), Math.Round(at.Transform.Position.Z, 2)) : null;
		}
		// ui_delete <id> deletes it as the keyboard does (outside the MCP request), so the confirmation opens;
		// confirm true or false answers the open confirmation as its buttons do.
		if (r.TryGetProperty("find", out JsonElement find) && find.ValueKind == JsonValueKind.Array && find.GetArrayLength() == 3 && document != null)
		{
			var at = new System.Numerics.Vector3(find[0].GetSingle(), find[1].GetSingle(), find[2].GetSingle());
			float radius = r.TryGetProperty("radius", out JsonElement rad) && rad.ValueKind == JsonValueKind.Number ? rad.GetSingle() : 80f;
			var best = new Dictionary<Kind, (string Id, string Name, float Distance)>();
			foreach (ScenePlacement o in document.Objects())
			{
				if (!o.Id.StartsWith("s:", StringComparison.Ordinal) || !o.CanEdit || KindOf(o.Original) is not { } k)
				{
					continue;
				}
				float d = System.Numerics.Vector3.Distance(o.Transform.Position, at);
				if (d <= radius && (!best.TryGetValue(k, out var b) || d < b.Distance))
				{
					best[k] = (o.Id, o.Name, d);
				}
			}
			Picks.Clear();
			var picks = new JsonObject();
			foreach ((Kind k, var b) in best)
			{
				string key = k.ToString().ToLowerInvariant();
				Picks[key] = b.Id;
				picks[key] = new JsonObject { ["id"] = b.Id, ["name"] = b.Name, ["distance"] = Math.Round(b.Distance, 1) };
			}
			answer["picks"] = picks;
		}
		if (r.TryGetProperty("ui_delete", out JsonElement uiDelete) && uiDelete.GetString() is { } rawTarget && Resolve(rawTarget) is { } target && RepeatSection.Ui is { } ui)
		{
			ui.Post(_ =>
			{
				FromMcp.Value = null;
				StudioSession? session = _window?.Session;
				session?.Select(target, true);
				session?.DeleteSelected();
				StudioLog.Info(Part, $"check: delete of {target} asked as the keyboard does, error “{session?.Error}”");
			}, null);
			answer["ui_delete"] = target;
		}
		if (r.TryGetProperty("confirm", out JsonElement confirm) && confirm.ValueKind is JsonValueKind.True or JsonValueKind.False)
		{
			answer["dialog_open"] = _dialog != null;
			if (_dialog != null)
			{
				_testAnswer = confirm.GetBoolean();
				_testSilence = r.TryGetProperty("silence", out JsonElement quiet) && quiet.ValueKind == JsonValueKind.True;
				_dialog.Hide();
			}
		}
		answer["occluders_silenced"] = _occludersSilenced;
		return answer;
	}
}
