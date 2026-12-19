// SPDX-License-Identifier: GPL-3.0-only
// A check route for the material preview, without the ui.
// view_settings {"check_material_preview": {...}}: RenderSettings.Apply hands the value here, Serialize adds the answer
// under "material_preview". The preview is drawn by a private renderer (never the 3D view's) and written to a PNG.
//   {"find": "steel"}                           game material files whose name holds the text
//   {"meshes": "text"}                          game .mesh files whose path holds the text
//   {"mesh": "<.mesh path>"}                    the mesh's slots (name, kind, layer count)
//   {"material": "<.mi path>"} or {"mesh": "<.mesh path>", "slot": "<name or index>"}
//       + "shape": sphere|cube|plane|face|mesh, "lighting": studio|neutral|day, "top"/"bottom": "#rrggbb" (sRGB),
//         "floor": bool, "grid": bool, "uv_scale": number, "light_yaw": radians, "layer": -1 or n,
//         "yaw", "pitch", "distance" (0 = framed), "size" (px, 512), "out": "<png path>"
//         shape "mesh" draws the request's mesh with the material on its part "part" (a number), the other parts keep their own
//   {"sweep": {"name": "steel", "shapes": [...], "lightings": [...], "out_dir": "<folder>"}} + the material keys: one PNG per pair,
//       named ours_<name>_<shape>_<lighting>.png
//   {"release": true}                           drop the private renderer
// Each draw repeats until the textures are loaded (60 s at most); the answer gives frames, CPU and GPU time.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NCWE.Core;
using NCWE.Formats;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

public static class MaterialPreviewCheck
{
	private const string Part = "material-preview";
	private static D3DRenderer? _renderer;

	private static int _size;

