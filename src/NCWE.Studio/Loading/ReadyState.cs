// SPDX-License-Identifier: GPL-3.0-only
// One state that says whether the scene has finished loading.
// Studio's bottom-right card shows its own sector and mesh streaming (MainWindow.UpdateStreaming: the
// streamer's PendingSectors, PendingMeshes, DeferredMeshes and the renderer's PendingWorldUploads). Studio
// adds layers that load after them: materials and textures, sector indexing and reads, emissive census,
// reflection probes, sun and sky maps, light shadows, fog and interior passes. ReadyState gathers the work
// left in each into one report, for the menu (on screen) and for MCP (view_settings "ready").
// - Sample (D3DRenderer.UploadStudioParams, at the head of every RenderScene, drawn or kept, main viewport only):
//   reads the counters below on the UI thread, publishes an immutable frame when a count changed, and raises
//   Changed at most once per frame, when a count changed or Ready flipped. No timer and no loop of its own: it
//   runs with Studio's frames, which go on while the view is still (StillFrames keeps the picture, not the call).
// - Snapshot (any thread, any rate): one volatile read and a clock read; no allocation, no scene walk. The report
//   is Ready once every layer has been at zero for SettleMs: the feeds pass every 200 ms and start the next
//   read only on their next pass, so a short gap at zero is not the end.
// Layers, in the report's order, and where their counts come from:
//   game_index        the session has no streamer yet: Studio indexes the game first (StudioSession._streamer null)
//   sectors           StreamingMetrics.PendingSectors of DesiredSectors (Studio's card)
//   meshes            PendingMeshes + DeferredMeshes + D3DRenderer.PendingWorldUploads, of CachedMeshes + queued
//                     (Studio's card); the streamer's busy workers when nothing else is left
//   materials         the mesh surfaces (material slots and UVs) loading, and those the last cull wanted
//                     without an entry yet (D3DRenderer._surfaceLoads, _cullWanted)
//   textures          the texture queue, the loads in flight and the reloads (_textureQueue, _textureLoads, _reloading)
//   decals            decal materials in flight (_decalLoads)
//   entities          entity visuals (doors, devices) and their surfaced meshes (StudioSession._doorVisualsPending,
//                     _doorSurfaces)
//   vfx               effects wanted whose resource is read for the first time (StudioSession._effects: Studio
//                     re-reads an effect beyond its hide distance every 500 ms, which is not counted), particle meshes
//   sector_index      sectors waiting for the indexing worker (SectorIndex.Pending, _running)
//   sector_reads      the serial read chain every feed queues its sector and resource reads on (FogFeed.Busy):
//                     fog parameters, light nodes, advertisement lights, the emissive census, area grades, probes
//   fog_volumes       the fog gathering pass and its result not applied yet (FogFeed._fogBusy, _fogResult, _fogDropped)
//   interior_volumes  the interior test and its result not applied yet (InteriorFeed._testing, _result, _dropped)
//   light_channels    the light node request scan (LightNodeFeed._scanning, _dropped)
//   emissive_census   emissive meshes queued for the census (EmissiveLights.Pending)
// game_grade the game's LUT still being read (GradeState.Texels, while the read chain runs)
//   reflection_probes chosen probes not built and shown yet, the relight in flight, a shown probe still to relight or waiting for its world sun mask, the choice pass
//   sun_shadow        the sun's map not drawn for the current shadow stamp (_sunValid, _sunPartial, _sunWorld against ShadowStamp)
//   sky_occlusion     sky slices left to draw (_skyNext of SkyMaps), or a redraw due for the current world
//   light_shadows     claimed shadow cubes not drawn for the current shadow stamp (the world, the mesh flags, the shadow LOD)
//   light_grid        built on the CPU in the frame that needs it: never pending, listed for completeness
//   ad_lights         no counter of its own yet: its reads are in sector_reads
//   gi                GI cells left to read near the camera, a cell set not uploaded, a relight due (GlobalIllumination.cs)
//   settling          every count is at zero, for less than SettleMs
//   frames            no sample for StaleMs: the main view is not drawing (Studio minimised and paused); Snapshot
//                     shows it, Changed is not raised for it (no frame raises it)
// The private counters of other files are read through compiled getters (no boxing, no enumerator on the heap);
// a missing field logs once and leaves that layer at zero.
// MCP: view_settings answers "ready": {ready, pending: [{id, remaining, total}], completed_ms_ago, last_load}.
// "wait_ready": {timeout_ms} waits without blocking the UI thread: WaitFirst runs first in
// Automation.Execute, waits for a sampled Ready (a task the sampler completes),
// then runs the command; the answer adds timed_out and waited_ms. Without that hook, Apply answers at once.
// timeout_ms is capped at 50 s: Studio's MCP server gives up on a call after 60 s and keeps the pipe busy until
// the call ends, so a longer wait breaks the calls after it. A longer load is waited for by repeating the call.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Linq.Expressions;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

