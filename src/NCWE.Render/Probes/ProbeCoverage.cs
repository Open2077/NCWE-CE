// SPDX-License-Identifier: GPL-3.0-only
// The probe coverage view: every surface painted with the colour of the reflection probe that gives it its ambient light.
// - One colour a probe (ProbeCoverageState.ColorOf). Where two mix, stripes of both, as wide as each one's share.
// - Red: no probe there, the surface is left to the baked GI (none in a room built by hand). Red stripes: a probe fading
//   out with nothing under it.
// - A wall with the colour of the room next door is lit by that room's probe. Two probes of a room that meet
//   without stripes, or with a red line, do not overlap.
// The mix is the game's (ProbeMix in NCWE.Core, where its evidence is; the shader below repeats ProbeMix.At).
// Drawn over the finished scene from its depth, so it works in every shading mode and leaves the scene's shaders alone;
// off, it costs nothing. The lines and icons are drawn over it.
// Limits: glass and other see-through surfaces show the paint of what is behind them; eALLOW_AMBIENT_CONTRIBUTION probes are
// taken as if no baked GI covered the point.
using System;
using System.Numerics;
using System.Runtime.InteropServices;
using NCWE.Core;
using Vortice.Direct3D;
using Vortice.Direct3D11;

namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	[StructLayout(LayoutKind.Sequential)]
	private struct CoverageGpu
	{
		// Color.W: how much of the probe's ambient counts. Falloff.W: the priority. Extra: volume channels, the number of
		// probes, the number of channel volumes.
		public Vector4 I0, I1, I2, Falloff, Color, Extra;
	}

	private static bool _coverage;

	// view_settings overlay.probe_coverage.
	public static bool ProbeCoverage
	{
		get => _coverage;
		set
		{
			if (_coverage != value)
			{
				_coverage = value;
				LastCoverageGpuMs = double.NaN;
				Touch();
			}
		}
	}

	public static double LastCoverageGpuMs { get; private set; } = double.NaN;

	private readonly CoverageGpu[] _coverageScratch = new CoverageGpu[ProbeMix.MaxProbes];

	private ID3D11Buffer? _coverageBuffer;

	private ID3D11ShaderResourceView? _coverageView;

	private ID3D11VertexShader? _coverageVs;

	private ID3D11PixelShader? _coveragePs;

	private bool _coverageBroken;

	private void DrawProbeCoverage(CameraFrame frame)
	{
		if (!ProbeCoverage || _coverageBroken || GameWorldOff || TransparentCapture || Wireframe || (object?)_depthRead == null || (object?)_depthSource == null || (object?)_stencilSource == null)
		{
			return;
		}
		try
		{
			EnsureCoveragePipeline();
		}
		catch (Exception ex)
		{
			_coverageBroken = true;
			StudioLog.Error("reflections", "probe coverage pipeline not created, the view is off for this run", ex);
			return;
		}
		// The light channel volumes of this frame: without preview lights nothing has uploaded them yet.
		UploadChannelVolumes(frame);
		ProbeBox[] probes = ProbeCoverageState.Probes;
		int count = Math.Min(probes.Length, ProbeMix.MaxProbes);
		_coverageScratch[0] = default;
		for (int i = 0; i < count; i++)
		{
			ProbeBox p = probes[i];
			Matrix4x4 m = Matrix4x4.CreateTranslation(frame.Origin) * p.InverseBoxView;
			_coverageScratch[i] = new CoverageGpu
			{
				I0 = new Vector4(m.M11, m.M21, m.M31, m.M41),
				I1 = new Vector4(m.M12, m.M22, m.M32, m.M42),
				I2 = new Vector4(m.M13, m.M23, m.M33, m.M43),
				Falloff = new Vector4(ProbeMix.Falloff(p.Edge), p.Priority),
				Color = new Vector4(ProbeCoverageState.ColorOf(p.Id), p.Ambient > 0 ? 1f : 0f),
				Extra = new Vector4(p.VolumeChannels, 0f, 0f, 0f)
			};
		}
		_coverageScratch[0].Extra.Y = count;
		_coverageScratch[0].Extra.Z = _channelSeenCount;
		MapCopy(_coverageBuffer!, MemoryMarshal.AsBytes(_coverageScratch.AsSpan(0, Math.Max(count, 1))));
		Mark(GpuMark.CoverageBegin);
		Context.OMSetRenderTargets(_sceneView!, _depthRead);
		Context.OMSetBlendState(_premultiplied);
		Context.OMSetDepthStencilState(_coverageDepth);
		Context.RSSetState(_coverageRasterizer);
		Context.IASetInputLayout(null);
		Context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
		Context.VSSetShader(_coverageVs);
		Context.PSSetShader(_coveragePs);
		Context.PSSetConstantBuffer(1u, _lighting);
		Context.PSSetShaderResource(14u, _coverageView);
		Context.PSSetShaderResource(12u, _depthSource);
		Context.PSSetShaderResource(13u, _stencilSource);
		Context.Draw(3u, 0u);
		DrawCalls++;
		Context.PSSetShaderResource(14u, null);
		Context.PSSetShaderResource(12u, null);
		Context.PSSetShaderResource(13u, null);
		Context.OMSetRenderTargets(_sceneView!, _depthView);
		Context.OMSetBlendState(null);
		Context.OMSetDepthStencilState(_depthState);
		Context.RSSetState(_rasterizer);
		Mark(GpuMark.CoverageEnd);
	}

	private ID3D11DepthStencilState? _coverageDepth;

	private ID3D11RasterizerState? _coverageRasterizer;

	private void EnsureCoveragePipeline()
	{
		if ((object?)_coveragePs != null)
		{
			return;
		}
		string source = (SampleCount > 1 ? "#define COVERAGE_MSAA 1\n" : "") + CoverageShader;
		_coverageVs = Device.CreateVertexShader(ShaderCache.Compile(source, "CoverageVS", "NCWE.ProbeCoverage", "vs_5_0").Span);
		uint stride = (uint)Marshal.SizeOf<CoverageGpu>();
		_coverageBuffer = Device.CreateBuffer(new BufferDescription(ProbeMix.MaxProbes * stride, BindFlags.ShaderResource, ResourceUsage.Dynamic, CpuAccessFlags.Write, ResourceOptionFlags.BufferStructured, stride));
		_coverageView = Device.CreateShaderResourceView(_coverageBuffer);
		_coverageDepth = Device.CreateDepthStencilState(new DepthStencilDescription
		{
			DepthEnable = false,
			DepthWriteMask = DepthWriteMask.Zero,
			DepthFunc = ComparisonFunction.Always
		});
		_coverageRasterizer = Device.CreateRasterizerState(new RasterizerDescription { FillMode = FillMode.Solid, CullMode = CullMode.None, DepthClipEnable = true, MultisampleEnable = SampleCount > 1 });
		_coveragePs = Device.CreatePixelShader(ShaderCache.Compile(source, "CoveragePS", "NCWE.ProbeCoverage", "ps_5_0").Span);
	}

	// One depth sample a pixel: the paint's edges are a little rough, for a quarter of the cost.
	private const string CoverageShader = @"