	// Never throws.
	public static JsonObject? Handle(JsonElement request)
	{
		try
		{
			string text = request.GetRawText();
			Task<JsonObject> task = Task.Run(() => Run(text));
			return task.Wait(TimeSpan.FromSeconds(600)) ? task.Result : new JsonObject { ["error"] = "the preview did not finish in 600 s" };
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "material preview check failed", ex);
			return new JsonObject { ["error"] = (ex.InnerException ?? ex).Message };
		}
	}

	private static JsonObject Run(string text)
	{
		// The route draws game meshes by path through its own provider, then gives the ui's provider back.
		Func<MaterialPreviewMesh, MaterialPreviewGeometry?>? uiProvider = MaterialPreviewMeshes.Provider;
		try
		{
			using JsonDocument json = JsonDocument.Parse(text);
			JsonElement r = json.RootElement;
			if (r.TryGetProperty("release", out JsonElement release) && release.ValueKind == JsonValueKind.True)
			{
				_renderer?.Dispose();
				_renderer = null;
				return new JsonObject { ["released"] = true };
			}
			StudioSession session = ViewportMenus.Main?.Session ?? throw new InvalidOperationException("no session");
			GameArchiveIndex index = session.Index ?? throw new InvalidOperationException("the game is not open in Studio");
			if (r.TryGetProperty("find", out JsonElement find))
			{
				return new JsonObject { ["files"] = new JsonArray(index.MaterialFiles(find.GetString() ?? "", 60).Select(f => (JsonNode?)f).ToArray()) };
			}
			if (r.TryGetProperty("meshes", out JsonElement meshText))
			{
				string needle = (meshText.GetString() ?? "").ToLowerInvariant();
				return new JsonObject { ["files"] = new JsonArray(index.PathsWithExtension(".mesh").Where(f => f.ToLowerInvariant().Contains(needle)).Take(60).Select(f => (JsonNode?)f).ToArray()) };
			}
			MaterialPreviewMeshes.Provider = request => MeshOf(index, request);
			if (r.TryGetProperty("mesh", out JsonElement meshPath) && !r.TryGetProperty("slot", out _) && !r.TryGetProperty("material", out _))
			{
				var slots = index.ReadMeshMaterialsAsync(GameArchiveIndex.ResourceHash(meshPath.GetString()), null).GetAwaiter().GetResult();
				return new JsonObject
				{
					["slots"] = new JsonArray(slots.Select((s, i) => (JsonNode?)new JsonObject
					{
						["index"] = i, ["slot"] = s.Slot, ["template"] = s.Template, ["kind"] = s.Material?.Kind.ToString(), ["layers"] = s.Material?.Layers.Length, ["key"] = s.Material?.Key
					}).ToArray())
				};
			}
			SurfaceMaterial material = ResolveMaterial(index, r);
			int size = r.TryGetProperty("size", out JsonElement s2) ? s2.GetInt32() : 512;
			if (_renderer == null || _size != size)
			{
				_renderer?.Dispose();
				_renderer = D3DRenderer.ForComposition(size, size);
				_size = size;
			}
			_renderer.MaterialSource = session.PreviewSource ?? new ArchiveMaterialSource(index);
			_renderer.Atmosphere = false;
			_renderer.ResizeScene(size, size);
			var answer = new JsonObject { ["material"] = material.Key, ["kind"] = material.Kind.ToString(), ["size"] = size };
			if (r.TryGetProperty("sweep", out JsonElement sweep))
			{
				string name = Str(sweep, "name") ?? "material";
				string dir = Str(sweep, "out_dir") ?? throw new InvalidOperationException("sweep needs out_dir");
				var shapes = sweep.TryGetProperty("shapes", out JsonElement sh) ? sh.EnumerateArray().Select(e => e.GetString()!).ToArray() : new[] { "sphere", "cube", "plane", "face" };
				var lightings = sweep.TryGetProperty("lightings", out JsonElement li) ? li.EnumerateArray().Select(e => e.GetString()!).ToArray() : new[] { "studio", "neutral", "day" };
				var files = new JsonArray();
				foreach (string shape in shapes)
				{
					foreach (string lighting in lightings)
					{
						string file = Path.Combine(dir, $"ours_{name}_{shape}_{lighting}.png");
						JsonObject one = DrawOne(material, Options(r, shape, lighting), r, file);
						one["file"] = file;
						files.Add(one);
					}
				}
				answer["drawn"] = files;
			}
			else
			{
				answer["drawn"] = DrawOne(material, Options(r, null, null), r, Str(r, "out"));
			}
			return answer;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "material preview check failed", ex);
			return new JsonObject { ["error"] = (ex.InnerException ?? ex).Message };
		}
		finally
		{
			MaterialPreviewMeshes.Provider = uiProvider;
		}
	}

	private static SurfaceMaterial ResolveMaterial(GameArchiveIndex index, JsonElement r)
	{
		if (r.TryGetProperty("slot", out _) && r.TryGetProperty("mesh", out JsonElement meshPath))
		{
			var slots = index.ReadMeshMaterialsAsync(GameArchiveIndex.ResourceHash(meshPath.GetString()), null).GetAwaiter().GetResult();
			string wanted = r.GetProperty("slot").ToString();
			MeshMaterialInfo? hit = int.TryParse(wanted, out int at) && at >= 0 && at < slots.Count ? slots[at] : slots.FirstOrDefault(s => s.Slot == wanted);
			return hit?.Material ?? throw new InvalidOperationException($"slot {wanted} of the mesh has no surface material");
		}
		string path = r.GetProperty("material").GetString()!;
		GameArchiveIndex.ImportedMaterial imported = index.ImportMaterialFile(path, editable: false);
		return index.MaterialSurface(imported.Material, "check:" + path, (_, file) => file) ?? throw new InvalidOperationException("the material has no surface");
	}

	private static MaterialPreviewOptions Options(JsonElement r, string? shape, string? lighting)
	{
		return new MaterialPreviewOptions(
			Shape: Enum.Parse<PreviewShape>(shape ?? Str(r, "shape") ?? "sphere", true),
			Lighting: Enum.Parse<StageLighting>(lighting ?? Str(r, "lighting") ?? "studio", true),
			BackgroundTop: Colour(Str(r, "top")),
			BackgroundBottom: Colour(Str(r, "bottom")),
			FloorShadow: !r.TryGetProperty("floor", out JsonElement f) || f.ValueKind != JsonValueKind.False,
			Grid: r.TryGetProperty("grid", out JsonElement g) && g.ValueKind == JsonValueKind.True,
			UvScale: r.TryGetProperty("uv_scale", out JsonElement u) ? u.GetSingle() : 1f,
			LightYaw: r.TryGetProperty("light_yaw", out JsonElement ly) ? ly.GetSingle() : 0f,
			Layer: r.TryGetProperty("layer", out JsonElement layer) ? layer.GetInt32() : -1,
			Mesh: r.TryGetProperty("mesh", out JsonElement m) ? new MaterialPreviewMesh(m.GetString()!, r.TryGetProperty("part", out JsonElement part) ? part.GetInt32() : 0) : null);
	}

	private static string _meshKey = "";

	private static MaterialPreviewGeometry? _mesh;

	// The first level of detail of a game mesh, in the renderer's space, on the floor: the part "Slot" takes the preview, the others their own material.
	private static MaterialPreviewGeometry? MeshOf(GameArchiveIndex index, MaterialPreviewMesh request)
	{
		string key = request.ObjectId + "#" + request.Slot;
		if (_mesh != null && _meshKey == key)
		{
			return _mesh;
		}
		ulong hash = GameArchiveIndex.ResourceHash(request.ObjectId);
		MeshAsset asset = index.ReadSurfacedMeshAsync(hash, 256).GetAwaiter().GetResult();
		MeshSurface? surface = index.ReadSurfaceAsync(hash).GetAwaiter().GetResult();
		SurfaceMaterial?[]? materials = surface?.For("default");
		Vector3 centre = asset.Bounds.Center;
		var offset = new Vector3(-centre.X, -asset.Bounds.Min.Y, -centre.Z);
		var parts = new List<MaterialPreviewPart>();
		for (int i = 0; i < asset.Parts.Length; i++)
		{
			MeshPart part = asset.Parts[i];
			if ((part.LodMask & 1u) == 0u)
			{
				continue;
			}
			Vector2[] uvs = surface != null && i < surface.Uvs.Length && surface.Uvs[i] is { Length: > 0 } u && u.Length == part.Vertices.Length ? u : new Vector2[part.Vertices.Length];
			MeshVertex[] vertices = part.Vertices.Select(v => v with { Position = v.Position + offset }).ToArray();
			SurfaceMaterial? own = i == request.Slot ? null : materials != null && i < materials.Length ? materials[i] ?? new SurfaceMaterial("preview:grey", SurfaceKind.Standard) { BaseColorScale = new Vector4(0.5f, 0.5f, 0.5f, 1f) } : null;
			parts.Add(new MaterialPreviewPart(vertices, uvs, part.Indices, i, own));
		}
		_meshKey = key;
		return _mesh = new MaterialPreviewGeometry(key, parts);
	}

	private static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

	// "#rrggbb" in sRGB to a linear colour; null: the default (0).
	private static Vector3 Colour(string? hex)
	{
		if (string.IsNullOrEmpty(hex) || hex.Length != 7)
		{
			return default;
		}
		float C(int at) => MathF.Pow(int.Parse(hex.AsSpan(at, 2), NumberStyles.HexNumber) / 255f, 2.2f);
		return new Vector3(C(1), C(3), C(5));
	}

	private static JsonObject DrawOne(SurfaceMaterial material, MaterialPreviewOptions options, JsonElement r, string? file)
	{
		D3DRenderer renderer = _renderer!;
		float yaw = r.TryGetProperty("yaw", out JsonElement y) ? y.GetSingle() : 0.6f;
		float pitch = r.TryGetProperty("pitch", out JsonElement p) ? p.GetSingle() : 0.35f;
		float distance = r.TryGetProperty("distance", out JsonElement d) ? d.GetSingle() : 0f;
		var watch = Stopwatch.StartNew();
		int frames = 0;
		bool done = false;
		while (!done && watch.Elapsed < TimeSpan.FromSeconds(60))
		{
			done = renderer.RenderMaterialPreview(material, options, yaw, pitch, distance);
			frames++;
			if (!done)
			{
				Thread.Sleep(30);
			}
		}
		double loadMs = watch.Elapsed.TotalMilliseconds;
		// Steady state: CPU time per frame, and the GPU timer's last reading.
		var steady = Stopwatch.StartNew();
		const int Steady = 12;
		for (int i = 0; i < Steady; i++)
		{
			renderer.RenderMaterialPreview(material, options, yaw, pitch, distance);
		}
		double cpuMs = steady.Elapsed.TotalMilliseconds / Steady;
		// The GPU timer's reading after each frame, spaced so the queries finish: the median of the last 40 of 60 frames.
		var gpu = new List<double>();
		for (int i = 0; i < 60; i++)
		{
			renderer.RenderMaterialPreview(material, options, yaw, pitch, distance);
			Thread.Sleep(4);
			if (i >= 20)
			{
				gpu.Add(D3DRenderer.LastSceneGpuMs);
			}
		}
		gpu.Sort();
		(byte[] rgba, int width, int height) = renderer.CapturePreviewRgba();
		if (!string.IsNullOrEmpty(file))
		{
			D3DRenderer.WritePreviewPng(file, rgba, width, height);
		}
		return new JsonObject
		{
			["shape"] = options.Shape.ToString(), ["lighting"] = options.Lighting.ToString(), ["loaded"] = done, ["frames_to_load"] = frames,
			["load_ms"] = Math.Round(loadMs), ["cpu_ms_per_frame"] = Math.Round(cpuMs, 2), ["gpu_ms_median"] = Math.Round(gpu[gpu.Count / 2], 3), ["gpu_ms_max"] = Math.Round(gpu[^1], 3),
			["distance"] = Math.Round(renderer.LastPreviewDistance, 3), ["texture_mb"] = renderer.TextureBytes >> 20
		};
	}
}