public sealed class ReadyLayer
{
	internal ReadyLayer(string id, int remaining, int total)
	{
		Id = id;
		Remaining = remaining;
		Total = total;
	}

	// A stable lowercase id (ReadyState's header lists them).
	public string Id { get; }

	public int Remaining { get; }

	// The layer's own total when it has one (sectors, meshes, sky slices), else the most it had left since it
	// last reached zero.
	public int Total { get; }
}

public sealed class ReadyReport
{
	internal ReadyReport(bool ready, IReadOnlyList<ReadyLayer> pending, long completedAtTicks)
	{
		Ready = ready;
		Pending = pending;
		CompletedAtTicks = completedAtTicks;
	}

	public bool Ready { get; }

	// The layers with work left, in a fixed order; empty when Ready.
	public IReadOnlyList<ReadyLayer> Pending { get; }

	// When the report last turned Ready, in Stopwatch.GetTimestamp() units (ReadyState.MillisecondsSince), or 0.
	public long CompletedAtTicks { get; }
}

public static class ReadyState
{
	private const string Part = "ready";

	private const int SettleMs = 750;

	private const int StaleMs = 1000;

	// A wait answers from a sample taken this many frames after it started: the first frames after a camera move
	// can still count the old scene.
	private const int WaitFrames = 3;
	internal static readonly string[] Ids =
	{
		"game_index", "sectors", "meshes", "materials", "textures", "decals", "entities", "vfx",
		"sector_index", "sector_reads", "fog_volumes", "interior_volumes", "light_channels", "emissive_census", "game_grade",
		"reflection_probes", "sun_shadow", "sky_occlusion", "light_shadows", "light_grid", "ad_lights", "gi",
	};

	private const int GameIndex = 0, Sectors = 1, Meshes = 2, Materials = 3, Textures = 4, Decals = 5, Entities = 6, Vfx = 7,
		SectorIndexLayer = 8, SectorReads = 9, FogVolumes = 10, InteriorVolumes = 11, LightChannelsLayer = 12, EmissiveCensus = 13,
		GameGrade = 14, ReflectionProbesLayer = 15, SunShadow = 16, SkyOcclusionLayer = 17, LightShadows = 18, GiLayer = 21;

	private static readonly long SettleTicks = Stopwatch.Frequency * SettleMs / 1000;

	private static readonly long StaleTicks = Stopwatch.Frequency * StaleMs / 1000;

	// Raised on the UI thread, at most once per frame, when a layer's count changed or Ready flipped. Read the state
	// with Snapshot(); a handler that throws is logged and the others still run.
	public static event Action? Changed;

	// What the last sample published: immutable, swapped whole.
	private sealed class Frame
	{
		public Frame(ReadyLayer[] pending, long quietSince, long previousCompleted)
		{
			QuietSince = quietSince;
			Busy = new ReadyReport(false, pending, previousCompleted);
			Stale = new ReadyReport(false, pending.Append(FramesLayer).ToArray(), previousCompleted);
			if (quietSince != 0)
			{
				Settling = new ReadyReport(false, new[] { SettlingLayer }, previousCompleted);
				ReadyView = new ReadyReport(true, Array.Empty<ReadyLayer>(), quietSince + SettleTicks);
			}
			else
			{
				Settling = ReadyView = Busy;
			}
		}

		// When every count reached zero, or 0 while some layer has work.
		public readonly long QuietSince;

