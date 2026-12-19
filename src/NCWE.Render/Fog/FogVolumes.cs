// SPDX-License-Identifier: GPL-3.0-only
// The game's fog volumes (worldStaticFogVolumeNode) in the 3D view.
// Studio lists these nodes as placements but reads none of their values and draws nothing.
// FogFeed reads the fog nodes of each sector near the camera once (in the background, from the game
// archives, after streaming settles, kept on disk by FogDiskCache), and
// every frame hands the renderer the boxes near the camera. D3DRenderer.DrawFogVolumes draws each
// box after the decals: the view ray is cut by the box and by the scene's depth, and the fog's
// density is integrated along it.
// A fog node's box is the unit cube from -1 to +1 scaled by its placement (WolvenKit Blender
// add-on: "CP77_UNIT_BOX_MINUS_ONE_TO_ONE_SCALED_BY_NODE_DATA"; the node has no size field).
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
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;
using Quaternion = System.Numerics.Quaternion;

namespace NCWE.Render;

// One fog node's values, read from its sector.
public sealed record FogParams(Vector3 Color, float DensityFactor, bool Absolute, float DensityFalloff, float BlendFalloff, float AmbientScale, bool Visible);

// One box to draw, in game space.
public readonly record struct FogBox(Vector3 Position, Quaternion Rotation, Vector3 HalfExtents, FogParams Params);

public sealed partial class D3DRenderer
{
	[StructLayout(LayoutKind.Sequential)]
	private struct FogGpu
	{
		public Vector4 M0, M1, M2, I0, I1, I2, Color, Shape, Extra;
	}

	private const int MaximumFogBoxes = 256;

	private FogBox[] _fogBoxes = Array.Empty<FogBox>();

	private readonly FogGpu[] _fogScratch = new FogGpu[MaximumFogBoxes];

	// Each box's lights: the preview lights whose sphere meets the box, at most FogLightsPerBox,
	// indices into t3 laid end to end (t15); a box's first index and count in Extra.z and Extra.w.
	// The fog pixel shader then visits only those, not all 256 lights for every box it crosses.
	private const int FogLightsPerBox = 32;

	private readonly int[] _fogLightIndices = new int[MaximumFogBoxes * FogLightsPerBox];

	private ID3D11Buffer? _fogLightBuffer;

	private ID3D11ShaderResourceView? _fogLightView;

	// For view_settings: light entries listed over all boxes last frame.
	public static int FogLightsListed { get; private set; }

	private ID3D11Buffer? _fogBuffer;

	private ID3D11ShaderResourceView? _fogView;

	private ID3D11VertexShader? _fogVs;

	private ID3D11PixelShader? _fogPs;

	private ID3D11DepthStencilState? _fogDepth;

	private bool _fogBroken;

	public int FogBoxesDrawn { get; private set; }

	// Density factor of the preview, NCWE_FOG_GAIN (default 1): to calibrate against the game.
	// NCWE_FOG_DEBUG: each box's faces painted magenta, to see where the boxes are.
	private static readonly bool FogDebug = Environment.GetEnvironmentVariable("NCWE_FOG_DEBUG") != null;

