// SPDX-License-Identifier: GPL-3.0-only
// The game's fog volumes (worldStaticFogVolumeNode) in the 3D view.
// Studio lists these nodes as placements but reads none of their values and draws nothing.
// FogFeed reads the fog nodes of each sector near the camera once (in the background, from the game
// archives, after streaming settles, kept on disk by FogDiskCache), and
// every frame hands the renderer the boxes near the camera. D3DRenderer.DrawFogVolumes draws each
// box after the decals: the view ray is cut by the box and by the scene's depth, and the fog's
// density is integrated along it.
// A fog node's box is the cube from -.5 to +.5 scaled by its placement (read in the game, 2.5: worldStaticFogVolumeNodeInstance
// scales a box of half a metre each way; the node has no size field).
// The project's rooms have their own (InteriorSettings.Air): clear air there takes the place of the street's fog, as in the game.
using System;
using System.Threading;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using NCWE.Core;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using WolvenKit.RED4.Archive.CR2W;
using WolvenKit.RED4.Types;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;
using Quaternion = System.Numerics.Quaternion;
using NCWE.Render;
using NCWE.Formats;
using NCWE.Studio.Session;

namespace NCWE.Studio;

internal static class FogFeed
{
	public const float Reach = 400f;

	private const string Part = "fog";

	// One fog placement of a sector, read from its snapshot once.
	private readonly record struct FogPlacement(int Node, Vector3 Position, Quaternion Rotation, Vector3 Half, string Id, PlacementTransform Transform);

	// The fog placements of each resident sector, indexed once per snapshot.
	private static readonly ConditionalWeakTable<SectorSnapshot, FogPlacement[]> Placements = new();

	// The values of each fog node, read once per sector from the game archives.
	private static readonly ConcurrentDictionary<(ulong Sector, int Node), FogParams> Params = new();

	private static readonly ConcurrentDictionary<ulong, bool> Requested = new();

	// Sector reads run one after another: the archive index failed when read from several threads.
	private static Task _reads = Task.CompletedTask;

	private static readonly object ReadsGate = new object();

	private static long _lastTick;

	private static int _lastCount = -1;

	private static (Vector3, int, int, int, int, int, int, bool, bool, bool, int) _lastKey;

	// Sectors indexed by FogOf since the last Update, for the timing line.
	private static int _indexed;

	// The fog boxes within reach, gathered on the thread pool from a copy of the resident sectors: one
	// pass at a time; a finished pass that differs from the last one is published here, and the next
	// Update hands it to the renderer on the UI thread.
	internal static FogBox[]? _fogResult;

	private static FogBox[] _fogPublished = Array.Empty<FogBox>();

	internal static int _fogBusy;

	internal static int _fogDropped;

	// When FogOf last indexed a new sector: sector reads wait until streaming has been quiet this long.
	private static long _lastIndexedTick;

