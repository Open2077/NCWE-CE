// SPDX-License-Identifier: GPL-3.0-only
// The real names of a game mesh's materials.
// A slot's own name is CMesh.MaterialEntries[i].Name. For many game meshes it says nothing: road and distant
// proxies name their only slot "MaterialTemplate" or "MaterialTemplate_<32 hex>", others "lambert", "default",
// "Terrain_material". A material is shown by its slot name and its file name:
//   line 1  "slot · file": the .mi stem for an external slot, "in mesh: <readable>" for a local one, where readable
//           is the stem of the local instance's colour texture (BaseColor, Albedo) or multilayer setup, else its base
//           .mi stem, else the mesh stem and the slot number. A path known only by its hash shows "#<16 hex> · unresolved", and
//           " · missing" when no archive holds it. No name is made up.
//   line 2  the stem of the template at the end of the material chain (.mt, .remt), else of the direct base.
// Of(index, mesh) reads the mesh once off the UI thread (plus each external .mi once), memoised per hash.
// TryGet answers from the memo without waiting, and starts the read when it is missing. Nothing is read until a
// name is asked for; Read is raised (off the UI thread) when a mesh's names arrive. The same read keeps each appearance's
// slot per render chunk (ChunkSlotsOf, for TextureScale.cs); a failed read is not final: Retry reads it again.
// Studio hooks: SlotMaterialName (the slot row's material line),
// ViewerTitle (the material viewer's title), PartSlotsShown (the mesh-edit part list), UvLabel (the UV editor's
// material list), Prefetch (the materials panel starts loading), First (api.materials.slots fields and
// the check route, read before the command runs).
// Check route: view_settings {"check_material_names": "<mesh depot path, 16-hex or decimal hash>"}, answered
// in the reply's "material_names".
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NCWE.Core;
using NCWE.Formats;
using WolvenKit.RED4.Archive.CR2W;
using WolvenKit.RED4.Archive.IO;
using WolvenKit.RED4.Types;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

// One material slot of a game mesh.
// Slot: the entry's name, as Studio shows it. Local: a local instance inside the mesh.
// File: the external .mi depot path (null for a local slot, or when only its hash is known). FileHash: its hash.
// Base, BaseHash: the instance's direct base material (.mi, .mt or .remt), null path when unresolved.
// Template: the .mt or .remt at the end of the chain, null when not reached.
// Readable: a local slot's readable name (texture or setup stem, else its base .mi stem, else "<mesh stem> #<index>"), the .mi stem for an
// external one, null when the .mi path is unresolved.
// Resolved: the slot's file path is known (always true for a local slot). InArchive: an archive holds the file.
internal sealed record MaterialName(int Index, string Slot, bool Local, string? File, ulong FileHash, string? Base, ulong BaseHash,
	string? Template, string? Readable, bool Resolved, bool InArchive);

internal static class MaterialNames
{
	private const string Part = "material-names";
	private static readonly string[] ReadableKeys = { "BaseColor", "Albedo", "DiffuseTexture", "MultilayerSetup" };

	private static readonly ConcurrentDictionary<ulong, Task<IReadOnlyList<MaterialName>>> Meshes = new();

	// An external material's direct base and the template its chain ends on, per .mi hash.
	private static readonly ConcurrentDictionary<ulong, (string? Base, ulong BaseHash, string? Template)> Instances = new();

	// Per mesh read, each appearance's slot name per render chunk (meshMeshAppearance.ChunkMaterials, the chunk's index),
	// set by the same read as the slots; empty for a mesh no archive holds or that is not a CMesh. Absent while the read runs
	// and after it failed.
	private static readonly ConcurrentDictionary<ulong, IReadOnlyList<string[]>> Chunks = new();

	// Meshes whose read failed (not readable, or an exception): Retry may read them again.
	private static readonly ConcurrentDictionary<ulong, bool> Failed = new();

	private static readonly object Gate = new object();

	private static GameArchiveIndex? _index;

	// Raised off the UI thread when the names of a mesh (its hash) have been read.
	public static event Action<ulong>? Read;

