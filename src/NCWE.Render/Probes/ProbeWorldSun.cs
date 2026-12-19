// SPDX-License-Identifier: GPL-3.0-only
// The world's sun shadow on each reflection probe's relit texels.
// The game's relight (m_reflectionProbeRelight) shadows each relit texel with its frame's sun cascades at that texel's world
// point, so the whole world shadows a probe. Marching through the probe's own depth (ProbeSunShadow in ReflectionProbes.cs)
// misses almost every occluder: from the City Hall forecourt probe 037's texels at 18:30, 97 % of the sun-facing ones are
// blocked in Studio's scene, and with that visibility the polished floor's streaks drop to the game's level. Here, per probe
// and per lighting:
// - Points (thread pool, once per probe, node transform, face map and capture shift): each of the 6 x 64 x 64 relit texels'
//   surface point and normal, from the decoded .envprobe as Relight reads it, in absolute view space. Sky texels are left
//   out. 786 KB, uploaded to the GPU once per probe.
// - Coverage: a relit texel is masked when it faces the sun and its point lies within MaskPointReach of its probe's capture
//   point; the rest keeps the march. The game's cascades are centred on the camera and end at a range (CascadeRange0..3,
//   Cyberpunk2077.exe strings; its distances were not read), past which a coarse distant slice takes over: a range around
//   the point the probe is seen from is the nearest rule this file can hold [inferred]. The fit and the compute pass apply
//   the same test, and every point within reach lies inside its map, so no texel is covered by one and not the other.
// - The plan (one per lighting): orthographic depth maps along the sun, MaskMapSize² texels each, sharing the sun's frame.
//   A map's frame is fitted once, to the points within reach of the probes it takes, with the eye `back` metres up the sun
//   from the most sunward capture point or point, and is then kept for that lighting: a probe that comes later joins a map
//   whose frame already holds its points, else it gets a frame of its own; probes whose points span more than
//   2 x MaskUnionHalf metres are split over several maps. One probe's points always fit one map (20 cm texels at its widest).
//   A redraw for the same lighting uses the same frames, so a texel's coverage never changes with it.
// - The map's casters: every streamed placement whose bounds meet that prism, taken as the sun map takes them
//   (SunShadow.cs), at the third level of detail where loaded (CoarseLod); parts under 5 m across only within
//   SmallCasterReach of a capture point of the map. The UI thread does this in slices of MaskFrameBudgetMs a frame (MaskJob):
//   the caster selection, a wait for the mesh flags that selection asked for (then a second selection when they changed the
//   decisions, so the job's own reads do not count as a world change), the batches' draws into the map, which keeps its
//   depth between frames. The fit runs on the thread pool; the GPU resources and the compute shader are made there too, when
//   the switch is first met. A batch reads its placements' instance slots when it draws, and leaves out released groups and
//   levels of detail no longer loaded; what else the streamed world changed meanwhile waits for the refresh below.
// - The mask (one compute pass per probe, one probe a frame): each point moved off its surface along its normal (a
//   constant plus a share of a texel that grows as the sun grazes, the normal-offset bias of shadow cascades), then 3 x 3
//   comparison taps of the map. The map's casters carry a small slope bias with a clamp of their own (not the light cubes').
//   One byte a texel: 0 to 254 the sun's visibility, 255 not known (sky, facing away, out of reach). Copied to a staging
//   buffer and read back frames later without waiting (24 KB).
// - The relight (ReflectionProbes.cs Relight) takes the mask in place of the depth march; a texel the mask does not know keeps
//   the march. A probe without a relit cube is first built with the march, then again with its mask; a probe that already
//   shows a cube keeps it until its mask is back. A later mask for the same lighting, drawn after the streamed world changed
//   (ShadowStamp, MaskRefreshMs apart, at most MaskRefreshes times and not after one that changed nothing), or after a map
//   drew cut-outs whose texture was still loading (MaskPartialRedraws times), replaces it only when it differs.
// - A change of lighting drops the plan, the job and every mask made under it: back to that lighting, the probes are masked
//   again.
// Switch: view_settings effects.probe_world_sun_shadow (on: the game always shadows its probes so). Off, PrepareReflections
// drops the plan and the job, and nothing else of this file runs; its GPU resources (65 MB, the map 64 MB) are made on the
// thread pool the first time the switch is met on.
// State: view_settings effects.reflection_state.world_sun (masks drawn, the last job's maps, its UI-thread ms in all and in its
// busiest frame, GPU and readback times). A frame over 4 ms of mask work logs a warning, once a job.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using NCWE.Core;
using Vortice.D3DCompiler;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Quaternion = System.Numerics.Quaternion;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	public static bool ProbeWorldSunShadow { get; set; } = true;

	private const int MaskMapSize = 4096;

	// A sun-facing relit texel is masked when its point lies within this many metres of its probe's capture point.
	private const float MaskPointReach = 400f;

	// The fit takes points this far past the reach, so a point the GPU keeps at the boundary still lies inside its map.
	private const float MaskFitSlack = 0.5f;

	// Around a map's points: room for the normal offset and the 3 x 3 taps.
	private const float MaskMargin = 2f;

	// A map spans at most 2 x MaskUnionHalf metres: one probe's points within reach always fit one.
	private const float MaskUnionHalf = MaskPointReach + MaskFitSlack + MaskMargin;

	private const int MaskTexels = 6 * ProbeSize * ProbeSize;

	// A redrawn mask for the same lighting, after the streamed world changed, at most this often per probe.
	private const long MaskRefreshMs = 5000;

	private const int MaskRefreshes = 2;

	// A map drawn while cut-out textures were still loading is drawn again this many times at most, MaskPartialMs apart.
	private const int MaskPartialRedraws = 3;

	private const long MaskPartialMs = 2000;

	// The wait for the mesh flags a selection asked for, before its map is drawn anyway.
	private const long MaskFlagsWaitMs = 5000;

	// A readback not back after this many frames is dropped, and the probe asked again.
	private const int MaskReadbackFrames = 240;

	// The probe's points: two float4 per relit texel, (position, 0) and (normal, 1 for a surface texel), absolute view space.
	private sealed record MaskPoints(string Key, Vector4[] Data, Vector3 Capture);

	// Per probe: the mask of the last lighting asked (Key: lighting and capture shift; PointsKey: the points it was drawn for),
	// its visibility per relit texel (-1 not known; null when no texel could be read), and Generation, which the probe's slot
	// key carries so a changed mask rebuilds it.
	private sealed class MaskState
	{
		public string Key = "", PointsKey = "";

		public bool Ready;

		public float[]? Visibility;

		public int Generation;

		public int Stamp;

		// Refreshes drawn for this lighting; Settled once one changed nothing.
		public int Refreshes;

		public bool Settled;

		// The last map drawn for it had cut-outs still loading; redrawn PartialRedraws times so far.
		public bool Partial;

		public int PartialRedraws;

		public long At;
	}

	private readonly record struct MaskFlight(MaskJob Job, string Probe, string Key, bool Refresh, int Stamp, long Issued, long Frame, int Evaluated, bool Partial);

	// One map's frame in the sun's frame of its plan: its eye (Centre, absolute view space), the middle of its points across
	// the sun, half its width, its depth, its texel in metres. Fixed once made; Probes grows as later probes join it.
	private sealed class MaskFrame
	{
		public required Vector3 Centre;

		public required float MidX, MidY, EyeZ, Half, Far, Texel;

		public required Matrix4x4 ViewProjection;

		public required ID3D11RasterizerState Raster;

		public readonly List<string> Probes = new();
	}

	// One probe in a plan: its points, its map (null when no point lies within reach) and its texels within reach.
	private sealed record MaskEntry(MaskPoints Points, string PointsKey, MaskFrame? Frame, int Evaluated);

	// One lighting's maps and the probes they mask.
	private sealed class MaskPlan
	{
		public required string MaskKey;

		public required Vector3 Sun;

		// The sun's frame: a rotation only, z along the sun's light.
		public required Matrix4x4 Look;

		public required float Back;

		public readonly List<MaskFrame> Frames = new();

		public readonly Dictionary<string, MaskEntry> Entries = new();
	}

	private readonly Dictionary<string, MaskState> _maskStates = new();

	// The points of the probes masked lately, by points key (two Vector4 a relit texel: 786 KB each).
	private readonly Dictionary<string, MaskPoints> _maskPoints = new();

	private Task<MaskPoints>? _maskPointsTask;

	private string _maskPointsWanted = "", _maskUploaded = "";

	private MaskFlight? _maskFlight;

	private MaskPlan? _maskPlan;

	private long _maskFrames;

	private bool _maskBroken;

	private ID3D11Texture2D? _maskTexture;

	private ID3D11DepthStencilView? _maskTarget;

	private ID3D11ShaderResourceView? _maskView;

	private ID3D11Buffer? _maskPointBuffer, _maskOut, _maskStaging, _maskConstants;

	private ID3D11ShaderResourceView? _maskPointView;

	private ID3D11UnorderedAccessView? _maskOutUav;

	private ID3D11ComputeShader? _maskCs;

	private ID3D11SamplerState? _maskCmp;

	// The GPU resources, made on the thread pool (the device is free-threaded) and taken by the UI thread once made.
	private sealed record MaskResources(ID3D11Texture2D Texture, ID3D11DepthStencilView Target, ID3D11ShaderResourceView View, ID3D11Buffer PointBuffer,
		ID3D11ShaderResourceView PointView, ID3D11Buffer Out, ID3D11UnorderedAccessView OutUav, ID3D11Buffer Staging, ID3D11Buffer Constants,
		ID3D11Buffer ShadowConstants, ID3D11SamplerState Cmp, ID3D11ComputeShader Cs, double Ms);

	private Task<MaskResources>? _maskInit;

	public static int ProbeMasksDrawn { get; private set; }

	public static int ProbeMaskRefreshes { get; private set; }

	public static int ProbeMaskChanges { get; private set; }

	public static double LastProbeMaskGpuMs { get; private set; } = double.NaN;

	public static long ProbeMaskGpuReads { get; private set; }

	public static double LastProbeMaskCpuMs { get; private set; }

	public static double LastProbeMaskPointsMs { get; private set; }

	public static double LastProbeMaskReadbackMs { get; private set; }

	public static long LastProbeMaskReadbackFrames { get; private set; }

	public static string ProbeMaskText { get; private set; } = "";

	// Chosen probes whose cube waits for a build or its mask (ReadyState).
	public static int ProbesStale { get; private set; }

	[StructLayout(LayoutKind.Sequential)]
	private struct MaskGpu
	{
		// The map's view-projection (relative to Centre); its eye (absolute view space); toward the sun; the bias (normal
		// offset per texel of slope, constant normal offset in metres, one texel in uv, depth bias); the count of packed words;
		// the probe's capture point (absolute view space) and the reach squared.
		public Matrix4x4 ViewProjection;

		public Vector4 Centre, Sun, Bias, Count, Capture;
	}

	private const string MaskShader = @"