		public readonly ReadyReport Busy, Stale, Settling, ReadyView;

		public ReadyReport At(long now) => QuietSince == 0 ? Busy : now - QuietSince >= SettleTicks ? ReadyView : Settling;
	}

	private static readonly ReadyLayer SettlingLayer = new("settling", 1, 1);

	private static readonly ReadyLayer FramesLayer = new("frames", 1, 1);

	private static Frame _frame = new(new[] { new ReadyLayer(Ids[GameIndex], 1, 1) }, 0, 0);

	private static long _lastSample;

	// Sampler state, UI thread only.
	private static readonly int[] Remaining = new int[Ids.Length];

	private static readonly int[] Natural = new int[Ids.Length];

	private static readonly int[] Highest = new int[Ids.Length];

	private static readonly int[] Published = Enumerable.Repeat(-1, Ids.Length).ToArray();

	private static readonly int[] PublishedTotal = new int[Ids.Length];

	private static bool _broken, _raisedReady;

	// NCWE_READY_TRACE=1: one log line per published change, for measuring a load.
	private static readonly bool Trace = Environment.GetEnvironmentVariable("NCWE_READY_TRACE") == "1";

	private static long _serial;

	// The current load, for the log line and last_load: when it started, and when each layer last reached zero.
	private static long _loadStarted;

	private static readonly long[] DoneAt = new long[Ids.Length];

	private static readonly bool[] SeenBusy = new bool[Ids.Length];

	private static bool _loadLogged = true;

	// The time the current load turned Ready, for its log line after the frame's sample; 0 when none is due.
	private static long _logAt;

	private static JsonObject? _lastLoad;

	// The sampler's own cost over the current load, for the log line and last_load.
	private static double _sampleMsMax, _sampleMsSum;

	private static int _samples;

	// The sampler's cost while the scene stays Ready (since the last load ended), for last_load.
	private static double _idleMsSum;

	private static int _idleSamples;

	// The waits in progress (UI thread only): each completes from the sampler.
	private static readonly List<(long Serial, TaskCompletionSource<ReadyReport> Done)> Waits = new();

	// Studio's objects, read by reflection when the session is first seen.
	private static MainWindow? _window;

	internal static int UiThread { get; private set; } = -1;

	private static StudioSession? _session;

	private static D3DRenderer? _main;

	private static Func<object, object?>? _streamerOf;

	private static Func<object, int>? _doorVisualsPending;

	private static Dictionary<(ulong Hash, string Appearance), Task<MeshAsset?>>? _doorSurfaces;

	private static Func<object, int>? _effectsPending;

	// The private counters of Studio's feeds.
	private static readonly Func<int>? FogBusy = () => FogFeed._fogBusy;

	private static readonly Func<int>? FogDropped = () => FogFeed._fogDropped;

	private static readonly Func<object?>? FogResult = () => FogFeed._fogResult;

	private static readonly Func<int>? InteriorTesting = () => InteriorFeed._testing;

	private static readonly Func<int>? InteriorDropped = () => InteriorFeed._dropped;

	private static readonly Func<object?>? InteriorResult = () => InteriorFeed._result;

	private static readonly Func<int>? LightScanning = () => LightNodeFeed._scanning;

	private static readonly Func<int>? LightDropped = () => LightNodeFeed._dropped;

	private static readonly Func<int>? ProbeTesting = () => ReflectionProbeFeed._testing;

	private static readonly Func<int>? IndexRunning = () => SectorIndex._running;

	private static readonly ICollection? IndexPending = SectorIndex.Pending as ICollection;

	private static readonly System.Collections.Concurrent.ConcurrentDictionary<(ulong, string), byte>? CensusPending =
		EmissiveLights.Pending;

	private static int _doorSurfacesSeen = -1, _doorSurfacesLoading;

	// From OutlinerFix.Attach, at the end of MainWindow's constructor (UI thread).
	internal static void Attach(MainWindow window)
	{
		_window = window;
		UiThread = Environment.CurrentManagedThreadId;
		_ui = SynchronizationContext.Current;
	}

