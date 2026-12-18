// SPDX-License-Identifier: GPL-3.0-only
// Each multilayer layer's microblend, captured when the
// archive index reads a .mlsetup, and read back by the renderer.
// MaterialLayer (NCWE.Core) has no field for it, so the values ride beside each layer instance.
using System;
using System.Runtime.CompilerServices;
using NCWE.Core;

namespace NCWE.Core;

public sealed record LayerMicroblend(ulong Texture, float Tile, float Contrast, float NormalStrength, float OffsetU, float OffsetV);

public static class LayerMicroblends
{
	private static readonly ConditionalWeakTable<MaterialLayer, LayerMicroblend> Table = new ConditionalWeakTable<MaterialLayer, LayerMicroblend>();

	public static void Attach(MaterialLayer layer, LayerMicroblend microblend)
	{
		Table.AddOrUpdate(layer, microblend);
	}

	public static LayerMicroblend? Get(MaterialLayer layer)
	{
		if (!Table.TryGetValue(layer, out LayerMicroblend value))
		{
			return null;
		}
		return value;
	}

	// Two floats as two halves in one uint (low = a, high = b): read with f16tof32 in HLSL.
	public static uint PackHalves(float a, float b)
	{
		return BitConverter.HalfToUInt16Bits((Half)a) | ((uint)BitConverter.HalfToUInt16Bits((Half)b) << 16);
	}
}
