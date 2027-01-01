// SPDX-License-Identifier: GPL-3.0-only
// The game's own global illumination in the game render.
// The game without ray tracing lights its scene
// with a probe GI that cannot be switched off (GlobaIlluminationRange High or Ultra). Its data is baked per 64 m cell in
// basegame_3_nightcity_gi.archive (base\worlds\03_night_city\sectors\_generated\global_illumination\x_y_z.gidata): no
// light, only geometry, albedo, visibility and transfer weights, relit by the game while it runs. The fields read follow
// WolvenKit's CGIDataReader.
// - GiCells (below) reads the cells whose centre lies within the game's streaming distance of the camera (153 m, the
//   worldGINode streamingDistance), on its own below-normal thread, through Studio's archive reader. It wakes only when
//   a drawn frame's camera moved by a few metres: no timer. A cell is decoded once: its bricks (4 m, one normal each), its probes (position, six ambient-cube faces, each a list of factors into the
//   bricks and a sky visibility), its tetrahedra (four probes, four neighbours) and its 32³ lookup grid, and the bricks'
//   points (GiPoints: 0.25 m apart, each with its own colour).
// - The GPU set: the cells of a 7 x 7 x 7 window around the camera's cell, in structured buffers (t1 to t5 of the pass,
//   ready-state layer "gi").
// - Relight, only when the cell set, the sun, the sun's map or the lamps change, as the game's m_giLitBrickLights has it for each
//   point: DirectCS lights every point of a brick by the sun (one tap of the sun map, SunShadow.cs) and the lamps, times
//   (albedo / pi + lightScaleCompensation), and keeps the brick's mean; GatherCS sums each probe face's factors (weight / 4096)
//   into the face's light and keeps its sky visibility (dead probes, with neither, are marked -1); BounceCS gives each brick back
//   what its probes gathered, times lerp(1, albedo, multiBouceSaturation) and multiBouceScale. The game goes round once a
//   frame and never stops; here the last two go round GiRounds times at a relight, where little is left to add.
// - The lamps, as the game's m_giLitBrickLights does: the lights Studio uploads this frame
//   (UploadPreviewLights hands each one to KeepGiLight, units, outdoor lamps off by day and area cones applied), except the
//   emissive stand-ins (the game's emissiveScale is 0), each times its node's scaleGI / 100 (a light with 0 is left out) and
//   the environment's localLightsScale. A brick takes the first 32 lamps whose radius + 3 m holds it: windowed inverse square
//   (1 - (d^2/r^2)^2)^2 / max(d^2, 1e-4), or 1 - d/r for a linear light, times N.L and the spot's cone, no shadow and no light
//   channel (the game's shader has neither). A lamp whose intensity x scaleGI / 100 has a square of 0.01 or less is left out, as
//   the game's list leaves it. By day the lamps' part is divided by the day gain, as
//   the material counts lamps against the sun. The lamp list (at most 256, those reaching the loaded cells) is rebuilt only
//   when an uploaded light or a light node changes.
// - The lamps' scale, so that a lamp's bounce keeps the game's ratio to its direct light:
//   [read] game, CPU (exe 2.5 at 0x14349a91a-0x14349a95a): a GI lamp's colour is the light's colour x 1/(4 pi) x scaleGI x
//   0.01; lamps with a radius of 0.25 m or less are left out (0x14349a922).
//   [read] game, m_giLitBrickLights (blob 00668_00b8dff8): each lamp adds colour / 64 x N.L x falloff x cone, the sum times
//   a constant (localLightsScale); the sun's term in the same sum also takes / 64, and both feed (albedo / pi +
//   compensation). So / 64 is a scale of the bricks' whole irradiance, not of the lamps against the sun.
//   [inferred] 1/(4 pi) turns the light's flux into the intensity its direct light uses (the same constant scales light
//   colours in place at 0x1435ba91a and 0x1435bb2a2; the direct shader was not read). The bounce's irradiance is then the
//   direct irradiance a surface at the brick would get, x scaleGI / 100 x localLightsScale.
//   Studio: PreviewLight.Color is linear colour x candela x 2^EV x 4 pi / 45 (LightUnits.cs), and its direct light
//   on a surface is pi x Color x falloff x N.L (the shader's BRDF line, diffuse / pi x Color x ... x pi). So a lamp here
//   is pi x Color x scaleGI / 100 x localLightsScale.
// - The pass, once per drawn frame after the kept depth (ScreenReflections.cs CaptureKeptFrame), at half resolution
//   (Ultra: full): each texel's position and normal from the kept depth, its cell, the lookup grid's tetrahedron, a walk
//   through the neighbours of at most 9 steps, the barycentric weights of the four probes, each probe's three faces chosen
//   by the normal (ambient cube). Output: rgb the sun bounce, a the sky visibility over an open field's (sides 0.5, up 1),
//   and a second target with the texel's distance and its coverage (0 outside the loaded cells, faded out from 120 to
//   150 m). A pass whose camera, set and light are those of the last one is not drawn again.
// - Shading: the material shader reads it back through the kept camera with a depth-aware upsample (as the
//   ambient occlusion). By day the bounce replaces the sky term's ground half (Studio's fixed stand-in for it), the sky
//   half takes min(sky maps, probes' sky visibility) so the two occlusions do not darken a pixel twice, and the ambient
//   occlusion multiplies both. In the lights-only view the probes' sky visibility takes its share (half) of the flat
//   night ambient and the lamps' bounce is added, cut by the occlusion like the day's. The sun, the lamps' direct light and
//   the reflections are unchanged.
// - Off: no thread work, no buffer, no texture (released at the switch). In the shader one uniform branch on
//   StudioParams[30].x; with it folded to false, fxc gives the material entries the slots and temps of the build before.
// Guards: every shader loop has a constant bound (the walk 9 steps, a probe face 4096 factors); a cell whose indices or
// floats do not check out is not used and is logged once; a pass whose size or camera is not finite is skipped and logged
// once.
// Keys: effects.gi ("off", "high", "ultra", or 0 to 2; the game render sets high), effects.gi_strength (0 to 2, the
// bounce's gain, 1 = the game's weights), effects.gi_lamps (the lamps' bounce, default on), debug.gi_view ("off", "bounce",
// "sky", or 0 to 2), debug.gi_every_frame (the pass on every drawn frame, for timing).
// GPU time: frame_rate.gi_gpu_ms (the pass), frame_rate.gi_light_gpu_ms (the last relight); state under effects.gi_state.
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using NCWE.Core;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

namespace NCWE.Render;

[StructLayout(LayoutKind.Sequential)]
internal struct GiU4
{
	public uint X, Y, Z, W;

	public GiU4(uint x, uint y, uint z, uint w)
	{
		X = x;
		Y = y;
		Z = z;
		W = w;
	}
}

// One decoded cell: what the GPU set needs, in cell-local indices.
internal sealed class GiCell
{
	public (int X, int Y, int Z) Key;

	// The core's minimum corner (game space): the cell index x 64.
	public Vector3 Core;

	// Per brick: (its minimum corner, normal axis 0..5 for +X, -X, +Y, -Y, +Z, -Z, plus 8 where the bake says no sun comes).
	public Vector4[] Bricks = Array.Empty<Vector4>();

	// Per brick: (first point, points, first bounce, bounces).
	public GiU4[] Spans = Array.Empty<GiU4>();

	// GiPoints.Pack.
	public uint[] Points = Array.Empty<uint>();

	// The light that comes back to a brick: (the share of it, the probe's face).
	public Vector4[] Bounces = Array.Empty<Vector4>();

	// Six per probe: (first factor, factor count, 0, sky visibility x 4096 | dead << 16).
	public GiU4[] Faces = Array.Empty<GiU4>();

	// Weight (1/4096) in the low 16 bits, brick index in the high 16.
	public uint[] Factors = Array.Empty<uint>();

	// Per tetrahedron: four probe indices (their bit 15: walled off, the tetrahedron's own mark), four neighbours (0xFFFF none), two per uint.
	public GiU4[] Tets = Array.Empty<GiU4>();

	// Three per tetrahedron: the barycentric rows over core-relative positions (lambda_i = dot(r.xyz, p) + r.w).
	public Vector4[] Rows = Array.Empty<Vector4>();

	// 32³ voxels of 2 m over the 64 m core, x fastest, two entries each: the starting tetrahedra of the four nets, 16 bits
	// each (0xFFFF none), in the order of GiVolume.Net. The nets share no tetrahedron.
	public uint[] Lookup = Array.Empty<uint>();

	public int Probes;

	public int DeadProbes;

	public int MaxFactorsPerFace;

	// Mean sky visibility per face over the live probes, for the reply.
	public float[] SkyMean = new float[6];

	public long Bytes => Bricks.Length * 16L + Spans.Length * 16L + Points.Length * 4L + Bounces.Length * 16L + Faces.Length * 16L + Factors.Length * 4L + Tets.Length * 16L + Rows.Length * 16L + Lookup.Length * 4L;

	public double ReadMs, DecodeMs;
}

// The GPU set, built by the reader thread from the cells of the window; its arrays are dropped once uploaded.
internal sealed class GiSet
{
	public long Version;

	// The window's minimum cell (game cell indices).
	public (int X, int Y, int Z) Origin;

	public Vector4[]? Bricks, Bounces;

	public GiU4[]? Faces, Spans;

	public uint[]? Points;

	public uint[]? Factors;

	public GiU4[]? Tets;

	public Vector4[]? Rows;

	public uint[]? Lookup;

	// Per window cell (7³): (probe base, tetrahedron base, lookup slot, 1 when loaded).
	public GiU4[]? Window;

	public int BrickCount, PointCount, FaceCount, FactorCount, TetCount, CellCount;

	public long Bytes;
}

public sealed partial class D3DRenderer
{
	public static readonly string[] GlobalIlluminationNames = { "off", "high", "ultra" };

	public static readonly string[] GlobalIlluminationViews = { "off", "bounce", "sky" };

	// Coverage fades out between these distances from the eye.
	private const float GiFadeStart = 120f, GiFadeEnd = 150f;

	// The probes' sky visibility of an open field: a side face sees half its hemisphere's sky [inferred].
	private const float GiSideSky = 0.5f;

	// The sky's share of the flat night ambient that the probes' sky visibility takes.
	private const float GiNightSkyShare = 0.5f;

