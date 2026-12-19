// SPDX-License-Identifier: GPL-3.0-only
// The material spheres of the Materials tab and the material preview.
// An offscreen renderer of its own (its own device and texture cache, the materials read through Studio's
// MaterialPreviews.Source), framed so the whole shape shows with a margin, unlike Studio's spheres, which overflow
// their tile. Requests are drawn a few per tick on the UI thread while the queue holds some; one whose textures are still
// loading is delivered as it is and waits: D3DRenderer.MaterialDataArrived puts it back in the queue, no timer polls. Complete card spheres are kept on disk, apart from Studio's own cache.
// The view is the renderer's RenderMaterialPreview (MaterialPreview.cs): the shapes, the Assets mode's stage
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using NCWE.Core;
using NCWE.Formats;
using NCWE.Formats.CustomMeshes;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

internal enum StageShape { Sphere, Cube, Plane, Face, Mesh }

internal enum StageLight { Studio, Neutral, Day }

// What the preview shows besides the material: the Assets mode stage and the view.
internal sealed record StageView
{
	public StageShape Shape { get; init; } = StageShape.Sphere;

	public StageLight Lighting { get; init; } = StageLight.Studio;

	// sRGB, top and bottom of the view: Gris (#3d3d3d) by default.
	public string BackgroundTop { get; init; } = "#3d3d3d";

	public string BackgroundBottom { get; init; } = "#3d3d3d";

	public bool FloorShadow { get; init; } = true;

	public bool Grid { get; init; }

	// 0: the material's own UV transform (on a mesh, its tiling); otherwise this many repeats over the shape.
	public float UvScale { get; init; } = 1;

	public float LightYaw { get; init; }

	public float Yaw { get; init; } = .6f;

	public float Pitch { get; init; } = .35f;

	// 0: framed.
	public float Distance { get; init; }

	// Multilayer: -1 all layers, n the layer n (0 based) alone.
	public int Layer { get; init; } = -1;

	public MaterialPreviewMesh? Mesh { get; init; }
}

internal sealed class MaterialSpheres : IDisposable
{
	private const string Part = "materials";

	// RenderMaterialBall's camera: 18 degrees of half field. A unit sphere fills the height at 3.24; 4.3 leaves a margin.
	private const float Framed = 4.3f;

	private sealed class Request
	{
		public required object Owner;

		public required SurfaceMaterial Material;

		public required int Size;

		public required StageView View;

		public required Action<WriteableBitmap, bool> Done { get; set; }

		public bool Keep;

		public int Attempts;

		public WriteableBitmap? Bitmap;
	}

	private static MaterialSpheres? _shared;

	private readonly DispatcherTimer _timer;

	private readonly List<Request> _queue = new();

	// Drawn before their textures arrived: they wait for MaterialDataArrived, not for a timer.
	private readonly List<Request> _waiting = new();

	private readonly System.Threading.SynchronizationContext? _ui;

	private bool _wakeSoon;

	private readonly Dictionary<(string Key, int Size), WriteableBitmap> _kept = new();

	private readonly Func<IMaterialSource?> _source;

	private D3DRenderer? _renderer;

	private byte[]? _pixels;

	private readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, WriteableBitmap> _views = new();

	private IMaterialSource? _rendererSource;

	private static readonly string Folder = StudioState.Cache("MaterialSpheres-v3");

	// The shapes, lighting, background and floor are drawn (RenderMaterialPreview).
	public static bool FullStage => true;

	// The distance the last view was drawn from: where a zoom starts when the view was framed.
	public static float LastDistance { get; private set; } = 4.3f;

	private MaterialSpheres(Func<IMaterialSource?> source)
	{
		_source = source;
		_timer = new DispatcherTimer();
		_timer.Interval = TimeSpan.FromMilliseconds(25);
		_timer.Tick += (_, _) => Step();
		_ui = System.Threading.SynchronizationContext.Current;
		D3DRenderer.MaterialDataArrived += Arrived;
	}

