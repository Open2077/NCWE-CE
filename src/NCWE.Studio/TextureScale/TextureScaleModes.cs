// SPDX-License-Identifier: GPL-3.0-only
// The per-object opt-out of "keep the texture scale".
// A mode per project object:
//   keep     (default) a scale change keeps the texture's texels per metre (TextureScale.cs). Asked for here, it
//            drops Studio's earlier texture ops and builds them again from the mesh's own proportions to the
//            current scale, so an object stretched while the pass was off or skipped gets its texture back to scale.
//   stretch  the pass skips the object from now on, and its original UVs come back: the texture stretches with the
//            object, as the game draws an asset placed with that scale.
//   restore  the original UVs come back and the mode stays as it is: in keep, the next scale change is kept from the
//            current scale.
// One request is one step of Studio's undo for all its objects: their mesh edits and modes change in one
// EditorDocument.Execute. The mode lives in the project, in ChangeSet.Splines (Studio's project-side store,
// SplineStore.cs) under "texture-scale:<id>" = {"TextureScale": "stretch"}. Keep is the absence of the entry, so
// a project that never opts out saves as before. Save, autosave, undo and Live carry it as they carry a spline.
// Studio's own ops are found by their markers: TextureScale.UvMark blocks, TextureSlice's block, and, for an object
// whose texture was kept before the blocks were labelled, a mesh edit made only of plain UV scales (uv-transform,
// channel 0, a diagonal matrix, no offset). A mesh edited after its slice block is refused: removing the block would
// shift the faces those later edits name. The other edits of an object are kept; a mesh edit left with no op is
// removed, so the object draws and exports the game's mesh again.
// Request: view_settings {"check_texture_scale": {"ids": [...], "mode": "keep" | "stretch" | "restore"}}. Without
// "mode" it only reports. The reply's "texture_scale" lists each object: its mode, Studio's texture ops, the other
// ops, its scale, and what the request did. It runs on Studio's UI thread; the MCP thread waits 5 s at most.
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NCWE.Core;
using NCWE.Core.MeshEditing;
using NCWE.Formats;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

public static class TextureScaleModes
{
	private const string Part = "texture-scale";

	public const string KeyPrefix = "texture-scale:";
	// How long a keep waits for the source mesh of an object that has none loaded yet.
	private const int SourceWaitMs = 3000;

	private static readonly JsonElement StretchEntry = JsonDocument.Parse("{\"TextureScale\":\"stretch\"}").RootElement.Clone();

	// True when the object's texture stretches with it: the texture-scale pass skips it. Read on every pass, so a lookup.
	public static bool Stretches(ChangeSet changes, string id) =>
		ProjectSplineStore.Raw(changes) is { } raw && raw.TryGetValue(KeyPrefix + id, out JsonElement entry)
		&& entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("TextureScale", out JsonElement mode)
		&& mode.ValueKind == JsonValueKind.String && mode.GetString() == "stretch";

	// Copies made in place (Studio's Duplicate, Ctrl+D: same mesh, same transform) of objects whose texture stretches:
	// their mode is copied. Called by the texture-scale pass with the objects it sees for the first time.
	internal static void InheritInPlace(EditorDocument document, List<string> fresh)
	{
		ChangeSet changes = document.Project.Changes;
		if (ProjectSplineStore.Raw(changes) is not { Count: > 0 } raw)
		{
			return;
		}
		List<ScenePlacement> sources = raw.Keys.Where(k => k.StartsWith(KeyPrefix, StringComparison.Ordinal))
			.Select(k => k[KeyPrefix.Length..]).Where(id => Stretches(changes, id))
			.Select(id => document.TryGetObject(id)).OfType<ScenePlacement>().Where(o => !o.Deleted && o.Mesh != null).ToList();
		if (sources.Count == 0)
		{
			return;
		}
		var pairs = new List<(string Source, string Copy)>();
		foreach (string id in fresh)
		{
			if (document.TryGetObject(id) is { Mesh: { } mesh } copy
				&& sources.FirstOrDefault(s => s.Id != id && s.Mesh!.Hash == mesh.Hash && s.Transform == copy.Transform) is { } source)
			{
				pairs.Add((source.Id, id));
			}
		}
		CopyFlags(document, pairs);
	}