	// The master environment's GlobalIlluminationSettings: localLightsScale 1.1 scales the lamps' sum, lightScaleCompenensation
	// 0.025 is added to albedo / pi (the game's m_giLitBrickLights, COM rows 2.x and 3.w; the field mapping is inferred).
	private const float GiLocalLightsScale = 1.1f, GiLightCompensation = 0.025f;

	// The game's caps: 512 lamps a cell (Studio uploads at most 256 lights), 32 a brick, a lamp reaching a brick within its radius
	// + 3 m.
	internal const int GiMaxLamps = 256;

	[StructLayout(LayoutKind.Sequential)]
	private struct GiLamp
	{
		// Game space: (position, radius), (irradiance colour, flags: bit 0 windowed inverse square), (spot axis, the cone's scale
		// and bias as two halves; 0 and 1 without a cone): the game's SimpleLight.
		public Vector4 Position, Colour, Axis;
	}

	// The irradiance of Studio's direct light per unit of PreviewLight.Color and of falloff (the pi of its BRDF line).
	private const float StudioIrradiancePerColour = MathF.PI;

	// PreviewLight.Color (4 pi / 45 of the game's intensity) to that intensity: the game's list leaves out a lamp whose intensity x
	// scaleGI / 100 has a square of 0.01 or less, and one of a radius of 0.25 m or less.
	private const float GameIntensityPerColour = 45f / (4f * MathF.PI), GiLampFloor = .01f, GiLampRadiusFloor = .25f;

	// Rounds of the light between bricks and probes at a relight.
	private const int GiRounds = 12;

	private ID3D11Buffer? _giLamps;

	private ID3D11ShaderResourceView? _giLampsView;

	// What UploadPreviewLights uploaded this frame (absolute view space), kept while GI is on.
	private readonly PreviewLight[] _giLampIn = new PreviewLight[GiMaxLamps];

	private readonly GiLamp[] _giLampOut = new GiLamp[GiMaxLamps];

	private bool _giLampDirty = true;

	private int _giLampKept = -1, _giLampCount;

	private long _giLampNodes = -1, _giLampVersion;

	private static bool _giLampsOn = true;

	public static bool GlobalIlluminationLamps { get => _giLampsOn; set { _giLampsOn = value; Touch(); } }

	public static int GlobalIlluminationLampCount { get; private set; }

	public static int GlobalIlluminationLampsScaled { get; private set; }

	// From UploadPreviewLights, for each light once its colour, units, day switch and cone are set: keeps it for
	// the lamps' bounce. Off, nothing is kept.
	private void KeepGiLight(int i, in PreviewLight light)
	{
		if (_giLevel == 0 || (uint)i >= GiMaxLamps)
		{
			return;
		}
		if (!MemoryMarshal.AsBytes(new ReadOnlySpan<PreviewLight>(in light)).SequenceEqual(MemoryMarshal.AsBytes(new ReadOnlySpan<PreviewLight>(in _giLampIn[i]))))
		{
			_giLampIn[i] = light;
			_giLampDirty = true;
		}
	}

	// The lamp list for the relight, rebuilt when an uploaded light, the light count, a light node or the loaded cells changed.
	// Returns the lamps' version.
	private long UpdateGiLamps()
	{
		int count = GatherLights && _giLampsOn ? Math.Min(_previewCount, GiMaxLamps) : 0;
		long nodes = LightNodeState.Version;
		if (!_giLampDirty && count == _giLampKept && nodes == _giLampNodes)
		{
			return _giLampVersion;
		}
		_giLampDirty = false;
		_giLampKept = count;
		_giLampNodes = nodes;
		// The loaded window's bounds in game space, each lamp's reach (radius + 3 m) tested against it.
		Vector3 low = new Vector3(_giOrigin.X, _giOrigin.Y, _giOrigin.Z) * 64f, high = low + new Vector3(GiCells.Window * 64f);
		int n = 0, scaled = 0;
		for (int i = 0; i < count; i++)
		{
			PreviewLight l = _giLampIn[i];
			LightNodeState.LightNode? node = LightNodeState.AtView(l.Position);
			if (node is { Unit: LightNodeState.DirectUnit } || !(l.Radius > 0f) || !float.IsFinite(l.Radius + l.Position.X + l.Position.Y + l.Position.Z + l.Color.X + l.Color.Y + l.Color.Z))
			{
				continue;
			}
			float scale = (node?.ScaleGI ?? 100f) / 100f;
			if (scale != 1f)
			{
				scaled++;
			}
			if (scale <= 0f || l.Radius <= GiLampRadiusFloor || (l.Color * (scale * GameIntensityPerColour)).LengthSquared() <= GiLampFloor)
			{
				continue;
			}
			Vector3 p = Coordinates.ViewToGame(l.Position);
			Vector3 nearest = Vector3.Clamp(p, low, high);
			float reach = l.Radius + 3f;
			if (Vector3.DistanceSquared(nearest, p) > reach * reach)
			{
				continue;
			}
			bool cone = l.Spot > 0.5f && l.CosInner - l.CosOuter > -1f;
			float coneScale = cone ? 1f / MathF.Max(l.CosInner - l.CosOuter, 1e-3f) : 0f, coneBias = cone ? -l.CosOuter * coneScale : 1f;
			Vector3 axis = cone && l.Direction.LengthSquared() > 1e-8f ? Vector3.Normalize(Coordinates.ViewToGame(l.Direction)) : Vector3.UnitZ;
			uint halves = BitConverter.HalfToUInt16Bits((Half)coneScale) | ((uint)BitConverter.HalfToUInt16Bits((Half)coneBias) << 16);
			uint flags = node?.Attenuation == "LA_Linear" ? 0u : 1u;
			_giLampOut[n++] = new GiLamp
			{
				Position = new Vector4(p, l.Radius),
				Colour = new Vector4(l.Color * (StudioIrradiancePerColour * scale * GiLocalLightsScale), BitConverter.UInt32BitsToSingle(flags)),
				Axis = new Vector4(axis, BitConverter.UInt32BitsToSingle(halves)),
			};
		}
		_giLampCount = n;
		GlobalIlluminationLampCount = n;
		GlobalIlluminationLampsScaled = scaled;
		if (n > 0)
		{
			if (_giLamps == null)
			{
				_giLamps = Structured(new GiLamp[GiMaxLamps], false, out _giLampsView, out _);
				GlobalIlluminationMegabytes = (_giBufferBytes + _giSize.W * (double)_giSize.H * 12.0) / 1048576.0;
			}
			Context.UpdateSubresource(_giLampOut, _giLamps);
		}
		return ++_giLampVersion;
	}

	private static int _giLevel;

	// 0 = off, 1 = high (half resolution), 2 = ultra (full resolution).
	public static int GlobalIlluminationLevel
	{
		get => _giLevel;
		set
		{
			value = Math.Clamp(value, 0, GlobalIlluminationNames.Length - 1);
			if (value != _giLevel)
			{
				_giLevel = value;
				if (value == 0)
				{
					GiCells.Off();
				}
				Touch();
			}
		}
	}

	private static float _giStrength = 1f;

	public static float GlobalIlluminationStrength { get => _giStrength; set { _giStrength = Math.Clamp(value, 0f, 2f); Touch(); } }

	private static int _giDebugView;

	public static int GlobalIlluminationView { get => _giDebugView; set { _giDebugView = Math.Clamp(value, 0, GlobalIlluminationViews.Length - 1); Touch(); } }

	// Timing only: the pass runs on every drawn frame, as while the camera moves (debug.gi_every_frame).
	public static bool GlobalIlluminationEveryFrame { get; set; }

	public static double LastGiGpuMs { get; private set; } = double.NaN;

	public static double LastGiLightGpuMs { get; private set; } = double.NaN;

	public static long GlobalIlluminationPasses { get; private set; }

	public static long GlobalIlluminationRelights { get; private set; }

	public static double GlobalIlluminationMegabytes { get; private set; }

	public static double LastGiUploadMs { get; private set; }

	[StructLayout(LayoutKind.Sequential)]
	private struct GiPassGpu
	{
		// The kept frame's clip space to camera-relative view space; Eye (its origin, the depth mip); Size (width, height,
		// fade start, fade end); Win (the window's minimum cell, its size); Misc (the side faces' open-field sky, the GI volumes, 0, 0); Clip
		// (the kept view-projection's fourth column: a point's planar depth, which the material shader compares).
		public Vector4 R0, R1, R2, R3, Eye, Size, Win, Misc, Clip;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct GiLightGpu
	{
		// Sun (game space direction toward the sun, 1 when lit); its colour; the sun map's rows and centre (view space, w = 1
		// while valid); the counts (bricks, probe faces), a gain on the gather (1); the lamps (count, the albedo's compensation,
		// 1 / the day gain, 0).
		public Vector4 Sun, SunColour, R0, R1, R2, R3, Centre, Counts, Lamps;
	}

	private ID3D11Buffer? _giBricks, _giSpans, _giPoints, _giBounces, _giDirect, _giBrickLit, _giFaces, _giFactors, _giProbeLit, _giTets, _giRows, _giLookup, _giWindow, _giPassConstants, _giLightConstants;

	private ID3D11ShaderResourceView? _giBricksView, _giSpansView, _giPointsView, _giBouncesView, _giDirectView, _giBrickLitView, _giFacesView, _giFactorsView, _giProbeLitView, _giTetsView, _giRowsView, _giLookupView, _giWindowView;

	private ID3D11UnorderedAccessView? _giDirectUav, _giBrickLitUav, _giProbeLitUav;

	private ID3D11ComputeShader? _giDirectCs, _giBounceCs, _giGatherCs;

	private ID3D11PixelShader? _giPs;

	private ID3D11SamplerState? _giCmp;

	private ID3D11Texture2D? _giTexture, _giInfoTexture;

	private ID3D11RenderTargetView? _giTarget, _giInfoTarget;

	private ID3D11ShaderResourceView? _giTextureView, _giInfoView;

	private (uint W, uint H) _giSize;

	private long _giUploaded = -1;

	private (int X, int Y, int Z) _giOrigin;

	private int _giBrickCount, _giFaceCount;

	private long _giBufferBytes;

	private string _giLit = "";

	// The relight key without the lamps, and when the bricks were last relit: while lights stream in, a change of the lamps
	// alone waits GiLampSettleMs since the last relight, so one relight takes a burst of sector lights.
	private string _giLitBase = "";