	public static ReadyReport Snapshot()
	{
		long now = Stopwatch.GetTimestamp();
		Frame frame = Volatile.Read(ref _frame);
		return now - Volatile.Read(ref _lastSample) > StaleTicks ? frame.Stale : frame.At(now);
	}

	public static double MillisecondsSince(long ticks) => ticks == 0 ? double.NaN : (Stopwatch.GetTimestamp() - ticks) * 1000.0 / Stopwatch.Frequency;

	// From D3DRenderer.UploadStudioParams, every RenderScene of every renderer: samples the main view's.
	internal static void Sample(D3DRenderer renderer)
	{
		if (_broken)
		{
			return;
		}
		try
		{
			if (_session == null)
			{
				Resolve();
			}
			if (_main != null && !ReferenceEquals(renderer, _main))
			{
				return;
			}
			long now = Stopwatch.GetTimestamp();
			Volatile.Write(ref _lastSample, now);
			_serial++;
			Count(renderer);
			bool changed = Publish(now);
			ReadyReport report = Volatile.Read(ref _frame).At(now);
			if (report.Ready != _raisedReady)
			{
				_raisedReady = report.Ready;
				changed = true;
			}
			double ms = (Stopwatch.GetTimestamp() - now) * 1000.0 / Stopwatch.Frequency;
			_sampleMsMax = Math.Max(_sampleMsMax, ms);
			_sampleMsSum += ms;
			_samples++;
			if (report.Ready)
			{
				_idleMsSum += ms;
				_idleSamples++;
			}
			if (_logAt != 0)
			{
				// The load's log line, outside the sampler's own measure: it is written once per load.
				LogLoad(_logAt);
				_logAt = 0;
			}
			if (Waits.Count > 0)
			{
				Release(report);
			}
			if (changed)
			{
				Raise();
			}
		}
		catch (Exception ex)
		{
			_broken = true;
			StudioLog.Error(Part, "ready state not sampled: it stays as last published until Studio restarts", ex);
		}
	}

	// Studio's view keeper renders on its own thread: Changed is posted to the UI thread's context, once per pending batch.
	private static SynchronizationContext? _ui;

	private static int _raisePosted;

	private static void Raise()
	{
		if (Environment.CurrentManagedThreadId != UiThread && _ui != null)
		{
			if (Interlocked.Exchange(ref _raisePosted, 1) == 0)
			{
				_ui.Post(_ => RaiseOnUi(), null);
			}
			return;
		}
		RaiseNow();
	}

	private static void RaiseOnUi()
	{
		Volatile.Write(ref _raisePosted, 0);
		RaiseNow();
	}

	private static void RaiseNow()
	{
		Action? handlers = Changed;
		if (handlers == null)
		{
			return;
		}
		foreach (Action handler in handlers.GetInvocationList())
		{
			try
			{
				handler();
			}
			catch (Exception ex)
			{
				StudioLog.Error(Part, "a ReadyState.Changed handler failed", ex);
			}
		}
	}

	// The session's renderer and the getters of its private counters, once per session.
	private static void Resolve()
	{
		StudioSession? session = _window?.Session;
		if (session == null)
		{
			return;
		}
		_session = session;
		_main = session._renderer;
		_streamerOf = s => ((StudioSession)s)._streamer;
		_doorVisualsPending = s => ((StudioSession)s)._doorVisualsPending;
		_doorSurfaces = session._doorSurfaces;
		_effectsPending = s => EffectsPending((StudioSession)s);
		if (_main == null || _streamerOf == null || _doorVisualsPending == null || _doorSurfaces == null || _effectsPending == null)
		{
			StudioLog.Warn(Part, $"StudioSession: renderer {_main != null}, streamer {_streamerOf != null}, entity visuals {_doorVisualsPending != null}, entity meshes {_doorSurfaces != null}, effects {_effectsPending != null}: the missing layers stay at zero");
		}
	}

