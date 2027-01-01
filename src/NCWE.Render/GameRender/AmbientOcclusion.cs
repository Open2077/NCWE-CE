// SPDX-License-Identifier: GPL-3.0-only
// Ambient occlusion in the game render.
// The game's AmbientOcclusion (Off, Low, Medium, High)
// shades its ambient light by a screen-space occlusion at half resolution. Studio draws forward, with no G-buffer and no depth
// pre-pass, so the occlusion is computed at the end of each drawn frame from the depth the frame keeps anyway
// (ScreenReflections.cs CaptureKeptFrame), and the next drawn frame's material shader reads it back (AoAt):
// - The occlusion pass, once per level of the hierarchy, coarsest first: GTAO (Jimenez et al. 2016, "Practical Real-Time
//   Strategies for Accurate Indirect Occlusion"): per pixel, Slices directions turned by a 4 x 4 interleaved pattern, Steps
//   samples on each side within the level's radius, the horizon of each side, the cosine-weighted visibility of the slice.
//   Studio has no normal buffer: the normal is rebuilt from the depth, on each axis from the neighbour nearer in depth, so an
//   edge does not bend it. Output RG16F: x the visibility, y the texel's distance.
// - The hierarchy (Medium, High): the game's SSAOAreaSettings hierarchyDepth 3 with combineResolutionsWithMul and
//   combineResolutionsBeforeBlur [read, the master environment]. Level l runs at 1 / 2^(l+1) resolution on the kept depth's
//   mip l+1 (the nearest of each block) with the radius times 2^l, and samples only its outer half (the inner half is the finer
//   level's), so a small occluder is not counted twice. Each finer level multiplies its visibility by the coarser one, read
//   from the four coarse texels around it weighted by position and depth agreement. Then the blur, on the product.
//   Each coarser level is blurred first, at its own size: its pattern repeats over 8 to 32 pixels of the screen, wider than the
//   last blur reaches, and showed as blotches and stripes.
// - The blur: separable over 4 texels (5 taps, the outer two halved: exactly one period of the pattern), weighted by depth
//   agreement. On High the vertical blur also blends in the last frame's occlusion (the temporal filter, OcclusionHistory):
//   each texel is projected into the last kept frame through one matrix (this frame's inverse view-projection, the origins'
//   offset, the last view-projection) and read there by position and depth agreement; a texel no history texel agrees with
//   (a disocclusion) keeps its own value. The pattern turns each frame on High, so the history averages its noise away.
// - The material shader projects its pixel into the kept frame, reads the four texels around it (GatherRed, GatherGreen of
//   t112) and weights them by bilinear position and depth agreement: a pixel no texel agrees with (a disocclusion, or a
//   hidden pixel Studio shades anyway) takes 1, no occlusion.
// - Where it applies: the sky's diffuse term, combined with the sky maps (SkyOcclusion.cs) by min so the two do not
//   darken a wall's foot twice (debug.ao_sky_product: by product, for the comparison); the lights-only ambient; the room's
//   environment colour and the fallback reflections (probes, sky) as specular occlusion. Never the sun, a lamp, emissive
//   surfaces, fog or particles, and not the screen reflection's hit, which is a visibility test already.
// - The lamps' highlight: the game's lightAoSpecularStrength, 0.5 in the master environment [read], takes that share of the
//   occlusion off each lamp's specular, lerp(1, ao, strength) [inferred: the formula is not read]. Its diffuse is not
//   occluded: lightAoDiffuseStrength is null there.
// - Strengths: the master environment's SSAOAreaSettings (cp2077_master_env_ep1_v006.env, constant curves), diffuse
//   ao^1.2, specular occlusion at 0.95, the lamps' specular at 0.5. An environment area holding the camera replaces them and caps the level
//   (AmbientOcclusionAreas.cs, AmbientOcclusionInForce, once per drawn frame).
// - The occlusion shown is one drawn frame old. A still view keeps drawing for StillFrames.ActiveMs after a change, so its
//   last frames carry the final pose's occlusion; the first valid pass asks one redraw. Nothing runs on a timer.
// - Off: no pass, no texture (released at the switch). In the shader, Light() shades exactly as before and only keeps its
//   ambient terms (moves); one uniform branch on StudioParams[28].x takes the occluded share off them. With the switch folded
//   to false, fxc gives the six material shaders the same instruction slots and temp registers as before AO2.
// Levels (AmbientOcclusionLevels): Low 1 slice x 4 steps, one level; Medium 2 x 6, two levels; High 3 x 8, three
// levels and the temporal filter. Textures: two half-resolution RG16F, a third on High (the history), one per coarser level.
// GPU time: frame_rate.ao_gpu_ms (marks AoBegin, AoEnd); the shader's read is part of scene_gpu_ms.
// Keys: effects.ao ("off", "low", "medium", "high", or 0 to 3; the game render sets GameAmbientOcclusionLevel), effects.ao_areas,
// effects.ao_debug (the occlusion alone in grey), debug.ao_sky_product.
using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using NCWE.Core;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	public static readonly string[] AmbientOcclusionNames = { "off", "low", "medium", "high" };

	// Per level: slices, steps on each side, the finest level's radius in metres, levels of the hierarchy, the temporal filter.
	private static readonly (int Slices, int Steps, float Radius, int Levels, bool Temporal)[] AmbientOcclusionLevels =
	{
		(0, 0, 0f, 0, false),
		(1, 4, 1f, 1, false),
		(2, 6, 1f, 2, false),
		(3, 8, 1f, 3, true),
	};

	// The deepest hierarchy: textures 3 and 4 are its coarser levels.
	private const int AoMaxLevels = 3;

	// The master environment's coneAoDiffuseStrength and coneAoSpecularStrength.
	private const float AoDiffuseStrength = 1.2f;

	private const float AoSpecularStrength = 0.95f;

	// The master environment's lightAoSpecularStrength.
	private const float AoLightSpecularStrength = 0.5f;

	// The longest sample offset, in pixels of the level: nearer than that the radius shrinks, the samples stay in cache.
	private const float AoMaxRadiusPixels = 64f;

	// Depth agreement of the blur, the upsample and the history: relative to the distance, plus metres.
	private const float AoBlurRelative = 0.05f;

	private const float AoBlurMetres = 0.05f;

	private static int _ambientOcclusionLevel;

	// 0 = off .. 3 = high.
	public static int AmbientOcclusionLevel
	{
		get => _ambientOcclusionLevel;
		set
		{
			value = Math.Clamp(value, 0, AmbientOcclusionNames.Length - 1);
			if (value != _ambientOcclusionLevel)
			{
				_ambientOcclusionLevel = value;
				Touch();
			}
		}
	}

	private static bool _aoDebug;

	public static bool AmbientOcclusionDebug { get => _aoDebug; set { _aoDebug = value; Touch(); } }

	private static bool _aoSkyProduct;

	public static bool AmbientOcclusionSkyProduct { get => _aoSkyProduct; set { _aoSkyProduct = value; Touch(); } }

	public static double LastAoGpuMs { get; private set; } = double.NaN;

	public static long AmbientOcclusionPasses { get; private set; }

	public static double AmbientOcclusionMegabytes { get; private set; }

	// The levels of the hierarchy and the temporal filter of the last pass, for the reply.
	public static int AmbientOcclusionLevelsDrawn { get; private set; }

	public static bool AmbientOcclusionTemporalDrawn { get; private set; }

	[StructLayout(LayoutKind.Sequential)]
	private struct AoGpu
	{
		// A (P11, P22, slices, steps), B (P33, P43, P34, radius), C (width, height, longest offset in pixels, pattern turn),
		// D (blur relative, blur metres, inner share of the radius, depth mip), E (coarser width, height, 1 with a coarser level,
		// step jitter turn).
		public Vector4 A, B, C, D, E;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct AoHistoryGpu
	{
		// Rows of the matrix from this frame's clip space to the last kept frame's; F (1 with a history, its weight, 0, 0).
		public Vector4 R0, R1, R2, R3, F;
	}

	// 0 and 2: the half-resolution pair, one the finished occlusion (t112), the other last frame's on High; 1: the blur's
	// half-resolution step; 3, 4: the quarter and eighth resolution levels.
	private readonly ID3D11Texture2D?[] _aoTextures = new ID3D11Texture2D?[5];

	private readonly ID3D11RenderTargetView?[] _aoTargets = new ID3D11RenderTargetView?[5];

	private readonly ID3D11ShaderResourceView?[] _aoViews = new ID3D11ShaderResourceView?[5];

	// The finished occlusion's texture: 0, or 2 while the temporal filter alternates them.
	private int _aoFinal;

	private ID3D11ShaderResourceView? _aoView => _aoViews[_aoFinal];

	private ID3D11PixelShader? _aoPs, _aoBlurX, _aoBlurY, _aoBlurYHistory;

	private readonly ID3D11Buffer?[] _aoConstants = new ID3D11Buffer?[AoMaxLevels];

	private readonly AoGpu[] _aoUploaded = new AoGpu[AoMaxLevels];

	private ID3D11Buffer? _aoHistoryConstants;

	private (uint W, uint H) _aoSize;

	private int _aoLevelsMade;

	private bool _aoHistoryMade;

	// The frame the history texture holds, and whether it holds one.
	private CameraFrame _aoHistoryFrame;

	private bool _aoHistoryValid;

	private uint _aoTurn;

	// Frames drawn since the camera last moved, for the history's share.
	private int _aoStill;

	private bool _aoKept, _aoBroken, _aoSkipLogged;

	// What is in force this drawn frame (AmbientOcclusionInForce): the menu's level capped by the environment area holding the
	// camera, the levels of the hierarchy, the strengths, the area's name.
	private static (int Level, int Levels, float Diffuse, float Specular, float LightSpecular, string Area) _aoForce = (0, 0, AoDiffuseStrength, AoSpecularStrength, AoLightSpecularStrength, "");

	internal static (int Level, int Levels, float Diffuse, float Specular, float LightSpecular, string Area) AmbientOcclusionForce => _aoForce;

	private bool AmbientOcclusionOn => AmbientOcclusionLevel > 0 && _aoForce.Level > 0 && !_aoBroken && !GameWorldOff && !TransparentCapture;

	// The occlusion of the kept frame is ready for the shader (t112).
	private bool AmbientOcclusionValid => AmbientOcclusionOn && _aoKept && _depthKept && _aoView != null;

	// The kept depth's mips the passes read (ScreenReflections.cs CaptureDepth): the screen reflections read mip 1, each
	// level of the hierarchy its own.
	private int KeptDepthMipsWanted => 1 + Math.Max(1, AmbientOcclusionOn ? _aoForce.Levels : 1);

	// Once per drawn frame, before the frame's values (WriteStudioParams): the base values (the master environment), or those of
	// the environment area holding the camera blended by its fade (AmbientOcclusionAreas.cs, effects.ao_areas).
	private static void AmbientOcclusionInForce()
	{
		int level = AmbientOcclusionLevel;
		float diffuse = AoDiffuseStrength, specular = AoSpecularStrength, lightSpecular = AoLightSpecularStrength;
		int depth = AoMaxLevels;
		string name = "";
		if (level > 0 && AmbientOcclusionAreaState.Count > 0)
		{
			var (area, weight) = AmbientOcclusionAreaState.Current(FogFeedState.LastEye);
			if (area != null)
			{
				float hour = Hour ?? 12f;
				float d = !area.Enable ? 0f : area.Diffuse != null ? AmbientOcclusionAreaState.At(area.Diffuse, hour) : diffuse;
				float s = !area.Enable ? 0f : area.Specular != null ? AmbientOcclusionAreaState.At(area.Specular, hour) : specular;
				float ls = !area.Enable ? 0f : area.LightSpecular != null ? AmbientOcclusionAreaState.At(area.LightSpecular, hour) : lightSpecular;
				diffuse += (d - diffuse) * weight;
				specular += (s - specular) * weight;
				lightSpecular += (ls - lightSpecular) * weight;
				if (weight > 0.5f)
				{
					// A cap cannot blend: it holds once the area is more than half in force.
					level = area.Enable ? Math.Min(level, area.LevelCap) : 0;
					depth = area.DepthCap;
				}
				name = $"{area.Name} (priority {area.Priority}, weight {weight:0.##})";
			}
		}
		_aoForce = (level, level > 0 ? Math.Min(AmbientOcclusionLevels[level].Levels, depth) : 0, diffuse, specular, lightSpecular, name);
	}

	private const string AoShader = @"
cbuffer AoConstants : register(b8) { float4 A; float4 B; float4 C; float4 D; float4 E; };
cbuffer AoHistory : register(b9) { float4 R0; float4 R1; float4 R2; float4 R3; float4 F; };
Texture2D<float> Depth : register(t0);
Texture2D<float2> AoIn : register(t1);
Texture2D<float2> AoLast : register(t2);
struct V { float4 position : SV_POSITION; };
static const float PI = 3.14159265;
static const float Bayer[16] = { 0, 8, 2, 10, 12, 4, 14, 6, 3, 11, 1, 9, 15, 7, 13, 5 };
// The distance of a texel of the level (the kept depth's mip D.w, reverse Z), 6e4 for the sky.
float Dist(int2 p) {
  float d = Depth.Load(int3(p, (int)D.w));
  return d > 0 ? abs(B.y/(d*B.z - B.x)) : 6e4;
}
// View space with z the distance (x right, y up): distances and angles as in the camera's own frame.
float3 ViewPos(int2 p) {
  p = clamp(p, 0, int2(C.xy) - 1);
  float z = Dist(p);
  float2 ndc = ((p + .5)/C.xy)*float2(2, -2) + float2(-1, 1);
  return float3(ndc.x*z/A.x, ndc.y*z/A.y, z);
}
float FastAcos(float x) { float r = (-0.156583*abs(x) + PI*.5)*sqrt(1 - abs(x)); return x >= 0 ? r : PI - r; }
// An RG texture of size size (x a value, y the distance) read at uv from its four texels around it, weighted by position and by
// agreement with the distance dist within tol. sum: the total weight, 0 when no texel agrees (the value is then 1).
float Agreeing(Texture2D<float2> tex, float2 size, float2 uv, float dist, float tol, out float sum) {
  float2 t = uv*size - .5, f = frac(t);
  int2 b = int2(floor(t)), e = int2(size) - 1;
  float2 s0 = tex.Load(int3(clamp(b, 0, e), 0)), s1 = tex.Load(int3(clamp(b + int2(1, 0), 0, e), 0));
  float2 s2 = tex.Load(int3(clamp(b + int2(0, 1), 0, e), 0)), s3 = tex.Load(int3(clamp(b + 1, 0, e), 0));
  float4 w = (float4((1 - f.x)*(1 - f.y), f.x*(1 - f.y), (1 - f.x)*f.y, f.x*f.y) + .01)*saturate(1 - abs(float4(s0.y, s1.y, s2.y, s3.y) - dist)/tol);
  sum = dot(w, 1);
  return sum > 1e-3 ? dot(w, float4(s0.x, s1.x, s2.x, s3.x))/sum : 1;
}
float2 AoPS(V v) : SV_TARGET {
  int2 p = int2(v.position.xy);
  float3 P = ViewPos(p);
  if (P.z > 5e4) return float2(1, 6e4);
  float3 l = ViewPos(p - int2(1, 0)), r = ViewPos(p + int2(1, 0)), u = ViewPos(p - int2(0, 1)), d = ViewPos(p + int2(0, 1));
  float3 dx = abs(r.z - P.z) < abs(P.z - l.z) ? r - P : P - l;
  float3 dy = abs(d.z - P.z) < abs(P.z - u.z) ? d - P : P - u;
  float3 N = normalize(cross(dx, dy));
  float3 W = normalize(-P);
  if (dot(N, W) < 0) N = -N;
  float radiusPx = min(B.w*A.x*.5*C.x/P.z, C.z);
  // The coarser level's visibility, multiplied in before the blur (combineResolutionsWithMul, combineResolutionsBeforeBlur).
  float coarse = 1, found = 0;
  [branch] if (E.z > .5) coarse = Agreeing(AoIn, E.xy, (p + .5)/C.xy, P.z, (P.z*D.x + D.y)*2, found);
  if (radiusPx < 1) return float2(coarse, P.z);
  uint2 q = (uint2)p & 3u;
  float rot = frac((Bayer[q.y*4 + q.x] + .5)/16 + C.w), jit = frac((Bayer[q.x*4 + q.y] + .5)/16 + E.w);
  float range = .615*B.w, fMul = -1/range, fAdd = (B.w - range)/range + 1;
  float inner = max(1, D.z*radiusPx);
  // Hard caps on the loops, whatever the constants hold: High's 3 x 8 is the most any level asks.
  uint slices = min((uint)A.z, 3u), steps = min((uint)A.w, 8u);
  float vis = 0;
  for (uint s = 0; s < slices; s++) {
    float phi = (s + rot)*PI/slices;
    float2 dir = float2(cos(phi), sin(phi));
    // The screen's y runs down, the view's up.
    float3 ortho = float3(dir.x, -dir.y, 0); ortho -= dot(ortho, W)*W;
    float3 axis = normalize(cross(ortho, W));
    float3 pn = N - axis*dot(N, axis);
    float pl = length(pn);
    float cosn = saturate(dot(pn, W)/max(pl, 1e-4));
    float n = (dot(ortho, pn) < 0 ? -1 : 1)*FastAcos(cosn);
    float low0 = cos(n + PI*.5), low1 = cos(n - PI*.5);
    float h0c = low0, h1c = low1;
    for (uint k = 0; k < steps; k++) {
      float t = (k + jit)/steps;
      int2 o = int2(round(dir*(inner + t*t*(radiusPx - inner))));
      float3 s0 = ViewPos(p + o) - P, s1 = ViewPos(p - o) - P;
      float d0 = length(s0), d1 = length(s1);
      h0c = max(h0c, lerp(low0, dot(s0, W)/max(d0, 1e-4), saturate(d0*fMul + fAdd)));
      h1c = max(h1c, lerp(low1, dot(s1, W)/max(d1, 1e-4), saturate(d1*fMul + fAdd)));
    }
    float h0 = n + clamp(-FastAcos(h1c) - n, -PI*.5, PI*.5), h1 = n + clamp(FastAcos(h0c) - n, -PI*.5, PI*.5);
    float sn = sin(n);
    vis += pl*(2*cosn + 2*(h0 + h1)*sn - cos(2*h0 - n) - cos(2*h1 - n))*.25;
  }
  return float2(saturate(vis/max(slices, 1u))*coarse, P.z);
}
// Four texels of the pattern: 5 taps, the outer two halved, weighted by depth agreement.
float2 Blur(int2 p, int2 axis) {
  float2 c = AoIn.Load(int3(p, 0));
  if (c.y > 5e4) return c;
  float tol = c.y*D.x + D.y, sum = 0, total = 0;
  [unroll] for (int i = -2; i <= 2; i++) {
    float2 s = AoIn.Load(int3(clamp(p + axis*i, 0, int2(C.xy) - 1), 0));
    float w = (abs(i) == 2 ? .5 : 1)*saturate(1 - abs(s.y - c.y)/tol);
    sum += s.x*w; total += w;
  }
  return float2(sum/max(total, 1e-4), c.y);
}
float2 BlurXPS(V v) : SV_TARGET { return Blur(int2(v.position.xy), int2(1, 0)); }
float2 BlurYPS(V v) : SV_TARGET { return Blur(int2(v.position.xy), int2(0, 1)); }
// The vertical blur and the temporal filter: the texel projected into the last kept frame (its half-resolution depth, D.w = 1),
// the history read there by agreement with its distance.
float2 BlurYHistoryPS(V v) : SV_TARGET {
  int2 p = int2(v.position.xy);
  float2 c = Blur(p, int2(0, 1));
  if (F.x < .5 || c.y > 5e4) return c;
  float2 ndc = ((p + .5)/C.xy)*float2(2, -2) + float2(-1, 1);
  float4 h = mul(float4(ndc, Depth.Load(int3(p, 1)), 1), float4x4(R0, R1, R2, R3));
  if (h.w <= .01) return c;
  float2 uv = h.xy/h.w*float2(.5, -.5) + .5;
  if (any(uv <= 0) || any(uv >= 1)) return c;
  float sum, last = Agreeing(AoLast, C.xy, uv, h.w, h.w*D.x + D.y, sum);
  return sum > 1e-3 ? float2(lerp(c.x, last, F.y), c.y) : c;
}
";

	// StudioParams[28] = (1 while valid, diffuse strength, specular strength, debug view), [29] = (width, height, 1 to combine with
	// the sky maps by min, the lamps' specular strength).
	private void AmbientOcclusionValues(Vector4[] values)
	{
		AmbientOcclusionInForce();
		bool valid = AmbientOcclusionValid;
		values[28] = new Vector4(valid ? 1f : 0f, _aoForce.Diffuse, _aoForce.Specular, AmbientOcclusionDebug ? 1f : 0f);
		values[29] = new Vector4(_aoSize.W, _aoSize.H, AmbientOcclusionSkyProduct ? 0f : 1f, _aoForce.LightSpecular);
	}

	// After the kept depth (CaptureKeptFrame): the occlusion of that frame, for the next.
	private void DrawAmbientOcclusion()
	{
		if (!AmbientOcclusionOn || !_depthKept)
		{
			ReleaseAmbientOcclusionWhenOff();
			return;
		}
		try
		{
			var level = AmbientOcclusionLevels[_aoForce.Level];
			level.Levels = _aoForce.Levels;
			uint w = Math.Max(_ssrSize.W >> 1, 1u), h = Math.Max(_ssrSize.H >> 1, 1u);
			Matrix4x4 p = _ssrFrameKept.Projection;
			// A kept frame of an odd size (a minimised or capture target) or a camera whose projection is not finite draws no
			// occlusion: the pass's cost follows its size, and a NaN radius would leave every sample to chance.
			if (w < 8 || h < 8 || w > 4096 || h > 4096 || !float.IsFinite(p.M11 + p.M22 + p.M33 + p.M43 + p.M34) || p.M11 == 0f || p.M22 == 0f)
			{
				if (!_aoSkipLogged)
				{
					_aoSkipLogged = true;
					StudioLog.Warn("ambient-occlusion", $"ambient occlusion skipped: kept frame {_ssrSize.W} x {_ssrSize.H}, projection {p.M11}, {p.M22}, {p.M33}, {p.M43}");
				}
				// The shader stops reading the last occlusion: it belongs to another frame.
				_aoKept = false;
				return;
			}
			EnsureAmbientOcclusion(w, h, level.Levels, level.Temporal);
			// On High the pattern turns each frame (golden-ratio steps), so the history averages its noise.
			float turn = level.Temporal ? (float)(_aoTurn * 0.6180339887 % 1.0) : 0f;
			float jitter = level.Temporal ? (float)(_aoTurn++ * 0.3819660113 % 1.0) : 0f;
			// The history's target is the texture not shown last frame.
			bool history = level.Temporal && _aoHistoryValid;
			int target = level.Temporal ? 2 - _aoFinal : 0;
			Mark(GpuMark.AoBegin);
			Context.PSSetShaderResource(112u, null!);
			Context.RSSetState(null);
			Context.OMSetBlendState(null);
			Context.OMSetDepthStencilState(null);
			Context.IASetInputLayout(null);
			Context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
			Context.VSSetShader(_ssrVs);
			Context.PSSetShader(_aoPs);
			Context.PSSetShaderResource(0u, _ssrDepthView);
			// Coarsest level first: each finer one multiplies in the one below it.
			for (int l = level.Levels - 1; l >= 0; l--)
			{
				uint lw = Math.Max(w >> l, 1u), lh = Math.Max(h >> l, 1u);
				bool coarser = l + 1 < level.Levels;
				var constants = new AoGpu
				{
					A = new Vector4(p.M11, p.M22, level.Slices, level.Steps),
					B = new Vector4(p.M33, p.M43, p.M34, level.Radius * (1 << l)),
					C = new Vector4(lw, lh, AoMaxRadiusPixels, turn),
					D = new Vector4(AoBlurRelative, AoBlurMetres, l > 0 ? 0.5f : 0f, l + 1),
					E = new Vector4(coarser ? Math.Max(w >> (l + 1), 1u) : 0f, coarser ? Math.Max(h >> (l + 1), 1u) : 0f, coarser ? 1f : 0f, jitter),
				};
				UploadAoConstants(l, constants);
				Context.RSSetViewport(0f, 0f, lw, lh);
				Context.PSSetConstantBuffer(8u, _aoConstants[l]);
				Context.OMSetRenderTargets(_aoTargets[l == 0 ? target : 2 + l]!);
				Context.PSSetShaderResource(1u, coarser ? _aoViews[3 + l] : null!);
				Context.Draw(3u, 0u);
				Context.PSSetShaderResource(1u, null!);
				if (l > 0)
				{
					// The level's own blur, through a corner of the blur's texture.
					BlurAo(_aoBlurX!, 2 + l, 1);
					BlurAo(_aoBlurY!, 1, 2 + l);
					Context.PSSetShader(_aoPs);
				}
			}
			Context.RSSetViewport(0f, 0f, w, h);
			Context.PSSetConstantBuffer(8u, _aoConstants[0]);
			BlurAo(_aoBlurX!, target, 1);
			Context.OMSetRenderTargets(_aoTargets[target]!);
			Context.PSSetShaderResource(1u, _aoViews[1]);
			if (level.Temporal)
			{
				UploadAoHistory(history);
				Context.PSSetShader(_aoBlurYHistory);
				Context.PSSetConstantBuffer(9u, _aoHistoryConstants);
				Context.PSSetShaderResource(2u, history ? _aoViews[2 - target] : null!);
				Context.Draw(3u, 0u);
				Context.PSSetShaderResource(2u, null!);
				Context.PSSetConstantBuffer(9u, null);
			}
			else
			{
				Context.PSSetShader(_aoBlurY);
				Context.Draw(3u, 0u);
			}
			Context.PSSetShaderResource(0u, null!);
			Context.PSSetShaderResource(1u, null!);
			Context.PSSetConstantBuffer(8u, null);
			Context.OMSetRenderTargets(_sceneView!);
			Context.RSSetViewport(0f, 0f, _ssrSize.W, _ssrSize.H);
			Mark(GpuMark.AoEnd);
			_aoFinal = target;
			_aoHistoryValid = level.Temporal;
			_aoHistoryFrame = _ssrFrameKept;
			AmbientOcclusionPasses++;
			AmbientOcclusionLevelsDrawn = level.Levels;
			AmbientOcclusionTemporalDrawn = level.Temporal;
			if (!_aoKept)
			{
				_aoKept = true;
				// The first occlusion: one redraw so a still view shows it.
				Touch();
			}
		}
		catch (Exception ex)
		{
			_aoBroken = true;
			_aoKept = false;
			StudioLog.Error("ambient-occlusion", "ambient occlusion not drawn: off until Studio restarts", ex);
		}
	}

	// One direction of the blur, from a texture to another, with the viewport and the constants in place.
	private void BlurAo(ID3D11PixelShader blur, int from, int to)
	{
		Context.OMSetRenderTargets(_aoTargets[to]!);
		Context.PSSetShader(blur);
		Context.PSSetShaderResource(1u, _aoViews[from]);
		Context.Draw(3u, 0u);
		Context.PSSetShaderResource(1u, null!);
	}

	// A level's constants are uploaded only when they change (the camera's projection, the level, the size, the turn on High):
	// a still view maps nothing.
	private void UploadAoConstants(int level, in AoGpu constants)
	{
		ref AoGpu last = ref _aoUploaded[level];
		if (constants.A != last.A || constants.B != last.B || constants.C != last.C || constants.D != last.D || constants.E != last.E)
		{
			Context.UpdateSubresource(in constants, _aoConstants[level]!);
			last = constants;
		}
	}

	// The matrix from this frame's clip space (the kept depth's own) to the last kept frame's: this frame's inverse
	// view-projection, the offset between the two origins, the last view-projection.
	private void UploadAoHistory(bool history)
	{
		_aoStill = history && _ssrFrameKept == _aoHistoryFrame ? _aoStill + 1 : 0;
		var constants = new AoHistoryGpu { F = new Vector4(0f, OcclusionHistory.Weight(_aoStill), 0f, 0f) };
		if (history && Matrix4x4.Invert(_ssrFrameKept.ViewProjection, out Matrix4x4 inverse))
		{
			Matrix4x4 m = inverse * Matrix4x4.CreateTranslation(_ssrFrameKept.Origin - _aoHistoryFrame.Origin) * _aoHistoryFrame.ViewProjection;
			constants.R0 = new Vector4(m.M11, m.M12, m.M13, m.M14);
			constants.R1 = new Vector4(m.M21, m.M22, m.M23, m.M24);
			constants.R2 = new Vector4(m.M31, m.M32, m.M33, m.M34);
			constants.R3 = new Vector4(m.M41, m.M42, m.M43, m.M44);
			constants.F.X = 1f;
		}
		Context.UpdateSubresource(in constants, _aoHistoryConstants!);
	}

	// The textures a level needs: the half-resolution pair and the blur's step, the history on High, one per coarser level.
	// Those it no longer needs are released.
	private void EnsureAmbientOcclusion(uint width, uint height, int levels, bool temporal)
	{
		if (_aoPs == null)
		{
			_aoPs = Device.CreatePixelShader(ShaderCache.Compile(AoShader, "AoPS", "NCWE.Ao", "ps_5_0").Span);
			_aoBlurX = Device.CreatePixelShader(ShaderCache.Compile(AoShader, "BlurXPS", "NCWE.AoBlurX", "ps_5_0").Span);
			_aoBlurY = Device.CreatePixelShader(ShaderCache.Compile(AoShader, "BlurYPS", "NCWE.AoBlurY", "ps_5_0").Span);
			_aoBlurYHistory = Device.CreatePixelShader(ShaderCache.Compile(AoShader, "BlurYHistoryPS", "NCWE.AoBlurYHistory", "ps_5_0").Span);
			for (int l = 0; l < AoMaxLevels; l++)
			{
				_aoConstants[l] = Device.CreateBuffer((uint)Marshal.SizeOf<AoGpu>(), BindFlags.ConstantBuffer);
				_aoUploaded[l] = default;
			}
			_aoHistoryConstants = Device.CreateBuffer((uint)Marshal.SizeOf<AoHistoryGpu>(), BindFlags.ConstantBuffer);
		}
		if (_aoTextures[0] != null && _aoSize == (width, height) && _aoLevelsMade == levels && _aoHistoryMade == temporal)
		{
			return;
		}
		if (_aoSize != (width, height))
		{
			ReleaseAmbientOcclusionTextures();
		}
		double bytes = 0;
		for (int i = 0; i < _aoTextures.Length; i++)
		{
			bool wanted = i <= 1 || (i == 2 && temporal) || (i >= 3 && i - 2 < levels);
			uint tw = i >= 3 ? Math.Max(width >> (i - 2), 1u) : width, th = i >= 3 ? Math.Max(height >> (i - 2), 1u) : height;
			if (!wanted)
			{
				ReleaseAmbientOcclusionTexture(i);
				continue;
			}
			if (_aoTextures[i] == null)
			{
				_aoTextures[i] = Device.CreateTexture2D(Format.R16G16_Float, tw, th, 1u, 1u, null, BindFlags.ShaderResource | BindFlags.RenderTarget);
				_aoTargets[i] = Device.CreateRenderTargetView(_aoTextures[i]!);
				_aoViews[i] = Device.CreateShaderResourceView(_aoTextures[i]!);
			}
			bytes += tw * th * 4.0;
		}
		if (!temporal)
		{
			// Without the history the finished occlusion is texture 0.
			_aoFinal = 0;
			_aoHistoryValid = false;
		}
		_aoSize = (width, height);
		_aoLevelsMade = levels;
		_aoHistoryMade = temporal;
		AmbientOcclusionMegabytes = bytes / 1048576.0;
		StudioLog.Info("ambient-occlusion", $"ambient occlusion textures made for {width} x {height}, {levels} level(s){(temporal ? " and the history" : "")} ({AmbientOcclusionMegabytes:F1} MB)");
	}

	// Off: the textures go, the shader reads nothing.
	private void ReleaseAmbientOcclusionWhenOff()
	{
		if (AmbientOcclusionLevel == 0 && _aoTextures[0] != null)
		{
			ReleaseAmbientOcclusionTextures();
		}
		_aoKept = _aoKept && AmbientOcclusionLevel > 0;
	}

	private void ReleaseAmbientOcclusionTextures()
	{
		for (int i = 0; i < _aoTextures.Length; i++)
		{
			ReleaseAmbientOcclusionTexture(i);
		}
		_aoSize = (0u, 0u);
		_aoLevelsMade = 0;
		_aoHistoryMade = false;
		_aoHistoryValid = false;
		_aoFinal = 0;
		_aoKept = false;
		AmbientOcclusionMegabytes = 0;
	}

	private void ReleaseAmbientOcclusionTexture(int i)
	{
		_aoViews[i]?.Dispose();
		_aoTargets[i]?.Dispose();
		_aoTextures[i]?.Dispose();
		_aoViews[i] = null;
		_aoTargets[i] = null;
		_aoTextures[i] = null;
	}
}
