// SPDX-License-Identifier: GPL-3.0-only
// The Prefabs panel's hover preview.
// The Add panel's asset cards turn in 3D when the pointer rests on them (AssetGrid +
// Viewport.AssetPreview); prefab cards showed a still icon. This gives prefab cards the same
// preview: after a 350 ms rest on a card, the prefab's meshes and entities are read, merged into
// one mesh with NCWE.Core.MeshMerge (as Studio merges an entity's components), and shown turning
// over the card's thumbnail by Studio's own AssetPreview.
// Wired from PrefabFolders.Bind, which MainWindow.RefreshPrefabs calls first.
// Left out of the preview: lights, effects, sounds and collision (no mesh), project meshes.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using NCWE.Core;
using NCWE.Studio.Viewport;
using NCWE.Formats;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

public static class PrefabPreview
{
	private const string Part = "prefab-preview";

	private const int RestMs = 350;

	// As the Add panel's hover (ThumbnailService.SurfaceSize).
	private const int SurfaceSize = 256;

	private const int CachedPrefabs = 12;
	private static readonly ConditionalWeakTable<object, Hover> Hovers = new();

	// Merged meshes by prefab file and write time, most recent last.
	private static readonly List<(string Key, MeshAsset Mesh)> Cache = new();

	// Called by PrefabFolders.Bind on each panel refresh (UI thread): wires the hover once per window.
	public static void Attach(MainWindow window)
	{
		try
		{
			if (Hovers.TryGetValue(window, out Hover? known))
			{
				known.Hide();
				return;
			}
			if (window.PrefabGrid is not GridView grid || grid.Parent is not Panel pane)
			{
				StudioLog.Warn(Part, "MainWindow.PrefabGrid or its pane not found: no prefab preview");
				return;
			}
			Hovers.Add(window, new Hover(window, grid, pane));
			StudioLog.Info(Part, "hover preview wired on the Prefabs panel");
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "hover preview not wired", ex);
		}
	}

	private sealed class Hover
	{
		private readonly MainWindow _window;

		private readonly GridView _grid;

		private readonly Canvas _layer;

		private readonly SwapChainPanel _panel;

		private AssetPreview? _preview;

		private string? _path;

		private CancellationTokenSource? _rest;

		public Hover(MainWindow window, GridView grid, Panel pane)
		{
			_window = window;
			_grid = grid;
			// A layer over the grid, in its cell, that never takes the pointer: clicks and
			// double-clicks still reach the cards.
			_layer = new Canvas { IsHitTestVisible = false };
			Grid.SetRow(_layer, Grid.GetRow(grid));
			Grid.SetColumn(_layer, Grid.GetColumn(grid));
			_layer.SizeChanged += (_, e) => _layer.Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, e.NewSize.Width, e.NewSize.Height) };
			_panel = new SwapChainPanel { Opacity = 0, IsHitTestVisible = false };
			_layer.Children.Add(_panel);
			pane.Children.Add(_layer);
			grid.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnMoved), handledEventsToo: true);
			grid.PointerExited += (_, _) => Hide();
			grid.Unloaded += (_, _) => Hide();
			grid.Loaded += (_, _) => WatchScroll();
			WatchScroll();
		}

		private void WatchScroll()
		{
			if (FindScroll(_grid) is { } scroller)
			{
				scroller.ViewChanging -= OnScroll;
				scroller.ViewChanging += OnScroll;
			}
		}

		private void OnScroll(object? sender, ScrollViewerViewChangingEventArgs e)
		{
			Hide();
		}

		private void OnMoved(object sender, PointerRoutedEventArgs e)
		{
			try
			{
				PrefabCard? card = (e.OriginalSource as FrameworkElement)?.DataContext as PrefabCard;
				string? path = card == null ? null : PathOf(card);
				if (path == null || path.EndsWith(Path.DirectorySeparatorChar))
				{
					Hide();
					return;
				}
				if (path == _path)
				{
					return;
				}
				Hide();
				_path = path;
				_ = ShowAsync(card!, path);
			}
			catch (Exception ex)
			{
				StudioLog.Error(Part, "hover not followed", ex);
			}
		}

		public void Hide()
		{
			_rest?.Cancel();
			_rest = null;
			_path = null;
			_panel.Opacity = 0;
			try
			{
				if (_preview != null)
				{
					_preview.Active = false;
					_preview.Clear();
				}
			}
			catch (Exception ex)
			{
				StudioLog.Error(Part, "preview not cleared", ex);
			}
		}

		private async Task ShowAsync(PrefabCard card, string path)
		{
			var rest = _rest = new CancellationTokenSource();
			try
			{
				await Task.Delay(RestMs, rest.Token);
				if (!Place(card))
				{
					return;
				}
				object? index = Index();
				if (index is not GameArchiveIndex archives)
				{
					StudioLog.Warn(Part, "no game index open: no prefab preview");
					return;
				}
				MeshAsset? mesh = await MergedAsync(archives, path, rest.Token);
				if (mesh == null || rest.IsCancellationRequested || _path != path)
				{
					return;
				}
				AssetPreview preview = Preview();
				preview.Active = true;
				preview.Present(mesh, false, mesh.PartTextures != null);
			}
			catch (OperationCanceledException)
			{
			}
			catch (Exception ex)
			{
				StudioLog.Error(Part, $"{Path.GetFileName(path)}: no preview", ex);
			}
		}

		// Lays the live view over the card's picture (false: the card left the panel).
		private bool Place(PrefabCard card)
		{
			if (_grid.ContainerFromItem(card) is not ContentControl container || container.ContentTemplateRoot is not FrameworkElement root)
			{
				return false;
			}
			FrameworkElement thumb = root is Panel { Children.Count: > 0 } panel && panel.Children[0] is FrameworkElement first ? first : root;
			Windows.Foundation.Rect bounds;
			try
			{
				bounds = thumb.TransformToVisual(_layer).TransformBounds(new Windows.Foundation.Rect(0, 0, thumb.ActualWidth, thumb.ActualHeight));
			}
			catch (Exception ex) when (ex is ArgumentException or System.Runtime.InteropServices.COMException)
			{
				return false;
			}
			if (bounds.Width < 8 || bounds.Height < 8)
			{
				return false;
			}
			Canvas.SetLeft(_panel, bounds.X);
			Canvas.SetTop(_panel, bounds.Y);
			_panel.Width = bounds.Width;
			_panel.Height = bounds.Height;
			return true;
		}

		// Studio's AssetPreview on the layer's panel, made once (again after it failed).
		private AssetPreview Preview()
		{
			if (_preview != null && _preview.Failed)
			{
				_preview.Dispose();
				_preview = null;
			}
			if (_preview != null)
			{
				return _preview;
			}
			var preview = new AssetPreview(_panel) { Spin = 0.9f };
			preview.Presented += () =>
			{
				if (_path != null)
				{
					_panel.Opacity = 1;
				}
			};
			return _preview = preview;
		}

		private object? Index()
		{
			StudioSession? session = _window.Session;
			return session?.Index;
		}
	}

	private static string? PathOf(PrefabCard card) => card.Entry.Path;

	private static ScrollViewer? FindScroll(DependencyObject root)
	{
		int count = VisualTreeHelper.GetChildrenCount(root);
		return Enumerable.Range(0, count).Select(i => VisualTreeHelper.GetChild(root, i))
			.Select(child => child as ScrollViewer ?? FindScroll(child)).FirstOrDefault(found => found != null);
	}

	// The prefab's meshes and entities, read with their surfaces and merged, cached by file and date.
	internal static async Task<MeshAsset?> MergedAsync(GameArchiveIndex index, string path, CancellationToken cancel)
	{
		string key = path + "|" + File.GetLastWriteTimeUtc(path).Ticks;
		lock (Cache)
		{
			int at = Cache.FindIndex(c => c.Key == key);
			if (at >= 0)
			{
				var hit = Cache[at];
				Cache.RemoveAt(at);
				Cache.Add(hit);
				return hit.Mesh;
			}
		}
		Source[] sources = Read(path);
		if (sources.Length == 0)
		{
			StudioLog.Debug(Part, $"{Path.GetFileName(path)}: nothing with a mesh to preview");
			return null;
		}
		var loaded = await Task.WhenAll(sources.Select(s => LoadAsync(index, s, cancel)));
		cancel.ThrowIfCancellationRequested();
		var parts = loaded.Where(l => l.Mesh != null).Select(l => (l.Mesh!, l.Source.Transform, l.Source.Appearance)).ToArray();
		if (parts.Length == 0)
		{
			StudioLog.Warn(Part, $"{Path.GetFileName(path)}: none of its {sources.Length} meshes could be read");
			return null;
		}
		MeshAsset merged = await Task.Run(() => MeshMerge.Merge(path, parts), cancel);
		StudioLog.Debug(Part, $"{Path.GetFileName(path)}: {parts.Length} of {sources.Length} meshes merged, {merged.TriangleCount:N0} triangles");
		lock (Cache)
		{
			Cache.Add((key, merged));
			if (Cache.Count > CachedPrefabs)
			{
				Cache.RemoveAt(0);
			}
		}
		return merged;
	}

	private readonly record struct Source(ulong Hash, bool Entity, string Appearance, PlacementTransform Transform, string Name);

	private static async Task<(Source Source, MeshAsset? Mesh)> LoadAsync(GameArchiveIndex index, Source s, CancellationToken cancel)
	{
		try
		{
			MeshAsset mesh = s.Entity
				? await index.ReadEntityMeshAsync(s.Hash, s.Appearance, true, SurfaceSize, cancel)
				: await index.ReadSurfacedMeshAsync(s.Hash, SurfaceSize, cancel, s.Appearance.Length > 0 ? s.Appearance : "default");
			return (s, mesh);
		}
		catch (OperationCanceledException)
		{
			throw;
		}
		catch (Exception ex)
		{
			StudioLog.Warn(Part, $"{s.Name}: not read ({ex.GetType().Name}: {ex.Message})");
			return (s, null);
		}
	}

	// Items of the prefab file that draw a mesh: game meshes, and elements built on an entity template.
	private static Source[] Read(string path)
	{
		using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(path));
		if (!doc.RootElement.TryGetProperty("prefab", out JsonElement prefab) || !prefab.TryGetProperty("Items", out JsonElement items))
		{
			return Array.Empty<Source>();
		}
		return items.EnumerateArray().Select(ToSource).OfType<Source>().ToArray();
	}

	private static Source? ToSource(JsonElement item)
	{
		string name = Str(item, "Name");
		PlacementTransform transform = TransformOf(item);
		if (item.TryGetProperty("Mesh", out JsonElement mesh) && mesh.ValueKind == JsonValueKind.Object
			&& mesh.TryGetProperty("Hash", out JsonElement hash) && hash.TryGetUInt64(out ulong value) && value != 0)
		{
			return new Source(value, false, Str(mesh, "Appearance"), transform, name);
		}
		if (item.TryGetProperty("Element", out JsonElement element) && element.ValueKind == JsonValueKind.Object
			&& Str(element, "Resource") is { Length: > 0 } resource && resource.EndsWith(".ent", StringComparison.OrdinalIgnoreCase))
		{
			return new Source(GameArchiveIndex.ResourceHash(resource), true, Str(element, "Appearance"), transform, name);
		}
		return null;
	}

	private static PlacementTransform TransformOf(JsonElement item)
	{
		if (!item.TryGetProperty("Transform", out JsonElement t))
		{
			return new PlacementTransform(Vector3.Zero, Quaternion.Identity, Vector3.One);
		}
		Vector3 V(string key, float fallback) => t.TryGetProperty(key, out JsonElement v)
			? new Vector3(F(v, "X", fallback), F(v, "Y", fallback), F(v, "Z", fallback)) : new Vector3(fallback);
		Quaternion rotation = t.TryGetProperty("Rotation", out JsonElement r)
			? new Quaternion(F(r, "X", 0), F(r, "Y", 0), F(r, "Z", 0), F(r, "W", 1)) : Quaternion.Identity;
		return new PlacementTransform(V("Position", 0), rotation, V("Scale", 1));
	}

	private static float F(JsonElement e, string key, float fallback)
	{
		return e.TryGetProperty(key, out JsonElement v) && v.ValueKind == JsonValueKind.Number ? v.GetSingle() : fallback;
	}

	private static string Str(JsonElement e, string key)
	{
		return e.TryGetProperty(key, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
	}
}