	private static void Count(D3DRenderer r)
	{
		Array.Clear(Remaining);
		Array.Clear(Natural);
		if (_session == null || _streamerOf?.Invoke(_session) is not NeighborhoodStreamer streamer)
		{
			Remaining[GameIndex] = 1;
			return;
		}
		long lap = Stopwatch.GetTimestamp();
		StreamingMetrics m = MetricsOf(streamer);
		Remaining[Sectors] = m.PendingSectors;
		Natural[Sectors] = m.DesiredSectors;
		int meshes = m.PendingMeshes + m.DeferredMeshes + r.PendingWorldUploads;
		Remaining[Meshes] = meshes == 0 && m.PendingSectors == 0 ? m.ActiveWorkers : meshes;
		Natural[Meshes] = m.CachedMeshes + m.PendingMeshes + m.DeferredMeshes;
		Lap(0, ref lap);
		(Remaining[Materials], Remaining[Textures], Remaining[Decals]) = r.ReadyMaterialCounts();
		Lap(1, ref lap);
		// The entity meshes (up to 600 tasks) are walked again only while some load, or when their number changed.
		if (_doorSurfaces != null && (_doorSurfacesLoading > 0 || _doorSurfaces.Count != _doorSurfacesSeen))
		{
			_doorSurfacesSeen = _doorSurfaces.Count;
			_doorSurfacesLoading = 0;
			foreach (Task<MeshAsset?> task in _doorSurfaces.Values)
			{
				_doorSurfacesLoading += task.IsCompleted ? 0 : 1;
			}
		}
		Remaining[Entities] = (_doorVisualsPending?.Invoke(_session) ?? 0) + _doorSurfacesLoading;
		Remaining[Vfx] = r.ReadyParticleMeshes() + (_effectsPending?.Invoke(_session) ?? 0);
		Lap(2, ref lap);
		Remaining[SectorIndexLayer] = (IndexPending?.Count ?? 0) + (IndexRunning?.Invoke() ?? 0);
		bool reading = FogFeed.Busy;
		Remaining[SectorReads] = reading ? 1 : 0;
		Remaining[FogVolumes] = FogFeedState.Enabled ? (FogBusy?.Invoke() ?? 0) + (FogDropped?.Invoke() ?? 0) + (FogResult?.Invoke() != null ? 1 : 0) : 0;
		Remaining[InteriorVolumes] = (InteriorTesting?.Invoke() ?? 0) + (InteriorDropped?.Invoke() ?? 0) + (InteriorResult?.Invoke() != null ? 1 : 0);
		Remaining[LightChannelsLayer] = (LightScanning?.Invoke() ?? 0) + (LightDropped?.Invoke() ?? 0);
		// ConcurrentDictionary.Count takes every lock of the table; IsEmpty does not when it is empty.
		Remaining[EmissiveCensus] = EmissiveLights.Active && CensusPending is { IsEmpty: false } census ? census.Count : 0;
		Remaining[GameGrade] = reading && D3DRenderer.GameRender && GradeState.On && !GradeState.Texels.ContainsKey(GradeState.BaseLut) ? 1 : 0;
		Remaining[ReflectionProbesLayer] = r.ReadyProbes(reading) + (D3DRenderer.ReflectionProbes ? ProbeTesting?.Invoke() ?? 0 : 0);
		Remaining[SunShadow] = r.ReadySun();
		(Remaining[SkyOcclusionLayer], Natural[SkyOcclusionLayer]) = r.ReadySky();
		Remaining[LightShadows] = r.ReadyShadows();
		Remaining[GiLayer] = r.ReadyGlobalIllumination();
		Lap(3, ref lap);
	}

	// NeighborhoodStreamer.Metrics walks the desired sectors and the wanted meshes again at each streamer tick (every
	// frame): 0.38 to 0.46 ms a frame at the City Hall and in Japantown. It is read again only when something it counts
	// from moved: the revision, the desired set's generation, the sectors, errors, jobs, pending and wanted meshes, the
	// mesh cache.
	private static StreamingMetrics? _metrics;

	private static (long, long, int, int, int, int, int, int) _metricsKey;

	private static StreamingMetrics MetricsOf(NeighborhoodStreamer streamer)
	{
		(long generation, int work, int pending, int wanted, int cached) = streamer.ChangeKey;
		var key = (streamer.Revision, generation, streamer.Sectors.Count, streamer.Errors.Count, work, pending, wanted, cached);
		if (_metrics == null || key != _metricsKey)
		{
			_metrics = streamer.Metrics;
			_metricsKey = key;
		}
		return _metrics;
	}

