// SPDX-License-Identifier: GPL-3.0-only
// What is out of sight is not drawn.
// The view is cut to what its frustum holds, which in a building is every room, floor and street ahead, whatever the walls: a corridor
// drew 19 600 objects in 5 000 calls to show a hundred. The depth first pass (DepthFirst.cs) spares their pixels, not their triangles
// nor their calls.
// - After the opaque world of a frame, its depth is reduced on the GPU to tiles (the farthest and the nearest depth in each), and read
//   back without waiting, a frame or three later (TakeTiles).
// - The next cull tests each object in view against the newest tiles (Core/DepthTiles.cs), widened by the way the eye has gone since:
//   an object uncovered at an edge is there before the edge has passed it. A still view waits for the tiles of its own camera: what it
//   shows is exact (SightPending keeps the still-frame gate drawing until then).
// - Out of sight is not out of view: these objects stay in the lists that picking, snapping and box selection read, and their surfaces
//   and textures are loaded and kept as if they were drawn (KeepUnseen), so nothing appears without its material.
// Selected objects are always drawn. Off in wireframe, in captures with a clear background and in the Assets mode's stage.
// Switch: view_settings effects.skip_unseen, NCWE_PERF_OFF=out-of-sight.
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using NCWE.Core;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	private static bool _skipUnseen = PerfSwitches.On("out-of-sight");

	public static bool SkipUnseen
	{
		get => _skipUnseen;
		set
		{
			if (value != _skipUnseen)
			{
				_skipUnseen = value;
				Touch();
			}
		}
	}

	// For view_settings: the objects in view that the last frame left out.
	public static int UnseenPlacements { get; private set; }

	// The tiles' rows are at most this long; the reading back has room for as many frames as the GPU may be behind.
	private const int TilesAcross = 256, TileRing = 4;

	// What a frame's tiles were made of: two frames of the same view see the same.
	private readonly record struct Sight(CameraFrame Frame, int Width, int Height, int Groups, long World, float Far);

	private sealed class TileCopy
	{
		public ID3D11Texture2D? Staging;

		public Sight Sight;

		public Vector3 Eye;

		public int Tile;

		public bool Waiting;
	}

	private readonly TileCopy[] _tileCopies = [new(), new(), new(), new()];

	// The copy written last.
	private int _tileLast;

	private (int Width, int Height) _tileSize;

	private ID3D11Texture2D? _tiles;

	private ID3D11UnorderedAccessView? _tilesUav;

	private ID3D11ComputeShader? _tilesCs;

	private ID3D11Buffer? _tilesConstants;

	private readonly DepthTiles _sightTiles = new();

	private Sight? _sight;

	private Vector2[] _tileTexels = [];

	// Bumped with each tiles taken, for the cull's reuse.
	private int _sightVersion;

	private bool _sightBroken;

	// The tiles in use are not those of the view as it was drawn last.
	private bool _sightPending;

	private readonly List<(PreparedPlacement Instance, float Distance)> _unseen = [];

	[StructLayout(LayoutKind.Sequential)]
	private struct TilesGpu
	{
		public uint Width, Height, Tile, Samples;
	}

	private bool SightUsed => SkipUnseen && !_sightBroken && !Wireframe && !TransparentCapture && !GameWorldOff && Shading == SceneShading.Material;

	private Sight SightOf(CameraFrame frame) => new(frame, SceneWidth, SceneHeight, _groupGeneration, _worldVersion, DrawDistance);

	private bool SightPending() => _sightPending && SightUsed;

	// Before the cull: the newest tiles the GPU has finished. A view at rest waits for its own.
	private DepthTiles? TakeTiles(CameraFrame frame)
	{
		if (!SightUsed)
		{
			_sight = null;
			_sightPending = false;
			return null;
		}
		try
		{
			Sight now = SightOf(frame);
			for (int back = 0; back < TileRing; back++)
			{
				TileCopy copy = _tileCopies[(_tileLast + TileRing - back) % TileRing];
				if (!copy.Waiting)
				{
					continue;
				}
				bool own = copy.Sight == now;
				if (Context.Map(copy.Staging!, 0u, MapMode.Read, own ? Vortice.Direct3D11.MapFlags.None : Vortice.Direct3D11.MapFlags.DoNotWait, out MappedSubresource mapped).Failure)
				{
					continue;
				}
				try
				{
					ReadTiles(mapped, copy);
				}
				finally
				{
					Context.Unmap(copy.Staging!, 0u);
				}
				_sight = copy.Sight;
				_sightVersion++;
				// Those before it are of no use any more.
				for (; back < TileRing; back++)
				{
					_tileCopies[(_tileLast + TileRing - back) % TileRing].Waiting = false;
				}
			}
			_sightPending = _sight != now;
			// A picture to be kept (HoldFullView) takes the tiles of its own view or none.
			return _sight is null || (_fullViewHolds > 0 && _sightPending) ? null : _sightTiles;
		}
		catch (Exception ex)
		{
			StopSight(ex);
			return null;
		}
	}

	private unsafe void ReadTiles(MappedSubresource mapped, TileCopy copy)
	{
		int w = (copy.Sight.Width + copy.Tile - 1) / copy.Tile, h = (copy.Sight.Height + copy.Tile - 1) / copy.Tile;
		if (_tileTexels.Length < w * h)
		{
			_tileTexels = new Vector2[w * h];
		}
		for (int y = 0; y < h; y++)
		{
			new ReadOnlySpan<Vector2>((byte*)mapped.DataPointer + y * mapped.RowPitch, w).CopyTo(_tileTexels.AsSpan(y * w, w));
		}
		_sightTiles.Load(_tileTexels, copy.Sight.Width, copy.Sight.Height, copy.Tile, copy.Sight.Frame, copy.Eye);
	}

	// After the opaque world: its depth to tiles, and a copy to read. Nothing to do when the tiles in use are this view's.
	private void MakeTiles(CameraFrame frame, Vector3 eye)
	{
		if (!SightUsed || !_sightPending || _depthSource is null)
		{
			return;
		}
		int next = (_tileLast + 1) % TileRing;
		TileCopy copy = _tileCopies[next];
		if (copy.Waiting)
		{
			return;
		}
		try
		{
			int tile = (SceneWidth + TilesAcross - 1) / TilesAcross, w = (SceneWidth + tile - 1) / tile, h = (SceneHeight + tile - 1) / tile;
			EnsureTiles(w, h);
			Context.UpdateSubresource(new TilesGpu { Width = (uint)SceneWidth, Height = (uint)SceneHeight, Tile = (uint)tile, Samples = (uint)SampleCount }, _tilesConstants!);
			Context.OMSetRenderTargets((ID3D11RenderTargetView?)null, null);
			Context.CSSetShader(_tilesCs);
			Context.CSSetConstantBuffer(0u, _tilesConstants);
			Context.CSSetShaderResource(0u, _depthSource);
			Context.CSSetUnorderedAccessView(0u, _tilesUav);
			Context.Dispatch((uint)(w + 7) / 8, (uint)(h + 7) / 8, 1u);
			Context.CSSetUnorderedAccessView(0u, null);
			Context.CSSetShaderResource(0u, null);
			Context.CSSetShader(null);
			Context.OMSetRenderTargets(_sceneView!, _depthView);
			Context.CopyResource(copy.Staging!, _tiles!);
			(copy.Sight, copy.Eye, copy.Tile, copy.Waiting) = (SightOf(frame), eye + frame.Origin, tile, true);
			_tileLast = next;
		}
		catch (Exception ex)
		{
			StopSight(ex);
			Context.OMSetRenderTargets(_sceneView!, _depthView);
		}
	}

	private void EnsureTiles(int w, int h)
	{
		_tilesCs ??= Device.CreateComputeShader(ShaderCache.Compile((SampleCount > 1 ? "#define TILES_MSAA 1\n" : "") + TilesShader, "CS", "NCWE.OutOfSight", "cs_5_0").Span);
		_tilesConstants ??= Device.CreateBuffer((uint)Marshal.SizeOf<TilesGpu>(), BindFlags.ConstantBuffer);
		if (_tiles is not null && _tileSize == (w, h))
		{
			return;
		}
		ReleaseTiles();
		_tiles = Device.CreateTexture2D(Format.R32G32_Float, (uint)w, (uint)h, 1u, 1u, null, BindFlags.UnorderedAccess);
		_tilesUav = Device.CreateUnorderedAccessView(_tiles);
		foreach (TileCopy copy in _tileCopies)
		{
			copy.Staging = Device.CreateTexture2D(new Texture2DDescription
			{
				Width = (uint)w, Height = (uint)h, MipLevels = 1u, ArraySize = 1u, Format = Format.R32G32_Float, SampleDescription = new SampleDescription(1u, 0u),
				Usage = ResourceUsage.Staging, CPUAccessFlags = CpuAccessFlags.Read,
			});
		}
		_tileSize = (w, h);
	}

	private void ReleaseTiles()
	{
		_tilesUav?.Dispose();
		_tiles?.Dispose();
		_tilesUav = null;
		_tiles = null;
		foreach (TileCopy copy in _tileCopies)
		{
			copy.Staging?.Dispose();
			copy.Staging = null;
			copy.Waiting = false;
		}
	}

	private void StopSight(Exception ex)
	{
		_sightBroken = true;
		_sightPending = false;
		_cullValid = false;
		StudioLog.Error("out-of-sight", "everything in view is drawn until Studio restarts", ex);
	}

	// The materials of what is out of sight, asked for and kept from eviction: a sixteenth of them a frame.
	private void KeepUnseen()
	{
		const int parts = 16;
		for (int i = (int)(_frameNumber % parts); i < _unseen.Count; i += parts)
		{
			var (instance, distance) = _unseen[i];
			ulong mesh = instance.Source.MeshHash;
			if (!_surfaceEntries.ContainsKey(mesh))
			{
				WantSurface(mesh, distance);
			}
			else if (ReadySurface(mesh) is { } surface)
			{
				foreach (GpuMaterial? material in MaterialsFor(surface, instance.Source.Appearance))
				{
					if (material is not null)
					{
						PrepareMaterial(material);
					}
				}
			}
		}
	}

	private void DisposeSight()
	{
		ReleaseTiles();
		_tilesCs?.Dispose();
		_tilesConstants?.Dispose();
	}

	private const string TilesShader = """
	cbuffer Tiles : register(b0) { uint2 Size; uint Tile; uint Samples; };
	#ifdef TILES_MSAA
	Texture2DMS<float> Depth : register(t0);
	#else
	Texture2D<float> Depth : register(t0);
	#endif
	RWTexture2D<float2> Out : register(u0);
	[numthreads(8, 8, 1)]
	void CS(uint3 id : SV_DispatchThreadID) {
	  uint2 from = id.xy*Tile, to = min(from + Tile, Size);
	  if (any(from >= Size)) return;
	  float2 range = float2(1, 0);
	  for (uint y = from.y; y < to.y; y++)
	    for (uint x = from.x; x < to.x; x++) {
	#ifdef TILES_MSAA
	      for (uint s = 0; s < Samples; s++) { float d = Depth.Load(int2(x, y), s); range = float2(min(range.x, d), max(range.y, d)); }
	#else
	      float d = Depth[uint2(x, y)]; range = float2(min(range.x, d), max(range.y, d));
	#endif
	    }
	  Out[id.xy] = range;
	}
	""";
}