	// Raised on a reading thread, by every renderer (the 3D view's too, which streams the world): the waiting requests
	// go back to the queue once, 100 ms after the first arrival of a burst.
	private void Arrived() => _ui?.Post(_ =>
	{
		if (_wakeSoon || _waiting.Count == 0)
		{
			return;
		}
		_wakeSoon = true;
		RenderMenu.Later(() =>
		{
			_wakeSoon = false;
			_queue.AddRange(_waiting);
			_waiting.Clear();
			if (_queue.Count > 0 && !_timer.IsEnabled)
			{
				_timer.Start();
			}
		}, TimeSpan.FromMilliseconds(100));
	}, null);

	// One renderer for the tab and the preview window; its materials come from Studio's MaterialPreviews.
	public static MaterialSpheres Shared(MaterialStudio m, StudioSession session) => _shared ??= new MaterialSpheres(() => m.PreviewSource(session));

	// A card sphere: framed, at the usual angle, kept on disk once complete.
	public void Card(object owner, SurfaceMaterial material, int size, Action<WriteableBitmap> done)
	{
		if (Kept(material, size) is { } kept)
		{
			done(kept);
			return;
		}
		if (_queue.FirstOrDefault(r => r.Keep && r.Size == size && r.Material.Key == material.Key) is { } queued)
		{
			Action<WriteableBitmap, bool> first = queued.Done;
			queued.Done = (b, complete) => { first(b, complete); done(b); };
			return;
		}
		_queue.Add(new Request { Owner = owner, Material = material, Size = size, View = material.Kind == SurfaceKind.Multilayer ? Cards with { Layer = 0 } : Cards, Done = (b, _) => done(b), Keep = true });
		if (!_timer.IsEnabled)
		{
			_timer.Start();
		}
	}

	// The preview: drawn now, and again by the timer while its textures load.
	public void Now(object owner, SurfaceMaterial material, int size, StageView view, Action<WriteableBitmap, bool> done)
	{
		Cancel(owner);
		var request = new Request { Owner = owner, Material = material, Size = size, View = view, Done = done };
		bool complete;
		try
		{
			complete = Render(request);
		}
		catch (Exception ex) when (ex is not OutOfMemoryException)
		{
			StudioLog.Error(Part, "preview not drawn: " + material.Key, ex);
			return;
		}
		if (!complete)
		{
			_waiting.Insert(0, request);
		}
	}

	public void Cancel(object owner)
	{
		_queue.RemoveAll(r => ReferenceEquals(r.Owner, owner));
		_waiting.RemoveAll(r => ReferenceEquals(r.Owner, owner));
	}

	private void Step()
	{
		if (_queue.Count == 0)
		{
			_timer.Stop();
			return;
		}
		var watch = System.Diagnostics.Stopwatch.StartNew();
		for (int n = _queue.Count; n > 0 && _queue.Count > 0 && watch.ElapsedMilliseconds < 12; n--)
		{
			Request request = _queue[0];
			_queue.RemoveAt(0);
			bool complete;
			try
			{
				complete = Render(request);
			}
			catch (Exception ex) when (ex is not OutOfMemoryException)
			{
				StudioLog.Error(Part, "sphere not drawn: " + request.Material.Key, ex);
				complete = true;
			}
			// Its textures are not all there: it waits for the next arrival, 200 arrivals at most.
			if (!complete && ++request.Attempts < 200)
			{
				_waiting.Add(request);
			}
		}
	}