	private long _giLitAt;

	private const double GiLampSettleMs = 250.0;

	// While the view moves (ViewScale.cs) the nearest lamps change all the time: a relight four times a second was a frame in ten made late.
	private const double GiLampMotionMs = 1000.0;

	private bool _giRelightDue;

	private bool _giKept, _giBroken, _giSkipLogged, _giDataLogged;

	private (CameraFrame Frame, long Set, long Relights, uint W, uint H, long Volumes) _giLastPass;

	private bool GlobalIlluminationOn => GlobalIlluminationLevel > 0 && !_giBroken && !GameWorldOff && !TransparentCapture;

	private bool GlobalIlluminationValid => GlobalIlluminationOn && _giKept && _depthKept && _giTextureView != null;

	// The material pass's views (binds them with the kept frame's): null while GI is not valid.
	private ID3D11ShaderResourceView? _giTexBound => GlobalIlluminationValid ? _giTextureView : null;

	private ID3D11ShaderResourceView? _giInfoBound => GlobalIlluminationValid ? _giInfoView : null;

	// StudioParams[30] = (1 while valid, bounce gain, debug view, night sky share), [31] = (width, height, 0, 0).
	private void GlobalIlluminationValues(Vector4[] values)
	{
		bool valid = GlobalIlluminationValid;
		values[30] = new Vector4(valid ? 1f : 0f, GlobalIlluminationStrength, GlobalIlluminationView, GiNightSkyShare);
		values[31] = new Vector4(_giSize.W, _giSize.H, 0f, 0f);
	}

	// After PrepareReflections: the textures for this frame's material pass.
	private void PrepareGlobalIllumination(CameraFrame frame)
	{
		Context.PSSetShaderResource(113u, _giTexBound);
		Context.PSSetShaderResource(114u, _giInfoBound);
	}

	// Ready state (ReadyState.cs, layer "gi"): cells to read, a set not uploaded, a relight due.
	internal int ReadyGlobalIllumination()
	{
		if (!GlobalIlluminationOn)
		{
			return 0;
		}
		return GiCells.Pending + (GiCells.Set is { } set && set.Version != _giUploaded ? 1 : 0) + (_giRelightDue ? 1 : 0);
	}

	private const string GiShader = @"
cbuffer GiPass : register(b8) { float4 R0; float4 R1; float4 R2; float4 R3; float4 Eye; float4 Size; float4 Win; float4 Misc; float4 Clip; };
cbuffer GiLight : register(b9) { float4 Sun; float4 SunColour; float4 S0; float4 S1; float4 S2; float4 S3; float4 SunCentre; float4 Counts; float4 LampInfo; };
static const float PI = 3.14159265;
static const float3 Axes[6] = { float3(1, 0, 0), float3(-1, 0, 0), float3(0, 1, 0), float3(0, -1, 0), float3(0, 0, 1), float3(0, 0, -1) };
// A brick's light before any comes back: the mean over its points, 0.25 m apart, each with its own colour (GiPoints).
StructuredBuffer<float4> Bricks : register(t0);
Texture2D<float> SunMap : register(t1);
SamplerComparisonState Cmp : register(s0);
RWStructuredBuffer<float4> BrickLit : register(u0);
// The lamps (the game's SimpleLight): (position, radius), (irradiance colour, flags), (spot axis, cone scale and bias as halves).
struct GiLamp { float4 position; float4 colour; float4 axis; };
StructuredBuffer<GiLamp> Lamps : register(t2);
StructuredBuffer<uint4> Spans : register(t3);
StructuredBuffer<uint> Points : register(t4);
float SunAt(float3 p) {
  if (SunCentre.w < .5) return 1;
  float4 s = mul(float4(float3(p.x, p.z, -p.y) - SunCentre.xyz, 1), float4x4(S0, S1, S2, S3));
  float2 uv = s.xy*float2(.5, -.5) + .5;
  return all(uv > 0) && all(uv < 1) && s.z < 1 ? SunMap.SampleCmpLevelZero(Cmp, uv, s.z - .0005) : 1;
}
[numthreads(16, 1, 1)]
void DirectCS(uint3 id : SV_DispatchThreadID) {
  uint i = id.x;
  if (i >= (uint)Counts.x) return;
  float4 b = Bricks[i];
  uint4 span = Spans[i];
  uint facing = (uint)b.w, points = min(span.y, 2047u);
  float3 n = Axes[min(facing & 7, 5u)], middle = b.xyz + 2, c = 0;
  float NoL = facing < 8 && Sun.w > .5 ? saturate(dot(n, Sun.xyz)) : 0;
  uint close[32], used = 0, lamps = min((uint)LampInfo.x, 256u);
  for (uint k = 0; k < lamps && used < 32; k++) {
    float3 v = Lamps[k].position.xyz - middle; float reach = Lamps[k].position.w + 3;
    if (dot(v, v) < reach*reach) close[used++] = k;
  }
  if (NoL > 0 || used > 0) for (uint q = 0; q < points; q++) {
    uint s = Points[span.x + q];
    float3 p = b.xyz + float3(s & 15, (s >> 4) & 15, (s >> 8) & 15)*.25 + n*.125;
    float3 albedo = float3(((s >> 12) & 127)/127.0, ((s >> 19) & 127)/127.0, (s >> 26)/63.0), e = 0;
    for (uint j = 0; j < used; j++) {
      GiLamp l = Lamps[close[j]];
      float3 L = l.position.xyz - p;
      float d2 = max(dot(L, L), 1e-4), d = sqrt(d2), r = l.position.w;
      L /= d;
      uint cone = asuint(l.axis.w);
      float2 sb = f16tof32(uint2(cone, cone >> 16));
      float w = saturate(d2*d2/(r*r*r*r)), att = (asuint(l.colour.w) & 1) ? (1 - w)*(1 - w)/d2 : max(1 - d/r, 0);
      e += l.colour.rgb*(saturate(dot(n, L))*att*saturate(dot(l.axis.xyz, -L)*sb.x + sb.y));
    }
    e *= LampInfo.z;
    if (NoL > 0) e += SunColour.rgb*(NoL*SunAt(p));
    c += (albedo*albedo/PI + LampInfo.y)*e;
  }
  c /= max(points, 1u);
  BrickLit[i] = float4(all(c == c) ? c : 0, 0);
}
// What the probes gathered, back on the bricks they see (GiPoints.Bounces).
StructuredBuffer<float4> Direct : register(t5);
StructuredBuffer<float4> Bounces : register(t6);
StructuredBuffer<float4> Gathered : register(t7);
[numthreads(64, 1, 1)]
void BounceCS(uint3 id : SV_DispatchThreadID) {
  uint i = id.x;
  if (i >= (uint)Counts.x) return;
  uint4 span = Spans[i];
  float3 c = Direct[i].rgb;
  for (uint k = 0; k < min(span.w, 64u); k++) {
    float4 back = Bounces[span.z + k];
    c += clamp(Gathered[(uint)back.w].rgb, 0, 1000)*back.rgb;
  }
  BrickLit[i] = float4(all(c == c) ? c : 0, 0);
}
// Each probe face: its factors' share of the lit bricks, and its sky visibility (-1 for a dead probe).
StructuredBuffer<uint4> Faces : register(t9);
StructuredBuffer<uint> Factors : register(t10);
StructuredBuffer<float4> BricksLit : register(t8);
RWStructuredBuffer<float4> ProbeLit : register(u1);
[numthreads(64, 1, 1)]
void GatherCS(uint3 id : SV_DispatchThreadID) {
  uint i = id.x;
  if (i >= (uint)Counts.y) return;
  uint4 f = Faces[i];
  float3 acc = 0;
  uint count = min(f.y, 4096u);
  for (uint k = 0; k < count; k++) {
    uint u = Factors[f.x + k];
    acc += BricksLit[f.z + (u >> 16)].rgb*((u & 0xFFFF)/4096.0);
  }
  ProbeLit[i] = float4(acc*Counts.z, (f.w >> 16) ? -1 : (f.w & 0xFFFF)/4096.0);
}
// The pass: per texel of the kept depth's mip Eye.w, the probes around its position interpolated through the tetrahedra.
Texture2D<float> Depth : register(t0);
StructuredBuffer<uint4> WindowCells : register(t1);
StructuredBuffer<uint> Lookup : register(t2);
StructuredBuffer<uint4> Tets : register(t3);
StructuredBuffer<float4> TetRows : register(t4);
StructuredBuffer<float4> Probes : register(t5);
StructuredBuffer<float4> Volumes : register(t6);
StructuredBuffer<float4> Corners : register(t7);
struct V { float4 position : SV_POSITION; };
struct GiOut { float4 light : SV_TARGET0; float2 info : SV_TARGET1; };
float3 Rel(int2 p) {
  p = clamp(p, 0, int2(Size.xy) - 1);
  float d = Depth.Load(int3(p, (int)Eye.w));
  float2 ndc = ((p + .5)/Size.xy)*float2(2, -2) + float2(-1, 1);
  float4 r = mul(float4(ndc, d, 1), float4x4(R0, R1, R2, R3));
  return d > 0 ? r.xyz/r.w : float3(0, 0, 6e4);
}
uint Half(uint v, uint i) { return (i & 1) ? v >> 16 : v & 0xFFFF; }
// GiVolume.Holds, for the volumes in turn: a line straight up crosses a closed surface an odd number of times from inside it.
// The net of the first volume that holds the point (GiVolume.Net); the open air's first one outside every volume.
uint Net(float3 p) {
  uint n = min((uint)Misc.y, 96);
  for (uint i = 0; i < n; i++) {
    float4 lo = Volumes[i*2], hi = Volumes[i*2 + 1];
    if (any(p < lo.xyz) || any(p > hi.xyz)) continue;
    uint first = (uint)lo.w*3, count = (uint)hi.w & 0xFFFF; bool inside = false;
    for (uint k = 0; k < min(count, 12000); k++) {
      float3 a = Corners[first + k*3].xyz - p, b = Corners[first + k*3 + 1].xyz - p, c = Corners[first + k*3 + 2].xyz - p;
      float u = b.x*c.y - b.y*c.x, v = c.x*a.y - c.y*a.x, w = a.x*b.y - a.y*b.x, area = u + v + w;
      if ((u >= 0) == (v >= 0) && (v >= 0) == (w >= 0) && area != 0 && (u*a.z + v*b.z + w*c.z)/area > 0) inside = !inside;
    }
    if (inside) return (uint)hi.w >> 16;
  }
  return 0;
}
GiOut None(float dist) { GiOut o; o.light = float4(0, 0, 0, 1); o.info = float2(dist, 0); return o; }
GiOut GiPS(V v) {
  int2 p = int2(v.position.xy);
  if (Depth.Load(int3(p, (int)Eye.w)) <= 0) return None(6e4);
  float3 P = Rel(p);
  float dist = length(P), planar = dot(float4(P, 1), Clip);
  float fade = saturate((Size.w - dist)/max(Size.w - Size.z, 1));
  if (fade <= 0 || !(dist < 6e4)) return None(min(planar, 6e4));
  // The normal from the neighbour nearer in depth on each axis, turned toward the eye.
  float3 l = Rel(p - int2(1, 0)), r = Rel(p + int2(1, 0)), u = Rel(p - int2(0, 1)), d = Rel(p + int2(0, 1));
  float3 dx = abs(length(r) - dist) < abs(dist - length(l)) ? r - P : P - l;
  float3 dy = abs(length(d) - dist) < abs(dist - length(u)) ? d - P : P - u;
  float3 N = cross(dx, dy);
  N = dot(N, N) > 1e-12 ? normalize(N) : -normalize(P);
  if (dot(N, P) > 0) N = -N;
  float3 w = P + Eye.xyz;
  float3 g = float3(w.x, -w.z, w.y), ng = float3(N.x, -N.z, N.y);
  int3 cell = (int3)floor(g/64), wc = cell - (int3)Win.xyz;
  if (any(wc < 0) || any(wc >= (int)Win.w)) return None(planar);
  uint4 s = WindowCells[(wc.z*(int)Win.w + wc.y)*(int)Win.w + wc.x];
  if (s.w == 0) return None(planar);
  float3 lp = g - cell*64.0;
  int3 vx = clamp((int3)floor(lp*.5), 0, 31);
  uint net = Net(g);
  uint t = Half(Lookup[(s.z*32768 + vx.x + vx.y*32 + vx.z*1024)*2 + (net >> 1)], net);
  // No net of its kind here. As the game's lighting pass has it, where the baked light is nothing at all it covers nothing:
  // the reflection probes and the sky light the pixel, and nothing dims what it mirrors.
  if (t == 0xFFFF) return None(planar);
  uint4 tt = 0; float4 lam = .25;
  // The walk: at most 9 steps, toward the face opposite the most negative weight, stopping at the mesh's boundary.
  for (uint k = 0; k < 9; k++) {
    tt = Tets[s.y + t];
    float4 a = TetRows[(s.y + t)*3], b = TetRows[(s.y + t)*3 + 1], c = TetRows[(s.y + t)*3 + 2];
    lam.xyz = float3(dot(a.xyz, lp) + a.w, dot(b.xyz, lp) + b.w, dot(c.xyz, lp) + c.w);
    lam.w = 1 - lam.x - lam.y - lam.z;
    float m = min(min(lam.x, lam.y), min(lam.z, lam.w));
    if (m >= -1e-3) break;
    uint j = lam.x == m ? 0 : lam.y == m ? 1 : lam.z == m ? 2 : 3;
    uint next = Half(j < 2 ? tt.z : tt.w, j);
    if (next == 0xFFFF) break;
    t = next;
  }
  lam = max(lam, 0);
  float3 n2 = ng*ng;
  uint3 f = uint3(ng.x >= 0 ? 0 : 1, ng.y >= 0 ? 2 : 3, ng.z >= 0 ? 4 : 5);
  // A probe the tetrahedron marks as walled off counts only when all four are.
  uint4 pr = uint4(Half(tt.x, 0), Half(tt.x, 1), Half(tt.y, 0), Half(tt.y, 1));
  bool walls = !all(pr & 0x8000);
  float4 acc = 0; float wsum = 0;
  [unroll] for (uint i = 0; i < 4; i++) {
    uint q = (s.x + (pr[i] & 0x7FFF))*6;
    float4 fx = Probes[q + f.x], fy = Probes[q + f.y], fz = Probes[q + f.z];
    float wi = fx.w < 0 || walls && (pr[i] & 0x8000) ? 0 : lam[i];
    acc += (fx*n2.x + fy*n2.y + fz*n2.z)*wi; wsum += wi;
  }
  if (wsum < 1e-4) return None(planar);
  acc /= wsum;
  float open = (n2.x + n2.y)*Misc.x + (ng.z > 0 ? n2.z : 0);
  float sky = saturate((acc.w + .02)/(open + .02));
  if (!all(acc == acc) || !any(acc > 0)) return None(planar);
  GiOut o; o.light = float4(max(acc.rgb, 0), sky); o.info = float2(planar, fade); return o;
}
";

