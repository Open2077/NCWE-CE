// SPDX-License-Identifier: GPL-3.0-only
// Each multilayer layer's microblend, captured when the
// archive index reads a .mlsetup, and read back by the renderer.
// MaterialLayer (NCWE.Core) has no field for it, so the values ride beside each layer instance.
using System;
using System.Runtime.CompilerServices;
using NCWE.Core;
using WolvenKit.RED4.Types;

namespace NCWE.Formats;

public static class LayerMicroblendCapture
{
	// Called by GameArchiveIndex.SurfaceSetup right after each
	// MaterialLayer is built from a Multilayer_Layer.
	public static void Capture(MaterialLayer layer, Multilayer_Layer source)
	{
		try
		{
			if (layer == null || source == null)
			{
				return;
			}
			ulong texture = source.Microblend.DepotPath.GetRedHash();
			if (texture == 0L)
			{
				return;
			}
			LayerMicroblends.Attach(layer, new LayerMicroblend(texture, (float)source.MbTile, (float)source.MicroblendContrast, (float)source.MicroblendNormalStrength, (float)source.MicroblendOffsetU, (float)source.MicroblendOffsetV));
		}
		catch (Exception ex)
		{
			// A layer without a readable microblend draws as before: mask times opacity.
			StudioLog.Error("multilayer", "layer microblend not read", ex);
		}
	}
}