	private bool Render(Request request)
	{
		IMaterialSource? source = _source();
		if (source == null)
		{
			return true;
		}
		if (_renderer == null)
		{
			_renderer = D3DRenderer.ForComposition(request.Size, request.Size, 4);
			_renderer.Atmosphere = false;
		}
		if (!ReferenceEquals(_rendererSource, source))
		{
			_renderer.MaterialSource = source;
			_renderer.ResetMaterials();
			_rendererSource = source;
		}
		_renderer.ResizeScene(request.Size, request.Size);
		SurfaceMaterial material = Shown(request.Material, request.View);
		bool complete = Draw(_renderer, material, request.View);
		// One read-back buffer for every draw; Capture is the fallback when the reused read answers nothing.
		(int width, int height) = _renderer.CaptureSceneInto(ref _pixels);
		if (width == 0 || height == 0)
		{
			(_pixels, width, height) = _renderer.Capture(sceneOnly: true);
		}
		int length = width * height * 4;
		for (int i = 3; i < length; i += 4)
		{
			_pixels![i] = 255;
		}
		// The preview keeps one bitmap per view, so turning the shape allocates nothing; a card has its own.
		if (!request.Keep && request.Bitmap == null && _views.TryGetValue(request.Owner, out WriteableBitmap? kept))
		{
			request.Bitmap = kept;
		}
		if (request.Bitmap == null || request.Bitmap.PixelWidth != width || request.Bitmap.PixelHeight != height)
		{
			request.Bitmap = new WriteableBitmap(width, height);
		}
		if (!request.Keep)
		{
			_views.AddOrUpdate(request.Owner, request.Bitmap);
		}
		using (Stream stream = request.Bitmap.PixelBuffer.AsStream())
		{
			stream.Write(_pixels!, 0, length);
		}
		request.Bitmap.Invalidate();
		if (complete && request.Keep)
		{
			Keep(request, _pixels!, length);
		}
		request.Done(request.Bitmap, complete);
		return complete;
	}

	// The cards' spheres: Studio lighting on the Assets mode's dark background, no floor. A multilayer shows its base
	// layer: its mask is made for its mesh and paints patches on a sphere.
	private static readonly StageView Cards = new() { BackgroundTop = "#0c0e12", BackgroundBottom = "#0c0e12", FloorShadow = false };

	private static bool Draw(D3DRenderer renderer, SurfaceMaterial material, StageView view)
	{
		var options = new MaterialPreviewOptions(
			Shape: view.Shape switch { StageShape.Cube => PreviewShape.Cube, StageShape.Plane => PreviewShape.Plane, StageShape.Face => PreviewShape.Face, StageShape.Mesh when view.Mesh != null => PreviewShape.Mesh, _ => PreviewShape.Sphere },
			Lighting: view.Lighting switch { StageLight.Neutral => StageLighting.Neutral, StageLight.Day => StageLighting.Day, _ => StageLighting.Studio },
			BackgroundTop: Linear(view.BackgroundTop),
			BackgroundBottom: Linear(view.BackgroundBottom),
			FloorShadow: view.FloorShadow,
			Grid: view.Grid,
			// The UV scale and the layer are applied to the material itself (Shown).
			UvScale: 1f,
			LightYaw: view.LightYaw,
			Layer: -1,
			Mesh: view.Shape == StageShape.Mesh ? view.Mesh : null);
		bool complete = renderer.RenderMaterialPreview(material, options, view.Yaw, view.Pitch, view.Distance);
		LastDistance = renderer.LastPreviewDistance;
		return complete;
	}

	// What the stage draws: the UV scale applied, and a multilayer reduced to one layer when one is asked.
	internal static SurfaceMaterial Shown(SurfaceMaterial material, StageView view)
	{
		SurfaceMaterial m = material;
		if (view.Layer >= 0 && m.Kind == SurfaceKind.Multilayer && view.Layer < m.Layers.Length)
		{
			// The base layer covers everything: a single layer, without the mesh's mask and normal map, is that layer alone.
			MaterialLayer layer = m.Layers[view.Layer] with { Opacity = 1 };
			m = m with { Key = m.Key + "#layer" + view.Layer, Layers = System.Collections.Immutable.ImmutableArray.Create(layer), Mask = 0, GlobalNormal = 0 };
		}
		// On its mesh a material keeps the mesh's tiling.
		if (view.UvScale > 0 && view.Shape != StageShape.Mesh)
		{
			m = m with
			{
				Key = m.Key + "#uv" + view.UvScale.ToString(System.Globalization.CultureInfo.InvariantCulture),
				UvTransform = new Vector4(view.UvScale, view.UvScale, 0, 0),
				GlobalNormalTransform = new Vector4(view.UvScale, view.UvScale, 0, 0),
				Layers = System.Collections.Immutable.ImmutableArray.CreateRange(m.Layers.Select(l => l with { Tile = l.Tile / MeshTile(m) * view.UvScale })),
			};
		}
		return m;
	}

