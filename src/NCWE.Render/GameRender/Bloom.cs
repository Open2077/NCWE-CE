// SPDX-License-Identifier: GPL-3.0-only
// Bloom, the glow around emissive light.
// The game blooms its neons, signs, screens and holograms; Studio 1.0.0 has no post
// process at all, so its emissive surfaces stop at their edges.
// After the scene is finished and resolved (DrawBloom, called by RenderScene after MeasureExposure), on the
// scene texture (B8G8R8A8, already tone mapped): a bright pass at half size keeps what is near white
// (luminance over BloomThreshold, soft knee), five levels each half the size of the last blur it down,
// the levels are added back up with a tent filter, and the result is added to the scene, times
// BloomIntensity. No full-size pass reads and writes the same texture.
// Budget (planned before the code): six small passes, about 1.3 x the half-size area in pixels in
// all, under 0.5 ms at 2560 x 1440. Off by default, like every effect that changes the picture.
// view_settings: effects.bloom (bool), effects.bloom_intensity (0 to 2). Errors turn it off and log.
using System;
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
	public static bool Bloom { get; set; }

	public static float BloomIntensity { get; set; } = 1f;

	// Luminance of the tone-mapped scene from which a pixel starts to glow.
	private const float BloomThreshold = 0.72f;

	private const int BloomLevels = 5;

	private const string BloomShader = @"
