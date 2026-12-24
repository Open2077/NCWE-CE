// SPDX-License-Identifier: GPL-3.0-only
// Bloom, the glow around what shines: the game's own.
// Read from the game's files (2.5): the passes m_postfx_bloom_Downsample_Mip0, _Downsample and _BlurAndUpsample and
// m_postfxToneMappingApply of staticshader_final.cache, how the game's program fills their constants, and BloomAreaSettings of the
// master env cp2077_master_env_ep1_v006.env (its mipColors are the class's own: white).
// - It works on light, in cd/m2, before the exposure, the vignette and the colour LUT. A frame of 8 bits hides how bright a lamp is:
//   opaque pixels keep that in their alpha (GradeFunction.cs, Beyond), and LightBehind reads it.
// - Down: eight levels, each half the one above, of nine taps. In the first a tap counts by its luminance over 3, up to 1. A level is
//   held at 1000, 700, then 100.
// - Up: each level added to the one above it through four taps.
// - The frame is then 0.8 of its light plus 0.25 of the levels' mean (the game divides their sum by their number).
// - Only the difference that makes is added to the shown colour, so a pixel without glow keeps its 8 bits.
// After the scene is finished and resolved (DrawBloom, called by RenderScene after MeasureExposure). It also sets the alpha back to 1.
// view_settings: effects.bloom (bool), effects.bloom_intensity (0 to 2, on the 0.25). Errors turn it off and log.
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

	// BloomAreaSettings: sceneColorScale, bloomColorScale, blurSizeX and Y, luminanceThresholdMax (the least is 0), numDownsamplePasses.
	private const float BloomSceneScale = 0.8f, BloomScale = 0.25f, BloomBlurX = 0.5f, BloomBlurY = 2f, BloomThreshold = 3f;

	private const int BloomLevels = 8;

	// mipLuminanceClamp: the last one holds for the levels below it.
	private static readonly float[] BloomClamp = { 1000f, 700f, 100f };

	// The game render's frame keeps what is past white in its alpha.
	private bool KeepsBeyond => GameExposed && !_bloomBroken && !TransparentCapture;

	private const string BloomShader = @"
