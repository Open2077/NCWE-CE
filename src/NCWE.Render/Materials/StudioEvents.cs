// SPDX-License-Identifier: GPL-3.0-only
// The renderer's material data event.
// D3DRenderer.MaterialDataArrived: a texture or a surface read landed, from any thread. Coalesced, allocation-free:
// the listener posts to its own thread.
using System;
using System.Threading;
using NCWE.Core;

namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	// A texture or a surface read landed (texture, mask or surface arrival queued), from the reading thread.
	// Coalesced: raised on the first arrival after the renderer last drained its arrival queues (PumpMaterials),
	// so a burst of arrivals raises it once. Allocation-free; the listener posts to its own thread.
	public static event Action? MaterialDataArrived;

	private static int _materialDataPending;

	// Called after each _surfaceArrivals.Enqueue and _textureArrivals.Enqueue.
	private static void MaterialDataLanded()
	{
		if (Interlocked.Exchange(ref _materialDataPending, 1) != 0)
		{
			return;
		}
		try
		{
			MaterialDataArrived?.Invoke();
		}
		catch (Exception ex)
		{
			StudioLog.Error("materials", "a MaterialDataArrived listener failed", ex);
		}
	}

	// Called at the head of PumpMaterials: the next arrival raises the event again.
	private static void MaterialDataDrained() => Volatile.Write(ref _materialDataPending, 0);
}
