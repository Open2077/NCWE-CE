// SPDX-License-Identifier: GPL-3.0-only
// Each pixel visits only the lights that can reach it.
// Studio's lights-only shading loops over every preview light (up to 256) at every pixel, and a
// light is skipped only after its distance is computed: about 8 ms of a 12 ms scene in the Arasaka
// jungle, maximised. This sorts the lights into a grid of cells around the camera (world space,
// so it needs no projection and no depth pass), and the shading reads the list of its cell.
// - Grid: GridCells^3 cubes of CellSize metres, centred on the camera's cell (absolute view space,
//   snapped to the cell size, so a still camera keeps the same cells). A light enters every cell
//   its sphere's bounding box touches.
// - Built on the CPU in two passes (count, then fill at each cell's prefix-sum offset), only when
//   the lights or the grid's cell changed; else only the 32-byte grid origin is uploaded.
// - Buffers: t122 the cells (offset, count), t123 the grid (min corner camera-relative, 1/size;
//   cells per side, on), t124 the light indices. The first 256 indices are 0..255: a pixel outside
//   the grid, or a frame whose lists would overflow, reads (0, count) and visits every light.
// - Shaders (SHADER_EDITS): the NightLight loop (14 literals) and the material loop (6)
//   iterate their cell's list. Switch: view_settings effects.light_grid (default on).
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

	private const int GridCells = 32;

	private const float CellSize = 5f;

	private const int GridIdentity = 256;

	private const int GridCapacity = 1 << 20;

	private readonly uint[] _gridCells = new uint[GridCells * GridCells * GridCells * 2];

	private readonly int[] _gridCounts = new int[GridCells * GridCells * GridCells];

	private readonly uint[] _gridIndices = new uint[GridCapacity];

	private readonly PreviewLight[] _gridLights = new PreviewLight[256];

	private int _gridLightCount = -1;

	private Vector3 _gridCorner = new(float.NaN);

	private bool _gridValid, _gridBroken;

	private ID3D11Buffer? _gridCellBuffer, _gridParamBuffer, _gridIndexBuffer;

	private ID3D11ShaderResourceView? _gridCellView, _gridParamView, _gridIndexView;

	// For view_settings: entries in the last built lists, and the most lights a cell holds.
	public static int GridEntries { get; private set; }

	public static int GridBusiestCell { get; private set; }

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
			Vector3 corner = (Floor3(frame.Origin / CellSize) - new Vector3(GridCells / 2)) * CellSize;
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
				_gridValid = BuildGrid(corner);
				UploadGridLists();
			}
			on = on && _gridValid;
			var grid = new GridParams { Corner = new Vector4(corner - frame.Origin, 1f / CellSize), Size = new Vector4(GridCells, GridCells, GridCells, on ? 1f : 0f) };
			MapCopy(_gridParamBuffer!, MemoryMarshal.AsBytes(new ReadOnlySpan<GridParams>(in grid)));
		}
		catch (Exception ex)
		{
			_gridBroken = true;
			StudioLog.Error("light-grid", "light grid stopped: every pixel visits every light from now on", ex);
		}
	}

	// The lights changed since the last build: a byte compare of the array.
	private bool GridLightsChanged()
	{
		Span<PreviewLight> now = _previewLights.AsSpan(0, _previewCount);
		if (_gridLightCount == _previewCount && MemoryMarshal.AsBytes(now).SequenceEqual(MemoryMarshal.AsBytes(_gridLights.AsSpan(0, _previewCount))))
		{
			return false;
		}
		now.CopyTo(_gridLights);
		_gridLightCount = _previewCount;
		return true;
	}

	// Count each cell's lights, give each cell its offset after the identity block, fill.
	// False when the lists would not fit: the frame then visits every light.
	private bool BuildGrid(Vector3 corner)
	{
		Array.Clear(_gridCounts);
		ReadOnlySpan<PreviewLight> lights = _previewLights.AsSpan(0, _previewCount);
		for (int i = 0; i < lights.Length; i++)
		{
			PreviewLight reach = Widened(lights[i], i);
			if (CellRange(reach, corner, out Int3 low, out Int3 high))
			{
				for (int z = low.Z; z <= high.Z; z++)
					for (int y = low.Y; y <= high.Y; y++)
						for (int x = low.X; x <= high.X; x++)
							if (Reaches(reach, corner, x, y, z))
								_gridCounts[(z * GridCells + y) * GridCells + x]++;
			}
		}
		int at = GridIdentity, busiest = 0;
		for (int cell = 0; cell < _gridCounts.Length; cell++)
		{
			_gridCells[cell * 2] = (uint)at;
			_gridCells[cell * 2 + 1] = 0;
			at += _gridCounts[cell];
			busiest = Math.Max(busiest, _gridCounts[cell]);
		}
		GridEntries = at - GridIdentity;
		GridBusiestCell = busiest;
		if (at > GridCapacity)
		{
			StudioLog.Warn("light-grid", $"{GridEntries} light entries exceed the {GridCapacity - GridIdentity} room: every light this time");
			return false;
		}
		for (int i = 0; i < lights.Length; i++)
		{
			PreviewLight reach = Widened(lights[i], i);
			if (CellRange(reach, corner, out Int3 low, out Int3 high))
			{
				for (int z = low.Z; z <= high.Z; z++)
					for (int y = low.Y; y <= high.Y; y++)
						for (int x = low.X; x <= high.X; x++)
						{
							if (!Reaches(reach, corner, x, y, z))
							{
								continue;
							}
							int cell = (z * GridCells + y) * GridCells + x;
							_gridIndices[_gridCells[cell * 2] + _gridCells[cell * 2 + 1]++] = (uint)i;
						}
			}
		}
		return true;
	}

	private readonly record struct Int3(int X, int Y, int Z);

	private float _gridDayKey = -1f;

	// The light with its radius grown by its capsule's half-length (LightShapes.cs); by day in
	// the game render, cut to the distance where it still shows under the sun (GameRender.cs).
	private PreviewLight Widened(in PreviewLight light, int i)
	{
		PreviewLight wide = light;
		wide.Radius += CapsuleReach(i);
		if (DayLights)
		{
			wide.Radius = MathF.Min(wide.Radius, DayReach(light) + CapsuleReach(i));
		}
		return wide;
	}

	// The light's sphere meets the cell: the distance from its centre to the cell's box (0 inside)
	// is under its radius. Drops the bounding box's corners, about half of a large light's cells.
	private static bool Reaches(in PreviewLight light, Vector3 corner, int x, int y, int z)
	{
		Vector3 low = corner + new Vector3(x, y, z) * CellSize;
		Vector3 outside = Vector3.Max(Vector3.Max(low - light.Position, light.Position - (low + new Vector3(CellSize))), Vector3.Zero);
		return outside.LengthSquared() < light.Radius * light.Radius;
	}

	private static Vector3 Floor3(Vector3 v) => new(MathF.Floor(v.X), MathF.Floor(v.Y), MathF.Floor(v.Z));

	// The cells the light's sphere's bounding box touches, clamped to the grid; false when it
	// misses the grid entirely.
	private static bool CellRange(in PreviewLight light, Vector3 corner, out Int3 low, out Int3 high)
	{
		Vector3 a = Floor3((light.Position - new Vector3(light.Radius) - corner) / CellSize);
		Vector3 b = Floor3((light.Position + new Vector3(light.Radius) - corner) / CellSize);
		Vector3 last = new(GridCells - 1);
		bool meets = b.X >= 0 && b.Y >= 0 && b.Z >= 0 && a.X <= last.X && a.Y <= last.Y && a.Z <= last.Z;
		Vector3 l = Vector3.Clamp(a, Vector3.Zero, last), h = Vector3.Clamp(b, Vector3.Zero, last);
		low = new Int3((int)l.X, (int)l.Y, (int)l.Z);
		high = new Int3((int)h.X, (int)h.Y, (int)h.Z);
		return meets;
	}

	private void UploadGridLists()
	{
		MapCopy(_gridCellBuffer!, MemoryMarshal.AsBytes(_gridCells.AsSpan()));
		if (GridIdentity + GridEntries <= GridCapacity)
		{
			MapCopy(_gridIndexBuffer!, MemoryMarshal.AsBytes(_gridIndices.AsSpan(0, GridIdentity + GridEntries)));
		}
	}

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
		// The identity block: a pixel outside the grid reads (0, count) and visits every light.
		Enumerable.Range(0, GridIdentity).Select(i => (uint)i).ToArray().CopyTo(_gridIndices, 0);
		_gridCellBuffer = Device.CreateBuffer(new BufferDescription((uint)(_gridCells.Length * 4), BindFlags.ShaderResource, ResourceUsage.Dynamic, CpuAccessFlags.Write, ResourceOptionFlags.BufferStructured, 8u));
		_gridCellView = Device.CreateShaderResourceView(_gridCellBuffer);
		_gridParamBuffer = Device.CreateBuffer(new BufferDescription(32u, BindFlags.ShaderResource, ResourceUsage.Dynamic, CpuAccessFlags.Write, ResourceOptionFlags.BufferStructured, 16u));
		_gridParamView = Device.CreateShaderResourceView(_gridParamBuffer);
		_gridIndexBuffer = Device.CreateBuffer(new BufferDescription((uint)(GridCapacity * 4), BindFlags.ShaderResource, ResourceUsage.Dynamic, CpuAccessFlags.Write, ResourceOptionFlags.BufferStructured, 4u));
		_gridIndexView = Device.CreateShaderResourceView(_gridIndexBuffer);
		MapCopy(_gridIndexBuffer, MemoryMarshal.AsBytes(_gridIndices.AsSpan(0, GridIdentity)));
		StudioLog.Info("light-grid", $"light grid ready: {GridCells}^3 cells of {CellSize} m, {GridCapacity} entries");
	}
}