cbuffer Lighting : register(b1) { row_major float4x4 InverseVP; float4 EyeFog; };
#ifdef COVERAGE_MSAA
Texture2DMS<float> SceneDepth : register(t12);
Texture2DMS<uint2> SceneStencil : register(t13);
#else
Texture2D<float> SceneDepth : register(t12);
Texture2D<uint2> SceneStencil : register(t13);
#endif
struct Probe { float4 i0, i1, i2, falloff, color, extra; };
StructuredBuffer<Probe> Probes : register(t14);
// The light channel volumes, read as the scene's PixelChannels does (LightChannels.cs).
struct ChannelVolume { float4 i0, i1, i2, rect, height, poly; };
StructuredBuffer<float2> ChannelPoints : register(t119);
StructuredBuffer<ChannelVolume> ChannelVolumes : register(t120);
float3 Local(float3 p, float4 a, float4 b, float4 c) { return float3(dot(p, a.xyz) + a.w, dot(p, b.xyz) + b.w, dot(p, c.xyz) + c.w); }
bool InOutline(float2 q, float4 poly) {
  bool inside = false; uint first = (uint)poly.x, count = (uint)poly.y;
  for (uint i = 0, j = count - 1; i < count; j = i++) { float2 a = ChannelPoints[first + i], b = ChannelPoints[first + j];
    if ((a.y > q.y) != (b.y > q.y) && q.x < (b.x - a.x)*(q.y - a.y)/(b.y - a.y) + a.x) inside = !inside; }
  return inside;
}
uint PixelChannels(float3 p, uint n) {
  uint c = 0;
  for (uint k = 0; k < n; k++) {
    ChannelVolume v = ChannelVolumes[k];
    float3 q = Local(p, v.i0, v.i1, v.i2);
    if (q.x >= v.rect.x && q.x <= v.rect.y && q.y >= v.rect.z && q.y <= v.rect.w && q.z >= v.height.x && q.z <= v.height.y && (v.poly.y < 3 || InOutline(q.xy, v.poly))) c |= (uint)v.height.z;
  }
  return c == 0 ? 256u : c;
}
float4 CoverageVS(uint vertex : SV_VertexID) : SV_POSITION { return float4(vertex == 2 ? 3 : -1, vertex == 1 ? 3 : -1, .5, 1); }
float4 CoveragePS(float4 position : SV_POSITION) : SV_TARGET {
  int2 pixel = int2(position.xy); uint width, height;
#ifdef COVERAGE_MSAA
  uint samples; SceneDepth.GetDimensions(width, height, samples);
  float depth = SceneDepth.Load(pixel, 0); uint mark = SceneStencil.Load(pixel, 0).g;
#else
  SceneDepth.GetDimensions(width, height);
  float depth = SceneDepth.Load(int3(pixel, 0)); uint mark = SceneStencil.Load(int3(pixel, 0)).g;
#endif
  if (depth <= 0) discard;
  float4 h = mul(float4(position.xy/float2(width, height)*float2(2, -2) + float2(-1, 1), depth, 1), InverseVP);
  float3 p = h.xyz/h.w;
  // Decals and overlays are drawn pushed away from the eye (FogVolumes.cs undoes it the same way).
  if ((mark & 1) != 0) { float3 away = p - EyeFog.xyz; float pushed = max(length(away), 1e-3); p = EyeFog.xyz + away/pushed*max((pushed - .35)/1.004, 0); }
  uint count = min((uint)Probes[0].extra.y, 32u), channels = PixelChannels(p, (uint)Probes[0].extra.z);
  // What each probe adds, and how much of the ones before it stays.
  float added[32] = (float[32])0, kept[32] = (float[32])0; float cover = 0, previous = -1; uint k;
  [loop] for (k = 0; k < count; k++) {
    Probe b = Probes[k];
    float3 d = (1 - abs(Local(p, b.i0, b.i1, b.i2)))*b.falloff.xyz;
    float w = saturate(min(d.x, min(d.y, d.z))), add = 0, keep = 1;
    if (((uint)b.extra.x & channels) != 0 && w > .0001) {
      float under = previous > 0 ? previous : b.falloff.w;
      add = w*b.color.w;
      keep = 1 - saturate(b.falloff.w - previous)*add;
      previous = under + (b.falloff.w - under)*w;
    }
    added[k] = add; kept[k] = keep; cover = cover*keep + add;
  }
  // Back from the last: a probe's share is what the ones after it left. The two largest, the uncovered part among them.
  float3 none = float3(1, .05, .05), first = none, second = none;
  float a = max(1 - cover, 0), s = 0, total = max(cover, 1), left = 1;
  [loop] for (k = 0; k < count; k++) {
    uint i = count - 1 - k; float share = added[i]*left; left *= kept[i];
    if (share > a) { second = first; s = a; first = Probes[i].color.rgb; a = share; }
    else if (share > s) { second = Probes[i].color.rgb; s = share; }
  }
  bool other = s > .02*total && frac((position.x + position.y)/18) >= a/(a + s);
  const float strength = .6;
  return float4((other ? second : first)*strength, strength);
}
";
}