	// After the ambient occlusion (ScreenReflections.cs CaptureKeptFrame): the cells wanted around the camera, the
	// set's upload and relight when due, then the pass over the kept depth, for the next drawn frame.
	private void DrawGlobalIllumination()
	{
		if (!GlobalIlluminationOn || !_depthKept)
		{
			ReleaseGlobalIlluminationWhenOff();
			return;
		}
		try
		{
			GiCells.Want(LightNodeState.Index, Coordinates.ViewToGame(_ssrFrameKept.Origin));
			EnsureGlobalIlluminationShaders();
			if (GiCells.Set is { } set && set.Version != _giUploaded && set.Window != null)
			{
				UploadGlobalIllumination(set);
			}
			if (_giWindow == null)
			{
				return;
			}
			RelightGlobalIllumination();
			bool full = GlobalIlluminationLevel >= 2;
			uint w = full ? _ssrSize.W : Math.Max(_ssrSize.W >> 1, 1u), h = full ? _ssrSize.H : Math.Max(_ssrSize.H >> 1, 1u);
			Matrix4x4 vp = _ssrFrameKept.ViewProjection;
			bool finite = float.IsFinite(vp.M11 + vp.M12 + vp.M13 + vp.M14 + vp.M21 + vp.M22 + vp.M23 + vp.M24 + vp.M31 + vp.M32 + vp.M33 + vp.M34 + vp.M41 + vp.M42 + vp.M43 + vp.M44)
				&& float.IsFinite(_ssrFrameKept.Origin.X + _ssrFrameKept.Origin.Y + _ssrFrameKept.Origin.Z);
			Matrix4x4 inverse = default;
			if (w < 8 || h < 8 || w > 4096 || h > 4096 || !finite || !Matrix4x4.Invert(vp, out inverse) || !float.IsFinite(inverse.M11 + inverse.M22 + inverse.M33 + inverse.M44 + inverse.M43 + inverse.M34))
			{
				if (!_giSkipLogged)
				{
					_giSkipLogged = true;
					StudioLog.Warn("gi", $"GI pass skipped: kept frame {_ssrSize.W} x {_ssrSize.H}, camera not finite or not invertible");
				}
				_giKept = false;
				return;
			}
			var key = (_ssrFrameKept, _giUploaded, GlobalIlluminationRelights, w, h, UpdateGiVolumes());
			if (_giKept && key == _giLastPass && !GlobalIlluminationEveryFrame)
			{
				return;
			}
			EnsureGlobalIlluminationTargets(w, h);
			var constants = new GiPassGpu
			{
				R0 = new Vector4(inverse.M11, inverse.M12, inverse.M13, inverse.M14),
				R1 = new Vector4(inverse.M21, inverse.M22, inverse.M23, inverse.M24),
				R2 = new Vector4(inverse.M31, inverse.M32, inverse.M33, inverse.M34),
				R3 = new Vector4(inverse.M41, inverse.M42, inverse.M43, inverse.M44),
				Eye = new Vector4(_ssrFrameKept.Origin, full ? 0f : 1f),
				Size = new Vector4(w, h, GiFadeStart, GiFadeEnd),
				Win = new Vector4(_giOrigin.X, _giOrigin.Y, _giOrigin.Z, GiCells.Window),
				Misc = new Vector4(GiSideSky, _giVolumeCount, 0f, 0f),
				Clip = new Vector4(vp.M14, vp.M24, vp.M34, vp.M44),
			};
			Context.UpdateSubresource(in constants, _giPassConstants!);
			Mark(GpuMark.GiBegin);
			Context.PSSetShaderResource(113u, null!);
			Context.PSSetShaderResource(114u, null!);
			Context.RSSetState(null);
			Context.OMSetBlendState(null);
			Context.OMSetDepthStencilState(null);
			Context.IASetInputLayout(null);
			Context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
			Context.VSSetShader(_ssrVs);
			Context.PSSetShader(_giPs);
			Context.PSSetConstantBuffer(8u, _giPassConstants);
			Context.PSSetShaderResource(0u, _ssrDepthView);
			Context.PSSetShaderResource(1u, _giWindowView);
			Context.PSSetShaderResource(2u, _giLookupView);
			Context.PSSetShaderResource(3u, _giTetsView);
			Context.PSSetShaderResource(4u, _giRowsView);
			Context.PSSetShaderResource(5u, _giProbeLitView);
			Context.PSSetShaderResource(6u, _giVolumeView);
			Context.PSSetShaderResource(7u, _giTriangleView);
			Context.RSSetViewport(0f, 0f, w, h);
			Context.OMSetRenderTargets(new[] { _giTarget!, _giInfoTarget! });
			Context.Draw(3u, 0u);
			for (uint slot = 0; slot <= 7; slot++)
			{
				Context.PSSetShaderResource(slot, null!);
			}
			Context.PSSetConstantBuffer(8u, null);
			Context.OMSetRenderTargets(_sceneView!);
			Context.RSSetViewport(0f, 0f, _ssrSize.W, _ssrSize.H);
			Mark(GpuMark.GiEnd);
			_giLastPass = key;
			GlobalIlluminationPasses++;
			if (!_giKept)
			{
				_giKept = true;
				// The first pass: one redraw so a still view shows it.
				Touch();
			}
		}
		catch (Exception ex)
		{
			_giBroken = true;
			_giKept = false;
			StudioLog.Error("gi", "GI not drawn: off until Studio restarts", ex);
		}
	}