	// The slots of a game mesh, read once per hash off the UI thread. A mesh outside the archives (a custom mesh) or
	// one that cannot be read gives an empty list.
	public static Task<IReadOnlyList<MaterialName>> Of(GameArchiveIndex index, ulong meshHash)
	{
		lock (Gate)
		{
			if (!ReferenceEquals(_index, index))
			{
				// Another game index (Studio reopened the game): the hashes may name other files.
				Meshes.Clear();
				Instances.Clear();
				Chunks.Clear();
				Failed.Clear();
				_index = index;
			}
		}
		return Meshes.GetOrAdd(meshHash, hash => Task.Run(() => ReadMesh(index, hash)));
	}

	// Each appearance's slot name per render chunk once the mesh was read, else null (read running, not started, or failed).
	public static IReadOnlyList<string[]>? ChunkSlotsOf(ulong meshHash) => Chunks.TryGetValue(meshHash, out IReadOnlyList<string[]>? chunks) ? chunks : null;

	// True when the mesh's last read ended without its slots (not readable, or an exception).
	public static bool ReadFailed(ulong meshHash) => Failed.ContainsKey(meshHash);

	// Reads a mesh again when its read ended without its chunk slots (failed); otherwise the read as Of gives it.
	public static Task<IReadOnlyList<MaterialName>> Retry(GameArchiveIndex index, ulong meshHash)
	{
		if (Meshes.TryGetValue(meshHash, out Task<IReadOnlyList<MaterialName>>? done) && done.IsCompleted && !Chunks.ContainsKey(meshHash))
		{
			Failed.TryRemove(meshHash, out _);
			Meshes.TryRemove(new KeyValuePair<ulong, Task<IReadOnlyList<MaterialName>>>(meshHash, done));
		}
		return Of(index, meshHash);
	}

	// The slots when already read, else null; null also starts the read when index is given.
	public static IReadOnlyList<MaterialName>? TryGet(GameArchiveIndex? index, ulong meshHash)
	{
		if (Meshes.TryGetValue(meshHash, out Task<IReadOnlyList<MaterialName>>? task) && ReferenceEquals(_index, index ?? _index))
		{
			return task.IsCompletedSuccessfully ? task.Result : null;
		}
		if (index != null && meshHash != 0)
		{
			Of(index, meshHash);
		}
		return null;
	}

	// The slot of that name, or null.
	public static MaterialName? Find(IReadOnlyList<MaterialName>? slots, string? slot)
	{
		if (slots == null || slot == null)
		{
			return null;
		}
		foreach (MaterialName s in slots)
		{
			if (s.Slot == slot)
			{
				return s;
			}
		}
		return null;
	}

	// The file part of line 1: the .mi stem, "in mesh: <readable>", or "#<16 hex> · unresolved[ · missing]".
	public static string FileText(MaterialName m, bool shortNames = false)
	{
		if (m.Local)
		{
			return "in mesh: " + (shortNames ? Short(m.Readable ?? "") : m.Readable ?? "");
		}
		if (m.Readable != null)
		{
			return shortNames ? Short(m.Readable) : m.Readable;
		}
		return $"#{m.FileHash:x16} · unresolved" + (m.InArchive ? "" : " · missing");
	}

	// "slot · file".
	public static string Line1(MaterialName m) => m.Slot + " · " + FileText(m);

	// Line 1 with hash-tailed names shortened, for a row; the full line goes in its tooltip.
	public static string Line1Short(MaterialName m) => Short(m.Slot) + " · " + FileText(m, shortNames: true);

	// The stem of the chain's template, else of the direct base, else "#<16 hex> · unresolved", else "".
	public static string Line2(MaterialName m)
	{
		if (m.Template is { Length: > 0 } template)
		{
			return Path.GetFileNameWithoutExtension(template);
		}
		if (m.Base is { Length: > 0 } baseMaterial)
		{
			return Path.GetFileNameWithoutExtension(baseMaterial);
		}
		return m.BaseHash != 0 ? $"#{m.BaseHash:x16} · unresolved" : "";
	}

	// A name ending in 16 or more hex digits keeps the first 8 of them and "…": MaterialTemplate_dccff7ed…
	public static string Short(string name)
	{
		int end = name.Length, start = end;
		while (start > 0 && Uri.IsHexDigit(name[start - 1]))
		{
			start--;
		}
		// Letters a-f before the run belong to the word, not the hash: only a run after a separator counts.
		if (end - start < 16 || (start > 0 && char.IsLetterOrDigit(name[start - 1])))
		{
			return name;
		}
		return name[..(start + 8)] + "…";
	}