cbuffer Bloom : register(b0) { float4 Texel; float4 Params; };
Texture2D Source : register(t0);
SamplerState Linear : register(s0);
struct V { float4 position : SV_POSITION; float2 uv : TEXCOORD0; };
V FullVS(uint id : SV_VertexID) { V o; o.uv = float2((id << 1) & 2, id & 2); o.position = float4(o.uv*float2(2, -2) + float2(-1, 1), 0, 1); return o; }
float3 Box4(float2 uv) {
  float2 t = Texel.xy;
  return (Source.Sample(Linear, uv + float2(-t.x, -t.y)).rgb + Source.Sample(Linear, uv + float2(t.x, -t.y)).rgb
        + Source.Sample(Linear, uv + float2(-t.x, t.y)).rgb + Source.Sample(Linear, uv + float2(t.x, t.y)).rgb)*.25;
}
// Params.x threshold, Params.y knee, Params.z intensity.
float4 BrightPS(V v) : SV_TARGET {
  float3 c = Box4(v.uv);
  float l = max(c.r, max(c.g, c.b));
  float k = Params.y;
  float soft = clamp(l - Params.x + k, 0, 2*k); soft = soft*soft/(4*k + 1e-4);
  float w = max(soft, l - Params.x)/max(l, 1e-4);
  return float4(c*w, 1);
}
float4 DownPS(V v) : SV_TARGET { return float4(Box4(v.uv), 1); }
float4 UpPS(V v) : SV_TARGET {
  float2 t = Texel.xy;
  float3 c = Source.Sample(Linear, v.uv).rgb*4
    + (Source.Sample(Linear, v.uv + float2(t.x, 0)).rgb + Source.Sample(Linear, v.uv - float2(t.x, 0)).rgb
     + Source.Sample(Linear, v.uv + float2(0, t.y)).rgb + Source.Sample(Linear, v.uv - float2(0, t.y)).rgb)*2
    + Source.Sample(Linear, v.uv + t).rgb + Source.Sample(Linear, v.uv - t).rgb
    + Source.Sample(Linear, v.uv + float2(t.x, -t.y)).rgb + Source.Sample(Linear, v.uv + float2(-t.x, t.y)).rgb;
  return float4(c/16, 1);
}
float4 CompositePS(V v) : SV_TARGET { return float4(Source.Sample(Linear, v.uv).rgb*Params.z, 0); }
";

	[StructLayout(LayoutKind.Sequential)]
	private struct BloomGpu
	{
		public System.Numerics.Vector4 Texel;

		public System.Numerics.Vector4 Params;
	}

	private ID3D11VertexShader? _bloomVs;

	private ID3D11PixelShader? _bloomBright, _bloomDown, _bloomUp, _bloomComposite;

	private ID3D11Buffer? _bloomConstants;

	private ID3D11SamplerState? _bloomSampler;

	private ID3D11BlendState? _bloomAdd, _bloomOpaque;

	private readonly ID3D11Texture2D?[] _bloomTextures = new ID3D11Texture2D?[BloomLevels];

	private readonly ID3D11ShaderResourceView?[] _bloomViews = new ID3D11ShaderResourceView?[BloomLevels];

	private readonly ID3D11RenderTargetView?[] _bloomTargets = new ID3D11RenderTargetView?[BloomLevels];

	private readonly (uint W, uint H)[] _bloomSizes = new (uint, uint)[BloomLevels];

	private ID3D11Texture2D? _bloomFor;

	private ID3D11ShaderResourceView? _bloomSceneView;

	private ID3D11RenderTargetView? _bloomSceneTarget;

	private bool _bloomBroken;

	public static double LastBloomSetupMs { get; private set; }

	private void DrawBloom()
	{
		if (!Bloom || TransparentCapture || _bloomBroken || (object?)_scene == null)
		{
			return;
		}
		try
		{
			EnsureBloom();
			if (_timerOpen && !_timerBroken)
			{
				Mark(GpuMark.BloomBegin);
			}
			Texture2DDescription d = _scene.Description;
			Context.IASetInputLayout(null);
			Context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
			Context.VSSetShader(_bloomVs);
			Context.RSSetState(null);
			Context.OMSetDepthStencilState(null);
			Context.PSSetSampler(0u, _bloomSampler);
			Context.PSSetConstantBuffer(0u, _bloomConstants);
			// Bright pass: the scene into level 0 (half size).
			Pass(_bloomBright!, _bloomSceneView!, d.Width, d.Height, 0, _bloomOpaque!);
			// Down: each level into the next, smaller one.
			for (int i = 1; i < BloomLevels; i++)
			{
				Pass(_bloomDown!, _bloomViews[i - 1]!, _bloomSizes[i - 1].W, _bloomSizes[i - 1].H, i, _bloomOpaque!);
			}
			// Up: each level added into the larger one above it.
			for (int i = BloomLevels - 1; i > 0; i--)
			{
				Pass(_bloomUp!, _bloomViews[i]!, _bloomSizes[i].W, _bloomSizes[i].H, i - 1, _bloomAdd!);
			}
			// Composite: level 0 added onto the scene.
			SetBloomConstants(_bloomSizes[0].W, _bloomSizes[0].H);
			Context.PSSetShaderResource(0u, null);
			Context.OMSetRenderTargets(_bloomSceneTarget!);
			Context.RSSetViewport(0f, 0f, d.Width, d.Height);
			Context.OMSetBlendState(_bloomAdd);
			Context.PSSetShader(_bloomComposite);
			Context.PSSetShaderResource(0u, _bloomViews[0]);
			Context.Draw(3u, 0u);
			Context.PSSetShaderResource(0u, null);
			Context.OMSetRenderTargets((ID3D11RenderTargetView?)null);
			Context.OMSetBlendState(null);
			if (_timerOpen && !_timerBroken)
			{
				Mark(GpuMark.BloomEnd);
			}
		}
		catch (Exception ex)
		{
			_bloomBroken = true;
			StudioLog.Error("bloom", "bloom turned off for this run", ex);
		}

		void Pass(ID3D11PixelShader ps, ID3D11ShaderResourceView source, uint sourceW, uint sourceH, int target, ID3D11BlendState blend)
		{
			SetBloomConstants(sourceW, sourceH);
			Context.PSSetShaderResource(0u, null);
			Context.OMSetRenderTargets(_bloomTargets[target]!);
			Context.RSSetViewport(0f, 0f, _bloomSizes[target].W, _bloomSizes[target].H);
			Context.OMSetBlendState(blend);
			Context.PSSetShader(ps);
			Context.PSSetShaderResource(0u, source);
			Context.Draw(3u, 0u);
		}
	}

	private void SetBloomConstants(uint sourceW, uint sourceH)
	{
		var constants = new BloomGpu
		{
			Texel = new System.Numerics.Vector4(1f / sourceW, 1f / sourceH, 0f, 0f),
			Params = new System.Numerics.Vector4(BloomThreshold, 0.18f, BloomIntensity, 0f)
		};
		Context.UpdateSubresource(in constants, _bloomConstants!);
	}

	// Shaders and states once; the textures again whenever Studio makes a new scene texture (resize).
	private void EnsureBloom()
	{
		if (_bloomVs == null)
		{
			_bloomVs = Device.CreateVertexShader(ShaderCache.Compile(BloomShader, "FullVS", "NCWE.Bloom", "vs_5_0").Span);
			_bloomBright = Device.CreatePixelShader(ShaderCache.Compile(BloomShader, "BrightPS", "NCWE.Bloom", "ps_5_0").Span);
			_bloomDown = Device.CreatePixelShader(ShaderCache.Compile(BloomShader, "DownPS", "NCWE.Bloom", "ps_5_0").Span);
			_bloomUp = Device.CreatePixelShader(ShaderCache.Compile(BloomShader, "UpPS", "NCWE.Bloom", "ps_5_0").Span);
			_bloomComposite = Device.CreatePixelShader(ShaderCache.Compile(BloomShader, "CompositePS", "NCWE.Bloom", "ps_5_0").Span);
			_bloomConstants = Device.CreateBuffer((uint)Marshal.SizeOf<BloomGpu>(), BindFlags.ConstantBuffer);
			_bloomSampler = Device.CreateSamplerState(new SamplerDescription
			{
				Filter = Filter.MinMagMipLinear,
				AddressU = TextureAddressMode.Clamp,
				AddressV = TextureAddressMode.Clamp,
				AddressW = TextureAddressMode.Clamp,
				MaxLOD = float.MaxValue
			});
			_bloomOpaque = Device.CreateBlendState(BlendDescription.Opaque);
			BlendDescription add = default;
			add.RenderTarget[0] = new RenderTargetBlendDescription
			{
				BlendEnable = true,
				SourceBlend = Blend.One,
				DestinationBlend = Blend.One,
				BlendOperation = BlendOperation.Add,
				SourceBlendAlpha = Blend.Zero,
				DestinationBlendAlpha = Blend.One,
				BlendOperationAlpha = BlendOperation.Add,
				RenderTargetWriteMask = ColorWriteEnable.All
			};
			_bloomAdd = Device.CreateBlendState(add);
		}
		if (ReferenceEquals(_bloomFor, _scene))
		{
			return;
		}
		long started = System.Diagnostics.Stopwatch.GetTimestamp();
		ReleaseBloomTextures();
		Texture2DDescription d = _scene!.Description;
		_bloomSceneView = Device.CreateShaderResourceView(_scene);
		_bloomSceneTarget = Device.CreateRenderTargetView(_scene);
		uint w = d.Width, h = d.Height;
		for (int i = 0; i < BloomLevels; i++)
		{
			w = Math.Max(1u, w / 2u);
			h = Math.Max(1u, h / 2u);
			_bloomSizes[i] = (w, h);
			_bloomTextures[i] = Device.CreateTexture2D(Format.R16G16B16A16_Float, w, h, 1u, 1u, null, BindFlags.ShaderResource | BindFlags.RenderTarget);
			_bloomViews[i] = Device.CreateShaderResourceView(_bloomTextures[i]!);
			_bloomTargets[i] = Device.CreateRenderTargetView(_bloomTextures[i]!);
		}
		_bloomFor = _scene;
		LastBloomSetupMs = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
		StudioLog.Info("bloom", $"textures made for a {d.Width} x {d.Height} scene in {LastBloomSetupMs:F1} ms");
	}

	private void ReleaseBloomTextures()
	{
		_bloomSceneView?.Dispose();
		_bloomSceneTarget?.Dispose();
		_bloomSceneView = null;
		_bloomSceneTarget = null;
		for (int i = 0; i < BloomLevels; i++)
		{
			_bloomTargets[i]?.Dispose();
			_bloomViews[i]?.Dispose();
			_bloomTextures[i]?.Dispose();
			_bloomTargets[i] = null;
			_bloomViews[i] = null;
			_bloomTextures[i] = null;
		}
		_bloomFor = null;
	}
}