	private void EnsureGlobalIlluminationShaders()
	{
		if (_giPs != null)
		{
			return;
		}
		_giDirectCs = Device.CreateComputeShader(ShaderCache.Compile(GiShader, "DirectCS", "NCWE.GiDirect", "cs_5_0").Span);
		_giBounceCs = Device.CreateComputeShader(ShaderCache.Compile(GiShader, "BounceCS", "NCWE.GiBounce", "cs_5_0").Span);
		_giGatherCs = Device.CreateComputeShader(ShaderCache.Compile(GiShader, "GatherCS", "NCWE.GiGather", "cs_5_0").Span);
		_giPs = Device.CreatePixelShader(ShaderCache.Compile(GiShader, "GiPS", "NCWE.Gi", "ps_5_0").Span);
		_giPassConstants = Device.CreateBuffer((uint)Marshal.SizeOf<GiPassGpu>(), BindFlags.ConstantBuffer);
		_giLightConstants = Device.CreateBuffer((uint)Marshal.SizeOf<GiLightGpu>(), BindFlags.ConstantBuffer);
		_giCmp = Device.CreateSamplerState(new SamplerDescription
		{
			Filter = Filter.ComparisonMinMagMipLinear,
			AddressU = TextureAddressMode.Border,
			AddressV = TextureAddressMode.Border,
			AddressW = TextureAddressMode.Border,
			ComparisonFunc = ComparisonFunction.LessEqual,
			BorderColor = new Vortice.Mathematics.Color4(1f, 1f, 1f, 1f),
			MaxLOD = float.MaxValue,
		});
	}

	private ID3D11Buffer Structured<T>(T[] data, bool writable, out ID3D11ShaderResourceView view, out ID3D11UnorderedAccessView? uav) where T : unmanaged
	{
		int stride = Unsafe.SizeOf<T>();
		T[] source = data.Length > 0 ? data : new T[1];
		var buffer = Device.CreateBuffer(new ReadOnlySpan<T>(source), new BufferDescription((uint)(source.Length * stride),
			BindFlags.ShaderResource | (writable ? BindFlags.UnorderedAccess : BindFlags.None), ResourceUsage.Default, CpuAccessFlags.None, ResourceOptionFlags.BufferStructured, (uint)stride));
		view = Device.CreateShaderResourceView(buffer);
		uav = writable ? Device.CreateUnorderedAccessView(buffer) : null;
		_giBufferBytes += source.Length * (long)stride;
		return buffer;
	}

	// The set's buffers, replaced whole: the cells change by slabs when the camera crosses a cell.
	private void UploadGlobalIllumination(GiSet set)
	{
		long started = Stopwatch.GetTimestamp();
		if (!FiniteSet(set))
		{
			if (!_giDataLogged)
			{
				_giDataLogged = true;
				StudioLog.Warn("gi", "GI set not uploaded: a value is not finite");
			}
			_giUploaded = set.Version;
			return;
		}
		ReleaseGlobalIlluminationBuffers();
		_giBufferBytes = 0;
		_giBricks = Structured(set.Bricks!, false, out _giBricksView, out _);
		_giSpans = Structured(set.Spans!, false, out _giSpansView, out _);
		_giPoints = Structured(set.Points!, false, out _giPointsView, out _);
		_giBounces = Structured(set.Bounces!, false, out _giBouncesView, out _);
		_giDirect = Structured(new Vector4[Math.Max(set.BrickCount, 1)], true, out _giDirectView, out _giDirectUav);
		_giBrickLit = Structured(new Vector4[Math.Max(set.BrickCount, 1)], true, out _giBrickLitView, out _giBrickLitUav);
		_giFaces = Structured(set.Faces!, false, out _giFacesView, out _);
		_giFactors = Structured(set.Factors!, false, out _giFactorsView, out _);
		_giProbeLit = Structured(new Vector4[Math.Max(set.FaceCount, 1)], true, out _giProbeLitView, out _giProbeLitUav);
		_giTets = Structured(set.Tets!, false, out _giTetsView, out _);
		_giRows = Structured(set.Rows!, false, out _giRowsView, out _);
		_giLookup = Structured(set.Lookup!, false, out _giLookupView, out _);
		_giWindow = Structured(set.Window!, false, out _giWindowView, out _);
		_giOrigin = set.Origin;
		_giBrickCount = set.BrickCount;
		_giFaceCount = set.FaceCount;
		_giUploaded = set.Version;
		_giLit = "";
		_giLampDirty = true;
		GiCells.Uploaded(set);
		GlobalIlluminationMegabytes = (_giBufferBytes + _giSize.W * (double)_giSize.H * 12.0) / 1048576.0;
		LastGiUploadMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
		StudioLog.Info("gi", string.Create(System.Globalization.CultureInfo.InvariantCulture,
			$"GI set {set.Version} uploaded: {set.CellCount} cells, {set.BrickCount} bricks, {set.PointCount} points, {set.FaceCount / 6} probes, {set.FactorCount} factors, {set.TetCount} tetrahedra, {_giBufferBytes / 1048576.0:F1} MB in {LastGiUploadMs:F1} ms"));
		Touch();
	}

	private static bool FiniteSet(GiSet set)
	{
		foreach (Vector4 v in set.Bricks!)
		{
			if (!float.IsFinite(v.X + v.Y + v.Z + v.W))
			{
				return false;
			}
		}
		foreach (Vector4 v in set.Rows!)
		{
			if (!float.IsFinite(v.X + v.Y + v.Z + v.W))
			{
				return false;
			}
		}
		return true;
	}

	// The bricks and the probe faces relit when the set, the sun or the sun's map changed.
	private void RelightGlobalIllumination()
	{
		bool day = !LightsOnly;
		Vector3 sunView = SunLightDirection();
		Vector4 colour = day ? SunColorNow(new Vector4(2.7f, 2.58f, 2.38f, 0f)) : Vector4.Zero;
		bool map = SunActive && _sunValid;
		long lamps = UpdateGiLamps();
		// By day the material counts the lamps against the sun divided by the day gain (StudioParams[1].w): their bounce too.
		float lampGain = day ? 1f / MathF.Max(DayGainNow, 1f) : 1f;
		string litBase = FormattableString.Invariant($"{_giUploaded}|{(day ? 1 : 0)}|{sunView.X:F3},{sunView.Y:F3},{sunView.Z:F3}|{colour.X:F3},{colour.Y:F3},{colour.Z:F3}|{(map ? SunMapsDrawn : -1)}|{lampGain:F4}");
		string lit = FormattableString.Invariant($"{litBase}|{lamps}|{_giLampCount}");
		_giRelightDue = lit != _giLit;
		if (!_giRelightDue)
		{
			return;
		}
		if (litBase == _giLitBase && Stopwatch.GetElapsedTime(_giLitAt).TotalMilliseconds < (InMotion ? GiLampMotionMs : GiLampSettleMs))
		{
			// Only the lamps changed, and the bricks were relit moments ago: the still-scene gate draws again and this waits.
			Touch();
			return;
		}
		Vector3 sun = Coordinates.ViewToGame(sunView);
		Matrix4x4 m = _sunViewProjection;
		var constants = new GiLightGpu
		{
			Sun = new Vector4(sun, day && float.IsFinite(sun.X + sun.Y + sun.Z) ? 1f : 0f),
			SunColour = new Vector4(colour.X, colour.Y, colour.Z, 0f),
			R0 = new Vector4(m.M11, m.M12, m.M13, m.M14),
			R1 = new Vector4(m.M21, m.M22, m.M23, m.M24),
			R2 = new Vector4(m.M31, m.M32, m.M33, m.M34),
			R3 = new Vector4(m.M41, m.M42, m.M43, m.M44),
			Centre = new Vector4(_sunCentre, map ? 1f : 0f),
			Counts = new Vector4(_giBrickCount, _giFaceCount, 1f, 0f),
			Lamps = new Vector4(_giLamps != null ? _giLampCount : 0, GiLightCompensation, lampGain, 0f),
		};
		if (!float.IsFinite(constants.SunColour.X + constants.SunColour.Y + constants.SunColour.Z + constants.R0.X + constants.R1.Y + constants.R2.Z + constants.R3.W + constants.Centre.X + constants.Centre.Y + constants.Centre.Z))
		{
			if (!_giDataLogged)
			{
				_giDataLogged = true;
				StudioLog.Warn("gi", "GI relight skipped: the sun's values are not finite");
			}
			_giLit = lit;
			_giRelightDue = false;
			return;
		}
		Context.UpdateSubresource(in constants, _giLightConstants!);
		Mark(GpuMark.GiLightBegin);
		Context.CSSetConstantBuffer(9u, _giLightConstants);
		Context.CSSetSampler(0u, _giCmp);
		Context.CSSetShaderResource(0u, _giBricksView);
		Context.CSSetShaderResource(1u, map ? _sunView : null);
		Context.CSSetShaderResource(2u, _giLampCount > 0 ? _giLampsView : null);
		Context.CSSetShaderResource(3u, _giSpansView);
		Context.CSSetShaderResource(4u, _giPointsView);
		Context.CSSetShaderResource(6u, _giBouncesView);
		Context.CSSetShaderResource(9u, _giFacesView);
		Context.CSSetShaderResource(10u, _giFactorsView);
		void Run(ID3D11ComputeShader? shader, uint slot, ID3D11UnorderedAccessView? into, int items, int group)
		{
			Context.CSSetShader(shader);
			Context.CSSetUnorderedAccessView(slot, into);
			Context.Dispatch((uint)((items + group - 1) / group), 1u, 1u);
			Context.CSSetUnorderedAccessView(slot, null);
		}
		// The first gather takes the bricks as the sun and the lamps left them, the later ones with what came back.
		Run(_giDirectCs, 0u, _giDirectUav, _giBrickCount, 16);
		Context.CSSetShaderResource(8u, _giDirectView);
		Run(_giGatherCs, 1u, _giProbeLitUav, _giFaceCount, 64);
		for (int round = 0; round < GiRounds; round++)
		{
			Context.CSSetShaderResource(8u, null);
			Context.CSSetShaderResource(5u, _giDirectView);
			Context.CSSetShaderResource(7u, _giProbeLitView);
			Run(_giBounceCs, 0u, _giBrickLitUav, _giBrickCount, 64);
			Context.CSSetShaderResource(7u, null);
			Context.CSSetShaderResource(8u, _giBrickLitView);
			Run(_giGatherCs, 1u, _giProbeLitUav, _giFaceCount, 64);
		}
		for (uint slot = 0; slot <= 10; slot++)
		{
			Context.CSSetShaderResource(slot, null);
		}
		Context.CSSetConstantBuffer(9u, null);
		Context.CSSetShader(null);
		Mark(GpuMark.GiLightEnd);
		_giLit = lit;
		_giLitBase = litBase;
		_giLitAt = Stopwatch.GetTimestamp();
		_giRelightDue = false;
		GlobalIlluminationRelights++;
		Touch();
	}

