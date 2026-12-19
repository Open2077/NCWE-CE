// SPDX-License-Identifier: GPL-3.0-only
// The render side of the Assets mode, an empty scene to check assets.
// Flags the mode's ui/ code drives, through view_settings (RenderSettings.cs) or directly:
// - GameWorldOff (effects.game_world_off): the placements whose id starts with "s:" (the game's, see
//   SourceAnchor) leave the world sets, so the draw list and the shadow, sun and sky caster lists lose them.
//   The game's decals, preview lights (those that match no project light), fog volumes and particles go too.
//   The distant city is made of such placements. No sky: the background takes its place.
//   Studio's streaming is held on an empty set while the flag is on (AssetsMode.Tick), which evicts the sectors.
// - the background (effects.background_top, effects.background_bottom): two linear colours, top and bottom.
// - the ambient (effects.ambient_color, effects.ambient_strength): StudioParams[12], [13] (reads them).
// - the stage pass (effects.grid, effects.grid_fade, effects.floor_shadow, effects.floor_shadow_strength): one
//   fullscreen pass after the world: a grid and a floor that draws only the shadows it receives, at z = 0.
// - the transparent capture (RequestTransparentCapture): the next drawn frame runs without background, grid, fog
//   volumes, bloom and overlays, then is read back as RGBA with straight alpha.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NCWE.Core;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	private const string StagePart = "assets-mode";

	public static bool GameWorldOff { get; set; }

	// Linear colours, top and bottom of the view. The defaults are Studio's clear colour.
	public static Vector3 BackgroundTop { get; set; } = new(0.0010f, 0.0023f, 0.0049f);

	public static Vector3 BackgroundBottom { get; set; } = new(0.0010f, 0.0023f, 0.0049f);

	// The lights-only ambient. Unset, every shader keeps its own constant.
	public static bool AmbientSet { get; set; }

	public static Vector3 AmbientColor { get; set; } = new(0.024f, 0.024f, 0.022f);

	public static float AmbientStrength { get; set; } = 1f;

	public static bool Grid { get; set; }

	public static float GridFade { get; set; } = 80f;

	public static bool FloorShadow { get; set; }

	// Diagnostic (effects.floor_shadow_debug): 1 paints the shadow share, 2 the light seen, 3 the shadowed light, as grey.
	public static int FloorDebug { get; set; }

	public static float FloorShadowStrength { get; set; } = 0.75f;

	// For view_settings: the placements, decals and lights the flag kept out of the last publish.
	public static int GameDropped { get; private set; }

	public static int GameKept { get; private set; }

	// Preview lights offered to the last SetPreviewLights, and those kept (the project's).
	public static int LightsSeen { get; private set; }

	public static int LightsKept { get; private set; }

	public static double LastStageMs { get; private set; }

	// ---- the world filter -------------------------------------------------------------------------

	private sealed class SetClass
	{
		public bool Skip;

		public RenderGroupSet? Kept;
	}

	private sealed class DecalClass
	{
		public bool Skip;

		public RenderDecalGroup? Kept;
	}

	private static readonly ConditionalWeakTable<RenderGroupSet, SetClass> SetClasses = new();

	private static readonly ConditionalWeakTable<RenderDecalGroup, DecalClass> DecalClasses = new();

	private List<RenderGroupSet>? _lastSets;

	private List<RenderDecalGroup>? _lastDecals;

	private bool _filterApplied;

	private readonly List<PreviewLight> _projectLights = new();

	// What the shadow, sun and sky maps compare to know their casters changed: the group count and the world's mesh version
	// (a mesh uploaded after a cube was drawn leaves a cube without its caster).
	private int WorldStamp => unchecked(_worldGroups.Count * 31 + (int)_worldVersion);

	private static bool IsGame(string id) => id.StartsWith("s:", StringComparison.Ordinal);

	private IReadOnlyList<RenderGroupSet> FilterSets(IReadOnlyList<RenderGroupSet> sets)
	{
		_lastSets = new List<RenderGroupSet>(sets);
		_filterApplied = GameWorldOff;
		if (!GameWorldOff)
		{
			return sets;
		}
		try
		{
			var result = new List<RenderGroupSet>(sets.Count);
			int dropped = 0, kept = 0;
			foreach (RenderGroupSet set in sets)
			{
				SetClass c = SetClasses.GetValue(set, ClassifySet);
				if (c.Skip)
				{
					continue;
				}
				result.Add(c.Kept ?? set);
			}
			foreach (RenderGroupSet set in result)
			{
				foreach (RenderGroup g in set.Groups)
				{
					kept += g.Items.Length;
				}
			}
			GameKept = kept;
			GameDropped = dropped;
			return result;
		}
		catch (Exception ex)
		{
			StudioLog.Error(StagePart, "world sets not filtered, the game world stays", ex);
			return sets;
		}
	}

	private static SetClass ClassifySet(RenderGroupSet set)
	{
		var groups = new List<RenderGroup>();
		int game = 0, other = 0;
		foreach (RenderGroup group in set.Groups)
		{
			RenderPlacement[] items = group.Items;
			int gameHere = 0;
			foreach (RenderPlacement p in items)
			{
				if (IsGame(p.Id))
				{
					gameHere++;
				}
			}
			game += gameHere;
			other += items.Length - gameHere;
			if (gameHere == 0)
			{
				groups.Add(group);
			}
			else if (gameHere < items.Length)
			{
				groups.Add(new RenderGroup(Array.FindAll(items, p => !IsGame(p.Id))));
			}
		}
		if (other == 0)
		{
			return new SetClass { Skip = true };
		}
		return new SetClass { Kept = game == 0 ? null : new RenderGroupSet(groups.ToArray()) };
	}

	private IReadOnlyList<RenderDecalGroup> FilterDecals(IReadOnlyList<RenderDecalGroup> groups)
	{
		_lastDecals = new List<RenderDecalGroup>(groups);
		if (!GameWorldOff)
		{
			return groups;
		}
		try
		{
			var result = new List<RenderDecalGroup>(groups.Count);
			foreach (RenderDecalGroup group in groups)
			{
				DecalClass c = DecalClasses.GetValue(group, ClassifyDecals);
				if (!c.Skip)
				{
					result.Add(c.Kept ?? group);
				}
			}
			return result;
		}
		catch (Exception ex)
		{
			StudioLog.Error(StagePart, "decals not filtered, the game's decals stay", ex);
			return groups;
		}
	}

	private static DecalClass ClassifyDecals(RenderDecalGroup group)
	{
		RenderDecal[] items = group.Items;
		int game = 0;
		foreach (RenderDecal d in items)
		{
			if (IsGame(d.Id))
			{
				game++;
			}
		}
		if (game == items.Length)
		{
			return new DecalClass { Skip = true };
		}
		return new DecalClass { Kept = game == 0 ? null : new RenderDecalGroup(Array.FindAll(items, d => !IsGame(d.Id))) };
	}

	private IReadOnlyList<PreviewLight> FilterLights(IReadOnlyList<PreviewLight> lights)
	{
		if (!GameWorldOff)
		{
			return lights;
		}
		_projectLights.Clear();
		foreach (PreviewLight l in lights)
		{
			// The project's lights, and the stage lights of the Assets mode's Studio preset (StageLights.cs).
			if (LightNodeState.IsProject(l.Position) || StageLights.IsStage(l.Position))
			{
				_projectLights.Add(l);
			}
		}
		LightsSeen = lights.Count;
		LightsKept = _projectLights.Count;
		return _projectLights;
	}

	// Called at the head of each RenderScene: a flag that changed re-runs the filters on the last publish.
	private void ApplyWorldFilterChange()
	{
		if (_filterApplied == GameWorldOff)
		{
			return;
		}
		try
		{
			if (_lastSets != null && _worldInstances != null)
			{
				SetWorldSets(_lastSets);
			}
			else
			{
				_filterApplied = GameWorldOff;
			}
			if (_lastDecals != null)
			{
				SetDecals(_lastDecals);
			}
			foreach (ShadowSlot slot in _shadowSlots)
			{
				slot.World = -1;
			}
			_sunWorld = -1;
			_skyWorld = -1;
			Touch();
			StudioLog.Info(StagePart, GameWorldOff ? $"game world off: {GameKept} placements kept" : "game world on again");
		}
		catch (Exception ex)
		{
			_filterApplied = GameWorldOff;
			StudioLog.Error(StagePart, "game world switch not applied to the draw list", ex);
		}
	}

	// ---- the stage: background, grid, floor shadow ------------------------------------------------

	[StructLayout(LayoutKind.Sequential)]
	private struct StageGpu
	{
		public Vector4 Top, Bottom, Flags, Params2;
	}

	private ID3D11VertexShader? _stageVs;

	private ID3D11PixelShader? _backgroundPs, _stagePs;

	private ID3D11Buffer? _stageBuffer;

	private ID3D11DepthStencilState? _stageDepth;

	private bool _stageBroken;

	private void EnsureStage()
	{
		if ((object?)_stagePs != null)
		{
			return;
		}
		_stageVs = Device.CreateVertexShader(ShaderCache.Compile(StageShader, "StageVS", "NCWE.Stage", "vs_5_0").Span);
		_backgroundPs = Device.CreatePixelShader(ShaderCache.Compile(StageShader, "BackgroundPS", "NCWE.Stage", "ps_5_0").Span);
		_stagePs = Device.CreatePixelShader(ShaderCache.Compile(StageShader, "StagePS", "NCWE.Stage", "ps_5_0").Span);
		_stageBuffer = Device.CreateBuffer((uint)Marshal.SizeOf<StageGpu>(), BindFlags.ConstantBuffer);
		_stageDepth = Device.CreateDepthStencilState(new DepthStencilDescription
		{
			DepthEnable = true,
			DepthWriteMask = DepthWriteMask.Zero,
			DepthFunc = ComparisonFunction.GreaterEqual
		});
		StudioLog.Info(StagePart, "stage shaders ready");
	}

	// What one stage pass draws: the Assets mode builds it from the static switches, the material preview from its options.
	internal readonly record struct StageSettings(Vector3 Top, Vector3 Bottom, bool Grid, float GridFade, bool Floor, float FloorStrength, float Ambient, bool Sun, int Debug);

	private static StageSettings StageFromSwitches(bool grid, bool floor, bool lightsOnly)
	{
		float ambient = AmbientSet ? Vector3.Dot(AmbientColor * AmbientStrength, new Vector3(0.2126f, 0.7152f, 0.0722f)) : 0.0236f;
		bool sun = !lightsOnly;
		return new StageSettings(BackgroundTop, BackgroundBottom, grid, GridFade, floor, FloorShadowStrength, ambient + (sun ? 0.5f : 0f), sun, FloorDebug);
	}

	private void UpdateStageBuffer(in StageSettings s)
	{
		var value = new StageGpu
		{
			Top = new Vector4(s.Top, 0f),
			Bottom = new Vector4(s.Bottom, 0f),
			Flags = new Vector4(s.Grid ? 1f : 0f, s.Floor ? 1f : 0f, Math.Max(s.GridFade, 1f), Math.Clamp(s.FloorStrength, 0f, 1f)),
			Params2 = new Vector4(s.Ambient, s.Sun ? 1f : 0f, s.Debug, 0f)
		};
		Context.UpdateSubresource(in value, _stageBuffer!);
	}

	// Where DrawSky was: the stage's sun map when it is due (SunShadow.cs), then the two colours as a vertical gradient.
	private void DrawBackground()
	{
		DrawStageSun();
		DrawBackground(StageFromSwitches(false, false, LightsOnly));
	}

	private void DrawBackground(in StageSettings settings)
	{
		try
		{
			if (_stageBroken)
			{
				return;
			}
			EnsureStage();
			UpdateStageBuffer(in settings);
			Context.RSSetState(_rasterizer);
			Context.OMSetDepthStencilState(_skyDepth);
			Context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
			Context.IASetInputLayout(null);
			Context.VSSetShader(_stageVs);
			Context.PSSetShader(_backgroundPs);
			Context.PSSetConstantBuffer(5u, _stageBuffer);
			Context.Draw(3u, 0u);
		}
		catch (Exception ex)
		{
			_stageBroken = true;
			StudioLog.Error(StagePart, "background not drawn, stage off for this run", ex);
		}
	}

	// After RenderWorld: the grid and the shadow floor at z = 0, over the opaque scene, depth tested.
	private void DrawAssetsStage(CameraFrame frame)
	{
		bool grid = Grid && !TransparentCapture;
		bool floor = FloorShadow;
		if ((!grid && !floor) || Wireframe)
		{
			return;
		}
		DrawStage(frame, StageFromSwitches(grid, floor, LightsOnly), _sunView, _shadowSampler);
	}

	// The grid and the shadow floor over the opaque scene. sunMap, comparison: the depth map and the sampler the floor's shadow reads.
	private void DrawStage(CameraFrame frame, in StageSettings settings, ID3D11ShaderResourceView? sunMap, ID3D11SamplerState? comparison)
	{
		if (_stageBroken)
		{
			return;
		}
		try
		{
			EnsureStage();
			Matrix4x4.Invert(frame.View, out Matrix4x4 inverse);
			Context.UpdateSubresource<InstanceFrame>(new InstanceFrame
			{
				ViewProjection = frame.ViewProjection,
				Eye = new Vector4(inverse.Translation, 1f / Math.Max(1, SceneWidth)),
				Origin = new Vector4(frame.Origin, 1f / Math.Max(1, SceneHeight))
			}, _instanceFrame);
			UpdateStageBuffer(in settings);
			Context.RSSetState(_rasterizer);
			Context.OMSetBlendState(_premultiplied);
			Context.OMSetDepthStencilState(_stageDepth);
			Context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
			Context.IASetInputLayout(null);
			Context.VSSetShader(_stageVs);
			Context.VSSetConstantBuffer(0u, _instanceFrame);
			Context.PSSetShader(_stagePs);
			Context.PSSetConstantBuffer(0u, _instanceFrame);
			Context.PSSetConstantBuffer(1u, _lighting);
			Context.PSSetConstantBuffer(5u, _stageBuffer);
			Context.PSSetShaderResource(3u, _previewLightView);
			Context.PSSetShaderResource(118u, sunMap);
			Context.PSSetShaderResource(121u, _shadowView);
			Context.PSSetShaderResource(126u, _studioParamView);
			Context.PSSetSampler(7u, comparison);
			Mark(GpuMark.StageBegin);
			Context.Draw(3u, 0u);
			Mark(GpuMark.StageEnd);
			DrawCalls++;
			Context.OMSetBlendState(null);
			Context.OMSetDepthStencilState(_depthState);
			Context.RSSetState(_rasterizer);
			Context.IASetInputLayout(_instanceLayout);
			Context.VSSetShader(_instanceVs);
			Context.PSSetShader(_ps);
		}
		catch (Exception ex)
		{
			_stageBroken = true;
			StudioLog.Error(StagePart, "stage pass failed, grid and floor off for this run", ex);
		}
	}

	private const string StageShader = @"