	private const int QuietMs = 1500;
	// Called by StudioSession.UpdatePreviewLights every frame; works five times a second, from the session's renderer,
	// document, index and camera.
	public static void Update(StudioSession session)
	{
		StudioEvents.Install(session);
		try
		{
			long now = Environment.TickCount64;
			if (now - _lastTick < 200)
			{
				return;
			}
			_lastTick = now;
			long started = System.Diagnostics.Stopwatch.GetTimestamp();
			int gc0 = GC.CollectionCount(0), gc1 = GC.CollectionCount(1), gc2 = GC.CollectionCount(2);
			_indexed = 0;
			if (session._renderer is not D3DRenderer renderer
				|| session.Document is not EditorDocument document)
			{
				StudioLog.Warn(Part, "StudioSession has no _renderer or Document: fog volumes off");
				return;
			}
			object? index = session.Index;
			// D3 hooks R2 and R3: the index for full light reads, and the project lights for the preview.
			LightNodeState.Index = index;
			LightNodeState.GameDirectory = (index as GameArchiveIndex)?.GameDirectory;
			LightNodeFeed.UpdateProjectLights(session, document);
			// Assets mode: streaming parked, no fog boxes, no sector reads.
			AssetsMode.Tick(session, document);
			if (D3DRenderer.GameWorldOff)
			{
				renderer.SetFogBoxes(Array.Empty<FogBox>());
				return;
			}
			SceneCamera camera = session.Camera;
			if (camera?.Eye is not Vector3 eyeView)
			{
				StudioLog.Warn(Part, "StudioSession.Camera.Eye not found: fog volumes off");
				return;
			}
			Vector3 eye = Coordinates.ViewToGame(eyeView);
			// The probe coverage view keeps its own key: it follows the project's probes and a drag too.
			ReflectionProbeFeed.UpdateCoverage(session, document, index, eye);
			if (Interlocked.Exchange(ref _fogResult, null) is { } gathered && FogFeedState.Enabled)
			{
				renderer.SetFogBoxes(gathered);
				LogDensest(gathered);
			}
			// Nothing to redo: the same camera to the metre, the same sectors, nothing newly indexed,
			// no fog value read since, and the same switches (C1).
			// The project's change set too: a game volume moved by the gizmo moves its fog and channel volume.
			var key = (Vector3.Round(eye), document.ResidentSectors.Count, SectorIndex.Version, Params.Count, InteriorFeed.KnownVolumes, Volatile.Read(ref _feedVersion), LightNodeState.Known, FogFeedState.Enabled, renderer.LightsOnly, D3DRenderer.ReflectionProbes, RuntimeHelpers.GetHashCode(document.Project.Changes.Modified) ^ document.Project.Changes.Elements.GetHashCode());
			if (key.Equals(_lastKey))
			{
				return;
			}
			_lastKey = key;
			FogFeedState.LastDocument = new WeakReference<EditorDocument>(document);
			// New sectors are indexed by the worker (SectorIndex.cs), never here.
			SectorIndex.Want(document.ResidentSectors.Values);
			FogFeedState.LastEye = eye;
			InteriorFeed.Update(document, index, eye);
			// The game's reflection probes near the camera (ReflectionProbes.cs), when switched on.
			ReflectionProbeFeed.Update(document, index, eye);
			// The game volumes layer (GameVolumes.cs), when switched on.
			GameVolumes.Update(document, index, eye);
			double interiorMs = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
			// The game render lights by day too (GameRender.cs): its lights need their nodes then.
			if (renderer.GatherLights)
			{
				LightNodeFeed.Update(document, index, eye);
			}
			double lightsMs = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds - interiorMs;
			if (!FogFeedState.Enabled)
			{
				renderer.SetFogBoxes(Array.Empty<FogBox>());
				_fogPublished = Array.Empty<FogBox>();
				return;
			}
			Gather(document.ResidentSectors.Values.ToArray(), document.Project.Changes.Modified, document.Project.Changes.Elements, index, eye);
			double ms = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
			if (ms > 4)
			{
				(ms < 16 ? (Action<string, string>)StudioLog.Debug : StudioLog.Warn)(Part, $"update took {ms:F1} ms on the UI thread (interior {interiorMs:F1}, lights {lightsMs:F1}, fog {ms - interiorMs - lightsMs:F1}; garbage collections gen0 {GC.CollectionCount(0) - gc0}, gen1 {GC.CollectionCount(1) - gc1}, gen2 {GC.CollectionCount(2) - gc2}): {_indexed} sector(s) indexed, {document.ResidentSectors.Count} resident");
			}
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "fog volume update failed", ex);
		}
	}

	// UI thread: starts a gathering pass on the thread pool, or marks one for later when a pass runs.
	// The pass reads only the copied sector list, the fog placements index and Params (concurrent).
	private static void Gather(SectorSnapshot[] resident, System.Collections.Immutable.ImmutableDictionary<string, PlacementEdit> edits,
		System.Collections.Immutable.ImmutableDictionary<string, AuthoredElement> elements, object? index, Vector3 eye)
	{
		if (Interlocked.CompareExchange(ref _fogBusy, 1, 0) != 0)
		{
			Volatile.Write(ref _fogDropped, 1);
			return;
		}
		System.Threading.Tasks.Task.Run(() =>
		{
			long started = System.Diagnostics.Stopwatch.GetTimestamp();
			try
			{
				var near = resident
					.Where(SectorIndex.Ready)
					.SelectMany(sector => FogOf(sector).Select(p => (sector.Resource, p: Edited(p, edits))).Where(e => e.p != null).Select(e => (e.Resource, p: e.p!.Value)))
					.Where(e => Vector3.Distance(e.p.Position, eye) - e.p.Half.Length() <= Reach)
					.ToArray();
				// Only the sectors whose fog is within reach are read, each once.
				Array.ForEach(near.Where(e => !Params.ContainsKey((e.Resource.Hash, e.p.Node))).Select(e => e.Resource).DistinctBy(r => r.Hash).ToArray(),
					sector => Load(index, sector));
				FogBox[] boxes = near
					.Select(e => (e.Resource.Hash, e.p))
					.Select(e => Params.TryGetValue((e.Hash, e.p.Node), out FogParams? values) && values.Visible
						? new FogBox(e.p.Position, e.p.Rotation, e.p.Half, values) : (FogBox?)null)
					.OfType<FogBox>()
					.Concat(elements.Values.Select(RoomAir).OfType<FogBox>().Where(b => Vector3.Distance(b.Position, eye) - b.HalfExtents.Length() <= Reach))
					.ToArray();
				if (!boxes.AsSpan().SequenceEqual(_fogPublished))
				{
					_fogPublished = boxes;
					Volatile.Write(ref _fogResult, boxes);
					FeedChanged();
				}
				double ms = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
				if (ms > 16)
				{
					StudioLog.Debug(Part, $"fog gathering took {ms:F1} ms off the UI thread: {resident.Length} resident, {boxes.Length} box(es)");
				}
			}
			catch (Exception ex)
			{
				StudioLog.Error(Part, "fog gathering failed", ex);
			}
			finally
			{
				Volatile.Write(ref _fogBusy, 0);
				if (Interlocked.Exchange(ref _fogDropped, 0) == 1)
				{
					FeedChanged();
				}
			}
		});
	}

	// The air of a room of the project, as the export writes it (InteriorNodes.Fog); null for anything else.
	private static FogBox? RoomAir(AuthoredElement element)
	{
		if (element.Properties.Interior is not { Air: true } room)
		{
			return null;
		}
		Vector3 size = Vector3.Abs(element.Transform.Scale);
		return new FogBox(element.Transform.Position + Vector3.Transform(Vector3.UnitZ, element.Transform.Rotation) * (size.Z / 2f), element.Transform.Rotation, size / 2f,
			new FogParams(Vector3.One, room.FogDensity, true, 0f, 0f, 1f, true, -1f, true, 8));
	}

	// The placement where the project's edit puts it (GameVolumeEdit.cs), null when deleted.
	private static FogPlacement? Edited(FogPlacement p, System.Collections.Immutable.ImmutableDictionary<string, PlacementEdit> edits)
	{
		if (!edits.ContainsKey(p.Id))
		{
			return p;
		}
		return GameVolumeEdit.Effective(edits, p.Id, p.Transform) is { } t ? p with { Position = t.Position, Rotation = t.Rotation, Half = Vector3.Abs(t.Scale) / 2f, Transform = t } : null;
	}

	private static void LogDensest(FogBox[] boxes)
	{
		if (boxes.Length == _lastCount)
		{
			return;
		}
		_lastCount = boxes.Length;
		StudioLog.Debug(Part, $"{boxes.Length} fog volumes within {Reach} m, {Params.Count} fog nodes read; densest: "
			+ string.Join("; ", boxes.OrderByDescending(b => b.Params.Absolute ? b.Params.DensityFactor : b.Params.DensityFactor * 0.001f).Take(5)
				.Select(b => $"({b.Position.X:F0}, {b.Position.Y:F0}, {b.Position.Z:F0}) half {b.HalfExtents.X:F0}x{b.HalfExtents.Y:F0}x{b.HalfExtents.Z:F0} density {b.Params.DensityFactor:G3}{(b.Params.Absolute ? "" : " rel")} falloff {b.Params.DensityFalloff:G3} colour {b.Params.Color.X:F2},{b.Params.Color.Y:F2},{b.Params.Color.Z:F2}")));
	}

	// For the indexing worker (SectorIndex.cs).
	internal static void IndexSector(SectorSnapshot sector) => FogOf(sector);

	// A sector's fog placements, indexed on its first call.
	private static FogPlacement[] FogOf(SectorSnapshot sector)
	{
		return Placements.GetValue(sector, s =>
		{
			Interlocked.Increment(ref _indexed);
			_lastIndexedTick = Environment.TickCount64;
			return s.Placements
				.Where(p => p.Source.NodeType == "worldStaticFogVolumeNode")
				.Select(p => new FogPlacement(p.Source.NodeIndex, p.Transform.Position, p.Transform.Rotation, Vector3.Abs(p.Transform.Scale) / 2f, p.Id, p.Transform))
				.ToArray();
		});
	}

	// Reads the fog nodes of a sector once: from the disk cache, else off the UI thread from the
	// archives, once streaming has been quiet QuietMs, at below-normal priority.
	// index: NCWE.Formats.GameArchiveIndex.
	private static void Load(object? index, ResourceIdentity sector)
	{
		if (!Requested.TryAdd(sector.Hash, true))
		{
			return;
		}
		if (index == null)
		{
			StudioLog.Warn(Part, $"no game index open: fog values of {sector.Path} not read");
			Requested.TryRemove(sector.Hash, out _);
			return;
		}
		lock (ReadsGate)
		{
		// First the disk cache (opened off the UI thread: its first use reads a file and the game's
		// version); a sector it lacks waits for quiet streaming, then is parsed.
		_reads = _reads
			.ContinueWith(_ => FromCache(index, sector) ? Task.FromResult(true)
				: Task.Delay((int)Math.Clamp(QuietMs - (Environment.TickCount64 - _lastIndexedTick), 0, QuietMs)).ContinueWith(_ => false, TaskScheduler.Default), TaskScheduler.Default)
			.Unwrap()
			.ContinueWith(cachedTask =>
		{
			if (cachedTask.Result)
			{
				return;
			}
			long started = System.Diagnostics.Stopwatch.GetTimestamp();
			var thread = System.Threading.Thread.CurrentThread;
			var priority = thread.Priority;
			thread.Priority = System.Threading.ThreadPriority.BelowNormal;
			try
			{
				if (((GameArchiveIndex)index).ReadBytes(sector.Path) is not byte[] bytes)
				{
					StudioLog.Warn(Part, $"{sector.Path}: not in the archives");
					return;
				}
				// Read as Studio reads sectors (NCWE.Formats.CrowdProfiles.ReadSector): a default value
				// WolvenKit does not know (audioAmbientAreaNotifier.Settings) is not an error.
				using var input = new System.IO.MemoryStream(bytes);
				using var reader = new WolvenKit.RED4.Archive.IO.CR2WReader(input);
				reader.ParsingError += SectorReading.Tolerate;
				if (reader.ReadFile(out CR2WFile? file) != WolvenKit.RED4.Archive.IO.EFileReadErrorCodes.NoError || file?.RootChunk is not worldStreamingSector streaming)
				{
					StudioLog.Warn(Part, $"{sector.Path}: not readable as a streaming sector");
					return;
				}
				FogDiskCache.Entry[] entries = streaming.Nodes
					.Select((handle, i) => (node: handle.Chunk as worldStaticFogVolumeNode, i))
					.Where(e => e.node != null)
					.Select(e => new FogDiskCache.Entry(e.i, new FogParams(
						new Vector3(Lin(e.node!.Color.Red), Lin(e.node.Color.Green), Lin(e.node.Color.Blue)),
						Math.Max(Finite(e.node.DensityFactor, 0f), 0f), e.node.Absolute, Finite(e.node.DensityFalloff, 0f),
						Math.Clamp(Finite(e.node.BlendFalloff, 0f), 0f, 1f), Math.Max(Finite(e.node.AmbientScale, 1f), 0f),
						e.node.IsVisibleInGame, Finite(e.node.Absorption, -1f), e.node.ApplyHeightFalloff, e.node.Priority)))
					.ToArray();
				Array.ForEach(entries, e => Params[(sector.Hash, e.Node)] = e.Params);
				FogDiskCache.Put(index, sector.Hash, entries);
				int count = entries.Length;
				StudioLog.Debug(Part, $"{sector.Path}: {count} fog nodes read, {bytes.Length / 1024} KB in {System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms");
			}
			catch (Exception ex)
			{
				StudioLog.Error(Part, $"{sector.Path}: fog nodes not read", ex);
			}
			finally
			{
				thread.Priority = priority;
			}
		}, TaskScheduler.Default);
		}
	}

	private static bool FromCache(object index, ResourceIdentity sector)
	{
		try
		{
			if (FogDiskCache.Get(index, sector.Hash) is not { } cached)
			{
				return false;
			}
			Array.ForEach(cached, e => Params[(sector.Hash, e.Node)] = e.Params);
			return true;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, $"{sector.Path}: fog cache not read", ex);
			return false;
		}
	}

	// Another reader of the archives (InteriorFeed) runs on the same chain: the archive index is read
	// by one thread at a time. failure: the log line if work throws.
	// A read is queued or running (the still-frame gate keeps drawing until its result shows).
	internal static bool Busy => !_reads.IsCompleted;

	// Raised by a feed working off the UI thread (InteriorFeed, LightNodeFeed) when it has a result to
	// apply, or when it dropped a request while busy: either way the next pass must not be skipped.
	private static int _feedVersion;

	internal static void FeedChanged() => Interlocked.Increment(ref _feedVersion);

	// A fog node's values when read (GameVolumes.cs label data).
	internal static FogParams? TryParams(ulong sector, int node) => Params.TryGetValue((sector, node), out FogParams? p) ? p : null;

	internal static void QueueRead(Action work, string failure)
	{
		lock (ReadsGate)
		{
			_reads = _reads.ContinueWith(_ =>
			{
				try
				{
					work();
				}
				catch (Exception ex)
				{
					StudioLog.Error(Part, failure, ex);
				}
			}, TaskScheduler.Default);
		}
	}

	private static float Lin(byte b)
	{
		return MathF.Pow(b / 255f, 2.2f);
	}

	private static float Finite(float v, float fallback)
	{
		return float.IsFinite(v) ? v : fallback;
	}
}