	public static float FogGain { get; set; } = float.TryParse(Environment.GetEnvironmentVariable("NCWE_FOG_GAIN"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float gain) && gain > 0 ? gain : 1f;

	public void SetFogBoxes(FogBox[] boxes)
	{
		// FogFeed sends the boxes every frame: only a different set redraws a still view.
		if (!boxes.AsSpan().SequenceEqual(_fogBoxes))
		{
			Touch();
		}
		_fogBoxes = boxes;
	}

	// Called right after DrawDecals. True when it changed the pipeline state.
	private bool DrawFogVolumes(CameraFrame frame, Vector3 eye)
	{
		FogBoxesDrawn = 0;
		FogBox[] boxes = _fogBoxes;
		if (GameWorldOff || TransparentCapture || boxes.Length == 0 || _fogBroken || Wireframe || (object?)_depthRead == null || (object?)_depthSource == null || (object?)_stencilSource == null)
		{
			return false;
		}
		try
		{
			EnsureFogPipeline();
		}
		catch (Exception ex)
		{
			_fogBroken = true;
			StudioLog.Error("fog", "fog pipeline not created, fog volumes off for this run", ex);
			return false;
		}
		Vector3 origin = frame.Origin;
		// The boxes as the shader reads them, written in place (no per-frame allocation).
		int count = 0;
		foreach (FogBox box in boxes.AsSpan(0, Math.Min(boxes.Length, MaximumFogBoxes)))
		{
			if (ToGpu(box, origin) is FogGpu g)
			{
				_fogScratch[count++] = g;
			}
		}
		if (count == 0)
		{
			return false;
		}
		int listed = FogLightLists(count, origin);
		MappedSubresource mapped = Context.Map(_fogBuffer!, 0u, MapMode.WriteDiscard);
		try
		{
			unsafe
			{
				fixed (FogGpu* source = _fogScratch)
				{
					Buffer.MemoryCopy(source, (void*)mapped.DataPointer, (long)MaximumFogBoxes * sizeof(FogGpu), (long)count * sizeof(FogGpu));
				}
			}
		}
		finally
		{
			Context.Unmap(_fogBuffer!, 0u);
		}
		if (listed > 0)
		{
			MappedSubresource indices = Context.Map(_fogLightBuffer!, 0u, MapMode.WriteDiscard);
			try
			{
				Marshal.Copy(_fogLightIndices, 0, indices.DataPointer, listed);
			}
			finally
			{
				Context.Unmap(_fogLightBuffer!, 0u);
			}
		}
		Context.OMSetRenderTargets(_sceneView, _depthRead);
		Context.OMSetBlendState(_premultiplied);
		Context.OMSetDepthStencilState(_fogDepth);
		Context.RSSetState(_decalBoxRasterizer);
		Context.IASetInputLayout(null);
		Context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
		Context.VSSetShader(_fogVs);
		Context.PSSetShader(_fogPs);
		Context.VSSetShaderResource(14u, _fogView);
		Context.PSSetShaderResource(14u, _fogView);
		Context.PSSetShaderResource(12u, _depthSource);
		Context.PSSetShaderResource(13u, _stencilSource);
		// The preview lights (t3), as the lights-only shading reads them: they light the fog too.
		Context.PSSetShaderResource(3u, _previewLightView);
		Context.PSSetShaderResource(15u, _fogLightView);
		// Their shadow cubes (ShadowMaps.cs): the god rays.
		Context.PSSetShaderResource(121u, _shadowView);
		Context.PSSetSampler(7u, _shadowSampler);
		Mark(GpuMark.FogBegin);
		Context.DrawInstanced(36u, (uint)count, 0u, 0u);
		Mark(GpuMark.FogEnd);
		DrawCalls++;
		FogBoxesDrawn = count;
		Context.VSSetShaderResource(14u, null);
		Context.PSSetShaderResource(14u, null);
		Context.PSSetShaderResource(12u, null);
		Context.PSSetShaderResource(13u, null);
		Context.PSSetShaderResource(15u, null);
		Context.OMSetRenderTargets(_sceneView, _depthView);
		Context.OMSetBlendState(null);
		Context.OMSetDepthStencilState(_depthState);
		Context.RSSetState(_rasterizer);
		return true;
	}

	// Fills _fogLightIndices and each box's Extra.zw. A light meets a box when its distance to the
	// box, measured in metres along the box's own axes (the outside part of its box coordinates times
	// the axis lengths), is under its radius. Only in the lights-only view with fog lights on.
	private int FogLightLists(int count, Vector3 origin)
	{
		int listed = 0;
		bool lit = LightsOnly && FogLights && _worldInstances != null;
		ReadOnlySpan<PreviewLight> lights = _previewLights.AsSpan(0, lit ? _previewCount : 0);
		for (int b = 0; b < count; b++)
		{
			ref FogGpu g = ref _fogScratch[b];
			int first = listed;
			Vector3 size = new(new Vector3(g.M0.X, g.M1.X, g.M2.X).Length(), new Vector3(g.M0.Y, g.M1.Y, g.M2.Y).Length(), new Vector3(g.M0.Z, g.M1.Z, g.M2.Z).Length());
			for (int i = 0; i < lights.Length && listed - first < FogLightsPerBox; i++)
			{
				Vector3 p = lights[i].Position - origin;
				Vector3 local = new(Vector3.Dot(p, g.I0.AsVector3()) + g.I0.W, Vector3.Dot(p, g.I1.AsVector3()) + g.I1.W, Vector3.Dot(p, g.I2.AsVector3()) + g.I2.W);
				Vector3 outside = Vector3.Max(Vector3.Abs(local) - new Vector3(0.5f), Vector3.Zero) * size;
				if (outside.LengthSquared() < lights[i].Radius * lights[i].Radius)
				{
					_fogLightIndices[listed++] = i;
				}
			}
			g.Extra.Z = first;
			g.Extra.W = listed - first;
		}
		FogLightsListed = listed;
		return listed;
	}

	// One box as the shader reads it: box-to-view rows (m) and view-to-box rows (i), camera-relative.
	private static FogGpu? ToGpu(FogBox box, Vector3 origin)
	{
		Quaternion q = box.Rotation == default ? Quaternion.Identity : Quaternion.Normalize(box.Rotation);
		Vector3 ax = Coordinates.GameToView(Vector3.Transform(new Vector3(2f * box.HalfExtents.X, 0, 0), q));
		Vector3 ay = Coordinates.GameToView(Vector3.Transform(new Vector3(0, 2f * box.HalfExtents.Y, 0), q));
		Vector3 az = Coordinates.GameToView(Vector3.Transform(new Vector3(0, 0, 2f * box.HalfExtents.Z), q));
		if (ax.LengthSquared() < 1e-8f || ay.LengthSquared() < 1e-8f || az.LengthSquared() < 1e-8f)
		{
			return null;
		}
		Vector3 t = Coordinates.GameToView(box.Position) - origin;
		Vector3 ix = ax / ax.LengthSquared(), iy = ay / ay.LengthSquared(), iz = az / az.LengthSquared();
		FogParams p = box.Params;
		// Extinction per metre: an absolute density as is, a relative one in thousandths (the
		// WolvenKit add-on's reading). Height falloff along the box's own Z, blend at its faces.
		float density = (p.Absolute ? p.DensityFactor : p.DensityFactor * 0.001f) * FogGain;
		return new FogGpu
		{
			M0 = new Vector4(ax.X, ay.X, az.X, t.X),
			M1 = new Vector4(ax.Y, ay.Y, az.Y, t.Y),
			M2 = new Vector4(ax.Z, ay.Z, az.Z, t.Z),
			I0 = new Vector4(ix, -Vector3.Dot(ix, t)),
			I1 = new Vector4(iy, -Vector3.Dot(iy, t)),
			I2 = new Vector4(iz, -Vector3.Dot(iz, t)),
			// In the game render's lights-only view the faint ambient takes FogNightAmbient (GameRender.cs).
			Color = new Vector4(p.Color, p.AmbientScale * (GameRender && Current?.LightsOnly == true ? FogNightAmbient : 1f)),
			Shape = new Vector4(FogDebug ? -1f : Math.Clamp(density, 0f, 10f), p.DensityFalloff, p.BlendFalloff, 2f * box.HalfExtents.Z),
			// x: how strongly the placed and game lights light this fog (0: not at all).
			// y: 1 when the scattering takes the lights' shadow cubes (god rays).
			Extra = new Vector4(FogLights ? FogLightGain : 0f, FogShadows && Shadows ? 1f : 0f, 0f, 0f)
		};
	}

	private void EnsureFogPipeline()
	{
		if ((object?)_fogPs != null)
		{
			return;
		}
		string source = (SampleCount > 1 ? "#define FOG_MSAA 1\n" : "") + FogShader;
		ReadOnlyMemory<byte> vs = ShaderCache.Compile(source, "FogVS", "NCWE.Fog", "vs_5_0");
		_fogVs = Device.CreateVertexShader(vs.Span);
		_fogPs = Device.CreatePixelShader(ShaderCache.Compile(source, "FogPS", "NCWE.Fog", "ps_5_0").Span);
		_fogBuffer = Device.CreateBuffer(new BufferDescription((uint)(MaximumFogBoxes * Marshal.SizeOf<FogGpu>()), BindFlags.ShaderResource, ResourceUsage.Dynamic, CpuAccessFlags.Write, ResourceOptionFlags.BufferStructured, (uint)Marshal.SizeOf<FogGpu>()));
		_fogView = Device.CreateShaderResourceView(_fogBuffer);
		_fogLightBuffer = Device.CreateBuffer(new BufferDescription((uint)(_fogLightIndices.Length * 4), BindFlags.ShaderResource, ResourceUsage.Dynamic, CpuAccessFlags.Write, ResourceOptionFlags.BufferStructured, 4u));
		_fogLightView = Device.CreateShaderResourceView(_fogLightBuffer);
		_fogDepth = Device.CreateDepthStencilState(new DepthStencilDescription
		{
			DepthEnable = false,
			DepthWriteMask = DepthWriteMask.Zero,
			DepthFunc = ComparisonFunction.Always
		});
	}

	// Box faces drawn from inside (front faces culled), so the fog shows with the camera in the box.
	private const string FogShader = @"
cbuffer Frame : register(b0) { row_major float4x4 VP; float4 Eye; float4 Origin; };
cbuffer Lighting : register(b1) { row_major float4x4 InverseVP; float4 EyeFog; float4 Sun; float4 Horizon; float4 Zenith; float4 Ground; float4 LightInfo; };
cbuffer MaterialFrame : register(b4) { float4 TimeExposure; float4 SunColor; };
#ifdef FOG_MSAA
Texture2DMS<float> SceneDepth : register(t12);
Texture2DMS<uint2> SceneStencil : register(t13);
#else
Texture2D<float> SceneDepth : register(t12);
Texture2D<uint2> SceneStencil : register(t13);
#endif
struct FogBox { float4 m0, m1, m2, i0, i1, i2, color, shape, extra; };
struct PreviewLight { float3 position; float radius; float3 color; float spot; float3 direction; float cosOuter; float cosInner; float3 pad; };
StructuredBuffer<PreviewLight> PreviewLights : register(t3);
StructuredBuffer<FogBox> Fogs : register(t14);
StructuredBuffer<uint> FogLightIndex : register(t15);
// The shadow cubes, read as the scene's LightShadow does (ShadowMaps.cs, pad.z = slot + 1).
TextureCubeArray<float> ShadowMaps : register(t121);
SamplerComparisonState ShadowCmp : register(s7);
float LightShadow(PreviewLight l, float3 p) {
  float3 v = p - l.position; float z = max(abs(v.x), max(abs(v.y), abs(v.z)));
  float n = .05, f = max(l.radius, .2);
  float depth = f/(f - n) - f*n/((f - n)*max(z, n));
  return ShadowMaps.SampleCmpLevelZero(ShadowCmp, float4(v, l.pad.z - 1), depth);
}
static const uint CubeIndex[36] = { 1,3,7, 1,7,5, 0,6,2, 0,4,6, 2,7,3, 2,6,7, 0,1,5, 0,5,4, 4,5,7, 4,7,6, 0,3,1, 0,2,3 };
struct FOut { float4 position:SV_POSITION; nointerpolation uint box:BOX; };
FOut FogVS(uint vertex:SV_VertexID, uint instance:SV_InstanceID) {
  FogBox b = Fogs[instance];
  uint c = CubeIndex[vertex];
  float3 l = float3(c & 1, (c >> 1) & 1, (c >> 2) & 1) - .5;
  float3 world = float3(dot(l, b.m0.xyz), dot(l, b.m1.xyz), dot(l, b.m2.xyz)) + float3(b.m0.w, b.m1.w, b.m2.w);
  FOut o; o.position = mul(float4(world, 1), VP); o.box = instance;
  // A box the camera is in: its far faces may cross the near plane, kept on screen.
  o.position.z = max(o.position.z, 0);
  return o;
}
float3 Lin(float3 c) { return pow(saturate(c), 2.2); }
float3 Aces(float3 x) { return saturate((x*(2.51*x+.03))/(x*(2.43*x+.59)+.14)); }
float3 Display(float3 c) { return pow(Aces(c*max(TimeExposure.y, .5)), 1/2.2); }
float4 FogPS(FOut v
#ifdef FOG_MSAA
  , uint sampleIndex : SV_SampleIndex
#endif
) : SV_TARGET {
  FogBox b = Fogs[v.box];
  if (b.shape.x < 0) return float4(.5, 0, .5, .5);
  int2 pixel = int2(v.position.xy);
#ifdef FOG_MSAA
  float depth = SceneDepth.Load(pixel, sampleIndex); uint mark = SceneStencil.Load(pixel, sampleIndex).g;
#else
  float depth = SceneDepth.Load(int3(pixel, 0)); uint mark = SceneStencil.Load(int3(pixel, 0)).g;
#endif
  float3 eye = EyeFog.xyz;
  float2 ndc = v.position.xy*float2(Eye.w, Origin.w)*float2(2, -2) + float2(-1, 1);
  float4 h = mul(float4(ndc, max(depth, 1e-7), 1), InverseVP);
  float3 p = h.xyz/h.w;
  if ((mark & 1) != 0) { float3 d0 = p - eye; float pushed = max(length(d0), 1e-3); p = eye + d0/pushed*max((pushed - .35)/1.004, 0); }
  float3 ray = p - eye; float surface = length(ray); float3 dir = ray/max(surface, 1e-4);
  if (depth <= 0) surface = 1e6;
  // The ray in the box's space (-0.5..0.5); t stays in metres.
  float3 o = float3(dot(eye, b.i0.xyz) + b.i0.w, dot(eye, b.i1.xyz) + b.i1.w, dot(eye, b.i2.xyz) + b.i2.w);
  float3 d = float3(dot(dir, b.i0.xyz), dot(dir, b.i1.xyz), dot(dir, b.i2.xyz));
  float3 inv = 1/(abs(d) > 1e-8 ? d : 1e-8);
  float3 t0 = (-.5 - o)*inv, t1 = (.5 - o)*inv;
  float3 tn = min(t0, t1), tf = max(t0, t1);
  float enter = max(max(max(tn.x, tn.y), tn.z), 0), leave = min(min(min(tf.x, tf.y), tf.z), surface);
  if (leave <= enter) discard;
  float density = b.shape.x, falloff = b.shape.y, blend = max(b.shape.z, 1e-3), height = b.shape.w;
  // Density s*exp(-k*h) with h the height above the box's floor, linear along the ray:
  // h(t) = h0 + r*t. Its integral from enter to leave in closed form, no ray march.
  float h0 = (o.z + .5)*height, r = d.z*height, k = falloff, x = k*r;
  float span = leave - enter;
  float integral = abs(x) < 1e-4 ? exp(-k*(h0 + r*(enter + leave)*.5))*span
    : (exp(-k*(h0 + r*enter)) - exp(-k*(h0 + r*leave)))/x;
  // The soft faces (blend falloff): the weight at the middle of the path inside the box.
  float3 mid = o + d*(enter + leave)*.5;
  float3 edge = (.5 - abs(mid))*2;
  float w = saturate(min(min(edge.x, edge.y), edge.z)/blend);
  float tau = density*w*integral;
  float fog = 1 - exp(-tau);
  if (fog < .002) discard;
  // Lit by the sky by day; in the lights-only view (night, interior, world light off), a faint ambient.
  float3 ambient = LightInfo.y > .5 ? float3(.04, .045, .06) : Lin(Horizon.rgb)*.9 + Lin(Zenith.rgb)*.3;
  float3 c = b.color.rgb*ambient*b.color.a;
  // The lights scattered by the fog, in the lights-only view. For each light, the path inside the
  // box is cut to the light's sphere, and the shading's falloff 1/(d^2+1) is integrated along it
  // in closed form: with tp the ray's nearest point to the light and q^2 = h^2+1 (h the distance
  // of that point), the integral from a to b is (atan((b-tp)/q) - atan((a-tp)/q))/q. Isotropic
  // phase 1/(4 pi); spot cones taken at the nearest point; averaged over the path in the box.
  [branch] if (LightInfo.y > .5 && b.extra.x > 0) {
    float3 scatter = 0;
    // Only the lights listed for this box (FogLightLists): their spheres meet it.
    uint first = (uint)b.extra.z, listed = (uint)b.extra.w;
    for (uint k = 0; k < listed; k++) {
      PreviewLight l = PreviewLights[FogLightIndex[first + k]];
      float3 toLight = l.position - eye;
      float tp = dot(toLight, dir);
      float h2 = max(dot(toLight, toLight) - tp*tp, 0);
      float r2 = l.radius*l.radius;
      if (h2 >= r2) continue;
      float reach = sqrt(r2 - h2);
      float a = max(enter, tp - reach), bb = min(leave, tp + reach);
      if (bb <= a) continue;
      float q = sqrt(h2 + 1);
      float ta = atan((a - tp)/q), tb = atan((bb - tp)/q);
      float along = (tb - ta)/q;
      // God rays: a light with a shadow cube lights only the part of the path it sees. The
      // samples sit at equal steps of the angle (equiangular sampling), so each carries the same
      // share of the closed-form integral above: their lit fraction scales it, without bias.
      // Eight samples, shifted per pixel (interleaved gradient noise) so steps do not band.
      [branch] if (b.extra.y > .5 && l.pad.z > .5) {
        float jitter = frac(52.9829189*frac(dot(v.position.xy, float2(.06711056, .00583715))));
        float lit = 0;
        [unroll] for (uint k = 0; k < 8; k++) {
          float t = tp + q*tan(lerp(ta, tb, (k + jitter)/8));
          lit += LightShadow(l, eye + dir*t);
        }
        along *= lit/8;
      }
      float cone = 1;
      if (l.spot > .5) {
        float3 nearest = eye + dir*clamp(tp, a, bb);
        float3 fromLight = normalize(nearest - l.position);
        cone = saturate((dot(fromLight, l.direction) - l.cosOuter)/max(l.cosInner - l.cosOuter, 1e-3));
      }
      // The light's own share in the fog (the game's scaleVolFog / 100, in pad.y).
      scatter += l.color*along*cone*l.pad.y;
    }
    c += b.color.rgb*scatter*b.extra.x*(1/(4*3.14159265))/max(span, .25);
  }
  return float4(Display(c)*fog, fog);
}
";
}
