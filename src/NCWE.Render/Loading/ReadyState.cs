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

namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	// For ReadyState: the mesh surfaces loading or wanted without an entry, the textures queued, in flight or
	// reloading, the decal materials in flight.
	internal (int Materials, int Textures, int Decals) ReadyMaterialCounts()
	{
		// The pump starts a wanted surface as soon as fewer than MaxSurfaceLoads are in flight: none in flight means none
		// is waiting, and the list is walked only while surfaces load.
		int waiting = 0;
		if (_surfaceLoads > 0)
		{
			foreach (var (mesh, _) in _cullWanted)
			{
				waiting += _surfaceEntries.ContainsKey(mesh) ? 0 : 1;
			}
		}
		return (_surfaceLoads + waiting, _textureQueue.Count + _textureLoads + _reloading.Count, _decalLoads);
	}

	internal int ReadyParticleMeshes()
	{
		int loading = 0;
		foreach (ParticleMesh mesh in _particleMeshes.Values)
		{
			loading += mesh.Loading ? 1 : 0;
		}
		return loading;
	}

	// The chosen probes with their data and not shown yet, the relight in flight, and the chosen probes whose data is
	// still to be read while the read chain runs.
	internal int ReadyProbes(bool reading)
	{
		if (!ReflectionProbes || _probeBroken || GameWorldOff)
		{
			return 0;
		}
		int withData = 0, unread = 0;
		foreach (ReflectionProbeState.Chosen c in ReflectionProbeState.Current)
		{
			if (ReflectionProbeState.DataOf(c.Probe.Data) != null)
			{
				withData++;
			}
			else
			{
				unread++;
			}
		}
		int left = Math.Max(0, withData - ProbesShown);
		return left + (left == 0 && (_probeBuild != null || ProbesStale > 0 || _maskFlight != null || _maskJob != null) ? 1 : 0) + (reading ? unread : 0);
	}

	internal int ReadySun() => SunActive && (!_sunValid || _sunPartial || _sunWorld != ShadowStamp) ? 1 : 0;

	internal (int Left, int Total) ReadySky()
	{
		if (!SkyActive)
		{
			return (0, 0);
		}
		if (_skyNext >= 0)
		{
			return (SkyMaps - _skyNext, SkyMaps);
		}
		return (!_skyValid || _skyWorld != WorldStamp ? SkyMaps : 0, SkyMaps);
	}

	internal int ReadyShadows()
	{
		if (!Shadows || _shadowBroken)
		{
			return 0;
		}
		int left = 0;
		foreach (ShadowSlot s in _shadowSlots)
		{
			left += s.Frame == _shadowFrame && (s.Drawn == 0 || s.Partial || s.World != ShadowStamp) ? 1 : 0;
		}
		return left;
	}
}
