// SPDX-License-Identifier: GPL-3.0-only
// Sectors are indexed off the UI thread (plan C1).
// The fog, light-node and interior feeds each read a sector's placements once, on its first use
// (FogFeed.FogOf, LightNodeFeed.LightsOf, InteriorFeed.PlacementsOf), and they used to do it in
// FogFeed.Update on the UI thread: 6 to 9 ms per pass while streaming, 199 ms when 268 sectors
// arrived at once.
// Here the UI thread only lists the sectors it has not seen (Want), and a single worker at below
// normal priority indexes them for the three feeds. The feeds skip a sector until Ready: its
// fog, lights and volumes come one pass (200 ms) later, never on the UI thread.
// Budget: the UI thread's part is one lookup per resident sector (about 280); the worker holds
// no lock the render reads (the feeds' tables are ConditionalWeakTable and ConcurrentDictionary).
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using NCWE.Core;
using NCWE.Render;

namespace NCWE.Studio;

internal static class SectorIndex
{
	private const string Part = "sector-index";

	private static readonly object Marker = new();

	private static readonly ConditionalWeakTable<SectorSnapshot, object> Done = new();

	private static readonly ConditionalWeakTable<SectorSnapshot, object> Queued = new();

	internal static readonly ConcurrentQueue<SectorSnapshot> Pending = new();

	internal static int _running;

	// The worker's last batch, for the log line.
	private static int _batch;

	public static bool Ready(SectorSnapshot sector) => Done.TryGetValue(sector, out _);

	// Raised once per sector indexed: a pass with the same version, sectors and camera can be skipped.
	public static int Version => Volatile.Read(ref _version);

	private static int _version;

	// UI thread: queue the sectors not indexed or queued yet, and start the worker when idle.
	public static void Want(IEnumerable<SectorSnapshot> sectors)
	{
		foreach (SectorSnapshot sector in sectors)
		{
			if (!Done.TryGetValue(sector, out _) && !Queued.TryGetValue(sector, out _))
			{
				Queued.AddOrUpdate(sector, Marker);
				Pending.Enqueue(sector);
			}
		}
		Kick();
	}

	private static void Kick()
	{
		if (!Pending.IsEmpty && Interlocked.CompareExchange(ref _running, 1, 0) == 0)
		{
			Task.Run(Drain);
		}
	}

	private static void Drain()
	{
		Thread thread = Thread.CurrentThread;
		ThreadPriority priority = thread.Priority;
		thread.Priority = ThreadPriority.BelowNormal;
		long started = System.Diagnostics.Stopwatch.GetTimestamp();
		int count = 0;
		try
		{
			while (Pending.TryDequeue(out SectorSnapshot? sector))
			{
				try
				{
					FogFeed.IndexSector(sector);
					LightNodeFeed.IndexSector(sector);
					InteriorFeed.IndexSector(sector);
					GameVolumes.IndexSector(sector);
				}
				catch (Exception ex)
				{
					StudioLog.Error(Part, $"{sector.Resource.Path}: not indexed", ex);
				}
				Done.AddOrUpdate(sector, Marker);
				Interlocked.Increment(ref _version);
				count++;
			}
		}
		finally
		{
			thread.Priority = priority;
			Interlocked.Exchange(ref _running, 0);
		}
		_batch = count;
		if (count > 20)
		{
			StudioLog.Info(Part, $"{count} sectors indexed off the UI thread in {System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms");
		}
		Kick();
	}
}