	// Trace mode only: the sampler's time by part (streamer metrics, materials, entities and effects, Studio's feeds).
	private static readonly double[] PartMs = new double[4];

	private static void Lap(int part, ref long lap)
	{
		if (!Trace)
		{
			return;
		}
		long now = Stopwatch.GetTimestamp();
		PartMs[part] += (now - lap) * 1000.0 / Stopwatch.Frequency;
		lap = now;
	}

	// UI thread: a new frame when a count changed (true then); the load's timeline and its log line.
	private static bool Publish(long now)
	{
		bool changed = false, busy = false;
		for (int i = 0; i < Ids.Length; i++)
		{
			int left = Remaining[i];
			if (left > 0)
			{
				busy = true;
				Highest[i] = Math.Max(Highest[i], left);
				SeenBusy[i] = true;
				DoneAt[i] = 0;
			}
			else
			{
				if (Highest[i] != 0 && DoneAt[i] == 0)
				{
					DoneAt[i] = now;
				}
				Highest[i] = 0;
			}
			int total = Natural[i] > 0 ? Math.Max(Natural[i], left) : Highest[i];
			if (left != Published[i] || (left > 0 && total != PublishedTotal[i]))
			{
				changed = true;
			}
		}
		Frame last = Volatile.Read(ref _frame);
		if (busy && _loadLogged)
		{
			// A new load starts: the timeline restarts.
			_loadLogged = false;
			_loadStarted = now;
			for (int i = 0; i < Ids.Length; i++)
			{
				SeenBusy[i] = Remaining[i] > 0;
				DoneAt[i] = 0;
			}
			_sampleMsMax = _sampleMsSum = _idleMsSum = 0;
			_samples = _idleSamples = 0;
			Array.Clear(PartMs);
		}
		bool republish = changed || (busy && last.QuietSince != 0) || (!busy && last.QuietSince == 0);
		if (republish)
		{
			var pending = new List<ReadyLayer>();
			for (int i = 0; i < Ids.Length; i++)
			{
				int total = Natural[i] > 0 ? Math.Max(Natural[i], Remaining[i]) : Highest[i];
				Published[i] = Remaining[i];
				PublishedTotal[i] = total;
				if (Remaining[i] > 0)
				{
					pending.Add(new ReadyLayer(Ids[i], Remaining[i], total));
				}
			}
			long previous = last.QuietSince != 0 && now - last.QuietSince >= SettleTicks ? last.QuietSince + SettleTicks : last.Busy.CompletedAtTicks;
			long quiet = busy ? 0 : last.QuietSince != 0 ? last.QuietSince : now;
			Volatile.Write(ref _frame, new Frame(pending.ToArray(), quiet, previous));
			if (Trace)
			{
				StudioLog.Info(Part, $"trace +{(now - _loadStarted) * 1000 / Stopwatch.Frequency} ms: {(pending.Count == 0 ? "all at zero" : string.Join(", ", pending.Select(l => $"{l.Id} {l.Remaining}/{l.Total}")))}");
			}
		}
		Frame frame = Volatile.Read(ref _frame);
		if (!_loadLogged && frame.QuietSince != 0 && now - frame.QuietSince >= SettleTicks)
		{
			_loadLogged = true;
			_logAt = frame.QuietSince + SettleTicks;
		}
		return republish;
	}