	// The mode of each source copied to its copy, folded into the undo step that made the copies (the last one).
	internal static void CopyFlags(EditorDocument document, IReadOnlyList<(string Source, string Copy)> pairs)
	{
		try
		{
			ChangeSet changes = document.Project.Changes;
			if (ProjectSplineStore.Raw(changes) is not { } raw)
			{
				return;
			}
			int copied = 0;
			foreach ((string source, string copy) in pairs)
			{
				if (Stretches(changes, source) && !raw.ContainsKey(KeyPrefix + copy))
				{
					raw = raw.SetItem(KeyPrefix + copy, StretchEntry);
					copied++;
				}
			}
			if (copied == 0)
			{
				return;
			}
			document.Execute(L.T("Texture: stretch with the object"), SplineJson.With(changes, raw), false);
			if (!LinkedGroups.MergeLastTwo(document))
			{
				StudioLog.Warn(Part, "the copies' texture mode is a step of its own: the undo history was not read");
			}
			StudioLog.Info(Part, $"texture mode stretch copied to {copied} cop(ies)");
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "the copies' texture mode was not copied", ex);
		}
	}

	// The ops without Studio's texture ops, and how many were removed; null with the reason when they cannot be removed.
	public static ImmutableArray<MeshEditOp>? Strip(ImmutableArray<MeshEditOp> ops, out int removed, out string? refused)
	{
		removed = 0;
		refused = null;
		if (ops.IsDefaultOrEmpty)
		{
			return ImmutableArray<MeshEditOp>.Empty;
		}
		if (TextureSlice.FindBlock(ops) is { } slices)
		{
			if (slices.Start + slices.Length != ops.Length)
			{
				refused = "the mesh was edited after its texture slices";
				return null;
			}
			ops = ops.RemoveRange(slices.Start, slices.Length);
			removed += slices.Length;
		}
		bool labelled = false;
		for (int i = ops.Length - 1; i >= 0; i--)
		{
			if (UvBlockAt(ops, i) is int length)
			{
				ops = ops.RemoveRange(i, length);
				removed += length;
				labelled = true;
			}
		}
		if (!labelled && removed == 0 && ops.All(IsPlainScale))
		{
			removed = ops.Length;
			ops = ImmutableArray<MeshEditOp>.Empty;
		}
		return ops;
	}

	// The length of the UV block that starts at i (its marker and its uv-transform ops), or null.
	private static int? UvBlockAt(ImmutableArray<MeshEditOp> ops, int i)
	{
		if (ops[i] is not UvCornersOp { Parts.IsDefaultOrEmpty: true } marker || !marker.Label.StartsWith(TextureScale.UvMark, StringComparison.Ordinal))
		{
			return null;
		}
		int at = marker.Label.IndexOf("ops=", StringComparison.Ordinal);
		if (at < 0 || !int.TryParse(new string(marker.Label.Skip(at + 4).TakeWhile(char.IsDigit).ToArray()), NumberStyles.None, CultureInfo.InvariantCulture, out int count)
			|| i + 1 + count > ops.Length)
		{
			return null;
		}
		for (int k = i + 1; k <= i + count; k++)
		{
			if (ops[k] is not UvTransformOp)
			{
				return null;
			}
		}
		return 1 + count;
	}

	// A UV scale as the pass wrote it before its blocks were labelled.
	private static bool IsPlainScale(MeshEditOp op) => op is UvTransformOp { Channel: 0 } t
		&& MathF.Abs(t.Matrix.M12) < 1e-6f && MathF.Abs(t.Matrix.M21) < 1e-6f && MathF.Abs(t.Matrix.M31) < 1e-6f && MathF.Abs(t.Matrix.M32) < 1e-6f;

	// view_settings check_texture_scale. Never throws.
	public static JsonObject Handle(JsonElement request)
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
					StudioLog.Error(Part, "texture-scale request failed", ex);
					answer = new JsonObject { ["error"] = ex.Message };
				}
				finally
				{
					done.Set();
				}
			}, null);
			return done.Wait(TimeSpan.FromSeconds(5)) ? answer! : new JsonObject { ["error"] = "the UI thread did not answer in 5 s" };
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "texture-scale request failed", ex);
			return new JsonObject { ["error"] = ex.Message };
		}
	}

	private static JsonObject Run(string text)
	{
		using JsonDocument json = JsonDocument.Parse(text);
		JsonElement request = json.RootElement;
		if (TextureScale.SessionOf() is not { } session || session.Document is not EditorDocument document)
		{
			return new JsonObject { ["error"] = "no Studio session" };
		}
		List<string> ids = request.TryGetProperty("ids", out JsonElement list) && list.ValueKind == JsonValueKind.Array
			? list.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList()
			: new List<string>();
		string? mode = request.TryGetProperty("mode", out JsonElement m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
		if (mode != null && mode is not ("keep" or "stretch" or "restore"))
		{
			return new JsonObject { ["error"] = $"mode “{mode}”: keep, stretch or restore" };
		}
		var reply = new JsonObject();
		if (mode != null)
		{
			reply["applied"] = Set(session, document, ids, mode, out JsonObject outcome);
			reply["outcome"] = outcome;
		}
		reply["objects"] = new JsonArray(ids.Select(id => (JsonNode?)State(document, id)).ToArray());
		reply["status"] = session.Status;
		reply["store"] = "project";
		return reply;
	}

	// The object's mode and the ops of its mesh edit.
	public static JsonObject State(EditorDocument document, string id)
	{
		var state = new JsonObject { ["id"] = id };
		if (document.TryGetObject(id) is not { Deleted: false } placed)
		{
			state["error"] = "unknown object";
			return state;
		}
		ChangeSet changes = document.Project.Changes;
		state["mode"] = Stretches(changes, id) ? "stretch" : "keep";
		Vector3 s = placed.Transform.Scale;
		state["scale"] = new JsonArray(s.X, s.Y, s.Z);
		state["project_object"] = changes.Added.ContainsKey(id);
		ImmutableArray<MeshEditOp> ops = changes.Added.TryGetValue(id, out AuthoredPlacement? added) && added.MeshEdit is { Ops.IsDefault: false } edit ? edit.Ops : ImmutableArray<MeshEditOp>.Empty;
		state["mesh_edit"] = added?.MeshEdit != null;
		ImmutableArray<MeshEditOp>? left = Strip(ops, out int ours, out string? refused);
		state["texture_ops"] = ours;
		state["other_ops"] = left?.Length ?? ops.Length;
		state["slices"] = TextureSlice.FindBlock(ops) != null;
		if (refused != null)
		{
			state["restorable"] = false;
			state["reason"] = refused;
		}
		return state;
	}

	// One undo step for all the objects. True when the document changed.
	private static bool Set(StudioSession session, EditorDocument document, List<string> ids, string mode, out JsonObject outcome)
	{
		outcome = new JsonObject();
		string? editing = session.MeshEditId;
		ChangeSet start = document.Project.Changes, next = start;
		ImmutableDictionary<string, JsonElement> raw = ProjectSplineStore.Raw(start) ?? ImmutableDictionary<string, JsonElement>.Empty.WithComparers(StringComparer.Ordinal);
		bool rawChanged = false;
		var settled = new List<(string Id, Vector3 Scale)>();
		var messages = new List<string>();
		var touched = new HashSet<string>(StringComparer.Ordinal);
		int changed = 0;
		if (mode == "keep")
		{
			TextureScale.Prefetch(session, document, ids);
		}
		foreach (string id in ids.Distinct(StringComparer.Ordinal))
		{
			try
			{
				if (document.TryGetObject(id) is not { Deleted: false } placed)
				{
					outcome[id] = "unknown object";
					continue;
				}
				if (id == editing)
				{
					outcome[id] = "its mesh is being edited: close the mesh edit first";
					continue;
				}
				string key = KeyPrefix + id;
				if (mode == "stretch" && !raw.ContainsKey(key))
				{
					raw = raw.SetItem(key, StretchEntry);
					rawChanged = true;
					touched.Add(id);
				}
				else if (mode == "keep" && raw.ContainsKey(key))
				{
					raw = raw.Remove(key);
					rawChanged = true;
					touched.Add(id);
				}
				if (!next.Added.TryGetValue(id, out AuthoredPlacement? added))
				{
					outcome[id] = mode == "keep" ? "game object: its next scale change keeps the texture" : "game object: no texture ops to remove";
					continue;
				}
				ImmutableArray<MeshEditOp> ops = added.MeshEdit is { Ops.IsDefault: false } edit ? edit.Ops : ImmutableArray<MeshEditOp>.Empty;
				if (Strip(ops, out int removed, out string? refused) is not { } kept)
				{
					outcome[id] = refused;
					messages.Add(L.T("Texture ops left as they are: the mesh was edited after its texture slices"));
					continue;
				}
				ImmutableArray<MeshEditOp> block = ImmutableArray<MeshEditOp>.Empty;
				string note = "";
				if (mode == "keep")
				{
					Vector3 toK = TextureScale.KeptOf(placed.Transform.Scale);
					if (toK != Vector3.One)
					{
						if (TextureScale.MaskedChunks(session, added.Mesh.Hash) is not { } masked)
						{
							outcome[id] = "its materials are still being read: try again";
							continue;
						}
						if (SourceMesh(session, added.Mesh) is not { } source)
						{
							outcome[id] = "its source mesh did not load in time: try again";
							continue;
						}
						block = TextureScale.KeepOps(MeshEditor.Apply(source, kept), toK, masked, out note);
					}
				}
				if (removed == 0 && block.IsEmpty)
				{
					outcome[id] = mode == "keep" ? "nothing to change: the texture is at the mesh's own scale" : "no texture ops to remove";
					continue;
				}
				ImmutableArray<MeshEditOp> after = kept.AddRange(block);
				MeshEditDefinition? definition = after.IsEmpty ? null : (added.MeshEdit ?? new MeshEditDefinition(id, added.Name, added.Mesh)) with { Ops = after };
				if (definition != null)
				{
					MeshEdits.Validate(definition, added.Mesh);
				}
				next = next with { Added = next.Added.SetItem(id, added with { MeshEdit = definition }) };
				settled.Add((id, placed.Transform.Scale));
				touched.Add(id);
				changed++;
				outcome[id] = $"{removed} texture op(s) removed" + (block.IsEmpty ? "" : $", {block.Length} added") + (definition == null ? ", mesh edit removed" : "");
				if (note.Length > 0)
				{
					messages.Add(note);
				}
			}
			catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or ArgumentException or IndexOutOfRangeException)
			{
				StudioLog.Error(Part, $"{id}: texture mode {mode} not built", ex);
				outcome[id] = ex.Message;
			}
		}
		if (changed == 0 && !rawChanged)
		{
			if (messages.Count > 0)
			{
				session.Status = string.Join(" · ", messages.Distinct());
			}
			return false;
		}
		if (rawChanged)
		{
			next = SplineJson.With(next, raw.Count == 0 ? null : raw);
		}
		string label = mode switch
		{
			"keep" => L.T("Texture: keep scale"),
			"stretch" => L.T("Texture: stretch with the object"),
			_ => L.T("Restore original UVs"),
		};
		ChangeSet final = next;
		bool ok;
		try
		{
			// Through the session's Apply, which redraws the edited meshes.
			ok = session.Apply(() => document.Execute(label, final, false));
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, $"texture mode {mode} not applied", ex);
			ok = false;
		}
		if (!ok)
		{
			outcome["error"] = session.Error ?? "not applied";
			return false;
		}
		foreach ((string id, Vector3 scale) in settled)
		{
			TextureScale.Settle(id, scale);
		}
		string summary = mode switch
		{
			"keep" => L.T("Texture keeps its scale on {0} object(s)"),
			"stretch" => L.T("Texture stretches with {0} object(s)"),
			_ => L.T("Original UVs restored on {0} object(s)"),
		};
		messages.Insert(0, summary.Replace("{0}", touched.Count.ToString(CultureInfo.InvariantCulture)));
		session.Status = string.Join(" · ", messages.Distinct());
		StudioLog.Info(Part, $"mode {mode} on {ids.Count} object(s): {changed} mesh edit(s) changed{(rawChanged ? ", modes changed" : "")}");
		return true;
	}

	// The object's source mesh as Studio loads it for a mesh edit (StudioSession.EditSource, cached per mesh).
	private static EditableMesh? SourceMesh(StudioSession session, MeshReference mesh)
	{
		if (session.EditSource(mesh.Hash) is not Task<EditableSource> task)
		{
			StudioLog.Warn(Part, "StudioSession.EditSource not found: no source mesh");
			return null;
		}
		try
		{
			return task.Wait(SourceWaitMs) ? task.Result.Mesh : null;
		}
		catch (AggregateException ex)
		{
			StudioLog.Error(Part, $"{mesh.Path}: source mesh not read", ex.InnerException ?? ex);
			return null;
		}
	}
}
