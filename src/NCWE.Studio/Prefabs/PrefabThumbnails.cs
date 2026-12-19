// SPDX-License-Identifier: GPL-3.0-only
// Still pictures for prefabs saved without one.
// A prefab card shows <name>.ncwe-prefab.png, written only by Studio's own "Save the selection as
// a prefab" (it captures the 3D view). The MCP tool prefab_save writes the JSON alone, so a prefab
// saved by an agent shows an icon forever. When the Prefabs panel refreshes, each prefab of the
// open folder without a picture gets one: its meshes and entities merged (as the hover preview,
// PrefabPreview), drawn offscreen as Studio draws the Add panel's asset thumbnails
// (ThumbnailService: same camera angles, same renderer calls), saved as PNG next to the JSON, then
// the panel refreshes to show it. One prefab at a time; a prefab that fails is not retried until
// Studio restarts. Studio 1.0.0 reads these pictures as its own.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using NCWE.Core;
using NCWE.Formats;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

public static class PrefabThumbnails
{
	private const string Part = "prefab-thumbnails";

	// 4:3 like the card's picture (116 x 92 shown, decoded at 232 wide).
	private const int Width = 232;

	private const int Height = 174;

	private const string Suffix = ".ncwe-prefab.json";
	private static readonly HashSet<string> Tried = new(StringComparer.OrdinalIgnoreCase);

	private static bool _running;

	private static D3DRenderer? _renderer;

	private static readonly SceneCamera Camera = new SceneCamera { Pitch = 0.38f, Yaw = 0.85f };

	// Called by PrefabFolders.Bind when the panel refreshes (UI thread). folder: the open folder.
	public static void Fill(MainWindow window, string folder)
	{
		try
		{
			if (_running || !Directory.Exists(folder))
			{
				return;
			}
			string[] missing = Directory.EnumerateFiles(folder, "*" + Suffix)
				.Where(json => !File.Exists(PictureOf(json)) && !Tried.Contains(json))
				.ToArray();
			if (missing.Length == 0)
			{
				return;
			}
			if (Index(window) is not GameArchiveIndex index)
			{
				return;
			}
			_running = true;
			_ = MakeAsync(window, index, missing);
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "prefab pictures not made", ex);
		}
	}

	private static async Task MakeAsync(MainWindow window, GameArchiveIndex index, string[] files)
	{
		int made = 0;
		try
		{
			// One after another on the UI thread's context: the renderer is used from one thread.
			foreach (string json in files)
			{
				Tried.Add(json);
				made += await MakeOneAsync(index, json) ? 1 : 0;
			}
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "prefab pictures stopped", ex);
		}
		finally
		{
			_running = false;
			_renderer?.SetMesh(null);
		}
		StudioLog.Info(Part, $"{made} of {files.Length} prefab picture(s) made");
		if (made > 0)
		{
			Refresh(window);
		}
	}

	private static async Task<bool> MakeOneAsync(GameArchiveIndex index, string json)
	{
		try
		{
			MeshAsset? mesh = await PrefabPreview.MergedAsync(index, json, default);
			if (mesh == null)
			{
				return false;
			}
			_renderer ??= D3DRenderer.ForComposition(Width, Height);
			_renderer.SetMesh(mesh);
			Camera.Fit(mesh.Bounds, Width / (float)Height, anyYaw: false, 1.08f);
			_renderer.ResizeScene(Width, Height);
			_renderer.RenderScene(Camera, mesh.LodMasks.FirstOrDefault(1u), Array.Empty<bool>());
			var (pixels, width, height) = _renderer.Capture(sceneOnly: true);
			_renderer.SetMesh(null);
			await SavePngAsync(PictureOf(json), pixels, width, height);
			StudioLog.Debug(Part, $"{Path.GetFileName(PictureOf(json))} written ({width} x {height})");
			return true;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, $"{Path.GetFileName(json)}: no picture", ex);
			return false;
		}
	}

	// As ThumbnailService.SaveAsync: BGRA pixels to PNG through the Windows imaging encoder.
	private static async Task SavePngAsync(string file, byte[] pixels, int width, int height)
	{
		using var memory = new InMemoryRandomAccessStream();
		BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, memory);
		encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)width, (uint)height, 96.0, 96.0, pixels);
		await encoder.FlushAsync();
		byte[] bytes = new byte[memory.Size];
		using (var reader = new DataReader(memory.GetInputStreamAt(0)))
		{
			await reader.LoadAsync((uint)memory.Size);
			reader.ReadBytes(bytes);
		}
		string temp = file + ".tmp";
		await File.WriteAllBytesAsync(temp, bytes);
		File.Move(temp, file, overwrite: true);
	}

	// PrefabLibrary.ThumbnailOf: <name>.ncwe-prefab.png next to <name>.ncwe-prefab.json.
	private static string PictureOf(string json)
	{
		return json.Substring(0, json.Length - ".json".Length) + ".png";
	}

	private static object? Index(MainWindow window)
	{
		StudioSession? session = window.Session;
		return session?.Index;
	}

	private static void Refresh(MainWindow window)
	{
		try
		{
			window.RefreshPrefabs();
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "panel not refreshed", ex);
		}
	}
}