	private static void LogLoad(long readyAt)
	{
		double Ms(long t) => Math.Round((t - _loadStarted) * 1000.0 / Stopwatch.Frequency);
		var layers = Enumerable.Range(0, Ids.Length).Where(i => SeenBusy[i] && DoneAt[i] != 0).OrderBy(i => DoneAt[i]).ToArray();
		var text = new StringBuilder($"scene ready {Ms(readyAt)} ms after the load started; each layer at zero from:");
		var json = new JsonArray();
		foreach (int i in layers)
		{
			text.Append($" {Ids[i]} {Ms(DoneAt[i])}");
			json.Add(new JsonObject { ["id"] = Ids[i], ["done_ms"] = Ms(DoneAt[i]) });
		}
		double mean = _samples == 0 ? 0 : _sampleMsSum / _samples;
		text.Append($"; sampler {mean:F4} ms mean, {_sampleMsMax:F4} ms max over {_samples} frames");
		var load = new JsonObject
		{
			["ready_ms"] = Ms(readyAt),
			["layers"] = json,
			["sampler_mean_ms"] = Math.Round(mean, 4),
			["sampler_max_ms"] = Math.Round(_sampleMsMax, 4),
			["at_ticks"] = readyAt,
		};
		if (Trace && _samples > 0)
		{
			text.Append($"; by part (ms per frame): metrics {PartMs[0] / _samples:F4}, materials {PartMs[1] / _samples:F4}, entities and effects {PartMs[2] / _samples:F4}, feeds {PartMs[3] / _samples:F4}");
			// Snapshot's own cost after warm-up: 10 000 calls, their time and the bytes they allocated.
			const int Calls = 10000;
			for (int k = 0; k < Calls; k++)
			{
				Snapshot();
			}
			long bytes = GC.GetAllocatedBytesForCurrentThread(), started = Stopwatch.GetTimestamp();
			for (int k = 0; k < Calls; k++)
			{
				Snapshot();
			}
			double snapshotUs = (Stopwatch.GetTimestamp() - started) * 1e6 / Stopwatch.Frequency / Calls;
			bytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
			text.Append($"; Snapshot {snapshotUs:F3} us, {bytes} bytes over {Calls} calls");
			load["snapshot_us"] = Math.Round(snapshotUs, 3);
			load["snapshot_bytes"] = bytes;
		}
		StudioLog.Info(Part, text.ToString());
		Volatile.Write(ref _lastLoad, load);
	}

	// The MCP shape of a report.
	internal static JsonObject ToJson(ReadyReport report)
	{
		double ago = MillisecondsSince(report.CompletedAtTicks);
		var json = new JsonObject
		{
			["ready"] = report.Ready,
			["pending"] = new JsonArray(report.Pending.Select(l => (JsonNode?)new JsonObject { ["id"] = l.Id, ["remaining"] = l.Remaining, ["total"] = l.Total }).ToArray()),
			["completed_ms_ago"] = double.IsNaN(ago) ? null : (JsonNode?)Math.Round(ago),
		};
		if (Volatile.Read(ref _lastLoad) is { } load)
		{
			JsonObject copy = (JsonObject)load.DeepClone();
			copy["ended_ms_ago"] = Math.Round(MillisecondsSince((long)copy["at_ticks"]!));
			int idle = _idleSamples;
			copy["idle_sampler_mean_ms"] = idle == 0 ? null : (JsonNode?)Math.Round(_idleMsSum / idle, 4);
			copy["idle_frames"] = idle;
			copy.Remove("at_ticks");
			json["last_load"] = copy;
		}
		return json;
	}

	// UI thread. Completes with the first report that is Ready and sampled WaitFrames frames after the call, or with
	// the report at the timeout. No loop: the sampler completes it, a one-shot timer ends it.
	internal static Task<ReadyReport> WaitAsync(int timeoutMs)
	{
		var done = new TaskCompletionSource<ReadyReport>(TaskCreationOptions.RunContinuationsAsynchronously);
		Waits.Add((_serial + WaitFrames, done));
		if (timeoutMs >= 0)
		{
			var timeout = new CancellationTokenSource(timeoutMs);
			timeout.Token.Register(() => done.TrySetResult(Snapshot()));
			done.Task.ContinueWith(_ => timeout.Dispose(), TaskScheduler.Default);
		}
		return done.Task;
	}

	// From the sampler: completes the waits whose frames have come and whose report is Ready, drops the finished ones.
	private static void Release(ReadyReport report)
	{
		for (int i = Waits.Count - 1; i >= 0; i--)
		{
			var (serial, done) = Waits[i];
			if (done.Task.IsCompleted || (_serial >= serial && report.Ready && done.TrySetResult(report)))
			{
				Waits.RemoveAt(i);
			}
		}
	}

	internal static int TimeoutOf(JsonElement request) =>
		request.ValueKind == JsonValueKind.Object && request.TryGetProperty("timeout_ms", out JsonElement t) && t.TryGetInt32(out int ms) ? Math.Clamp(ms, 0, MaxWaitMs) : 30000;