	private void EnsureGlobalIlluminationTargets(uint width, uint height)
	{
		if (_giTexture != null && _giSize == (width, height))
		{
			return;
		}
		ReleaseGlobalIlluminationTargets();
		_giTexture = Device.CreateTexture2D(Format.R16G16B16A16_Float, width, height, 1u, 1u, null, BindFlags.ShaderResource | BindFlags.RenderTarget);
		_giTarget = Device.CreateRenderTargetView(_giTexture);
		_giTextureView = Device.CreateShaderResourceView(_giTexture);
		_giInfoTexture = Device.CreateTexture2D(Format.R16G16_Float, width, height, 1u, 1u, null, BindFlags.ShaderResource | BindFlags.RenderTarget);
		_giInfoTarget = Device.CreateRenderTargetView(_giInfoTexture);
		_giInfoView = Device.CreateShaderResourceView(_giInfoTexture);
		_giSize = (width, height);
		GlobalIlluminationMegabytes = (_giBufferBytes + width * (double)height * 12.0) / 1048576.0;
		StudioLog.Info("gi", $"GI textures made for {width} x {height} ({width * (double)height * 12.0 / 1048576.0:F1} MB)");
	}

	// Off: the buffers and textures go, the cells are dropped by the reader.
	private void ReleaseGlobalIlluminationWhenOff()
	{
		if (GlobalIlluminationLevel == 0 && (_giTexture != null || _giWindow != null))
		{
			ReleaseGlobalIlluminationTargets();
			ReleaseGlobalIlluminationBuffers();
			ReleaseGiVolumes();
			_giUploaded = -1;
			_giLit = "";
			GlobalIlluminationMegabytes = 0;
			StudioLog.Info("gi", "GI off: GPU buffers and textures released");
		}
		_giKept = _giKept && GlobalIlluminationLevel > 0;
		_giRelightDue = false;
	}

	private void ReleaseGlobalIlluminationTargets()
	{
		_giTextureView?.Dispose();
		_giTarget?.Dispose();
		_giTexture?.Dispose();
		_giInfoView?.Dispose();
		_giInfoTarget?.Dispose();
		_giInfoTexture?.Dispose();
		_giTextureView = null;
		_giTarget = null;
		_giTexture = null;
		_giInfoView = null;
		_giInfoTarget = null;
		_giInfoTexture = null;
		_giSize = (0u, 0u);
		_giKept = false;
	}

	private void ReleaseGlobalIlluminationBuffers()
	{
		foreach (IDisposable? d in new IDisposable?[] { _giSpansView, _giPointsView, _giBouncesView, _giDirectView, _giDirectUav, _giSpans, _giPoints, _giBounces, _giDirect, _giBricksView, _giBrickLitView, _giBrickLitUav, _giFacesView, _giFactorsView, _giProbeLitView, _giProbeLitUav, _giTetsView, _giRowsView, _giLookupView, _giWindowView,
			_giBricks, _giBrickLit, _giFaces, _giFactors, _giProbeLit, _giTets, _giRows, _giLookup, _giWindow, _giLampsView, _giLamps })
		{
			d?.Dispose();
		}
		_giLampsView = null;
		_giLamps = null;
		_giLampDirty = true;
		_giLampCount = 0;
		GlobalIlluminationLampCount = 0;
		_giBricksView = _giSpansView = _giPointsView = _giBouncesView = _giDirectView = _giBrickLitView = _giFacesView = _giFactorsView = _giProbeLitView = _giTetsView = _giRowsView = _giLookupView = _giWindowView = null;
		_giDirectUav = _giBrickLitUav = _giProbeLitUav = null;
		_giBricks = _giSpans = _giPoints = _giBounces = _giDirect = _giBrickLit = _giFaces = _giFactors = _giProbeLit = _giTets = _giRows = _giLookup = _giWindow = null;
		_giBufferBytes = 0;
		_giBrickCount = _giFaceCount = 0;
		_giKept = false;
	}
}

public static class GiCells
{
	private const string Part = "gi";

	// The worldGINode streamingDistance read in the sectors near the poses (all 153).
	internal const float StreamingDistance = 153f;

	// A loaded cell stays until its centre is this far: a camera that turns back does not read it again.
	private const float KeepDistance = 185f;

	internal const int Window = 7;

	// The reader wakes once the camera moved this far since it last woke.
	private const float WakeDistance = 8f;

	// The most factors a probe face may name: the shader's gather loop stops there whatever the data says.
	internal const int MaxFactorsPerFace = 4096;

	private const string Folder = @"base\worlds\03_night_city\sectors\_generated\global_illumination\";

	private static readonly object Gate = new();

	private static Thread? _thread;

	private static readonly AutoResetEvent WakeEvent = new(false);

	private static Vector3 _eye;

	private static Vector3 _woken = new(float.NaN);

	private static object? _index;

	private static bool _on;

	// Reader thread only.
	private static readonly Dictionary<(int, int, int), GiCell> Cells = new();

	private static readonly HashSet<(int, int, int)> Absent = new();

	private static readonly HashSet<(int, int, int)> Rejected = new();

	private static GiSet? _set;

	private static long _version;

	// The window and cells of the last set built (reader thread only).
	private static string _layout = "";

	private static int _pending, _wanted, _loaded, _busy;

	internal static GiSet? Set => Volatile.Read(ref _set);

	// Cells within reach not read yet, while the reader works; 1 before its first wake.
	internal static int Pending => Volatile.Read(ref _busy) == 0 && !float.IsNaN(_woken.X) ? 0 : Math.Max(Volatile.Read(ref _pending), 1);

	internal static int WantedCells => Volatile.Read(ref _wanted);

	internal static int LoadedCells => Volatile.Read(ref _loaded);

	internal static int RejectedCells { get; private set; }

	internal static long RamBytes { get; private set; }

	// The last set: its build time from the wake, the cells read for it, their read and decode times.
	internal static double LastSetMs { get; private set; }

	internal static int LastCellsRead { get; private set; }

	internal static double LastCellReadMsMedian { get; private set; }

	internal static double LastCellReadMsMax { get; private set; }

	internal static double LastDecodeMsMedian { get; private set; }

	internal static int MaxFactorsSeen { get; private set; }

	internal static float[] SkyMeans { get; private set; } = new float[6];

	internal static int DeadProbes { get; private set; }

	// From the render thread, once per drawn frame while GI is on: wakes the reader when the camera moved.
	internal static void Want(object? index, Vector3 eye)
	{
		lock (Gate)
		{
			_index = index ?? _index;
			_eye = eye;
			_on = true;
			if (!float.IsNaN(_woken.X) && Vector3.DistanceSquared(eye, _woken) < WakeDistance * WakeDistance)
			{
				return;
			}
			if (_index == null)
			{
				return;
			}
			_woken = eye;
			Volatile.Write(ref _busy, 1);
			if (_thread == null)
			{
				_thread = new Thread(Run) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "NCWE GI cells" };
				_thread.Start();
			}
		}
		WakeEvent.Set();
	}

	// GI switched off: the reader drops every cell and the set.
	internal static void Off()
	{
		lock (Gate)
		{
			if (!_on)
			{
				return;
			}
			_on = false;
			_woken = new Vector3(float.NaN);
		}
		WakeEvent.Set();
	}

	private static void Run()
	{
		while (true)
		{
			WakeEvent.WaitOne();
			try
			{
				Update();
			}
			catch (Exception ex)
			{
				Volatile.Write(ref _busy, 0);
				StudioLog.Error(Part, "GI cells not updated", ex);
			}
		}
	}