cbuffer ProbeMask : register(b0) { row_major float4x4 VP; float4 Centre; float4 Sun; float4 Bias; float4 Count; float4 Capture; };
StructuredBuffer<float4> Points : register(t0);
Texture2D<float> Map : register(t1);
SamplerComparisonState Cmp : register(s0);
RWStructuredBuffer<uint> Mask : register(u0);
// The sun's visibility at one relit texel's surface point, -1 when not known: sky, facing away, beyond the reach.
float Visibility(uint i) {
  float4 p = Points[i*2], n = Points[i*2 + 1];
  if (n.w < .5) return -1;
  float nol = dot(n.xyz, Sun.xyz);
  if (nol <= 0) return -1;
  float3 d = p.xyz - Capture.xyz;
  if (dot(d, d) > Capture.w) return -1;
  float3 q = p.xyz - Centre.xyz + n.xyz*(Bias.y + Bias.x*sqrt(saturate(1 - nol*nol)));
  float4 s = mul(float4(q, 1), VP);
  float2 uv = s.xy*float2(.5, -.5) + .5;
  if (any(uv <= Bias.z) || any(uv >= 1 - Bias.z) || s.z <= 0 || s.z >= 1) return -1;
  float lit = 0;
  [unroll] for (int y = -1; y <= 1; y++) {
    [unroll] for (int x = -1; x <= 1; x++) lit += Map.SampleCmpLevelZero(Cmp, uv + float2(x, y)*Bias.z, s.z - Bias.w);
  }
  return lit/9;
}
[numthreads(64, 1, 1)]
void MaskCS(uint3 id : SV_DispatchThreadID) {
  uint w = id.x;
  if (w >= (uint)Count.x) return;
  uint packed = 0;
  [unroll] for (uint k = 0; k < 4; k++) {
    float v = Visibility(w*4 + k);
    uint b = v < 0 ? 255u : (uint)round(saturate(v)*254);
    packed |= b << (8*k);
  }
  Mask[w] = packed;
}
";

	// Whether the world's sun shadow applies to this probe now: the switch, a sun above the horizon with Studio's sun map on.
	private bool WorldSunApplies(ReflectionProbeState.Chosen c) =>
		ProbeWorldSunShadow && !_maskBroken && ProbeSunShadows && SunActive && !LightsOnly && !c.Probe.AllInShadow && SunLightDirection().Y > 0.0005f;

	private static string MaskKey(string light) => FormattableString.Invariant($"{light}|{ProbeCaptureShift.X:F2},{ProbeCaptureShift.Y:F2},{ProbeCaptureShift.Z:F2}");

	// What a probe's points depend on: the probe, its node's transform, the face map and the capture shift.
	private static string PointsKey(ReflectionProbeState.Chosen c, string probe)
	{
		Vector3 t = c.Transform.Position;
		Quaternion r = c.Transform.Rotation;
		return FormattableString.Invariant($"{probe}|{t.X:F3},{t.Y:F3},{t.Z:F3}|{r.X:F4},{r.Y:F4},{r.Z:F4},{r.W:F4}|{ProbeFaceMap}|{ProbeCaptureShift.X:F2},{ProbeCaptureShift.Y:F2},{ProbeCaptureShift.Z:F2}");
	}

	// The lighting a probe's slot must hold: with the world's shadow, the mask's generation once its mask is back ("?" before:
	// no build holds that).
	private string WantedLight(ReflectionProbeState.Chosen c, string probe, string light, bool applies)
	{
		if (!applies)
		{
			return light;
		}
		return _maskStates.TryGetValue(probe, out MaskState? s) && s.Ready && s.Key == MaskKey(light) ? $"{light}|w{s.Generation}" : $"{light}|w?";
	}

	// The mask a build takes: ready, the visibility (null: none could be read, the march stands in).
	private (bool Ready, float[]? Visibility) MaskFor(string probe, string light) =>
		_maskStates.TryGetValue(probe, out MaskState? s) && s.Ready && s.Key == MaskKey(light) ? (true, s.Visibility) : (false, null);

	// The UI thread's time for this work per frame: selection, draws and dispatches stop for the frame past it.
	private const double MaskFrameBudgetMs = 2.5;

	// One pass over some maps of a plan. Phases: Fit (the new probes into the plan's frames, on the thread pool), then per map
	// Select (casters, by budget), Settle (the mesh flags the selection asked for, the batches listed), Draw (batches, by
	// budget), Masks (one probe's compute pass a frame, each read back before the next).
	// One batch's casters in chunks that double up to 1 024 entries (16 KB): a batch of tens of thousands of instances never
	// asks for one large array, whose fresh pages cost the UI thread milliseconds of faults.
	private sealed class CasterBatch
	{
		private const int MaxChunk = 1024;

		public readonly List<(PreparedGroup Group, PreparedPlacement Placement)[]> Chunks = new();

		public int Count, Last;

		public void Add(PreparedGroup group, PreparedPlacement placement)
		{
			if (Chunks.Count == 0 || Last == Chunks[^1].Length)
			{
				Chunks.Add(new (PreparedGroup, PreparedPlacement)[Chunks.Count == 0 ? 8 : Math.Min(2 * Chunks[^1].Length, MaxChunk)]);
				Last = 0;
			}
			Chunks[^1][Last++] = (group, placement);
			Count++;
		}

		// The chunk's filled length.
		public int LengthOf(int chunk) => chunk == Chunks.Count - 1 ? Last : Chunks[chunk].Length;
	}

	private sealed class MaskJob
	{
		public required MaskPlan Plan;

		public required bool Refresh;

		// The probes to place in the plan (a first mask), with their points; empty for a refresh.
		public required (string Probe, string PointsKey, MaskPoints Points)[] Fresh;

		// The maps to draw and, for each, the probes to mask with it.
		public (MaskFrame Frame, string[] Probes)[] Work = Array.Empty<(MaskFrame, string[])>();

		public int Index, Phase, Stamp, Masked, Casters, Frames, Selections, ItemSelections, Evaluated, Known, Shadowed, Off, Probes;

		public Task<(MaskEntry[] Entries, MaskFrame[] Made)>? Fit;

		public PreparedGroup[] Groups = Array.Empty<PreparedGroup>();

		public Vector3[] Captures = Array.Empty<Vector3>();

		public int Group, Item;

		public long SettleSince;

		// The casters by batch, each with its group: a placement's slot is read when its batch draws, and a released group's
		// placements are left out then (the streamed world may change between the selection and the draw).
		public Dictionary<(ulong Mesh, uint Lod, string? Appearance), CasterBatch> Batches = new();

		// The batches handed to the draw as they stand, without a copy.
		public KeyValuePair<(ulong Mesh, uint Lod, string? Appearance), CasterBatch>[] Draws = Array.Empty<KeyValuePair<(ulong, uint, string?), CasterBatch>>();

		// Whether the map's first batch starts the slot buffer over (it is filled as a ring, see Settle).
		public bool SlotsDiscard;

		// Draw: the next batch; Slots: where the next batch's slots go in the map's slot buffer, filled once per map (one
		// discard a map, the slices after it append without waiting on the GPU).
		public int Draw, MapCasters, Slots;

		public bool Selected;

		public long Triangles;

		// The map being drawn has cut-outs still loading; AnyPartial over the job.
		public bool Partial, AnyPartial;

		public double CpuMs, MaxFrameMs, MaxFrameGcMs;

		public int MaxFramePhase;

		public bool Warned;

		// The first single step of the job (a batch's draw, 32 placements of the selection) over SlowStepMs, for the warning.
		public string Slow = "";
	}

	private const double SlowStepMs = 3;

	private const int FitPhase = 0, SelectPhase = 1, SettlePhase = 2, DrawPhase = 3, MasksPhase = 4;

	private static readonly string[] MaskPhaseNames = { "fit", "select", "settle", "draw", "masks" };

	private MaskJob? _maskJob;

	private ID3D11Buffer? _maskSlots, _maskShadowConstants;

	private int _maskSlotCapacity;

	// The slot ring's next free entry; the largest batch count a map has had, the next selection's table size.
	private int _maskSlotHead, _maskBatchCount = 1024;

	[DllImport("kernel32.dll")]
	private static extern bool QueryThreadCycleTime(IntPtr thread, out ulong cycles);

	[DllImport("kernel32.dll")]
	private static extern IntPtr GetCurrentThread();

	// The UI thread's own CPU cycles in millions: a slow step that used few of them waited (a lock, the driver, the scheduler).
	private static double ThreadMegaCycles() => QueryThreadCycleTime(GetCurrentThread(), out ulong cycles) ? cycles / 1e6 : double.NaN;

	// The last finished job: UI-thread ms of its busiest frame and in all, frames, GPU ms in all (GpuTimer.cs sums).
	public static double LastMaskJobMaxFrameMs { get; private set; }

	public static double LastMaskJobCpuMs { get; private set; }

	public static int LastMaskJobFrames { get; private set; }

	public static double ProbeMaskGpuSumMs { get; private set; }

	// GPU ms of the probe mask work since the last job started (its chunks are read back frames after they ran).
	public static double LastMaskJobGpuMs => ProbeMaskGpuSumMs - _maskJobGpuStart;

	private static double _maskJobGpuStart;

	public static int MaskJobsDone { get; private set; }

	// Off: the plan, the job and the readback in flight are dropped, so the ready report does not wait on them.
	private void ProbeMasksOff()
	{
		if (_maskPlan != null || _maskJob != null || _maskFlight != null)
		{
			DropMaskPlan();
			_maskFlight = null;
		}
	}

	// The lighting moved on, or the switch went off: the masks made under the plan are forgotten, so a probe is masked again
	// when that lighting comes back (a probe still waiting for its first mask would otherwise keep its key and never be asked).
	private void DropMaskPlan()
	{
		string? key = _maskPlan?.MaskKey ?? _maskJob?.Plan.MaskKey;
		if (key != null)
		{
			foreach (MaskState s in _maskStates.Values)
			{
				if (s.Key == key)
				{
					s.Key = "";
					s.PointsKey = "";
					s.Ready = false;
				}
			}
		}
		_maskPlan = null;
		_maskJob = null;
	}

	// Once a frame from PrepareReflections, while the switch is on: the readback in flight, then the job's next step, within
	// MaskFrameBudgetMs of the UI thread.
	private void UpdateProbeMasks(ReflectionProbeState.Chosen[] chosen, string[] keys, string light)
	{
		if (_maskBroken)
		{
			return;
		}
		long started = Stopwatch.GetTimestamp();
		TimeSpan paused = GC.GetTotalPauseDuration();
		MaskJob? timed = null;
		int phase = -1;
		try
		{
			_maskFrames++;
			StartMaskResources();
			ReadProbeMask();
			string maskKey = MaskKey(light);
			if (_maskPlan is { } plan && plan.MaskKey != maskKey)
			{
				DropMaskPlan();
			}
			_maskJob ??= StartMaskJob(chosen, keys, maskKey);
			if (_maskJob is not { } job)
			{
				return;
			}
			timed = job;
			phase = job.Phase;
			Touch();
			StepMaskJob(job, started);
		}
		catch (Exception ex)
		{
			_maskBroken = true;
			_maskFlight = null;
			_maskJob = null;
			_maskPlan = null;
			StudioLog.Error("reflections", "probe world sun mask failed: probes keep the depth march until Studio restarts", ex);
		}
		finally
		{
			if (timed != null)
			{
				double ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
				double gc = (GC.GetTotalPauseDuration() - paused).TotalMilliseconds;
				timed.CpuMs += ms;
				if (ms > timed.MaxFrameMs)
				{
					timed.MaxFrameMs = ms;
					timed.MaxFrameGcMs = gc;
					timed.MaxFramePhase = phase;
				}
				timed.Frames++;
				LastProbeMaskCpuMs = ms;
				if (ms > 4 && !timed.Warned)
				{
					timed.Warned = true;
					StudioLog.Warn("reflections", FormattableString.Invariant($"probe world sun mask work took {ms:F1} ms of the UI thread in one frame (phase {MaskPhaseNames[Math.Clamp(phase, 0, MaskPhaseNames.Length - 1)]}, {gc:F1} ms of it in garbage collection pauses){(timed.Slow.Length > 0 ? "; " + timed.Slow : "")}"));
				}
			}
			if (_maskStates.Count > 4 * ReflectionProbeState.MaxProbes)
			{
				var keep = keys.ToHashSet();
				Array.ForEach(_maskStates.Keys.Where(k => !keep.Contains(k) && _maskPlan?.Entries.ContainsKey(k) != true).ToArray(), k => _maskStates.Remove(k));
			}
		}
	}

	// A job for the probes that want a first mask under this lighting, else for those due a redraw; null while their points
	// are being computed or when none wants one.
	private MaskJob? StartMaskJob(ReflectionProbeState.Chosen[] chosen, string[] keys, string maskKey)
	{
		if (_maskFlight != null)
		{
			return null;
		}
		long now = Environment.TickCount64;
		string[] pointsKeys = chosen.Select((c, i) => PointsKey(c, keys[i])).ToArray();
		int[] wanted = Enumerable.Range(0, chosen.Length)
			.Where(i => WorldSunApplies(chosen[i]) && ReflectionProbeState.DataOf(chosen[i].Probe.Data) != null
				&& (!_maskStates.TryGetValue(keys[i], out MaskState? s) || s.Key != maskKey || s.PointsKey != pointsKeys[i]))
			.ToArray();
		if (wanted.Length == 0)
		{
			return StartRefresh(chosen, keys, maskKey, now);
		}
		var fresh = new (string, string, MaskPoints)[wanted.Length];
		for (int w = 0; w < wanted.Length; w++)
		{
			int i = wanted[w];
			if (!_maskPoints.TryGetValue(pointsKeys[i], out MaskPoints? p))
			{
				PreparePoints(chosen[i], pointsKeys[i]);
				Touch();
				return null;
			}
			fresh[w] = (keys[i], pointsKeys[i], p);
		}
		MaskPlan plan = _maskPlan ??= NewMaskPlan(maskKey);
		PrunePlan(plan, keys);
		foreach (var (probe, pointsKey, _) in fresh)
		{
			// A probe already in the plan with other points (its node moved) leaves its map.
			if (plan.Entries.Remove(probe, out MaskEntry? old))
			{
				old.Frame?.Probes.Remove(probe);
			}
			MaskState state = _maskStates.TryGetValue(probe, out MaskState? before) ? before : new MaskState();
			state.Key = maskKey;
			state.PointsKey = pointsKey;
			state.Ready = false;
			state.Visibility = null;
			state.Generation++;
			state.Refreshes = 0;
			state.Settled = false;
			state.Partial = false;
			state.PartialRedraws = 0;
			_maskStates[probe] = state;
		}
		_maskJobGpuStart = ProbeMaskGpuSumMs;
		return new MaskJob { Plan = plan, Refresh = false, Fresh = fresh, Probes = fresh.Length, Stamp = ShadowStamp };
	}

	// The probes due a redraw, each on its own map's kept frame: after the streamed world changed, or after cut-outs loaded.
	private MaskJob? StartRefresh(ReflectionProbeState.Chosen[] chosen, string[] keys, string maskKey, long now)
	{
		if (_maskPlan is not { } plan || plan.MaskKey != maskKey)
		{
			return null;
		}
		int stamp = ShadowStamp;
		var due = new List<(MaskFrame Frame, string Probe)>();
		for (int i = 0; i < chosen.Length; i++)
		{
			if (!WorldSunApplies(chosen[i]) || !plan.Entries.TryGetValue(keys[i], out MaskEntry? entry) || entry.Frame == null
				|| !_maskStates.TryGetValue(keys[i], out MaskState? s) || !s.Ready || s.Key != maskKey || s.Visibility == null)
			{
				continue;
			}
			bool world = !s.Settled && s.Refreshes < MaskRefreshes && s.Stamp != stamp && now - s.At > MaskRefreshMs;
			bool partial = s.Partial && s.PartialRedraws < MaskPartialRedraws && now - s.At > MaskPartialMs;
			if (world || partial)
			{
				due.Add((entry.Frame, keys[i]));
			}
		}
		if (due.Count == 0)
		{
			return null;
		}
		_maskJobGpuStart = ProbeMaskGpuSumMs;
		var job = new MaskJob
		{
			Plan = plan,
			Refresh = true,
			Fresh = Array.Empty<(string, string, MaskPoints)>(),
			Probes = due.Count,
			Phase = SelectPhase,
			Work = due.GroupBy(d => d.Frame).Select(g => (g.Key, g.Select(d => d.Probe).ToArray())).ToArray(),
		};
		BeginSelect(job);
		return job;
	}

	private MaskPlan NewMaskPlan(string maskKey)
	{
		Vector3 sun = Vector3.Normalize(SunLightDirection());
		Vector3 up = MathF.Abs(sun.Y) > 0.99f ? Vector3.UnitZ : Vector3.UnitY;
		return new MaskPlan
		{
			MaskKey = maskKey,
			Sun = sun,
			Look = Matrix4x4.CreateLookAtLeftHanded(Vector3.Zero, -sun, up),
			Back = Math.Clamp(300f / MathF.Max(sun.Y, 0.05f), 300f, 1500f),
		};
	}

	// Entries of probes no longer chosen leave a plan that grew past twice the probes shown; their masks are forgotten.
	private void PrunePlan(MaskPlan plan, string[] keys)
	{
		if (plan.Entries.Count <= 2 * ReflectionProbeState.MaxProbes)
		{
			return;
		}
		var keep = keys.ToHashSet();
		foreach (string probe in plan.Entries.Keys.Where(k => !keep.Contains(k)).ToArray())
		{
			plan.Entries.Remove(probe, out MaskEntry? e);
			e?.Frame?.Probes.Remove(probe);
			if (_maskStates.TryGetValue(probe, out MaskState? s) && s.Key == plan.MaskKey)
			{
				s.Key = "";
				s.Ready = false;
			}
		}
		plan.Frames.RemoveAll(f => f.Probes.Count == 0);
	}

	private void StepMaskJob(MaskJob job, long started)
	{
		bool Spent() => Stopwatch.GetElapsedTime(started).TotalMilliseconds > MaskFrameBudgetMs;
		switch (job.Phase)
		{
			case FitPhase:
				MaskPlan plan = job.Plan;
				job.Fit ??= Task.Run(() =>
				{
					var result = FitIntoPlan(plan, job.Fresh);
					Touch();
					return result;
				});
				if (!job.Fit.IsCompleted)
				{
					return;
				}
				if (job.Fit.IsFaulted)
				{
					throw job.Fit.Exception?.GetBaseException() ?? new InvalidOperationException("probe world sun fit failed");
				}
				EndFit(job, job.Fit.Result);
				return;
			case SelectPhase:
				SelectCasters(job, Spent);
				return;
			case SettlePhase:
				Settle(job);
				return;
			case DrawPhase:
				DrawCasters(job, Spent);
				return;
		}
		if (_maskFlight != null)
		{
			return;
		}
		string[] probes = job.Work[job.Index].Probes;
		if (job.Masked < probes.Length)
		{
			DispatchMask(job, probes[job.Masked++]);
			return;
		}
		job.Index++;
		if (job.Index < job.Work.Length)
		{
			job.ItemSelections = 0;
			BeginSelect(job);
			return;
		}
		FinishMaskJob(job);
	}

	// Each new probe's sun-facing points within reach: their bounds in the plan's sun frame (rotated, absolute) and count.
	private readonly record struct MaskBounds(Vector3 Min, Vector3 Max, float CaptureZ, int Kept, int Evaluated);

	private static MaskBounds BoundsOf(MaskPoints points, Matrix4x4 look, Vector3 sun)
	{
		float reach = MaskPointReach * MaskPointReach, fit = (MaskPointReach + MaskFitSlack) * (MaskPointReach + MaskFitSlack);
		var min = new Vector3(float.MaxValue);
		var max = new Vector3(float.MinValue);
		int kept = 0, evaluated = 0;
		for (int i = 0; i < MaskTexels; i++)
		{
			Vector4 n = points.Data[2 * i + 1];
			if (n.W < 0.5f || n.X * sun.X + n.Y * sun.Y + n.Z * sun.Z <= 0f)
			{
				continue;
			}
			Vector4 p = points.Data[2 * i];
			var position = new Vector3(p.X, p.Y, p.Z);
			float d = Vector3.DistanceSquared(position, points.Capture);
			if (d > fit)
			{
				continue;
			}
			Vector3 l = Vector3.TransformNormal(position, look);
			min = Vector3.Min(min, l);
			max = Vector3.Max(max, l);
			kept++;
			evaluated += d <= reach ? 1 : 0;
		}
		return new MaskBounds(min, max, Vector3.TransformNormal(points.Capture, look).Z, kept, evaluated);
	}

	// Thread pool: the new probes into the plan. A probe joins the first kept frame that already holds its points, with the
	// casters up the sun at least three quarters of `back` from them; the others are grouped greedily into new frames at most
	// 2 x MaskUnionHalf across. Kept frames are not changed here (their Probes are added to on the UI thread).
	private (MaskEntry[] Entries, MaskFrame[] Made) FitIntoPlan(MaskPlan plan, (string Probe, string PointsKey, MaskPoints Points)[] fresh)
	{
		MaskFrame[] kept = plan.Frames.ToArray();
		var entries = new MaskEntry[fresh.Length];
		var open = new List<(Vector3 Min, Vector3 Max, float CaptureZ, List<int> Members)>();
		var bounds = new MaskBounds[fresh.Length];
		for (int i = 0; i < fresh.Length; i++)
		{
			MaskBounds b = bounds[i] = BoundsOf(fresh[i].Points, plan.Look, plan.Sun);
			if (b.Kept == 0 || b.Evaluated == 0)
			{
				entries[i] = new MaskEntry(fresh[i].Points, fresh[i].PointsKey, null, 0);
				continue;
			}
			MaskFrame? home = kept.FirstOrDefault(f => Holds(f, b, plan.Back));
			if (home != null)
			{
				entries[i] = new MaskEntry(fresh[i].Points, fresh[i].PointsKey, home, b.Evaluated);
				continue;
			}
			int g = open.FindIndex(o => MathF.Max(o.Max.X, b.Max.X) - MathF.Min(o.Min.X, b.Min.X) <= 2f * (MaskUnionHalf - MaskMargin)
				&& MathF.Max(o.Max.Y, b.Max.Y) - MathF.Min(o.Min.Y, b.Min.Y) <= 2f * (MaskUnionHalf - MaskMargin));
			if (g < 0)
			{
				open.Add((b.Min, b.Max, b.CaptureZ, new List<int> { i }));
			}
			else
			{
				var o = open[g];
				open[g] = (Vector3.Min(o.Min, b.Min), Vector3.Max(o.Max, b.Max), MathF.Min(o.CaptureZ, b.CaptureZ), o.Members);
				o.Members.Add(i);
			}
		}
		Matrix4x4 look = plan.Look;
		Vector3 xAxis = new(look.M11, look.M21, look.M31), yAxis = new(look.M12, look.M22, look.M32), zAxis = new(look.M13, look.M23, look.M33);
		var made = new List<MaskFrame>();
		foreach (var (min, max, captureZ, members) in open)
		{
			float midX = (min.X + max.X) * 0.5f, midY = (min.Y + max.Y) * 0.5f;
			float half = MathF.Min(MathF.Max(max.X - min.X, max.Y - min.Y) * 0.5f + MaskMargin, MaskUnionHalf);
			// The eye up the sun from the most sunward capture point or point of its probes.
			float eyeZ = MathF.Min(min.Z, captureZ) - plan.Back;
			float far = max.Z - eyeZ + 20f;
			ID3D11RasterizerState raster = MaskRaster(far);
			var frame = new MaskFrame
			{
				Centre = xAxis * midX + yAxis * midY + zAxis * eyeZ,
				MidX = midX,
				MidY = midY,
				EyeZ = eyeZ,
				Half = half,
				Far = far,
				Texel = 2f * half / MaskMapSize,
				ViewProjection = look * Matrix4x4.CreateOrthographicLeftHanded(half * 2f, half * 2f, 0.1f, far),
				Raster = raster,
			};
			made.Add(frame);
			foreach (int i in members)
			{
				entries[i] = new MaskEntry(fresh[i].Points, fresh[i].PointsKey, frame, bounds[i].Evaluated);
			}
		}
		return (entries, made.ToArray());
	}

	// The casters' state for a map of this depth: half the slope as bias, clamped to 20 cm (the light cubes keep their own
	// constant and slope bias, tuned for them). One state per 50 m of depth, kept.
	private ID3D11RasterizerState MaskRaster(float far)
	{
		int step = (int)MathF.Ceiling(far / 50f);
		return _maskRasters.GetOrAdd(step, s => Device.CreateRasterizerState(new RasterizerDescription
		{
			FillMode = FillMode.Solid,
			CullMode = CullMode.None,
			DepthClipEnable = true,
			DepthBias = 0,
			SlopeScaledDepthBias = 0.5f,
			DepthBiasClamp = 0.2f / (s * 50f),
		}));
	}

	private readonly System.Collections.Concurrent.ConcurrentDictionary<int, ID3D11RasterizerState> _maskRasters = new();

	// Whether a placement casts into the sun's map, asked of the flags directly: the maps' decision table
	// (MeshShadowFlags.cs CastsOf) is sized for the sun map's few thousand casters, and the probe maps' 100 000 and more
	// would grow it (rehashes of a large table in one frame) and make each of its clears on a flags change cost milliseconds.
	private static bool CastsSunUncached(RenderPlacement p) => !MeshShadowFlagsOn || MeshShadowFlags.Casts(p.Id, p.MeshHash).Sun;

	// Whether a kept frame already holds a probe's points, with the casters up the sun far enough from them.
	private static bool Holds(MaskFrame f, MaskBounds b, float back)
	{
		float room = f.Half - MaskMargin;
		return b.Min.X >= f.MidX - room && b.Max.X <= f.MidX + room && b.Min.Y >= f.MidY - room && b.Max.Y <= f.MidY + room
			&& MathF.Min(b.Min.Z, b.CaptureZ) - f.EyeZ >= 0.75f * back && b.Max.Z - f.EyeZ <= f.Far - 20f;
	}

	// The fit taken: the entries into the plan and their maps; the maps that take a new probe are drawn.
	private void EndFit(MaskJob job, (MaskEntry[] Entries, MaskFrame[] Made) fit)
	{
		MaskPlan plan = job.Plan;
		plan.Frames.AddRange(fit.Made);
		long now = Environment.TickCount64;
		var work = new Dictionary<MaskFrame, List<string>>();
		for (int i = 0; i < job.Fresh.Length; i++)
		{
			string probe = job.Fresh[i].Probe;
			MaskEntry entry = fit.Entries[i];
			plan.Entries[probe] = entry;
			if (entry.Frame == null)
			{
				// No sun-facing texel within reach: the march stands in for the whole probe.
				if (_maskStates.TryGetValue(probe, out MaskState? s) && s.Key == plan.MaskKey)
				{
					s.Ready = true;
					s.Stamp = job.Stamp;
					s.At = now;
				}
				continue;
			}
			entry.Frame.Probes.Add(probe);
			if (!work.TryGetValue(entry.Frame, out List<string>? list))
			{
				work[entry.Frame] = list = new List<string>();
			}
			list.Add(probe);
		}
		job.Work = work.Select(e => (e.Key, e.Value.ToArray())).ToArray();
		if (job.Work.Length == 0)
		{
			ProbeMaskText = $"{string.Join(", ", job.Fresh.Select(f => f.Probe))}: no sun-facing texel within {MaskPointReach:0} m, the depth march stands in";
			_maskJob = null;
			return;
		}
		job.Index = 0;
		BeginSelect(job);
	}

	private void BeginSelect(MaskJob job)
	{
		MaskFrame frame = job.Work[job.Index].Frame;
		job.Phase = SelectPhase;
		job.Groups = _worldGroups.ToArray();
		job.Group = job.Item = 0;
		job.Batches = new(_maskBatchCount);
		job.MapCasters = 0;
		job.Selected = false;
		job.Masked = 0;
		job.Captures = frame.Probes.Where(job.Plan.Entries.ContainsKey).Select(p => job.Plan.Entries[p].Points.Capture).ToArray();
		job.Stamp = ShadowStamp;
		job.Selections++;
		job.ItemSelections++;
	}

	// The casters whose bounds meet the map's prism, as the sun map takes them (not a proxy, a mesh with its levels read, its
	// flags let it cast the sun), at the third level of detail where loaded; parts under 5 m across only near a capture point.
	private void SelectCasters(MaskJob job, Func<bool> spent)
	{
		MaskFrame frame = job.Work[job.Index].Frame;
		Matrix4x4 look = job.Plan.Look;
		Vector3 centre = frame.Centre;
		float half = frame.Half, far = frame.Far;
		bool Reaches(InstanceBounds b)
		{
			Vector3 v = Vector3.Transform(b.Center - centre, look);
			float r = b.Extents.Length();
			return MathF.Abs(v.X) <= half + r && MathF.Abs(v.Y) <= half + r && v.Z >= -r && v.Z <= far + r;
		}
		Vector3[] captures = job.Captures;
		bool NearCapture(InstanceBounds b)
		{
			foreach (Vector3 c in captures)
			{
				if (Meets(b, c, SmallCasterReach))
				{
					return true;
				}
			}
			return false;
		}
		int checkedItems = 0;
		long chunk = Stopwatch.GetTimestamp();
		double chunkCpu = ThreadMegaCycles();
		while (job.Group < job.Groups.Length)
		{
			PreparedGroup g = job.Groups[job.Group];
			if (job.Item == 0 && (g.Items.Length == 0 || g.Released || g.Mesh == 0L || !Reaches(g.Bounds)))
			{
				job.Group++;
				continue;
			}
			for (; job.Item < g.Items.Length; job.Item++)
			{
				if ((++checkedItems & 31) == 0)
				{
					double ms = Stopwatch.GetElapsedTime(chunk).TotalMilliseconds;
					if (ms > SlowStepMs && job.Slow.Length == 0)
					{
						job.Slow = FormattableString.Invariant($"32 placements of the selection took {ms:F1} ms, {ThreadMegaCycles() - chunkCpu:F1} million cycles of the thread (group {job.Group}, item {job.Item}, {g.Items.Length} items)");
					}
					chunk = Stopwatch.GetTimestamp();
					chunkCpu = ThreadMegaCycles();
					if (spent())
					{
						return;
					}
				}
				PreparedPlacement p = g.Items[job.Item];
				if (p.Slot < 0 || p.Source.Proxy || !Reaches(p.Bounds) || !_worldLods.TryGetValue(p.Source.MeshHash, out uint[]? lods) || !CastsSunUncached(p.Source)
					|| (MathF.Max(p.Bounds.Extents.X, MathF.Max(p.Bounds.Extents.Y, p.Bounds.Extents.Z)) < 2.5f && !NearCapture(p.Bounds)))
				{
					continue;
				}
				var key = (p.Source.MeshHash, CoarseLod(p.Source.MeshHash, lods), p.Source.Appearance);
				if (!_lodParts.ContainsKey((key.MeshHash, key.Item2)))
				{
					continue;
				}
				if (!job.Batches.TryGetValue(key, out CasterBatch? casters))
				{
					job.Batches[key] = casters = new CasterBatch();
				}
				casters.Add(g, p);
				job.MapCasters++;
			}
			job.Group++;
			job.Item = 0;
		}
		job.Phase = SettlePhase;
		job.SettleSince = Environment.TickCount64;
	}

	// After a selection: the mesh flags it asked for are read (else their placements were taken as casting), the GPU
	// resources made; when the flags changed the decisions since the selection began, it runs once more, so the job's own reads
	// do not stamp the map as an older world. Then the batches are listed, a slice of their own.
	private void Settle(MaskJob job)
	{
		if (_maskCs == null)
		{
			return;
		}
		if (MeshShadowFlags.Pending > 0 && Environment.TickCount64 - job.SettleSince < MaskFlagsWaitMs)
		{
			return;
		}
		if (ShadowStamp != job.Stamp && job.ItemSelections < 2)
		{
			BeginSelect(job);
			return;
		}
		// The slot buffer is filled as a ring: each map appends after the last one without waiting on the GPU (no-overwrite),
		// and only a map that does not fit before the end starts it over (a discard, which can wait on the driver).
		if (_maskSlots == null || job.MapCasters > _maskSlotCapacity)
		{
			_maskSlots?.Dispose();
			_maskSlotCapacity = Math.Max(262144, job.MapCasters * 2);
			_maskSlots = Device.CreateBuffer((uint)(_maskSlotCapacity * 4), BindFlags.VertexBuffer, ResourceUsage.Dynamic, CpuAccessFlags.Write);
			_maskSlotHead = _maskSlotCapacity;
		}
		job.SlotsDiscard = _maskSlotHead + job.MapCasters > _maskSlotCapacity;
		job.Slots = job.SlotsDiscard ? 0 : _maskSlotHead;
		_maskSlotHead = job.Slots + job.MapCasters;
		_maskBatchCount = Math.Max(_maskBatchCount, job.Batches.Count);
		job.Draws = job.Batches.ToArray();
		job.Casters += job.MapCasters;
		job.Draw = 0;
		job.Partial = false;
		job.Batches = new();
		job.Phase = DrawPhase;
	}

	// The selected batches into the map, by budget; the map is cleared on the first draw frame.
	private void DrawCasters(MaskJob job, Func<bool> spent)
	{
		MaskFrame frame = job.Work[job.Index].Frame;
		Mark(GpuMark.ProbeMaskBegin);
		try
		{
			Context.IASetPrimitiveTopology(Vortice.Direct3D.PrimitiveTopology.TriangleList);
			Context.VSSetShaderResource(0u, _instanceStaticView);
			Context.VSSetConstantBuffer(0u, _maskShadowConstants);
			Context.RSSetState(frame.Raster);
			Context.OMSetDepthStencilState(_shadowDepth);
			Context.RSSetViewport(0f, 0f, MaskMapSize, MaskMapSize);
			Context.OMSetRenderTargets((ID3D11RenderTargetView?)null, _maskTarget);
			if (job.Draw == 0)
			{
				Context.ClearDepthStencilView(_maskTarget!, DepthStencilClearFlags.Depth, 1f, 0);
				var constants = new ShadowFrameGpu { ViewProjection = frame.ViewProjection, Origin = new Vector4(frame.Centre, 0f) };
				Context.UpdateSubresource(in constants, _maskShadowConstants!);
			}
			Context.IASetVertexBuffer(1u, _maskSlots!, 4u);
			Context.PSSetSampler(8u, _materialSampler);
			Context.PSSetConstantBuffer(6u, _shadowClipConstants);
			int first = job.Draw;
			for (; job.Draw < job.Draws.Length; job.Draw++)
			{
				if (job.Draw > first && spent())
				{
					FlushSlice(job);
					return;
				}
				var ((mesh, lod, appearance), casters) = (job.Draws[job.Draw].Key, job.Draws[job.Draw].Value);
				long batchStarted = Stopwatch.GetTimestamp();
				double batchCpu = ThreadMegaCycles();
				if (!_lodParts.TryGetValue((mesh, lod), out GpuPart[]? gpuParts))
				{
					continue;
				}
				// This batch's slots as they stand now, after the map's earlier ones in the ring.
				int start = job.Slots, count = 0;
				bool discard = job.SlotsDiscard;
				job.SlotsDiscard = false;
				MappedSubresource mapped = Context.Map(_maskSlots!, 0u, discard ? MapMode.WriteDiscard : MapMode.WriteNoOverwrite);
				try
				{
					unsafe
					{
						int* slots = (int*)mapped.DataPointer + start;
						for (int c = 0; c < casters.Chunks.Count; c++)
						{
							var chunk = casters.Chunks[c];
							for (int i = 0, n = casters.LengthOf(c); i < n; i++)
							{
								var (group, placement) = chunk[i];
								if (!group.Released && placement.Slot >= 0)
								{
									slots[count++] = placement.Slot;
								}
							}
						}
					}
				}
				finally
				{
					Context.Unmap(_maskSlots!, 0u);
				}
				if (count == 0)
				{
					continue;
				}
				job.Slots += count;
				double slotsMs = Stopwatch.GetElapsedTime(batchStarted).TotalMilliseconds;
				ShadowPart[] shadowParts = ShadowParts(mesh, gpuParts, appearance);
				double partsMs = Stopwatch.GetElapsedTime(batchStarted).TotalMilliseconds - slotsMs;
				foreach (ShadowPart s in shadowParts)
				{
					if (s.Skip)
					{
						continue;
					}
					job.Partial |= s.Pending;
					job.Triangles += (long)s.Part.Count * count / 3;
					if (s.Base == null)
					{
						Context.IASetInputLayout(_instanceLayout);
						Context.VSSetShader(_shadowVs);
						Context.PSSetShader(null);
					}
					else
					{
						Context.IASetInputLayout(_surfaceInstanceLayout);
						Context.VSSetShader(_shadowClipVs);
						Context.PSSetShader(_shadowClipPs);
						var clip = new ShadowClipGpu { UvTransform = s.UvTransform, Cut = new Vector4(s.Threshold, s.Alpha, 0f, 0f) };
						Context.UpdateSubresource(in clip, _shadowClipConstants!);
						Context.PSSetShaderResource(125u, s.Base);
						Context.IASetVertexBuffer(2u, s.Uv!, 8u);
					}
					DrawShadowPart(s.Part, count, start);
				}
				double batchMs = Stopwatch.GetElapsedTime(batchStarted).TotalMilliseconds;
				if (batchMs > SlowStepMs && job.Slow.Length == 0)
				{
					job.Slow = FormattableString.Invariant($"the batch of mesh {mesh:x16} ({count} instances, {gpuParts.Length} parts) took {batchMs:F1} ms ({ThreadMegaCycles() - batchCpu:F1} million cycles of the thread): slots {slotsMs:F1}, parts {partsMs:F1}, draws {batchMs - slotsMs - partsMs:F1}");
				}
			}
			job.AnyPartial |= job.Partial;
			job.Phase = MasksPhase;
			FlushSlice(job);
		}
		finally
		{
			Context.PSSetConstantBuffer(6u, null);
			Mark(GpuMark.ProbeMaskEnd);
			RestoreScenePass();
		}
	}

	// The slice's draws handed to the driver now: left queued, its work for them (several ms under a large map) lands in a
	// later call of any frame.
	private void FlushSlice(MaskJob job)
	{
		long started = Stopwatch.GetTimestamp();
		Context.Flush();
		double ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
		if (ms > SlowStepMs && job.Slow.Length == 0)
		{
			job.Slow = FormattableString.Invariant($"the flush of a draw slice took {ms:F1} ms");
		}
	}

	// One probe's compute pass on its map, copied for the readback.
	private void DispatchMask(MaskJob job, string probe)
	{
		MaskFrame frame = job.Work[job.Index].Frame;
		if (!job.Plan.Entries.TryGetValue(probe, out MaskEntry? entry) || entry.Frame != frame)
		{
			return;
		}
		MaskPoints points = entry.Points;
		if (_maskUploaded != points.Key)
		{
			Context.UpdateSubresource(new ReadOnlySpan<Vector4>(points.Data), _maskPointBuffer!, 0u, 0u, 0u);
			_maskUploaded = points.Key;
		}
		var constants = new MaskGpu
		{
			ViewProjection = frame.ViewProjection,
			Centre = new Vector4(frame.Centre, 0f),
			Sun = new Vector4(job.Plan.Sun, 0f),
			Bias = new Vector4(1.5f * frame.Texel, 0.2f, 1f / MaskMapSize, 0.15f / frame.Far),
			Count = new Vector4(MaskTexels / 4, 0f, 0f, 0f),
			Capture = new Vector4(points.Capture, MaskPointReach * MaskPointReach),
		};
		Mark(GpuMark.ProbeMaskBegin);
		Context.UpdateSubresource(in constants, _maskConstants!);
		Context.CSSetConstantBuffer(0u, _maskConstants);
		Context.CSSetShader(_maskCs);
		Context.CSSetShaderResource(0u, _maskPointView);
		Context.CSSetShaderResource(1u, _maskView);
		Context.CSSetSampler(0u, _maskCmp);
		Context.CSSetUnorderedAccessView(0u, _maskOutUav);
		Context.Dispatch((uint)((MaskTexels / 4 + 63) / 64), 1u, 1u);
		Context.CSSetUnorderedAccessView(0u, null);
		Context.CSSetShaderResource(0u, null);
		Context.CSSetShaderResource(1u, null);
		Context.CSSetConstantBuffer(0u, null);
		Context.CSSetShader(null);
		Context.CopyResource(_maskStaging!, _maskOut!);
		Mark(GpuMark.ProbeMaskEnd);
		_maskFlight = new MaskFlight(job, probe, job.Plan.MaskKey, job.Refresh, job.Stamp, Stopwatch.GetTimestamp(), _maskFrames, entry.Evaluated, job.Partial);
		job.Evaluated += entry.Evaluated;
		ProbeMasksDrawn++;
		if (job.Refresh)
		{
			ProbeMaskRefreshes++;
		}
	}

	private void FinishMaskJob(MaskJob job)
	{
		_maskJob = null;
		MaskJobsDone++;
		LastMaskJobMaxFrameMs = job.MaxFrameMs;
		LastMaskJobCpuMs = job.CpuMs;
		LastMaskJobFrames = job.Frames;
		MaskFrame widest = job.Work.Select(w => w.Frame).MaxBy(f => f.Half)!;
		ProbeMaskText = string.Create(System.Globalization.CultureInfo.InvariantCulture,
			$"{job.Probes} probe(s){(job.Refresh ? " (refresh)" : "")} on {job.Work.Length} map(s) of {job.Plan.Frames.Count}: {job.Evaluated} sun-facing texels within {MaskPointReach:0} m, read back {job.Known} known ({job.Off} off the fit), {(job.Known > 0 ? 100.0 * job.Shadowed / job.Known : 0):0.#} % in shadow; widest map {widest.Half * 2f:0} m across ({widest.Texel * 100f:0.#} cm texels), depth {widest.Far:0} m, back {job.Plan.Back:0} m; casters {job.Casters}, triangles {job.Triangles}, selections {job.Selections}{(job.AnyPartial ? ", cut-outs still loading" : "")}; UI thread {job.CpuMs:0.#} ms over {job.Frames} frames, at most {job.MaxFrameMs:0.##} ms in one ({MaskPhaseNames[Math.Clamp(job.MaxFramePhase, 0, MaskPhaseNames.Length - 1)]}, {job.MaxFrameGcMs:0.#} ms of it in garbage collection){(job.Slow.Length > 0 ? "; " + job.Slow : "")}");
		StudioLog.Info("reflections", $"probe world sun job done: {ProbeMaskText}");
	}

	// The points of one probe on the thread pool; the result is taken on a later frame.
	private void PreparePoints(ReflectionProbeState.Chosen c, string key)
	{
		if (_maskPointsTask is { } task)
		{
			if (!task.IsCompleted)
			{
				return;
			}
			_maskPointsTask = null;
			if (task.IsFaulted)
			{
				_maskBroken = true;
				StudioLog.Error("reflections", $"probe world sun points of {_maskPointsWanted} not computed: probes keep the depth march until Studio restarts", task.Exception?.GetBaseException() ?? new InvalidOperationException("no exception"));
				return;
			}
			if (_maskPoints.Count >= 2 * ReflectionProbeState.MaxProbes)
			{
				_maskPoints.Clear();
			}
			_maskPoints[task.Result.Key] = task.Result;
			if (task.Result.Key == key)
			{
				return;
			}
		}
		ReflectionProbeState.ProbeData data = ReflectionProbeState.DataOf(c.Probe.Data)!;
		var faces = ParseFaceMap(ProbeFaceMap);
		Quaternion rotation = c.Transform.Rotation;
		Vector3 capture = c.Transform.Position + Vector3.Transform(c.Probe.CaptureOffset, rotation) + ProbeCaptureShift;
		_maskPointsWanted = key;
		_maskPointsTask = Task.Run(() =>
		{
			long started = Stopwatch.GetTimestamp();
			MaskPoints points = Points(key, data.Texels, faces, rotation, capture);
			LastProbeMaskPointsMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
			Touch();
			return points;
		});
	}

	// Each relit texel's surface point as Relight finds it: the cube direction into the probe's frame, the .envprobe texel it
	// falls on, the planar depth along it; then turned with the node, moved to the capture point, into view space.
	private static MaskPoints Points(string key, byte[] src, (int U, float Su, int V, float Sv)[] faces, Quaternion rotation, Vector3 capture)
	{
		DecodedProbe d = Decode(src, faces);
		Quaternion toProbe = Quaternion.Inverse(rotation);
		var data = new Vector4[2 * MaskTexels];
		for (int f = 0; f < 6; f++)
		{
			for (int y = 0; y < ProbeSize; y++)
			{
				for (int x = 0; x < ProbeSize; x++)
				{
					int o = (f * ProbeSize + y) * ProbeSize + x;
					Vector3 view = CubeDirection(f, (2f * x + 1f) / ProbeSize - 1f, (2f * y + 1f) / ProbeSize - 1f);
					Vector3 local = Vector3.Transform(Coordinates.ViewToGame(view), toProbe);
					var (face, px, py, major) = ProbeTexel(local, faces);
					int k = (face * ProbeSource + py) * ProbeSource + px;
					if (d.Sky[k] >= 1f || !float.IsFinite(d.Depth[k]))
					{
						continue;
					}
					Vector3 world = capture + Vector3.Transform(local / major * d.Depth[k], rotation);
					Vector3 normal = Vector3.Transform(d.Normal[k], rotation);
					data[2 * o] = new Vector4(Coordinates.GameToView(world), 0f);
					data[2 * o + 1] = new Vector4(Coordinates.GameToView(normal), 1f);
				}
			}
		}
		return new MaskPoints(key, data, Coordinates.GameToView(capture));
	}

	// The GPU resources on the thread pool, asked the first time the switch is met on; taken once made.
	private void StartMaskResources()
	{
		if (_maskCs != null)
		{
			return;
		}
		_maskInit ??= Task.Run(CreateMaskResources);
		if (!_maskInit.IsCompleted)
		{
			return;
		}
		if (_maskInit.IsFaulted)
		{
			throw _maskInit.Exception?.GetBaseException() ?? new InvalidOperationException("probe world sun resources not made");
		}
		MaskResources r = _maskInit.Result;
		_maskTexture = r.Texture;
		_maskTarget = r.Target;
		_maskView = r.View;
		_maskPointBuffer = r.PointBuffer;
		_maskPointView = r.PointView;
		_maskOut = r.Out;
		_maskOutUav = r.OutUav;
		_maskStaging = r.Staging;
		_maskConstants = r.Constants;
		_maskShadowConstants = r.ShadowConstants;
		_maskCmp = r.Cmp;
		_maskCs = r.Cs;
		StudioLog.Info("reflections", FormattableString.Invariant($"probe world sun masks ready: a {MaskMapSize} px map, {MaskTexels} texels a probe, made off the UI thread in {r.Ms:F0} ms"));
	}

	private MaskResources CreateMaskResources()
	{
		long started = Stopwatch.GetTimestamp();
		WarmMaskCode();
		ReadOnlyMemory<byte> code = ShaderCache.Compile(MaskShader, "MaskCS", "NCWE.ProbeMask", "cs_5_0");
		ID3D11Texture2D texture = Device.CreateTexture2D(new Texture2DDescription
		{
			Width = MaskMapSize,
			Height = MaskMapSize,
			MipLevels = 1u,
			ArraySize = 1u,
			Format = Format.R32_Typeless,
			SampleDescription = new SampleDescription(1u, 0u),
			Usage = ResourceUsage.Default,
			BindFlags = BindFlags.DepthStencil | BindFlags.ShaderResource,
		});
		ID3D11Buffer points = Device.CreateBuffer(new BufferDescription((uint)(2 * MaskTexels * 16), BindFlags.ShaderResource, ResourceUsage.Default, CpuAccessFlags.None, ResourceOptionFlags.BufferStructured, 16u));
		ID3D11Buffer output = Device.CreateBuffer(new BufferDescription((uint)MaskTexels, BindFlags.UnorderedAccess, ResourceUsage.Default, CpuAccessFlags.None, ResourceOptionFlags.BufferStructured, 4u));
		return new MaskResources(
			texture,
			Device.CreateDepthStencilView(texture, new DepthStencilViewDescription { Format = Format.D32_Float, ViewDimension = DepthStencilViewDimension.Texture2D }),
			Device.CreateShaderResourceView(texture, new ShaderResourceViewDescription
			{
				Format = Format.R32_Float,
				ViewDimension = Vortice.Direct3D.ShaderResourceViewDimension.Texture2D,
				Texture2D = new Texture2DShaderResourceView { MostDetailedMip = 0u, MipLevels = 1u },
			}),
			points,
			Device.CreateShaderResourceView(points),
			output,
			Device.CreateUnorderedAccessView(output),
			Device.CreateBuffer(new BufferDescription((uint)MaskTexels, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read, ResourceOptionFlags.None, 0u)),
			Device.CreateBuffer((uint)Marshal.SizeOf<MaskGpu>(), BindFlags.ConstantBuffer),
			Device.CreateBuffer((uint)Marshal.SizeOf<ShadowFrameGpu>(), BindFlags.ConstantBuffer),
			Device.CreateSamplerState(new SamplerDescription
			{
				Filter = Filter.ComparisonMinMagMipLinear,
				AddressU = TextureAddressMode.Clamp,
				AddressV = TextureAddressMode.Clamp,
				AddressW = TextureAddressMode.Clamp,
				ComparisonFunc = ComparisonFunction.LessEqual,
				MaxLOD = float.MaxValue,
			}),
			Device.CreateComputeShader(code.Span),
			Stopwatch.GetElapsedTime(started).TotalMilliseconds);
	}

	// The job's methods and its batch table compiled here on the thread pool, so the first job's frames do not pay the JIT.
	private static void WarmMaskCode()
	{
		try
		{
			const System.Reflection.BindingFlags any = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static
				| System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly;
			string[] names = { "StartMaskJob", "StartRefresh", "StepMaskJob", "EndFit", "BeginSelect", "SelectCasters", "Settle", "DrawCasters", "DispatchMask",
				"FinishMaskJob", "ReadProbeMask", "FitIntoPlan", "BoundsOf", "Holds", "PointsKey", "ShadowParts", "DrawShadowPart", "CastsSunUncached", "FlushSlice", "CoarseLod",
				"ShadowLod", "Meets", "RestoreScenePass", "UpdateProbeMasks" };
			// Reflection stays: PrepareMethod takes a method handle, which only reflection hands out.
			foreach (System.Reflection.MethodInfo m in typeof(D3DRenderer).GetMethods(any).Where(m => names.Contains(m.Name) && !m.IsGenericMethodDefinition))
			{
				System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(m.MethodHandle);
			}
			foreach (System.Reflection.MethodInfo m in typeof(MeshShadowFlags).GetMethods(any).Where(m => m.Name is "Casts" or "NodeFlags" or "TryParseId" or "MeshFlagsOf"))
			{
				System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(m.MethodHandle);
			}
			var batches = new Dictionary<(ulong Mesh, uint Lod, string? Appearance), CasterBatch>();
			for (ulong i = 0; i < 64; i++)
			{
				if (!batches.TryGetValue((i, 0u, null), out var list))
				{
					batches[(i, 0u, null)] = list = new CasterBatch();
				}
			}
			_ = batches.ToArray();
		}
		catch (Exception ex)
		{
			StudioLog.Warn("reflections", $"probe world sun code not compiled ahead: the first job compiles it ({ex.GetType().Name}: {ex.Message})");
		}
	}

	// The mask in flight, when the GPU has written it: its bytes into visibilities for the probe's state.
	private unsafe void ReadProbeMask()
	{
		if (_maskFlight is not { } flight)
		{
			return;
		}
		if (Context.Map(_maskStaging!, 0u, MapMode.Read, Vortice.Direct3D11.MapFlags.DoNotWait, out MappedSubresource mapped).Failure)
		{
			if (_maskFrames - flight.Frame > MaskReadbackFrames)
			{
				StudioLog.Warn("reflections", $"probe world sun mask of {flight.Probe} not back after {MaskReadbackFrames} frames: asked again");
				_maskFlight = null;
				if (!flight.Refresh && _maskStates.TryGetValue(flight.Probe, out MaskState? lost) && lost.Key == flight.Key)
				{
					lost.Key = "";
				}
			}
			return;
		}
		var visibility = new float[MaskTexels];
		int shadowed = 0, known = 0;
		try
		{
			byte* bytes = (byte*)mapped.DataPointer;
			for (int i = 0; i < MaskTexels; i++)
			{
				byte b = bytes[i];
				visibility[i] = b == 255 ? -1f : b / 254f;
				if (b != 255)
				{
					known++;
					shadowed += b < 127 ? 1 : 0;
				}
			}
		}
		finally
		{
			Context.Unmap(_maskStaging!, 0u);
		}
		_maskFlight = null;
		LastProbeMaskReadbackMs = Stopwatch.GetElapsedTime(flight.Issued).TotalMilliseconds;
		LastProbeMaskReadbackFrames = _maskFrames - flight.Frame;
		if (ReferenceEquals(flight.Job, _maskJob))
		{
			flight.Job.Known += known;
			flight.Job.Shadowed += shadowed;
			flight.Job.Off += Math.Abs(known - flight.Evaluated);
		}
		if (!_maskStates.TryGetValue(flight.Probe, out MaskState? state) || state.Key != flight.Key)
		{
			return;
		}
		state.Stamp = flight.Stamp;
		state.At = Environment.TickCount64;
		if (!flight.Refresh)
		{
			state.Visibility = known > 0 ? visibility : null;
			state.Ready = true;
			state.Partial = flight.Partial;
			return;
		}
		if (state.Partial)
		{
			state.PartialRedraws++;
		}
		state.Partial = flight.Partial;
		// A refresh, drawn on the same frame, replaces the mask only where the world changed it: over 0.5 % of the known texels
		// moved by more than a quarter. A texel known to one and not the other moved.
		float[]? before = state.Visibility;
		int moved = 0;
		if (before == null)
		{
			moved = known;
		}
		else
		{
			for (int i = 0; i < MaskTexels; i++)
			{
				float a = before[i], b = visibility[i];
				moved += (a < 0f) != (b < 0f) || MathF.Abs(a - b) > 0.25f ? 1 : 0;
			}
		}
		state.Refreshes++;
		state.Settled = moved <= Math.Max(known, 1) / 200;
		if (!state.Settled)
		{
			state.Visibility = known > 0 ? visibility : null;
			state.Generation++;
			ProbeMaskChanges++;
		}
	}
}