cbuffer Bloom : register(b0) { float4 Texel; float4 Params; };
cbuffer MaterialFrame : register(b4) { float4 TimeExposure; float4 SunColor; };
Texture2D Source : register(t0);
Texture2D Kept : register(t1);
Texture2D Glow : register(t2);
StructuredBuffer<float4> StudioParams : register(t126);
SamplerState Linear : register(s0);
" + GradeFunction + @"
struct V { float4 position : SV_POSITION; float2 uv : TEXCOORD0; };
V FullVS(uint id : SV_VertexID) { V o; o.uv = float2((id << 1) & 2, id & 2); o.position = float4(o.uv*float2(2, -2) + float2(-1, 1), 0, 1); return o; }
static const float2 Taps[9] = { float2(-1.7, 1.7), float2(0, 1.75), float2(1.7, 1.7), float2(-1.75, 0), float2(0, 0), float2(1.75, 0), float2(-1.7, -1.7), float2(0, -1.75), float2(1.7, -1.7) };
// Params.x: the frame's unit of light for a cd/m2.
float4 LightPS(V v) : SV_TARGET { return float4(LightBehind(Source.Load(int3(v.position.xy, 0)))/(max(Vignette(v.uv*float2(2, -2) + float2(-1, 1)), .05)*Params.x), 1); }
// Texel.xy: a texel of the source times the blur's size. Params.x: 1 over the threshold, 0 past the first level; .y the clamp.
float4 DownPS(V v) : SV_TARGET {
  float3 sum = 0;
  [unroll] for (uint i = 0; i < 9; i++) {
    float3 c = Source.SampleLevel(Linear, v.uv + Taps[i]*Texel.xy, 0).rgb;
    sum += Params.x > 0 ? c*saturate(dot(c, float3(.299, .587, .114))*Params.x) : c;
  }
  sum /= 9; float most = max(sum.r, max(sum.g, sum.b));
  return float4(sum*(min(most, Params.y)/max(most, 1e-7)), 1);
}
float4 UpPS(V v) : SV_TARGET {
  float2 t = Texel.xy*.5;
  return float4((Source.SampleLevel(Linear, v.uv - t, 0).rgb + Source.SampleLevel(Linear, v.uv + float2(t.x, -t.y), 0).rgb
    + Source.SampleLevel(Linear, v.uv + float2(-t.x, t.y), 0).rgb + Source.SampleLevel(Linear, v.uv + t, 0).rgb)*.25, 0);
}
// Params: the unit, the scene's scale, the glow's over the number of levels.
float4 CompositePS(V v) : SV_TARGET {
  int3 at = int3(v.position.xy, 0); float unit = Params.x*Vignette(v.uv*float2(2, -2) + float2(-1, 1));
  float3 light = Source.Load(at).rgb, glow = Glow.SampleLevel(Linear, v.uv, 0).rgb;
  return float4(saturate(Kept.Load(at).rgb + Display((light*Params.y + glow*Params.z)*unit) - Display(light*unit)), 1);
}
float4 AlphaPS(V v) : SV_TARGET { return 1; }
";

	[StructLayout(LayoutKind.Sequential)]
	private struct BloomGpu
	{
		public System.Numerics.Vector4 Texel;

		public System.Numerics.Vector4 Params;
	}

	private ID3D11VertexShader? _bloomVs;

	private ID3D11PixelShader? _bloomLight, _bloomDown, _bloomUp, _bloomComposite, _bloomAlphaPs;

	private ID3D11Buffer? _bloomConstants;

	private ID3D11SamplerState? _bloomSampler;

	private ID3D11BlendState? _bloomAdd, _bloomOpaque, _bloomAlpha;

	// [0] is the frame's light at full size, [1] to [8] the levels.
	private readonly ID3D11Texture2D?[] _bloomTextures = new ID3D11Texture2D?[BloomLevels + 1];

	private readonly ID3D11ShaderResourceView?[] _bloomViews = new ID3D11ShaderResourceView?[BloomLevels + 1];

	private readonly ID3D11RenderTargetView?[] _bloomTargets = new ID3D11RenderTargetView?[BloomLevels + 1];

	private readonly (uint W, uint H)[] _bloomSizes = new (uint, uint)[BloomLevels + 1];

	// The shown colours, copied: the last pass writes the scene it reads.
	private ID3D11Texture2D? _bloomKept;

	private ID3D11ShaderResourceView? _bloomKeptView;

	private ID3D11Texture2D? _bloomFor;

	private ID3D11RenderTargetView? _bloomSceneTarget;

	private bool _bloomBroken;

	public static double LastBloomSetupMs { get; private set; }

	private void DrawBloom()
	{
		if ((!Bloom && !KeepsBeyond) || TransparentCapture || _bloomBroken || (object?)_scene == null)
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
			Context.PSSetConstantBuffer(4u, _materialFrame);
			if (!Bloom)
			{
				Pass(_bloomAlphaPs!, null, _bloomSceneTarget!, (d.Width, d.Height), _bloomAlpha!, default, default);
			}
			else
			{
				float unit = FrameUnit;
				Pass(_bloomLight!, SceneTexture, _bloomTargets[0]!, _bloomSizes[0], _bloomOpaque!, default, new(unit, 0f, 0f, 0f));
				for (int i = 1; i <= BloomLevels; i++)
				{
					Pass(_bloomDown!, _bloomViews[i - 1], _bloomTargets[i]!, _bloomSizes[i], _bloomOpaque!, Blur(i - 1),
						new(i == 1 ? 1f / BloomThreshold : 0f, BloomClamp[Math.Min(i, BloomClamp.Length) - 1], 0f, 0f));
				}
				for (int i = BloomLevels; i > 1; i--)
				{
					Pass(_bloomUp!, _bloomViews[i], _bloomTargets[i - 1]!, _bloomSizes[i - 1], _bloomAdd!, Blur(i), default);
				}
				// The first level was the last target: it is let go before it is read.
				Context.OMSetRenderTargets((ID3D11RenderTargetView?)null);
				Context.CopyResource(_bloomKept!, _scene);
				Context.PSSetShaderResource(1u, _bloomKeptView);
				Context.PSSetShaderResource(2u, _bloomViews[1]);
				Pass(_bloomComposite!, _bloomViews[0], _bloomSceneTarget!, (d.Width, d.Height), _bloomOpaque!, default,
					new(unit, BloomSceneScale, BloomScale / BloomLevels * BloomIntensity, 0f));
				Context.PSSetShaderResource(1u, null);
				Context.PSSetShaderResource(2u, null);
			}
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

		System.Numerics.Vector4 Blur(int level) => new(BloomBlurX / _bloomSizes[level].W, BloomBlurY / _bloomSizes[level].H, 0f, 0f);

		void Pass(ID3D11PixelShader ps, ID3D11ShaderResourceView? source, ID3D11RenderTargetView target, (uint W, uint H) size, ID3D11BlendState blend,
			System.Numerics.Vector4 texel, System.Numerics.Vector4 values)
		{
			var constants = new BloomGpu { Texel = texel, Params = values };
			Context.UpdateSubresource(in constants, _bloomConstants!);
			Context.PSSetShaderResource(0u, null);
			Context.OMSetRenderTargets(target);
			Context.RSSetViewport(0f, 0f, size.W, size.H);
			Context.OMSetBlendState(blend);
			Context.PSSetShader(ps);
			Context.PSSetShaderResource(0u, source);
			Context.Draw(3u, 0u);
		}
	}

	// Shaders and states once; the textures again whenever Studio makes a new scene texture (resize).
	private void EnsureBloom()
	{
		if (_bloomVs == null)
		{
			_bloomVs = Device.CreateVertexShader(ShaderCache.Compile(BloomShader, "FullVS", "NCWE.Bloom", "vs_5_0").Span);
			_bloomLight = Device.CreatePixelShader(ShaderCache.Compile(BloomShader, "LightPS", "NCWE.Bloom", "ps_5_0").Span);
			_bloomDown = Device.CreatePixelShader(ShaderCache.Compile(BloomShader, "DownPS", "NCWE.Bloom", "ps_5_0").Span);
			_bloomUp = Device.CreatePixelShader(ShaderCache.Compile(BloomShader, "UpPS", "NCWE.Bloom", "ps_5_0").Span);
			_bloomComposite = Device.CreatePixelShader(ShaderCache.Compile(BloomShader, "CompositePS", "NCWE.Bloom", "ps_5_0").Span);
			_bloomAlphaPs = Device.CreatePixelShader(ShaderCache.Compile(BloomShader, "AlphaPS", "NCWE.Bloom", "ps_5_0").Span);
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
			add.RenderTarget[0] = new RenderTargetBlendDescription { RenderTargetWriteMask = ColorWriteEnable.Alpha };
			_bloomAlpha = Device.CreateBlendState(add);
		}
		if (ReferenceEquals(_bloomFor, _scene))
		{
			return;
		}
		long started = System.Diagnostics.Stopwatch.GetTimestamp();
		ReleaseBloomTextures();
		Texture2DDescription d = _scene!.Description;
		_bloomSceneTarget = Device.CreateRenderTargetView(_scene);
		_bloomKept = Device.CreateTexture2D(d.Format, d.Width, d.Height, 1u, 1u, null, BindFlags.ShaderResource);
		_bloomKeptView = Device.CreateShaderResourceView(_bloomKept);
		// The levels halve a frame rounded up to what the last of them divides, as the game's do.
		static uint Whole(uint size) => (size + (1u << BloomLevels) - 1u) >> BloomLevels << BloomLevels;
		for (int i = 0; i <= BloomLevels; i++)
		{
			(uint w, uint h) = _bloomSizes[i] = i == 0 ? (d.Width, d.Height) : (Whole(d.Width) >> i, Whole(d.Height) >> i);
			_bloomTextures[i] = Device.CreateTexture2D(Format.R11G11B10_Float, w, h, 1u, 1u, null, BindFlags.ShaderResource | BindFlags.RenderTarget);
			_bloomViews[i] = Device.CreateShaderResourceView(_bloomTextures[i]!);
			_bloomTargets[i] = Device.CreateRenderTargetView(_bloomTextures[i]!);
		}
		_bloomFor = _scene;
		LastBloomSetupMs = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
		StudioLog.Info("bloom", $"textures made for a {d.Width} x {d.Height} scene in {LastBloomSetupMs:F1} ms");
	}

	private void ReleaseBloomTextures()
	{
		_bloomSceneTarget?.Dispose();
		_bloomKeptView?.Dispose();
		_bloomKept?.Dispose();
		_bloomSceneTarget = null;
		_bloomKeptView = null;
		_bloomKept = null;
		for (int i = 0; i <= BloomLevels; i++)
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