	private static void Update()
	{
		Vector3 eye;
		object? index;
		bool on;
		lock (Gate)
		{
			(eye, index, on) = (_eye, _index, _on);
		}
		if (!on)
		{
			if (Cells.Count > 0 || Set != null)
			{
				Cells.Clear();
				_layout = "";
				Volatile.Write(ref _set, null);
				RamBytes = 0;
				Volatile.Write(ref _loaded, 0);
				Volatile.Write(ref _wanted, 0);
				StudioLog.Info(Part, "GI off: cells and set released");
				D3DRenderer.Touch();
			}
			return;
		}
		if (index == null)
		{
			return;
		}
		long started = Stopwatch.GetTimestamp();
		Volatile.Write(ref _busy, 1);
		var wanted = new List<(int, int, int)>();
		int cx = (int)MathF.Floor(eye.X / 64f), cy = (int)MathF.Floor(eye.Y / 64f), cz = (int)MathF.Floor(eye.Z / 64f);
		int r = (int)MathF.Ceiling(StreamingDistance / 64f) + 1;
		for (int z = cz - r; z <= cz + r; z++)
		{
			for (int y = cy - r; y <= cy + r; y++)
			{
				for (int x = cx - r; x <= cx + r; x++)
				{
					if (Vector3.Distance(Centre(x, y, z), eye) <= StreamingDistance && !Absent.Contains((x, y, z)) && !Rejected.Contains((x, y, z)))
					{
						wanted.Add((x, y, z));
					}
				}
			}
		}
		Volatile.Write(ref _wanted, wanted.Count);
		var missing = wanted.Where(k => !Cells.ContainsKey(k)).OrderBy(k => Vector3.DistanceSquared(Centre(k.Item1, k.Item2, k.Item3), eye)).ToArray();
		Volatile.Write(ref _pending, missing.Length);
		var reads = new List<double>();
		var decodes = new List<double>();
		foreach (var key in missing)
		{
			string path = $"{Folder}{key.Item1}_{key.Item2}_{key.Item3}.gidata";
			long t0 = Stopwatch.GetTimestamp();
			byte[]? buffer;
			try
			{
				buffer = (BufferReader ?? throw new InvalidOperationException("no GI buffer reader set"))(index, path);
			}
			catch (Exception ex)
			{
				Rejected.Add(key);
				RejectedCells = Rejected.Count;
				StudioLog.Error(Part, $"{path}: not read, the cell is left out", ex);
				Interlocked.Decrement(ref _pending);
				continue;
			}
			double readMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
			if (buffer == null)
			{
				Absent.Add(key);
				Interlocked.Decrement(ref _pending);
				continue;
			}
			long t1 = Stopwatch.GetTimestamp();
			GiCell? cell;
			try
			{
				cell = Decode(buffer, key);
			}
			catch (Exception ex)
			{
				cell = null;
				StudioLog.Warn(Part, $"{path}: not decoded ({ex.Message}): the cell is left out");
			}
			if (cell == null)
			{
				Rejected.Add(key);
				RejectedCells = Rejected.Count;
				Interlocked.Decrement(ref _pending);
				continue;
			}
			cell.ReadMs = readMs;
			cell.DecodeMs = Stopwatch.GetElapsedTime(t1).TotalMilliseconds;
			reads.Add(readMs);
			decodes.Add(cell.DecodeMs);
			Cells[key] = cell;
			Interlocked.Decrement(ref _pending);
		}
		// Cells beyond the keep distance go.
		foreach (var key in Cells.Keys.Where(k => Vector3.Distance(Centre(k.Item1, k.Item2, k.Item3), eye) > KeepDistance).ToArray())
		{
			Cells.Remove(key);
		}
		Volatile.Write(ref _loaded, Cells.Count);
		// A set is built again only when its window or its cells changed: the GPU keeps the last one otherwise.
		string layout = $"{cx - Window / 2},{cy - Window / 2},{cz - Window / 2}|" + string.Join(";", Cells.Keys.OrderBy(k => k));
		if (layout == _layout && Set != null)
		{
			LastSetMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
			Volatile.Write(ref _pending, 0);
			Volatile.Write(ref _busy, 0);
			return;
		}
		_layout = layout;
		GiSet set = Build(cx, cy, cz);
		Volatile.Write(ref _set, set);
		RamBytes = Cells.Values.Sum(c => c.Bytes) + set.Bytes;
		if (Cells.Count > 0)
		{
			MaxFactorsSeen = Cells.Values.Max(c => c.MaxFactorsPerFace);
			DeadProbes = Cells.Values.Sum(c => c.DeadProbes);
			int probes = Cells.Values.Sum(c => c.Probes - c.DeadProbes);
			SkyMeans = Enumerable.Range(0, 6).Select(f => probes > 0 ? Cells.Values.Sum(c => c.SkyMean[f] * (c.Probes - c.DeadProbes)) / probes : 0f).ToArray();
		}
		LastSetMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
		LastCellsRead = reads.Count;
		if (reads.Count > 0)
		{
			reads.Sort();
			decodes.Sort();
			LastCellReadMsMedian = reads[reads.Count / 2];
			LastCellReadMsMax = reads[^1];
			LastDecodeMsMedian = decodes[decodes.Count / 2];
			StudioLog.Info(Part, string.Create(System.Globalization.CultureInfo.InvariantCulture,
				$"{reads.Count} GI cell(s) read in {LastSetMs:F0} ms (read median {LastCellReadMsMedian:F1} ms, max {LastCellReadMsMax:F1} ms; decode median {LastDecodeMsMedian:F1} ms); {Cells.Count} loaded, {set.CellCount} in the window, {RamBytes / 1048576.0:F1} MB"));
		}
		Volatile.Write(ref _pending, 0);
		Volatile.Write(ref _busy, 0);
		D3DRenderer.Touch();
	}

	private static Vector3 Centre(int x, int y, int z) => new(x * 64f + 32f, y * 64f + 32f, z * 64f + 32f);

	// Reads a GI cell's data buffer from the archives (GiCellReader.ReadBuffer in NCWE.Formats); set at startup.
	public static Func<object, string, byte[]?>? BufferReader { get; set; }

	private static readonly Vector3[] Axes = { Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ };

	// The layout of WolvenKit's CGIDataReader. Every count and index is
	// checked against the buffer: a cell that does not check out is null, and logged by the caller.
	internal static GiCell? Decode(byte[] b, (int X, int Y, int Z) key)
	{
		int o = 0;
		void Need(int n)
		{
			if (n < 0 || o + (long)n > b.Length)
			{
				throw new InvalidOperationException($"buffer ends at {b.Length}, {n} bytes wanted at {o}");
			}
		}
		void Tag(string expected)
		{
			Need(4);
			string t = System.Text.Encoding.ASCII.GetString(b, o, 4);
			if (t != expected)
			{
				throw new InvalidOperationException($"tag {t} at {o}, {expected} expected");
			}
			o += 4;
		}
		Tag("zpIG");
		Need(44 + 24);
		uint U(int at) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(at));
		int nb = (int)U(o + 12), ns = (int)U(o + 16), np = (int)U(o + 20), nf = (int)U(o + 24), nt = (int)U(o + 28);
		o += 44;
		Vector3 boundsMin = new(BitConverter.ToSingle(b, o), BitConverter.ToSingle(b, o + 4), BitConverter.ToSingle(b, o + 8));
		o += 24;
		if (nb < 0 || ns < 0 || np < 0 || nf < 0 || nt < 0 || nb > 65535 || np > 32767 || nt >= 65535)
		{
			throw new InvalidOperationException($"counts out of range: bricks {nb}, surfels {ns}, probes {np}, factors {nf}, tetrahedra {nt}");
		}
		var cell = new GiCell { Key = key, Core = new Vector3(key.X * 64f, key.Y * 64f, key.Z * 64f) };
		if (Vector3.Distance(boundsMin + new Vector3(26f), cell.Core) > 0.5f)
		{
			throw new InvalidOperationException($"bounds start at {boundsMin}, not 26 m below the cell's core {cell.Core}");
		}
		Tag("kcrb");
		Need(nb * 8);
		int bricksAt = o;
		o += nb * 8;
		Tag("frus");
		Need(ns * 4);
		int surfelsAt = o;
		o += ns * 4;
		Need(4);
		int nc = (int)U(o);
		o += 4;
		Need(nc * 3);
		int paletteAt = o;
		o += nc * 3;
		cell.Bricks = new Vector4[nb];
		cell.Spans = new GiU4[nb];
		cell.Points = new uint[ns];
		var colours = new int[ns];
		long red = 0, green = 0, blue = 0, known = 0;
		for (int i = 0; i < nb; i++)
		{
			uint packed = U(bricksAt + i * 8), pos = U(bricksAt + i * 8 + 4);
			int axis = (int)((pos >> 27) & 7), first = (int)(packed & 0x1FFFFF), length = (int)(packed >> 21);
			if (axis > 5)
			{
				throw new InvalidOperationException($"brick {i} has normal axis {axis}");
			}
			if (first + (long)length > ns)
			{
				throw new InvalidOperationException($"brick {i} names points {first} to {first + length} of {ns}");
			}
			Vector3 corner = cell.Core + new Vector3((int)(pos & 511) - 64, (int)((pos >> 9) & 511) - 64, (int)((pos >> 18) & 511) - 64) * 4f;
			cell.Bricks[i] = new Vector4(corner, axis + ((pos >> 31) != 0 ? 8 : 0));
			cell.Spans[i] = new GiU4((uint)first, (uint)length, 0u, 0u);
			Need(1);
			int runs = b[o++], point = 0;
			Need(runs * 3);
			for (int k = 0; k < runs; k++, o += 3)
			{
				int idx = b[o] | (b[o + 1] << 8), count = b[o + 2];
				for (int end = Math.Min(point + count, length); point < end; point++)
				{
					colours[first + point] = idx;
				}
				if (idx < nc)
				{
					red += b[paletteAt + idx * 3] * count;
					green += b[paletteAt + idx * 3 + 1] * count;
					blue += b[paletteAt + idx * 3 + 2] * count;
					known += count;
				}
			}
		}
		// Some points name a colour past the palette's end (one cell of those looked at; where the game finds it was not read):
		// they take the cell's mean, so that their walls are not black.
		byte Mean(long sum) => (byte)(known > 0 ? sum / known : 0);
		uint unknown = GiPoints.Pack(0, Mean(red), Mean(green), Mean(blue));
		for (int i = 0; i < ns; i++)
		{
			uint place = U(surfelsAt + i * 4) & 0xFFF;
			int c = paletteAt + colours[i] * 3;
			cell.Points[i] = colours[i] < nc ? GiPoints.Pack(place, b[c], b[c + 1], b[c + 2]) : unknown | place;
		}
		for (int l = 0; l < 255; l++)
		{
			Need(2);
			int c = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(o));
			o += 2;
			Need(c * 4);
			o += c * 4;
		}
		Tag("borp");
		Need(np * 44);
		int probesAt = o;
		o += np * 44;
		Tag("tcaf");
		Need(nf * 4);
		cell.Factors = new uint[nf];
		for (int i = 0; i < nf; i++)
		{
			uint f = U(o + i * 4);
			if ((f >> 16) >= (uint)nb)
			{
				throw new InvalidOperationException($"factor {i} names brick {f >> 16} of {nb}");
			}
			cell.Factors[i] = f;
		}
		o += nf * 4;
		var probePos = new Vector3[np];
		cell.Faces = new GiU4[np * 6];
		cell.Probes = np;
		var skySum = new double[6];
		for (int i = 0; i < np; i++)
		{
			int at = probesAt + i * 44;
			ushort W(int k) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(at + k * 2));
			probePos[i] = new Vector3((W(0) - 32768) * 0.25f, (W(1) - 32768) * 0.25f, (W(2) - 32768) * 0.25f) - cell.Core;
			ulong q = BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(at + 32));
			uint d = U(at + 40);
			uint[] sky = { (uint)(q & 0xFFFF), (uint)((q >> 16) & 0xFFFF), (uint)((q >> 32) & 0xFFFF), (uint)((q >> 48) & 0xFFFF), d & 0xFFFF, d >> 16 };
			bool dead = true;
			for (int f = 0; f < 6; f++)
			{
				int first = W(4 + 2 * f) | ((W(5 + 2 * f) & 63) << 16), count = W(5 + 2 * f) >> 6;
				if (first + (long)count > nf)
				{
					throw new InvalidOperationException($"probe {i} face {f} names factors {first} to {first + count} of {nf}");
				}
				cell.MaxFactorsPerFace = Math.Max(cell.MaxFactorsPerFace, count);
				dead &= count == 0 && sky[f] == 0;
				cell.Faces[i * 6 + f] = new GiU4((uint)first, (uint)Math.Min(count, MaxFactorsPerFace), 0u, Math.Min(sky[f], 0xFFFFu));
			}
			if (dead)
			{
				cell.DeadProbes++;
				for (int f = 0; f < 6; f++)
				{
					cell.Faces[i * 6 + f].W |= 1u << 16;
				}
			}
			else
			{
				for (int f = 0; f < 6; f++)
				{
					skySum[f] += sky[f] / 4096.0;
				}
			}
		}
		int live = np - cell.DeadProbes;
		// The light that comes back: from the probes that see each brick (their factors name it).
		var seenBy = new List<int>[nb];
		for (int i = 0; i < np * 6; i++)
		{
			GiU4 face = cell.Faces[i];
			for (uint k = face.X; k < face.X + face.Y; k++)
			{
				List<int> list = seenBy[cell.Factors[k] >> 16] ??= new List<int>();
				if (list.Count == 0 || list[^1] != i / 6)
				{
					list.Add(i / 6);
				}
			}
		}
		var bounces = new List<Vector4>(nb * 3);
		var rows = new List<(int Probe, Vector3 Share)>();
		for (int i = 0; i < nb; i++)
		{
			if (seenBy[i] is not { } seen)
			{
				continue;
			}
			ref GiU4 span = ref cell.Spans[i];
			int axis = (int)cell.Bricks[i].W & 7;
			GiPoints.Bounces(cell.Points.AsSpan((int)span.X, (int)span.Y), new Vector3(cell.Bricks[i].X, cell.Bricks[i].Y, cell.Bricks[i].Z) - cell.Core, Axes[axis], seen, probePos, rows);
			span.Z = (uint)bounces.Count;
			span.W = (uint)rows.Count;
			bounces.AddRange(rows.Select(row => new Vector4(row.Share, row.Probe * 6 + axis)));
		}
		cell.Bounces = bounces.ToArray();
		cell.SkyMean = skySum.Select(v => live > 0 ? (float)(v / live) : 0f).ToArray();
		Tag("rtet");
		Need(nt * 88);
		cell.Tets = new GiU4[nt];
		cell.Rows = new Vector4[nt * 3];
		for (int i = 0; i < nt; i++)
		{
			int at = o + i * 88 + 64;
			var v = new int[4];
			var nbr = new uint[4];
			for (int k = 0; k < 4; k++)
			{
				v[k] = BinaryPrimitives.ReadInt16LittleEndian(b.AsSpan(at + k * 2)) & 0xFFFF;
				int n = BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(at + 8 + k * 4));
				if (v[k] >= np || n < -1 || n >= nt)
				{
					throw new InvalidOperationException($"tetrahedron {i}: probe {v[k]} of {np}, neighbour {n} of {nt}");
				}
				nbr[k] = n < 0 ? 0xFFFFu : (uint)n;
				// 16 bytes a probe: how far toward 15 points of the face across from it the way is free, then the mark. The game
				// weighs those distances too; only the mark is read here.
				if (b[o + i * 88 + k * 16 + 15] != 0)
				{
					v[k] |= 0x8000;
				}
			}
			cell.Tets[i] = new GiU4((uint)v[0] | ((uint)v[1] << 16), (uint)v[2] | ((uint)v[3] << 16), nbr[0] | (nbr[1] << 16), nbr[2] | (nbr[3] << 16));
			Barycentric(probePos[v[0] & 0x7FFF], probePos[v[1] & 0x7FFF], probePos[v[2] & 0x7FFF], probePos[v[3] & 0x7FFF], out cell.Rows[i * 3], out cell.Rows[i * 3 + 1], out cell.Rows[i * 3 + 2]);
		}
		o += nt * 88;
		Tag("tlov");
		Need(32768 * 8);
		cell.Lookup = new uint[65536];
		for (int i = 0; i < 131072; i++)
		{
			uint t = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(o + i * 2));
			if (t >= (uint)Math.Max(nt, 1))
			{
				throw new InvalidOperationException($"lookup voxel {i / 4}, net {i % 4} names tetrahedron {t} of {nt}");
			}
			// 0 is in the open air's first net: in the others, nothing here.
			cell.Lookup[i / 2] |= (t == 0 && i % 4 != 0 ? 0xFFFFu : t) << (i % 2 * 16);
		}
		o += 32768 * 8;
		Tag("fdne");
		return cell;
	}

	// The rows of the inverse of (a - d, b - d, c - d): lambda_i = dot(r_i, p) + r_i.w for i = 0..2, lambda_3 = 1 - their sum.
	// A flat tetrahedron gives rows of 0 and w = 0.25: the four probes then weigh the same and the walk stops there.
	private static void Barycentric(Vector3 a, Vector3 b, Vector3 c, Vector3 d, out Vector4 r0, out Vector4 r1, out Vector4 r2)
	{
		double ax = a.X - d.X, ay = a.Y - d.Y, az = a.Z - d.Z;
		double bx = b.X - d.X, by = b.Y - d.Y, bz = b.Z - d.Z;
		double cx = c.X - d.X, cy = c.Y - d.Y, cz = c.Z - d.Z;
		double det = ax * (by * cz - bz * cy) - bx * (ay * cz - az * cy) + cx * (ay * bz - az * by);
		if (Math.Abs(det) < 1e-6)
		{
			r0 = r1 = r2 = new Vector4(0f, 0f, 0f, 0.25f);
			return;
		}
		double k = 1.0 / det;
		// Rows of the inverse of the matrix whose columns are (a - d), (b - d), (c - d).
		var i0 = new Vector3((float)((by * cz - bz * cy) * k), (float)((bz * cx - bx * cz) * k), (float)((bx * cy - by * cx) * k));
		var i1 = new Vector3((float)((az * cy - ay * cz) * k), (float)((ax * cz - az * cx) * k), (float)((ay * cx - ax * cy) * k));
		var i2 = new Vector3((float)((ay * bz - az * by) * k), (float)((az * bx - ax * bz) * k), (float)((ax * by - ay * bx) * k));
		r0 = new Vector4(i0, -Vector3.Dot(i0, d));
		r1 = new Vector4(i1, -Vector3.Dot(i1, d));
		r2 = new Vector4(i2, -Vector3.Dot(i2, d));
	}

	// The cells of the window around the camera's cell, concatenated: probe and brick indices stay cell-local, each
	// window entry gives the bases.
	private static GiSet Build(int cx, int cy, int cz)
	{
		int h = Window / 2;
		var origin = (cx - h, cy - h, cz - h);
		var chosen = Cells.Values.Where(c => c.Key.X - origin.Item1 is >= 0 and < Window && c.Key.Y - origin.Item2 is >= 0 and < Window && c.Key.Z - origin.Item3 is >= 0 and < Window)
			.OrderBy(c => c.Key).ToArray();
		var set = new GiSet
		{
			Version = Interlocked.Increment(ref _version),
			Origin = origin,
			CellCount = chosen.Length,
			BrickCount = chosen.Sum(c => c.Bricks.Length),
			PointCount = chosen.Sum(c => c.Points.Length),
			FaceCount = chosen.Sum(c => c.Faces.Length),
			FactorCount = chosen.Sum(c => c.Factors.Length),
			TetCount = chosen.Sum(c => c.Tets.Length),
		};
		set.Bricks = new Vector4[set.BrickCount];
		set.Spans = new GiU4[set.BrickCount];
		set.Points = new uint[set.PointCount];
		set.Bounces = new Vector4[chosen.Sum(c => c.Bounces.Length)];
		set.Faces = new GiU4[set.FaceCount];
		set.Factors = new uint[set.FactorCount];
		set.Tets = new GiU4[set.TetCount];
		set.Rows = new Vector4[set.TetCount * 3];
		set.Lookup = new uint[chosen.Length * 65536];
		set.Window = new GiU4[Window * Window * Window];
		int brick = 0, point = 0, bounce = 0, face = 0, factor = 0, tet = 0;
		for (int slot = 0; slot < chosen.Length; slot++)
		{
			GiCell c = chosen[slot];
			c.Bricks.CopyTo(set.Bricks, brick);
			c.Points.CopyTo(set.Points, point);
			for (int i = 0; i < c.Spans.Length; i++)
			{
				GiU4 span = c.Spans[i];
				set.Spans[brick + i] = new GiU4(span.X + (uint)point, span.Y, span.Z + (uint)bounce, span.W);
			}
			for (int i = 0; i < c.Bounces.Length; i++)
			{
				set.Bounces[bounce + i] = c.Bounces[i] with { W = c.Bounces[i].W + face };
			}
			for (int i = 0; i < c.Faces.Length; i++)
			{
				GiU4 f = c.Faces[i];
				set.Faces[face + i] = new GiU4(f.X + (uint)factor, f.Y, (uint)brick, f.W);
			}
			c.Factors.CopyTo(set.Factors, factor);
			c.Tets.CopyTo(set.Tets, tet);
			c.Rows.CopyTo(set.Rows, tet * 3);
			c.Lookup.CopyTo(set.Lookup, slot * 65536);
			int w = ((c.Key.Z - origin.Item3) * Window + (c.Key.Y - origin.Item2)) * Window + (c.Key.X - origin.Item1);
			set.Window[w] = new GiU4((uint)(face / 6), (uint)tet, (uint)slot, 1u);
			brick += c.Bricks.Length;
			point += c.Points.Length;
			bounce += c.Bounces.Length;
			face += c.Faces.Length;
			factor += c.Factors.Length;
			tet += c.Tets.Length;
		}
		set.Bytes = set.Bricks.Length * 32L + set.Points.Length * 4L + set.Bounces.Length * 16L + set.Faces.Length * 16L + set.Factors.Length * 4L + set.Tets.Length * 16L + set.Rows.Length * 16L + set.Lookup.Length * 4L + set.Window.Length * 16L;
		return set;
	}

	// Once uploaded, the set's arrays are dropped: the GPU holds them.
	internal static void Uploaded(GiSet set)
	{
		long bytes = set.Bytes;
		set.Bricks = null;
		set.Spans = null;
		set.Points = null;
		set.Bounces = null;
		set.Faces = null;
		set.Factors = null;
		set.Tets = null;
		set.Rows = null;
		set.Lookup = null;
		set.Window = null;
		set.Bytes = 0;
		RamBytes = Math.Max(0, RamBytes - bytes);
	}
}