cbuffer Frame : register(b0) { row_major float4x4 VP; float4 Eye; float4 Origin; };
cbuffer Lighting : register(b1) { row_major float4x4 InverseVP; float4 EyeFog; float4 Sun; float4 Horizon; float4 Zenith; float4 Ground; float4 LightInfo; };
cbuffer Stage : register(b5) { float4 Top; float4 Bottom; float4 Flags; float4 Params2; };
struct PreviewLight { float3 position; float radius; float3 color; float spot; float3 direction; float cosOuter; float cosInner; float3 pad; };
StructuredBuffer<PreviewLight> PreviewLights : register(t3);
StructuredBuffer<float4> StudioParams : register(t126);
Texture2D<float> SunShadowMap : register(t118);
TextureCubeArray<float> ShadowMaps : register(t121);
SamplerComparisonState ShadowCmp : register(s7);
struct V { float4 position : SV_POSITION; float2 ndc : TEXCOORD0; };
V StageVS(uint id : SV_VertexID) { V o; float2 p = float2((id << 1) & 2, id & 2); o.ndc = p*float2(2, -2) + float2(-1, 1); o.position = float4(o.ndc, 0, 1); return o; }
float4 BackgroundPS(V s) : SV_TARGET {
  float t = saturate(.5 - .5*s.ndc.y);
  return float4(pow(max(lerp(Top.rgb, Bottom.rgb, t), 0), 1/2.2), 1);
}
float LightShadow(PreviewLight l, float3 p) {
  if (l.pad.z < .5) return 1;
  float3 v = p - l.position; float z = max(abs(v.x), max(abs(v.y), abs(v.z)));
  float n = .05, f = max(l.radius, .2);
  float depth = f/(f - n) - f*n/((f - n)*max(z, n));
  return ShadowMaps.SampleCmpLevelZero(ShadowCmp, float4(v, l.pad.z - 1), depth);
}
float SunShadow(float3 world) {
  if (StudioParams[10].w < .5) return 1;
  float4x4 m = float4x4(StudioParams[6], StudioParams[7], StudioParams[8], StudioParams[9]);
  float4 s = mul(float4(world + Origin.xyz - StudioParams[10].xyz, 1), m);
  float2 uv = s.xy*float2(.5, -.5) + .5;
  if (any(uv < 0) || any(uv > 1) || s.z > 1) return 1;
  float d = s.z - .0001, t = max(StudioParams[10].w, 1.)/2048, sum = 0;
  [unroll] for (int y = -1; y <= 1; y++) [unroll] for (int x = -1; x <= 1; x++)
    sum += SunShadowMap.SampleCmpLevelZero(ShadowCmp, uv + float2(x, y)*t, d);
  return sum/9;
}
// The share of the light reaching the floor that its shadows take away: ambient and unshadowed light stay in the denominator.
static float gDebugTotal = 0, gDebugLit = 0;
float ShadowShare(float3 p) {
  float total = Params2.x, lit = Params2.x;
  if (Params2.y > .5) { float w = saturate(Sun.y)*2.7; total += w; lit += w*SunShadow(p); }
  uint count = (uint)abs(LightInfo.x);
  for (uint i = 0; i < count; i++) {
    PreviewLight l = PreviewLights[i];
    float3 L = l.position - p; float d = length(L);
    if (d >= l.radius) continue;
    L /= max(d, 1e-3);
    float w = saturate(1 - pow(d/l.radius, 4)); w *= w;
    float cone = l.spot > .5 ? saturate((dot(-L, l.direction) - l.cosOuter)/max(l.cosInner - l.cosOuter, 1e-3)) : 1;
    float e = dot(l.color, float3(.2126, .7152, .0722))*w/(d*d + 1)*saturate(L.y)*cone;
    total += e; lit += e*LightShadow(l, p);
  }
  gDebugTotal = total; gDebugLit = lit;
  return total > 1e-6 ? saturate(1 - lit/total) : 0;
}
float GridLine(float2 c, float spacing, float2 fw) {
  float2 d = abs(frac(c/spacing + .5) - .5)*spacing;
  float2 k = d/max(fw, 1e-7);
  float px = spacing/max(max(fw.x, fw.y), 1e-7);
  return (1 - min(min(k.x, k.y), 1))*saturate((px - 5)/10);
}
struct SOut { float4 color : SV_TARGET; float depth : SV_Depth; };
SOut StagePS(V s) {
  float4 a = mul(float4(s.ndc, .5, 1), InverseVP);
  float3 dir = normalize(a.xyz/a.w - EyeFog.xyz);
  float y0 = -Origin.y;
  float t = (y0 - EyeFog.y)/(abs(dir.y) > 1e-6 ? dir.y : 1e-6);
  float3 p = EyeFog.xyz + dir*t;
  float3 pa = p + Origin.xyz;
  float2 c = float2(pa.x, -pa.z);
  float2 fw = fwidth(c);
  float4 clip = mul(float4(p, 1), VP);
  bool valid = t > 0 && clip.w > 0 && t < max(Flags.z*5, 400);
  float shadow = (valid && Flags.y > .5) ? ShadowShare(p)*Flags.w : 0;
  float4 col = float4(0, 0, 0, shadow);
  if (Flags.x > .5) {
    float fade = saturate(1 - t/Flags.z);
    float l10 = GridLine(c, .1, fw)*.14*saturate(1 - t/(Flags.z*.15));
    float l1 = GridLine(c, 1, fw)*.30*saturate(1 - t/(Flags.z*.6));
    float l100 = GridLine(c, 10, fw)*.45*fade;
    float la = max(l10, max(l1, l100));
    float3 lc = float3(.62, .62, .62);
    float ax = saturate(1 - abs(c.y)/(max(fw.y, 1e-7)*1.6))*fade;
    float ay = saturate(1 - abs(c.x)/(max(fw.x, 1e-7)*1.6))*fade;
    float axisX = ax*.9, axisY = ay*.9;
    float3 xc = float3(.941, .416, .416), yc = float3(.471, .745, .275);
    float3 rgb = lc*la; float al = la;
    rgb = xc*axisX + rgb*(1 - axisX); al = axisX + al*(1 - axisX);
    rgb = yc*axisY + rgb*(1 - axisY); al = axisY + al*(1 - axisY);
    col.rgb = rgb + col.rgb*(1 - al);
    col.a = al + col.a*(1 - al);
  }
  if (Params2.z > .5 && valid) { PreviewLight l0 = PreviewLights[0]; float g = Params2.z < 1.5 ? shadow/max(Flags.w, 1e-3) : (Params2.z < 2.5 ? saturate(gDebugTotal/4) : (Params2.z < 3.5 ? saturate(gDebugLit/4) : (Params2.z < 4.5 ? saturate(l0.pad.z/2) : LightShadow(l0, p)))); col = float4(g, g, g, 1); }
  if (!valid || col.a < 1./255) discard;
  SOut o; o.color = col; o.depth = saturate(clip.z/clip.w);
  return o;
}
";

	// ---- the transparent capture ------------------------------------------------------------------

	private enum CaptureStage { None, Requested, Rendering, Done, Failed }

	private static CaptureStage _captureStage;

	private static long _captureStarted;

	private static string? _capturePath;

	private static (byte[] Rgba, int Width, int Height)? _captureResult;

	private static string _captureNote = "";

	// True during the one frame drawn for the capture.
	public static bool TransparentCapture => _captureStage == CaptureStage.Rendering;

	public static bool TransparentCaptureReady => _captureStage is CaptureStage.Done or CaptureStage.Failed;

	public static string CaptureState => _captureStage.ToString().ToLowerInvariant();

	public static string CaptureNote => _captureNote;

	public static string? CapturePath => _capturePath;

	// Raised on the render thread once a capture is Done or Failed (TransparentCaptureReady turns true): the Assets
	// mode's photo (AssetsMcp.cs) waits on it instead of polling.
	public static event Action? CaptureFinished;

	// Asks for the next drawn frame to be captured with its alpha. path: also writes a PNG.
	public static void RequestTransparentCapture(string? path)
	{
		_capturePath = path;
		_captureResult = null;
		_captureNote = "";
		_captureStarted = Environment.TickCount64;
		_captureStage = CaptureStage.Requested;
		Touch();
	}

	// The RGBA pixels (straight alpha) of the last capture, once; null when none is ready.
	public static (byte[] Rgba, int Width, int Height)? TakeTransparentCapture()
	{
		(byte[], int, int)? result = _captureResult;
		_captureResult = null;
		_captureStage = CaptureStage.None;
		return result;
	}

	// Head of RenderScene: a request becomes the capture frame on the renderer that holds the world.
	private void AdvanceCapture()
	{
		if (_captureStage == CaptureStage.Requested && _worldInstances != null)
		{
			_captureStage = CaptureStage.Rendering;
			Touch();
		}
		else if (_captureStage is CaptureStage.Requested or CaptureStage.Rendering && Environment.TickCount64 - _captureStarted > 8000)
		{
			_captureNote = "timeout: no frame drawn in 8 s";
			_captureStage = CaptureStage.Failed;
			Touch();
			CaptureFinished?.Invoke();
		}
	}

	// After the multisample resolve of the capture frame.
	private unsafe void FinishCapture()
	{
		if (_captureStage != CaptureStage.Rendering || _worldInstances == null || (object?)_scene == null)
		{
			return;
		}
		var watch = Stopwatch.StartNew();
		try
		{
			Texture2DDescription d = _scene.Description;
			d.BindFlags = BindFlags.None;
			d.Usage = ResourceUsage.Staging;
			d.CPUAccessFlags = CpuAccessFlags.Read;
			d.MiscFlags = ResourceOptionFlags.None;
			using ID3D11Texture2D staging = Device.CreateTexture2D(in d);
			Context.CopyResource(staging, _scene);
			MappedSubresource map = Context.Map(staging, 0u);
			int w = (int)d.Width, h = (int)d.Height;
			var rgba = new byte[w * h * 4];
			int additive = 0;
			try
			{
				for (int y = 0; y < h; y++)
				{
					byte* row = (byte*)map.DataPointer + (nint)y * (nint)map.RowPitch;
					int o = y * w * 4;
					for (int x = 0; x < w; x++)
					{
						float b = row[x * 4] / 255f, g = row[x * 4 + 1] / 255f, r = row[x * 4 + 2] / 255f, a = row[x * 4 + 3] / 255f;
						float lum = Math.Clamp(0.2126f * r + 0.7152f * g + 0.0722f * b, 0f, 1f);
						if (lum > a + 1f / 255f)
						{
							additive++;
							a = lum;
						}
						if (a <= 0f)
						{
							continue;
						}
						rgba[o + x * 4] = (byte)Math.Clamp(r / a * 255f + 0.5f, 0f, 255f);
						rgba[o + x * 4 + 1] = (byte)Math.Clamp(g / a * 255f + 0.5f, 0f, 255f);
						rgba[o + x * 4 + 2] = (byte)Math.Clamp(b / a * 255f + 0.5f, 0f, 255f);
						rgba[o + x * 4 + 3] = (byte)Math.Clamp(a * 255f + 0.5f, 0f, 255f);
					}
				}
			}
			finally
			{
				Context.Unmap(staging, 0u);
			}
			_captureResult = (rgba, w, h);
			if (_capturePath != null)
			{
				WritePng(_capturePath, rgba, w, h);
			}
			_captureNote = $"{w}x{h}, {additive} additive pixel(s) lifted, {watch.Elapsed.TotalMilliseconds:0.0} ms";
			_captureStage = CaptureStage.Done;
			StudioLog.Info(StagePart, "transparent capture: " + _captureNote);
		}
		catch (Exception ex)
		{
			_captureNote = "failed: " + ex.Message;
			_captureStage = CaptureStage.Failed;
			StudioLog.Error(StagePart, "transparent capture failed", ex);
		}
		Touch();
		CaptureFinished?.Invoke();
	}

	// Internal: the Assets mode's photo (AssetsMcp.cs) writes its solid-colour PNG with it too.
	internal static void WritePng(string path, byte[] rgba, int width, int height)
	{
		byte[] raw = new byte[(width * 4 + 1) * height];
		for (int y = 0; y < height; y++)
		{
			Buffer.BlockCopy(rgba, y * width * 4, raw, y * (width * 4 + 1) + 1, width * 4);
		}
		using var compressed = new MemoryStream();
		using (var z = new ZLibStream(compressed, CompressionLevel.Fastest, true))
		{
			z.Write(raw, 0, raw.Length);
		}
		string full = Path.GetFullPath(path);
		Directory.CreateDirectory(Path.GetDirectoryName(full)!);
		using var file = File.Create(full);
		file.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
		var header = new byte[13];
		WriteBigEndian(header, 0, (uint)width);
		WriteBigEndian(header, 4, (uint)height);
		header[8] = 8;
		header[9] = 6;
		Chunk(file, "IHDR", header);
		Chunk(file, "IDAT", compressed.ToArray());
		Chunk(file, "IEND", Array.Empty<byte>());
	}

	private static void WriteBigEndian(byte[] b, int at, uint v)
	{
		b[at] = (byte)(v >> 24);
		b[at + 1] = (byte)(v >> 16);
		b[at + 2] = (byte)(v >> 8);
		b[at + 3] = (byte)v;
	}

	private static uint[]? _crcTable;

	private static void Chunk(Stream s, string type, byte[] data)
	{
		var length = new byte[4];
		WriteBigEndian(length, 0, (uint)data.Length);
		s.Write(length);
		var body = new byte[4 + data.Length];
		for (int i = 0; i < 4; i++)
		{
			body[i] = (byte)type[i];
		}
		Buffer.BlockCopy(data, 0, body, 4, data.Length);
		s.Write(body);
		if (_crcTable == null)
		{
			var table = new uint[256];
			for (uint n = 0; n < 256; n++)
			{
				uint c = n;
				for (int k = 0; k < 8; k++)
				{
					c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
				}
				table[n] = c;
			}
			_crcTable = table;
		}
		uint crc = 0xFFFFFFFFu;
		foreach (byte b in body)
		{
			crc = _crcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
		}
		var tail = new byte[4];
		WriteBigEndian(tail, 0, crc ^ 0xFFFFFFFFu);
		s.Write(tail);
	}
}