	// Under the 60 s after which Studio's MCP server gives up on a call.
	private const int MaxWaitMs = 50000;

	internal static JsonObject WaitAnswer(ReadyReport report, double waitedMs)
	{
		JsonObject json = ToJson(report);
		json["timed_out"] = !report.Ready;
		json["waited_ms"] = Math.Round(waitedMs);
		return json;
	}

	// The answer WaitFirst computed for the command it runs next (Apply takes it).
	private static JsonObject? _waited;

	[ThreadStatic]
	private static bool _rerun;

	// Called first in Automation.Execute(command), on the UI thread: null lets Execute go on. For an
	// api.view with wait_ready, a task that waits for Ready (or the timeout), then runs the command
	// through Execute and gives its result: the reply's "ready" then holds the wait's answer.
	internal static Task<object>? WaitFirst(Automation automation, JsonElement command)
	{
		try
		{
			if (_rerun || command.ValueKind != JsonValueKind.Object || !command.TryGetProperty("op", out JsonElement op) || op.ValueKind != JsonValueKind.String
				|| op.GetString() != "api.view" || !command.TryGetProperty("wait_ready", out JsonElement request))
			{
				return null;
			}
			return Wait(automation, command.Clone(), TimeoutOf(request));
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "wait_ready not waited: the command runs at once", ex);
			return null;
		}
	}

	private static async Task<object> Wait(Automation automation, JsonElement command, int timeoutMs)
	{
		var watch = Stopwatch.StartNew();
		// A hidden window pauses its frames, and with no frame nothing finishes loading: hold it awake while waiting.
		IDisposable? awake = null;
		try
		{
			awake = NCWE.Studio.FramePacer.Hold("wait_ready");
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "wait_ready could not hold frames awake: a hidden window may not load", ex);
		}
		ReadyReport report;
		try
		{
			report = await WaitAsync(timeoutMs);
		}
		finally
		{
			awake?.Dispose();
		}
		Volatile.Write(ref _waited, WaitAnswer(report, watch.Elapsed.TotalMilliseconds));
		Task<object> run;
		_rerun = true;
		try
		{
			run = automation.Execute(command);
		}
		finally
		{
			_rerun = false;
		}
		return await run;
	}

	// For RenderSettings.Apply: the answer of wait_ready. WaitFirst's when it ran; without the hook, the
	// state as it is (Apply runs on the UI thread, and a wait there would stop the frames the scene loads with).
	internal static JsonObject Answer(JsonElement request)
	{
		if (Interlocked.Exchange(ref _waited, null) is { } waited)
		{
			return waited;
		}
		JsonObject now = WaitAnswer(Snapshot(), 0);
		now["note"] = "not waited: Automation.Execute has no WaitFirst hook in this build";
		StudioLog.Warn(Part, "wait_ready answered at once: the WaitFirst hook is not in this build");
		return now;
	}

	// The effect resources read once: Studio reads an effect again each time it comes back into its 250 ms scan. An
	// effect beyond its own hide distance (known only once read) is dropped by the next scan and created again by
	// the one after, so a few effects are re-read every 500 ms for as long as the camera stays: that re-read is not
	// a load. UI thread only.
	private static readonly HashSet<string> EffectsRead = new(StringComparer.OrdinalIgnoreCase);

	// For each effect of the session: 1 while a wanted effect without a playback (waiting) has its resource read for
	// the first time.
	private static int EffectLoading(string resource, Task load, bool waiting)
	{
		if (load.IsCompleted)
		{
			EffectsRead.Add(resource);
			return 0;
		}
		return waiting && !EffectsRead.Contains(resource) ? 1 : 0;
	}

	// StudioSession._effects: the effects wanted, not failed, without a playback yet, whose resource is read for the
	// first time. The values' struct enumerator: no allocation.
	private static int EffectsPending(StudioSession session)
	{
		int count = 0;
		foreach (StudioSession.PlayingEffect item in session._effects.Values)
		{
			count += EffectLoading(item.Resource, item.Load, item.Playback == null && !item.Failed && item.Wanted);
		}
		return count;
	}
}
