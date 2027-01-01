// SPDX-License-Identifier: GPL-3.0-only
// Each pixel visits only the lights that can reach it.
// Studio's lights-only shading loops over every preview light (up to 256) at every pixel, and a
// light is skipped only after its distance is computed: about 8 ms of a 12 ms scene in the Arasaka
// jungle, maximised. This sorts the lights into a grid of cells around the camera (world space,
// so it needs no projection and no depth pass), and the shading reads the list of its cell.
// - Grid: cubes of 2.5 m centred near the camera (absolute view space, moved in steps of GridStep metres, so a still or slow camera
//   keeps the same cells), 64 a side; 32 of 5 m when the lists would not fit. Which lamps a cell lists is LampCells (NCWE.Core):
//   those whose falloff and cone can reach it, so the picture is the same as with every lamp.
// - Built on the CPU only when the lamps, as they are drawn, or the grid's place changed; else only the 32-byte grid origin is
//   uploaded.
// - Buffers: t122 the cells (offset, count), then one more for what is outside the grid; t123 the grid (min corner camera-relative,
//   1/size; cells per side, on), t124 the light indices. The first 256 indices are 0..255: a frame whose lists would overflow
//   reads (0, count) and visits every light.
// - Shaders: the NightLight loop (D3DRenderer.cs), the material loop and the particles' iterate their cell's list. Switch:
//   view_settings effects.light_grid (default on).
using System;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using NCWE.Core;
using Vortice.Direct3D11;

namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	public static bool LightGrid { get; set; } = true;

	private const int GridSide = 64;

	private const float CellSize = 2.5f, GridStep = 10f;

	private const int GridIdentity = 256;

	private const int GridCapacity = 1 << 20;

	private readonly LampCells _lampCells = new(GridCapacity);

	// The lamps as they are drawn this frame, and those of the last build.
	private readonly LampCells.Lamp[] _gridLamps = new LampCells.Lamp[256], _gridBuilt = new LampCells.Lamp[256];

	private int _gridLightCount = -1, _gridSide = GridSide;

	private float _gridCell = CellSize;

	private Vector3 _gridCorner = new(float.NaN);

	private bool _gridValid, _gridBroken;

	private ID3D11Buffer? _gridCellBuffer, _gridParamBuffer, _gridIndexBuffer;

	private ID3D11ShaderResourceView? _gridCellView, _gridParamView, _gridIndexView;

	// For view_settings: entries in the last built lists, and the most lights a cell holds.
	public static int GridEntries { get; private set; }

	public static int GridBusiestCell { get; private set; }

	// What the last build took, in ms, and the size of its cells.
	public static double GridBuildMs { get; private set; }

	public static float GridCellSize { get; private set; }

	// Called by UploadPreviewLights after the lights are uploaded.
	private void UploadLightGrid(CameraFrame frame)
	{
		if (_gridBroken)
		{
			return;
		}
		try
		{
			EnsureGridBuffers();
			Vector3 corner = Floor3(frame.Origin / GridStep) * GridStep - new Vector3(GridSide * CellSize * 0.5f);
			bool on = LightGrid && _previewCount > 0;
			bool moved = corner != _gridCorner;
			bool changed = on && GridLightsChanged();
			if (on && DayGridKey != _gridDayKey)
			{
				_gridDayKey = DayGridKey;
				changed = true;
			}
			if (on && (moved || changed))
			{
				_gridCorner = corner;
				BuildGrid(corner);
			}
			on = on && _gridValid;
			var grid = new GridParams { Corner = new Vector4(corner - frame.Origin, 1f / _gridCell), Size = new Vector4(_gridSide, _gridSide, _gridSide, on ? 1f : 0f) };
			MapCopy(_gridParamBuffer!, MemoryMarshal.AsBytes(new ReadOnlySpan<GridParams>(in grid)));
		}
		catch (Exception ex)
		{
			_gridBroken = true;
			StudioLog.Error("light-grid", "light grid stopped: every pixel visits every light from now on", ex);
		}
	}

	// Called for each light by UploadPreviewLights, once its colour, cone and shape are set (absolute view space).
	private void KeepGridLamp(int i, in PreviewLight light)
	{
		LightShapeGpu shape = _lightShapes[i];
		bool node = shape.B.Z >= 0.5f;
		float half = CapsuleReach(i);
		// By day in the game render, cut to the distance where it still shows under the sun (GameRender.cs).
		_gridLamps[i] = new LampCells.Lamp(light.Position, light.Radius, light.Direction, light.Spot > 0.5f ? light.CosOuter : -1f, half, shape.C.Y, shape.D.W, node ? 0f : 1f,
			shape.B.X > 0.5f, light.Color != Vector3.Zero, DayLights ? DayReach(_previewLights[i]) : float.MaxValue);
	}

	// The lamps changed since the last build. The sun's level moves their day cut all the time: DayGridKey says when to follow it.
	private bool GridLightsChanged()
	{
		bool same = _gridLightCount == _previewCount;
		for (int i = 0; same && i < _previewCount; i++)
		{
			same = _gridLamps[i] with { Limit = 0f } == _gridBuilt[i] with { Limit = 0f };
		}
		return !same;
	}

	private void BuildGrid(Vector3 corner)
	{
		long started = System.Diagnostics.Stopwatch.GetTimestamp();
		ReadOnlySpan<LampCells.Lamp> lamps = _gridLamps.AsSpan(0, _previewCount);
		lamps.CopyTo(_gridBuilt);
		_gridLightCount = _previewCount;
		(_gridSide, _gridCell) = (GridSide, CellSize);
		_gridValid = _lampCells.Build(lamps, corner, _gridSide, _gridCell, GridIdentity);
		if (!_gridValid)
		{
			(_gridSide, _gridCell) = (GridSide / 2, CellSize * 2f);
			_gridValid = _lampCells.Build(lamps, corner, _gridSide, _gridCell, GridIdentity);
		}
		if (_gridValid)
		{
			(GridEntries, GridBusiestCell, GridCellSize) = (_lampCells.Used - GridIdentity, _lampCells.Busiest, _gridCell);
			MapCopy(_gridCellBuffer!, MemoryMarshal.AsBytes(_lampCells.Cells.AsSpan()));
			MapCopy(_gridIndexBuffer!, MemoryMarshal.AsBytes(_lampCells.Indices.AsSpan(0, _lampCells.Used)));
		}
		else
		{
			StudioLog.Warn("light-grid", $"the lists of {_previewCount} lights exceed {GridCapacity - GridIdentity} entries: every light this time");
		}
		GridBuildMs = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
	}

	private float _gridDayKey = -1f;

	private static Vector3 Floor3(Vector3 v) => new(MathF.Floor(v.X), MathF.Floor(v.Y), MathF.Floor(v.Z));

	private unsafe void MapCopy(ID3D11Buffer buffer, ReadOnlySpan<byte> bytes)
	{
		MappedSubresource mapped = Context.Map(buffer, 0u, MapMode.WriteDiscard);
		try
		{
			bytes.CopyTo(new Span<byte>((void*)mapped.DataPointer, bytes.Length));
		}
		finally
		{
			Context.Unmap(buffer, 0u);
		}
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct GridParams
	{
		public Vector4 Corner;

		public Vector4 Size;
	}

	private void EnsureGridBuffers()
	{
		if (_gridCellBuffer != null)
		{
			return;
		}
		// The identity block: without the grid a pixel reads (0, count) and visits every light.
		Enumerable.Range(0, GridIdentity).Select(i => (uint)i).ToArray().CopyTo(_lampCells.Indices, 0);
		_gridCellBuffer = Device.CreateBuffer(new BufferDescription((uint)((GridSide * GridSide * GridSide + 1) * 8), BindFlags.ShaderResource, ResourceUsage.Dynamic, CpuAccessFlags.Write, ResourceOptionFlags.BufferStructured, 8u));
		_gridCellView = Device.CreateShaderResourceView(_gridCellBuffer);
		_gridParamBuffer = Device.CreateBuffer(new BufferDescription(32u, BindFlags.ShaderResource, ResourceUsage.Dynamic, CpuAccessFlags.Write, ResourceOptionFlags.BufferStructured, 16u));
		_gridParamView = Device.CreateShaderResourceView(_gridParamBuffer);
		_gridIndexBuffer = Device.CreateBuffer(new BufferDescription((uint)(GridCapacity * 4), BindFlags.ShaderResource, ResourceUsage.Dynamic, CpuAccessFlags.Write, ResourceOptionFlags.BufferStructured, 4u));
		_gridIndexView = Device.CreateShaderResourceView(_gridIndexBuffer);
		MapCopy(_gridIndexBuffer, MemoryMarshal.AsBytes(_lampCells.Indices.AsSpan(0, GridIdentity)));
		StudioLog.Info("light-grid", $"light grid ready: {GridSide}^3 cells of {CellSize} m, {GridCapacity} entries");
	}
}