	// A multilayer's layers tile over the mesh's UVs; the base layer's tile stands for the mesh's own scale.
	private static float MeshTile(SurfaceMaterial m) => m.Layers.Length > 0 ? MathF.Max(1, m.Layers[0].Tile) : 1;

	private static Vector3 Linear(string hex)
	{
		static float C(string h, int i)
		{
			float c = Convert.ToInt32(h.Substring(i, 2), 16) / 255f;
			return c <= .04045f ? c / 12.92f : MathF.Pow((c + .055f) / 1.055f, 2.4f);
		}
		string h = hex.TrimStart('#');
		return new Vector3(C(h, 0), C(h, 2), C(h, 4));
	}

	// ---- The card cache ------------------------------------------------------------------------------

	private WriteableBitmap? Kept(SurfaceMaterial material, int size)
	{
		if (_kept.TryGetValue((material.Key, size), out WriteableBitmap? bitmap))
		{
			return bitmap;
		}
		string file = KeptFile(material.Key, size);
		if (!File.Exists(file))
		{
			return null;
		}
		try
		{
			var image = TextureFiles.Load(file);
			if (image.Width != size || image.Height != size)
			{
				return null;
			}
			byte[] rgba = image.Pixels;
			var bgra = new byte[rgba.Length];
			for (int i = 0; i < rgba.Length; i += 4)
			{
				bgra[i] = rgba[i + 2];
				bgra[i + 1] = rgba[i + 1];
				bgra[i + 2] = rgba[i];
				bgra[i + 3] = 255;
			}
			bitmap = new WriteableBitmap(size, size);
			using (Stream stream = bitmap.PixelBuffer.AsStream())
			{
				stream.Write(bgra);
			}
			bitmap.Invalidate();
			return _kept[(material.Key, size)] = bitmap;
		}
		catch (Exception ex) when (ex is not OutOfMemoryException)
		{
			// Unreadable or partly written: drawn again.
			StudioLog.Warn(Part, $"kept sphere not read, drawn again: {file}: {ex.Message}");
			return null;
		}
	}

	private static string KeptFile(string key, int size) => Path.Combine(Folder, $"{CustomMeshInfo.Fnv1a64(key):x16}-{size}.png");

	private void Keep(Request request, byte[] bgra, int length)
	{
		if (request.Bitmap == null || request.Material.Key.Length == 0)
		{
			return;
		}
		_kept[(request.Material.Key, request.Size)] = request.Bitmap;
		string file = KeptFile(request.Material.Key, request.Size);
		int size = request.Size;
		var rgba = new byte[length];
		for (int i = 0; i < length; i += 4)
		{
			rgba[i] = bgra[i + 2];
			rgba[i + 1] = bgra[i + 1];
			rgba[i + 2] = bgra[i];
			rgba[i + 3] = 255;
		}
		_ = Task.Run(() =>
		{
			try
			{
				Directory.CreateDirectory(Folder);
				string temporary = file + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
				TextureFiles.SavePng(new(size, size, rgba), temporary);
				File.Move(temporary, file, true);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				// The file being read or written by another draw of the same sphere: the next draw keeps it.
				StudioLog.Info(Part, "sphere not kept on disk this time: " + ex.Message);
			}
		});
	}

	public void Dispose()
	{
		D3DRenderer.MaterialDataArrived -= Arrived;
		_timer.Stop();
		_queue.Clear();
		_waiting.Clear();
		_renderer?.Dispose();
	}
}

// material, the others keep their own. Read once off the UI thread; the renderer asks every frame and gets the cached
// geometry, or null (no mesh drawn) until it is read.
internal static class PreviewMeshes
{
	private sealed record Wanted(ulong Hash, string Appearance, string? PartKey);

	private static readonly Dictionary<string, Wanted> Requests = new();

	private static readonly Dictionary<string, MaterialPreviewGeometry?> Read = new();

	private static readonly HashSet<string> Reading = new();

