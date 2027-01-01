// SPDX-License-Identifier: GPL-3.0-only
// GPU time of the scene and of each game render pass.
// Studio's GpuSceneMilliseconds is only refreshed while its statistics are shown, so the renderer
// times its frames itself: timestamp queries in a ring of eight frames, read back without waiting
// (DoNotFlush) eight frames later: at four, a GPU-bound frame (the CPU runs up to three frames ahead) was often not done,
// its reading was dropped and the last one stood for many frames. GpuTimerReads and GpuTimerMisses count the frames
// read and dropped (frame_rate.gpu_timer_reads, gpu_timer_misses), so a measure takes only readings made after its switch. Sections: the whole scene (RenderScene,
// with the multisample resolve and the bloom since ), the fog volumes (DrawFogVolumes), the
// shadow cube drawn this frame (DrawPendingShadow), the bloom (DrawBloom) and the ambient occlusion
// (DrawAmbientOcclusion, frame_rate.ao_gpu_ms) and the GI pass and relight (DrawGlobalIllumination, frame_rate.gi_gpu_ms,
// gi_light_gpu_ms).
// A section not run in a frame counts 0. Only drawn scenes are timed: a kept frame has no scene.
// Read by view_settings (frame_rate.scene_gpu_ms, fog_gpu_ms, shadow_gpu_ms). Any error turns the
// timer off for the run and logs it.
using System;
using Vortice.Direct3D11;
using NCWE.Core;

namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	private enum GpuMark { SceneBegin, FogBegin, FogEnd, ShadowBegin, ShadowEnd, BloomBegin, BloomEnd, SunBegin, SunEnd, SkyBegin, SkyEnd, StageBegin, StageEnd, CopyBegin, CopyEnd, ProbeBegin, ProbeEnd, AoBegin, AoEnd, GiBegin, GiEnd, GiLightBegin, GiLightEnd, ProbeMaskBegin, ProbeMaskEnd, CoverageBegin, CoverageEnd, DepthBegin, DepthEnd, OpaqueBegin, OpaqueEnd, DecalsEnd, GlassBegin, GlassEnd, SceneEnd }

	private const int GpuRing = 8;

	private static readonly GpuMark[] OptionalMarks = { GpuMark.FogBegin, GpuMark.FogEnd, GpuMark.ShadowBegin, GpuMark.ShadowEnd, GpuMark.BloomBegin, GpuMark.BloomEnd, GpuMark.SunBegin, GpuMark.SunEnd, GpuMark.SkyBegin, GpuMark.SkyEnd, GpuMark.StageBegin, GpuMark.StageEnd, GpuMark.CopyBegin, GpuMark.CopyEnd, GpuMark.ProbeBegin, GpuMark.ProbeEnd, GpuMark.AoBegin, GpuMark.AoEnd, GpuMark.GiBegin, GpuMark.GiEnd, GpuMark.GiLightBegin, GpuMark.GiLightEnd, GpuMark.ProbeMaskBegin, GpuMark.ProbeMaskEnd, GpuMark.CoverageBegin, GpuMark.CoverageEnd, GpuMark.DepthBegin, GpuMark.DepthEnd, GpuMark.OpaqueBegin, GpuMark.OpaqueEnd, GpuMark.DecalsEnd, GpuMark.GlassBegin, GpuMark.GlassEnd };

	private const int GpuMarks = 35;

	private readonly ID3D11Query?[] _timerDisjoint = new ID3D11Query?[GpuRing];

	private readonly ID3D11Query?[] _timerStamps = new ID3D11Query?[GpuRing * GpuMarks];

	private readonly bool[] _timerIssued = new bool[GpuRing];

	private readonly bool[] _timerMarked = new bool[GpuMarks];

	private int _timerSlot;

	private bool _timerOpen, _timerBroken;

	public static double LastSceneGpuMs { get; private set; } = double.NaN;

	public static long GpuTimerReads { get; private set; }

	public static long GpuTimerMisses { get; private set; }

	public static double LastFogGpuMs { get; private set; } = double.NaN;

	public static double LastShadowGpuMs { get; private set; } = double.NaN;

	public static double LastBloomGpuMs { get; private set; } = double.NaN;

	// The sun's shadow map (SunShadow.cs): the last map drawn.
	public static double LastSunGpuMs { get; private set; } = double.NaN;

	// The sky's occlusion maps (SkyOcclusion.cs): the last slice drawn.
	public static double LastSkyGpuMs { get; private set; } = double.NaN;

	// The Assets mode's grid and shadow floor (AssetsMode.cs).
	public static double LastStageGpuMs { get; private set; } = double.NaN;

	// The opaque world: its depth (DepthFirst.cs) and its colour; then the decals laid on it, and the glass with the mesh decals.
	public static double LastDepthGpuMs { get; private set; } = double.NaN;

	public static double LastOpaqueGpuMs { get; private set; } = double.NaN;

	public static double LastDecalGpuMs { get; private set; } = double.NaN;

	public static double LastGlassGpuMs { get; private set; } = double.NaN;

	private void BeginSceneTimer()
	{
		if (_timerBroken)
		{
			return;
		}
		try
		{
			int slot = _timerSlot;
			if (_timerDisjoint[slot] == null)
			{
				_timerDisjoint[slot] = Device.CreateQuery(new QueryDescription(QueryType.TimestampDisjoint));
				for (int m = 0; m < GpuMarks; m++)
				{
					_timerStamps[slot * GpuMarks + m] = Device.CreateQuery(new QueryDescription(QueryType.Timestamp));
				}
			}
			else if (_timerIssued[slot])
			{
				ReadSceneTimer(slot);
			}
			Array.Clear(_timerMarked);
			Context.Begin(_timerDisjoint[slot]!);
			_timerScale[slot] = SceneScale;
			_timerOpen = true;
			Mark(GpuMark.SceneBegin);
		}
		catch (Exception ex)
		{
			StopTimer(ex);
		}
	}

	private void Mark(GpuMark mark)
	{
		if (_timerOpen && !_timerBroken)
		{
			Context.End(_timerStamps[_timerSlot * GpuMarks + (int)mark]!);
			_timerMarked[(int)mark] = true;
		}
	}

	private void EndSceneTimer()
	{
		if (!_timerOpen || _timerBroken)
		{
			return;
		}
		try
		{
			// A section not run this frame: both its marks at the same point, 0 ms.
			Array.ForEach(OptionalMarks, m =>
			{
				if (!_timerMarked[(int)m])
				{
					Mark(m);
				}
			});
			Mark(GpuMark.SceneEnd);
			Context.End(_timerDisjoint[_timerSlot]!);
			_timerIssued[_timerSlot] = true;
			_timerOpen = false;
			_timerSlot = (_timerSlot + 1) % GpuRing;
		}
		catch (Exception ex)
		{
			StopTimer(ex);
		}
	}

	private unsafe void ReadSceneTimer(int slot)
	{
		_timerIssued[slot] = false;
		TimestampDisjoint disjoint = default;
		if (Context.GetData(_timerDisjoint[slot]!, (nint)(&disjoint), (uint)sizeof(TimestampDisjoint), AsyncGetDataFlags.DoNotFlush).Code != 0 || disjoint.Disjoint != 0 || disjoint.Frequency == 0)
		{
			GpuTimerMisses++;
			return;
		}
		ulong* stamps = stackalloc ulong[GpuMarks];
		for (int m = 0; m < GpuMarks; m++)
		{
			if (Context.GetData(_timerStamps[slot * GpuMarks + m]!, (nint)(stamps + m), 8u, AsyncGetDataFlags.DoNotFlush).Code != 0)
			{
				GpuTimerMisses++;
				return;
			}
		}
		double ms = 1000.0 / disjoint.Frequency;
		GpuTimerReads++;
		LastSceneGpuMs = (stamps[(int)GpuMark.SceneEnd] - stamps[(int)GpuMark.SceneBegin]) * ms;
		NoteSceneCost(LastSceneGpuMs, _timerScale[slot]);
		// What the probes' ambient light adds to it, while it is being measured (ProbeAmbient.cs).
		NoteAmbientCost(slot, LastSceneGpuMs);
		LastDepthGpuMs = (stamps[(int)GpuMark.DepthEnd] - stamps[(int)GpuMark.DepthBegin]) * ms;
		LastOpaqueGpuMs = Math.Max(0, (stamps[(int)GpuMark.OpaqueEnd] - stamps[(int)GpuMark.OpaqueBegin]) * ms - LastDepthGpuMs);
		LastDecalGpuMs = (stamps[(int)GpuMark.DecalsEnd] - stamps[(int)GpuMark.OpaqueEnd]) * ms;
		LastGlassGpuMs = (stamps[(int)GpuMark.GlassEnd] - stamps[(int)GpuMark.GlassBegin]) * ms;
		LastFogGpuMs = (stamps[(int)GpuMark.FogEnd] - stamps[(int)GpuMark.FogBegin]) * ms;
		LastShadowGpuMs = (stamps[(int)GpuMark.ShadowEnd] - stamps[(int)GpuMark.ShadowBegin]) * ms;
		LastBloomGpuMs = (stamps[(int)GpuMark.BloomEnd] - stamps[(int)GpuMark.BloomBegin]) * ms;
		// A frame without a sun map keeps the last map's time: the map is drawn on few frames.
		double sun = (stamps[(int)GpuMark.SunEnd] - stamps[(int)GpuMark.SunBegin]) * ms;
		if (sun > 0)
		{
			LastSunGpuMs = sun;
		}
		LastStageGpuMs = (stamps[(int)GpuMark.StageEnd] - stamps[(int)GpuMark.StageBegin]) * ms;
		LastSsrCopyGpuMs = (stamps[(int)GpuMark.CopyEnd] - stamps[(int)GpuMark.CopyBegin]) * ms;
		// The ambient occlusion's passes (AmbientOcclusion.cs), 0 while it is off.
		LastAoGpuMs = (stamps[(int)GpuMark.AoEnd] - stamps[(int)GpuMark.AoBegin]) * ms;
		// The GI pass and relight (GlobalIllumination.cs): a frame that drew neither (both marks together, under 5 µs) keeps the last time (a still view
		// skips the pass unless debug.gi_every_frame).
		double gi = (stamps[(int)GpuMark.GiEnd] - stamps[(int)GpuMark.GiBegin]) * ms;
		if (gi > 0.005)
		{
			LastGiGpuMs = gi;
		}
		double giLight = (stamps[(int)GpuMark.GiLightEnd] - stamps[(int)GpuMark.GiLightBegin]) * ms;
		if (giLight > 0.005)
		{
			LastGiLightGpuMs = giLight;
		}
		// A frame without a probe relit keeps the last upload's time.
		double probe = (stamps[(int)GpuMark.ProbeEnd] - stamps[(int)GpuMark.ProbeBegin]) * ms;
		if (probe > 0)
		{
			LastProbeGpuMs = probe;
		}
		// A probe's world sun map and mask (ProbeWorldSun.cs): a frame without one keeps the last one's time.
		double probeMask = (stamps[(int)GpuMark.ProbeMaskEnd] - stamps[(int)GpuMark.ProbeMaskBegin]) * ms;
		if (probeMask > 0.005)
		{
			LastProbeMaskGpuMs = probeMask;
			ProbeMaskGpuReads++;
			ProbeMaskGpuSumMs += probeMask;
		}
		// The probe coverage view (ProbeCoverage.cs).
		if (ProbeCoverage)
		{
			LastCoverageGpuMs = (stamps[(int)GpuMark.CoverageEnd] - stamps[(int)GpuMark.CoverageBegin]) * ms;
		}
		double sky = (stamps[(int)GpuMark.SkyEnd] - stamps[(int)GpuMark.SkyBegin]) * ms;
		if (sky > 0)
		{
			LastSkyGpuMs = sky;
		}
	}

	private void StopTimer(Exception ex)
	{
		_timerBroken = true;
		_timerOpen = false;
		StudioLog.Error("frames", "GPU timer stopped for this run", ex);
	}
}