	private static IReadOnlyList<MaterialName> ReadMesh(GameArchiveIndex index, ulong meshHash)
	{
		try
		{
			string? meshPath = index.Find(meshHash)?.Path;
			using MemoryStream? input = Extract(index, meshHash);
			if (input == null)
			{
				Chunks[meshHash] = Array.Empty<string[]>();
				return Array.Empty<MaterialName>();
			}
			using var reader = new CR2WReader(input);
			reader.ParsingError += SectorReading.Tolerate;
			if (reader.ReadFile(out CR2WFile? file) != EFileReadErrorCodes.NoError || file == null)
			{
				StudioLog.Warn(Part, $"{meshPath ?? meshHash.ToString("x16")}: not readable, its material names stay Studio's");
				Failed[meshHash] = true;
				return Array.Empty<MaterialName>();
			}
			using (file)
			{
				if (file.RootChunk is not CMesh mesh)
				{
					Chunks[meshHash] = Array.Empty<string[]>();
					return Array.Empty<MaterialName>();
				}
				string meshStem = meshPath != null && !IsHashText(meshPath) ? Path.GetFileNameWithoutExtension(meshPath) : $"#{meshHash:x16}";
				var slots = new List<MaterialName>(mesh.MaterialEntries.Count);
				for (int i = 0; i < mesh.MaterialEntries.Count; i++)
				{
					CMeshMaterialEntry entry = mesh.MaterialEntries[i];
					string name = entry.Name.ToString() ?? $"material {i}";
					int at = (ushort)entry.Index;
					if ((bool)entry.IsLocalInstance)
					{
						IMaterial? material = at < mesh.LocalMaterialBuffer.Materials.Count ? mesh.LocalMaterialBuffer.Materials[at]
							: at < mesh.LocalMaterialInstances.Count ? mesh.LocalMaterialInstances[at].Chunk
							: at < mesh.PreloadLocalMaterialInstances.Count ? mesh.PreloadLocalMaterialInstances[at].Chunk : null;
						var instance = material as CMaterialInstance;
						(string? basePath, ulong baseHash) = instance != null ? PathOf(instance.BaseMaterial.DepotPath) : (null, 0UL);
						string? template = TemplateOf(index, basePath, baseHash, 0);
						string readable = ReadableOf(instance) ?? BaseInstanceStem(basePath) ?? $"{meshStem} #{i}";
						slots.Add(new MaterialName(i, name, true, null, 0, basePath, baseHash, template, readable, true, true));
					}
					else
					{
						(string? path, ulong hash) = at < mesh.ExternalMaterials.Count ? PathOf(mesh.ExternalMaterials[at].DepotPath) : (null, 0UL);
						bool inArchive = hash != 0 && Entry(index, hash) != null;
						(string? basePath, ulong baseHash, string? template) = inArchive ? InstanceOf(index, hash, 0) : (null, 0UL, null);
						slots.Add(new MaterialName(i, name, false, path, hash, basePath, baseHash, template,
							path != null ? Path.GetFileNameWithoutExtension(path) : null, path != null, inArchive));
					}
				}
				var chunks = new List<string[]>();
				foreach (var appearance in mesh.Appearances)
				{
					if (appearance.Chunk is meshMeshAppearance drawn)
					{
						chunks.Add(drawn.ChunkMaterials.Select(m => m.ToString() ?? "").ToArray());
					}
				}
				Chunks[meshHash] = chunks;
				Failed.TryRemove(meshHash, out _);
				return slots;
			}
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, $"{meshHash:x16}: material names not read", ex);
			Failed[meshHash] = true;
			return Array.Empty<MaterialName>();
		}
		finally
		{
			try
			{
				Read?.Invoke(meshHash);
			}
			catch (Exception ex)
			{
				StudioLog.Error(Part, "a listener of MaterialNames.Read failed", ex);
			}
		}
	}

	// A depot path's text when the game resolves it, else null, and its hash.
	private static (string? Path, ulong Hash) PathOf(ResourcePath depotPath)
	{
		string? text = depotPath.GetResolvedText();
		return (string.IsNullOrEmpty(text) ? null : text, depotPath.GetRedHash());
	}

	private static bool IsHashText(string path) => path.Length > 0 && path.All(char.IsAsciiDigit);

	// The stem of a base material that is itself an instance file (.mi), a real file name the slot wears.
	private static string? BaseInstanceStem(string? basePath) =>
		basePath != null && (basePath.EndsWith(".mi", StringComparison.OrdinalIgnoreCase) || basePath.EndsWith(".w2mi", StringComparison.OrdinalIgnoreCase))
			? Path.GetFileNameWithoutExtension(basePath) : null;

	// The stem of the instance's colour texture or multilayer setup, when its path is resolved.
	private static string? ReadableOf(CMaterialInstance? instance)
	{
		if (instance == null)
		{
			return null;
		}
		foreach (string key in ReadableKeys)
		{
			foreach (CKeyValuePair pair in instance.Values)
			{
				if (pair.Key.ToString() == key && pair.Value is IRedRef reference && reference.DepotPath.GetResolvedText() is { Length: > 0 } text)
				{
					return Path.GetFileNameWithoutExtension(text);
				}
			}
		}
		return null;
	}

	// The template a base material leads to: itself when it is a .mt or .remt, else the end of the .mi chain.
	private static string? TemplateOf(GameArchiveIndex index, string? basePath, ulong baseHash, int depth)
	{
		if (basePath != null && !basePath.EndsWith(".mi", StringComparison.OrdinalIgnoreCase) && !basePath.EndsWith(".w2mi", StringComparison.OrdinalIgnoreCase))
		{
			return basePath;
		}
		return baseHash != 0 && depth < 8 && Entry(index, baseHash) != null ? InstanceOf(index, baseHash, depth + 1).Template : null;
	}

	// An external .mi: its direct base and its chain's template, read once per hash.
	private static (string? Base, ulong BaseHash, string? Template) InstanceOf(GameArchiveIndex index, ulong hash, int depth)
	{
		if (Instances.TryGetValue(hash, out var known))
		{
			return known;
		}
		(string?, ulong, string?) result = (null, 0, null);
		try
		{
			using MemoryStream? input = Extract(index, hash);
			if (input != null)
			{
				using var reader = new CR2WReader(input);
				reader.ParsingError += SectorReading.Tolerate;
				if (reader.ReadFile(out CR2WFile? file) == EFileReadErrorCodes.NoError && file != null)
				{
					using (file)
					{
						if (file.RootChunk is CMaterialInstance instance)
						{
							(string? basePath, ulong baseHash) = PathOf(instance.BaseMaterial.DepotPath);
							result = (basePath, baseHash, TemplateOf(index, basePath, baseHash, depth));
						}
					}
				}
			}
		}
		catch (Exception ex)
		{
			StudioLog.Warn(Part, $"material {hash:x16}: base not read ({ex.GetType().Name}: {ex.Message})");
		}
		Instances[hash] = result;
		return result;
	}

	// GameArchiveIndex.EntryOrNull(hash): the archive entry, or null when no archive holds that hash.
	private static object? Entry(GameArchiveIndex index, ulong hash) => index.EntryOrNull(hash);

	// The entry's bytes through GameArchiveIndex.ExtractEntry, or null when no archive holds that hash.
	private static MemoryStream? Extract(GameArchiveIndex index, ulong hash)
	{
		return index.EntryOrNull(hash) is { } entry ? index.ExtractEntry(entry, CancellationToken.None) : null;
	}

	// ---- Studio hooks: on the UI thread, never reading. ----


	private static StudioSession? Session() => ViewportMenus.Main is { } main
		? main.Session : null;

	private static GameArchiveIndex? IndexOf(StudioSession? session) => session == null ? null
		: session.Index;

	// The mesh a project object wears, or null.
	private static MeshReference? MeshOf(StudioSession session, string? id)
	{
		if (id == null)
		{
			return null;
		}
		var document = session.Document;
		return document?.TryGetObject(id)?.Mesh;
	}

	// MainWindow.LoadMaterialsAsync, first: the materials panel starts reading this mesh's slots, so the names
	// read here usually arrive before Studio's own (slower) read ends.
	public static void Prefetch(MeshReference? mesh)
	{
		try
		{
			if (mesh != null && IndexOf(Session()) is { } index)
			{
				Of(index, mesh.Hash);
			}
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "material names not requested for the materials panel", ex);
		}
	}

	// MainWindow.LoadMaterialsAsync: the slot row's material line. Studio shows the .mi stem of an external
	// slot and the slot name again for a local one; here a local slot shows "in mesh: <readable>" and an external one
	// whose path is unresolved "#<hash> · unresolved". Until the names are read, Studio's own text.
	public static string SlotMaterialName(string shown, MeshReference? mesh, GameArchiveIndex.SlotInfo? slot)
	{
		try
		{
			if (mesh == null || slot == null || Find(TryGet(IndexOf(Session()), mesh.Hash), slot.Name) is not { } m)
			{
				return shown;
			}
			return m.Local || !m.Resolved ? FileText(m, shortNames: true) : shown;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "slot row material name not given", ex);
			return shown;
		}
	}

	// MainWindow.OpenMaterialViewer: the viewer's title "slot · file" for the mesh the panel shows.
	public static string ViewerTitle(string slot, MainWindow window)
	{
		try
		{
			if (window._shownMaterials is not { } shown)
			{
				return slot;
			}
			return Find(TryGet(IndexOf(Session()), shown.Mesh), slot) is { } m ? Line1(m) : slot;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "material viewer title not given", ex);
			return slot;
		}
	}

	private static readonly ConditionalWeakTable<IReadOnlyDictionary<string, string[]>, IReadOnlyDictionary<string, string[]>> Labelled = new();

	// MainWindow.UpdateMeshEditPanel: replaces index.PartSlots(hash), whose names only label the part list
	// ("Part i: <slot>"). The slot names become "slot · file" once read; Studio's own dictionary until then.
	public static IReadOnlyDictionary<string, string[]>? PartSlotsShown(GameArchiveIndex? index, ulong meshHash)
	{
		IReadOnlyDictionary<string, string[]>? slots = index?.PartSlots(meshHash);
		try
		{
			if (slots == null || TryGet(index, meshHash) is not { Count: > 0 } names)
			{
				return slots;
			}
			if (Labelled.TryGetValue(slots, out IReadOnlyDictionary<string, string[]>? labelled))
			{
				return labelled;
			}
			labelled = slots.ToDictionary(p => p.Key, p => p.Value.Select(s => Find(names, s) is { } m ? Line1Short(m) : s).ToArray());
			Labelled.AddOrUpdate(slots, labelled);
			return labelled;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "mesh-edit part names not given", ex);
			return slots;
		}
	}

	// UvEditorPane.SyncMaterials: the material list's text for a slot (its value stays the slot name).
	public static string UvLabel(string slot, StudioSession? session)
	{
		try
		{
			if (session == null || session.MeshEditId is not string id
				|| MeshOf(session, id) is not { } mesh)
			{
				return slot;
			}
			return Find(TryGet(IndexOf(session), mesh.Hash), slot) is { } m ? Line1Short(m) : slot;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "UV editor material name not given", ex);
			return slot;
		}
	}

	// ---- Automation: api.materials.slots and the check route. ----

	[ThreadStatic]
	private static bool _rerun;

	// Called first in NCWE.Studio.Automation.Execute(command), on the UI thread: null lets Execute go on.
	// api.materials.slots: a task that reads the names off the UI thread, runs the command, then adds each slot's
	// file, base, readable, resolved, in_archive, line1 and line2. api.view with check_material_names and a
	// mesh not read yet: a task that reads it, then runs the command (the check route then answers from the memo).
	internal static Task<object>? First(Automation automation, JsonElement command)
	{
		try
		{
			if (_rerun || command.ValueKind != JsonValueKind.Object || !command.TryGetProperty("op", out JsonElement op) || op.ValueKind != JsonValueKind.String)
			{
				return null;
			}
			string? name = op.GetString();
			StudioSession? session = Session();
			GameArchiveIndex? index = IndexOf(session);
			if (index == null || session == null)
			{
				return null;
			}
			if (name == "api.view" && command.TryGetProperty("check_material_names", out JsonElement request))
			{
				ulong hash = HashOf(request);
				return hash == 0 || TryGet(index, hash) != null ? null : Rerun(automation, command.Clone(), Of(index, hash), null);
			}
			if (name == "api.materials.slots" && command.TryGetProperty("id", out JsonElement id) && id.ValueKind == JsonValueKind.String
				&& MeshOf(session, id.GetString()) is { } mesh)
			{
				return Rerun(automation, command.Clone(), Of(index, mesh.Hash), automation);
			}
			return null;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "material names not read before the command: it runs at once", ex);
			return null;
		}
	}

	private static async Task<object> Rerun(Automation automation, JsonElement command, Task<IReadOnlyList<MaterialName>> read, object? addTo)
	{
		IReadOnlyList<MaterialName> names = await read;
		Task<object> run;
		_rerun = true;
		try
		{
			run = automation.Execute(command);
		}
		finally
		{
			_rerun = false;
		}
		object result = await run;
		return addTo == null ? result : WithNames(automation, result, names);
	}

	// The api.materials.slots reply as JSON, each slot with its names.
	private static object WithNames(Automation automation, object result, IReadOnlyList<MaterialName> names)
	{
		try
		{
			JsonSerializerOptions options = Automation.Options;
			if (JsonSerializer.SerializeToNode(result, result.GetType(), options) is not JsonObject reply || reply["slots"] is not JsonArray slots)
			{
				return result;
			}
			foreach (JsonNode? node in slots)
			{
				if (node is JsonObject slot && Find(names, slot["name"]?.GetValue<string>()) is { } m)
				{
					slot["file"] = m.Local ? null : m.File ?? $"#{m.FileHash:x16}";
					slot["base"] = m.Template ?? m.Base ?? (m.BaseHash != 0 ? $"#{m.BaseHash:x16}" : null);
					slot["readable"] = m.Readable;
					slot["resolved"] = m.Resolved;
					slot["in_archive"] = m.InArchive;
					slot["line1"] = Line1(m);
					slot["line2"] = Line2(m);
				}
			}
			return reply;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "api.materials.slots answered without the material names", ex);
			return result;
		}
	}

	// A mesh given as a depot path, a 16-hex hash or a decimal hash.
	private static ulong HashOf(JsonElement request)
	{
		if (request.ValueKind == JsonValueKind.Number && request.TryGetUInt64(out ulong number))
		{
			return number;
		}
		string text = request.ValueKind == JsonValueKind.String ? request.GetString()?.Trim() ?? "" : "";
		if (text.Length == 16 && ulong.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong hex))
		{
			return hex;
		}
		if (text.Length > 0 && text.All(char.IsAsciiDigit) && ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out ulong decimalHash))
		{
			return decimalHash;
		}
		return text.Length > 0 ? GameArchiveIndex.ResourceHash(text) : 0;
	}

	private static JsonObject? _answer;

	// view_settings (RenderSettings.Apply): a check_material_names request is answered in the next reply.
	public static void ApplySettings(JsonElement command, List<JsonObject> ignored)
	{
		if (!command.TryGetProperty("check_material_names", out JsonElement request))
		{
			return;
		}
		JsonObject answer;
		try
		{
			ulong hash = HashOf(request);
			GameArchiveIndex? index = IndexOf(Session());
			if (hash == 0 || index == null)
			{
				answer = new JsonObject { ["error"] = hash == 0 ? "needs a mesh depot path or hash" : "the game is not open in Studio" };
			}
			else if (TryGet(index, hash) is not { } names)
			{
				answer = new JsonObject { ["mesh"] = $"{hash:x16}", ["pending"] = true, ["note"] = "read started: repeat the call" };
			}
			else
			{
				answer = new JsonObject
				{
					["mesh"] = $"{hash:x16}",
					["path"] = index.Find(hash)?.Path,
					["slots"] = new JsonArray(names.Select(m => (JsonNode?)new JsonObject
					{
						["index"] = m.Index, ["slot"] = m.Slot, ["local"] = m.Local, ["file"] = m.File, ["file_hash"] = m.FileHash == 0 ? null : $"{m.FileHash:x16}",
						["base"] = m.Base, ["base_hash"] = m.BaseHash == 0 ? null : $"{m.BaseHash:x16}", ["template"] = m.Template, ["readable"] = m.Readable,
						["resolved"] = m.Resolved, ["in_archive"] = m.InArchive, ["line1"] = Line1(m), ["line1_short"] = Line1Short(m), ["line2"] = Line2(m),
					}).ToArray()),
				};
				if (names.Count == 0)
				{
					answer["note"] = index.Find(hash) == null ? "no archive holds this mesh" : "not a game mesh, or not readable (see studio.log)";
				}
			}
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "check_material_names not answered", ex);
			answer = new JsonObject { ["error"] = (ex.InnerException ?? ex).Message };
		}
		Volatile.Write(ref _answer, answer);
	}

	// The api.view reply: material_names once after a request.
	public static void Reply(JsonObject reply)
	{
		if (Interlocked.Exchange(ref _answer, null) is { } answer)
		{
			reply["material_names"] = answer;
		}
	}
}