	private static Func<GameArchiveIndex?>? _index;

	// Raised on the UI thread when a mesh finished reading: the views draw again.
	public static event Action? Ready;

	public static void Attach(Func<GameArchiveIndex?> index)
	{
		_index = index;
		MaterialPreviewMeshes.Provider = Get;
	}

	// game material the parts of that slot wear in the mesh's appearance.
	public static MaterialPreviewMesh Request(string id, int slot, MeshReference mesh, string? partKey)
	{
		var request = new MaterialPreviewMesh(id, slot);
		Requests[Key(request)] = new Wanted(mesh.Hash, mesh.Appearance, partKey);
		return request;
	}

	private static string Key(MaterialPreviewMesh r) => r.ObjectId + "#" + r.Slot;

	// The renderer asks every frame: the last request and its answer are kept by reference, so a frame allocates nothing.
	private static MaterialPreviewMesh? _lastRequest;

	private static MaterialPreviewGeometry? _lastGeometry;

	private static MaterialPreviewGeometry? Get(MaterialPreviewMesh request)
	{
		if (ReferenceEquals(request, _lastRequest) && _lastGeometry != null)
		{
			return _lastGeometry;
		}
		string key = Key(request);
		if (Read.TryGetValue(key, out MaterialPreviewGeometry? geometry))
		{
			(_lastRequest, _lastGeometry) = (request, geometry);
			return geometry;
		}
		if (!Requests.TryGetValue(key, out Wanted? wanted) || _index?.Invoke() is not { } index || !Reading.Add(key))
		{
			return null;
		}
		System.Threading.SynchronizationContext? ui = System.Threading.SynchronizationContext.Current;
		_ = System.Threading.Tasks.Task.Run(() =>
		{
			MaterialPreviewGeometry? built = null;
			try
			{
				built = Build(index, key, wanted);
				StudioLog.Info("materials", $"preview mesh {key}: {built?.Parts.Count ?? 0} part(s), {built?.Parts.Count(p => p.Material == null) ?? 0} wearing the slot");
			}
			catch (Exception ex)
			{
				StudioLog.Error("materials", "preview mesh " + key + " not read", ex);
			}
			ui?.Post(_ =>
			{
				Read[key] = built;
				Reading.Remove(key);
				Ready?.Invoke();
			}, null);
		});
		return null;
	}

	private static MaterialPreviewGeometry? Build(GameArchiveIndex index, string key, Wanted wanted)
	{
		MeshAsset asset = index.ReadSurfacedMeshAsync(wanted.Hash, 256, default, wanted.Appearance).GetAwaiter().GetResult();
		MeshSurface? surface = index.ReadSurfaceAsync(wanted.Hash).GetAwaiter().GetResult();
		SurfaceMaterial?[]? materials = surface?.For(wanted.Appearance);
		Vector3 centre = asset.Bounds.Center;
		var offset = new Vector3(-centre.X, -asset.Bounds.Min.Y, -centre.Z);
		var parts = new List<MaterialPreviewPart>();
		var grey = new SurfaceMaterial("preview:grey", SurfaceKind.Standard) { BaseColorScale = new Vector4(.5f, .5f, .5f, 1) };
		for (int i = 0; i < asset.Parts.Length; i++)
		{
			MeshPart part = asset.Parts[i];
			if ((part.LodMask & 1u) == 0u)
			{
				continue;
			}
			Vector2[] uvs = surface != null && i < surface.Uvs.Length && surface.Uvs[i] is { Length: > 0 } u && u.Length == part.Vertices.Length ? u : new Vector2[part.Vertices.Length];
			MeshVertex[] vertices = part.Vertices.Select(v => v with { Position = v.Position + offset }).ToArray();
			SurfaceMaterial? own = materials != null && i < materials.Length ? materials[i] : null;
			bool wears = wanted.PartKey != null && own?.Key == wanted.PartKey;
			parts.Add(new MaterialPreviewPart(vertices, uvs, part.Indices, i, wears ? null : own ?? grey));
		}
		return new MaterialPreviewGeometry(key, parts);
	}
}
