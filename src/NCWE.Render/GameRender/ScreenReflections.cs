// SPDX-License-Identifier: GPL-3.0-only
// Screen-space reflections on glossy surfaces.
// The game's raster path reflects what is on screen with a full-resolution SSR on the previous frame's colour, blurred by
// the roughness, over its reflection probes 
// Studio draws forward, with no G-buffer, so the reflection is traced in the material pixel shader itself, where the
// normal, the roughness and F0 are known (ScreenReflection):
// - At the end of each drawn frame (before the exposure and the bloom), CaptureKeptFrame keeps that frame for the next:
//   CaptureColour draws the resolved scene's light into a mip-mapped texture (t110), CaptureDepth copies the scene depth (sample
//   0 when multisampled) into an R32 texture (t111) whose next mips hold the nearest depth of each 2 x 2 block, and keeps
//   the frame's camera (view-projection, origin, projection terms). The depth and the camera are shared: they are kept
//   while the screen reflections or the ambient occlusion (AmbientOcclusion.cs) are on, the colour only for the
//   screen reflections. The ambient occlusion pass then runs on the kept depth.
// - The next frame's material shader traces as the game does (m_postfxSSR_LOW to ULTRA in the engine's static shader
//   cache): rays spread over the lobe by the roughness, even steps over the screen in the kept depth, the kept colour read at
//   the mip the lobe covers there. Its fades: the last twentieth of the screen, rays back to the eye, the roughness.
//   The probe or sky reflection fills the rest.
// - The game averages its noisy rays over frames and neighbours. Here each 2 x 2 quad shares its pixels' rays.
// - Cost: where the depth pass (Performance/DepthFirst.cs) is off, hidden pixels are shaded too: a pixel behind the kept depth at
//   its own position skips the trace. The march reads the half-resolution depth. The frame is display-referred (after the tone curve or the
//   game's LUT): the kept colour is brought back to light through that same curve (LightBehind), from which a clipped lamp comes
//   back too dark.
// - A still scene is not redrawn (StillFrames.cs): the kept frame then is the frame on screen. The first capture
//   after the switch asks for one redraw, nothing else marks the scene dirty.
// Quality mirrors the game's ScreenSpaceReflectionsQuality (r6/config/settings/platform/pc/options.json: Off, Low,
// Medium, High, Ultra, Insane): ScreenReflectionLevels below. Insane is not offered: Ultra is Studio's top budget.
// GPU time: frame_rate.ssr_copy_gpu_ms (marks CopyBegin, CopyEnd: the depth, and the colour while the reflections are
// on); the trace itself is part of the scene's shading.
// Switch: view_settings effects.ssr ("off", "low", "medium", "high", "ultra"; the game render sets "high").
using System;
using System.Numerics;
using System.Runtime.InteropServices;
using NCWE.Core;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	public static readonly string[] ScreenReflectionNames = { "off", "low", "medium", "high", "ultra" };

	// Per level, the game's: steps, rays, the roughness reflected in full and the one no longer reflected (Cyberpunk2077.exe,
	// the settings by quality).
	private static readonly (int Steps, int Rays, float Full, float Gone)[] ScreenReflectionLevels =
	{
		(0, 0, 0f, 0f),
		(24, 1, 0.3f, 0.5f),
		(32, 2, 0.4f, 0.6f),
		(32, 3, 0.5f, 0.7f),
		(32, 4, 0.6f, 0.8f),
	};

	// The kept depth's mips: full resolution, then the nearest of each 2 x 2 block of the mip above. The screen reflections read
	// mip 1, the ambient occlusion's hierarchy mips 1 to 3: only the mips wanted are drawn (KeptDepthMipsWanted).
	private const int DepthMips = 4;

	// 0 = off .. 4 = ultra.
	public static int ScreenReflectionQuality { get; set; }

	private ID3D11Texture2D? _ssrColor;

	private ID3D11ShaderResourceView? _ssrColorView;

	private ID3D11RenderTargetView? _ssrColorTarget;

	private ID3D11PixelShader? _ssrLight;

	private ID3D11Texture2D? _ssrDepth;

	private ID3D11ShaderResourceView? _ssrDepthView;

	private ID3D11RenderTargetView? _ssrDepthTarget;

	// The depth's mips past the first: one render target and one view of the mip above each.
	private ID3D11RenderTargetView[] _ssrDepthMipTargets = Array.Empty<ID3D11RenderTargetView>();

	private ID3D11ShaderResourceView[] _ssrDepthMipViews = Array.Empty<ID3D11ShaderResourceView>();

	private ID3D11PixelShader? _ssrNearest;

	private ID3D11VertexShader? _ssrVs;

	private ID3D11PixelShader? _ssrResolve;

	private ID3D11PixelShader? _ssrResolveMs;

	private ID3D11SamplerState? _reflectSampler;

	// The kept depth's size, and the kept colour's.
	private (uint W, uint H) _ssrSize;

	private (uint W, uint H) _ssrColorSize;

	private bool _ssrBroken;

	// The frame being drawn (PrepareReflections), and the one the kept textures hold.
	private CameraFrame _ssrFrameNow;

	private CameraFrame _ssrFrameKept;

	// The kept depth and camera are valid; the kept colour is valid.
	private bool _depthKept;

	private bool _colourKept;

	public static double LastSsrCopyGpuMs { get; private set; } = double.NaN;

	public static int ScreenReflectionCaptures { get; private set; }

	// The kept colour as light: the screen's curve and the vignette taken off, so that a hit is as bright as what it shows and
	// its mips average light.
	private const string LightShader = @"
cbuffer MaterialFrame : register(b4) { float4 TimeExposure; float4 SunColor; };
Texture2D<float4> Shown : register(t0);
StructuredBuffer<float4> StudioParams : register(t126);
" + GradeFunction + @"
float4 LightPS(float4 position : SV_POSITION) : SV_TARGET {
  uint w, h; Shown.GetDimensions(w, h);
  return float4(LightBehind(Shown.Load(int3(position.xy, 0)))/max(Vignette(position.xy/float2(w, h)*2 - 1), .05), 1);
}
";

	private const string ResolveShader = @"
#ifdef DEPTH_MSAA
Texture2DMS<float> Depth : register(t0);
float Read(int2 p) { return Depth.Load(p, 0); }
#else
Texture2D<float> Depth : register(t0);
float Read(int2 p) { return Depth.Load(int3(p, 0)); }
#endif
struct V { float4 position : SV_POSITION; };
V FullVS(uint id : SV_VertexID) { V o; float2 uv = float2((id << 1) & 2, id & 2); o.position = float4(uv*float2(2, -2) + float2(-1, 1), 0, 1); return o; }
float DepthPS(V v) : SV_TARGET { return Read(int2(v.position.xy)); }
// The next depth mip: the nearest (largest, reverse Z) of each 2 x 2 block of the mip above.
Texture2D<float> Above : register(t1);
float NearestPS(V v) : SV_TARGET {
  uint w, h; Above.GetDimensions(w, h);
  int2 p = int2(v.position.xy)*2, e = int2(w, h) - 1;
  return max(max(Above.Load(int3(min(p, e), 0)), Above.Load(int3(min(p + int2(1, 0), e), 0))),
             max(Above.Load(int3(min(p + int2(0, 1), e), 0)), Above.Load(int3(min(p + 1, e), 0))));
}
";

	private bool ScreenReflectionsOn => ScreenReflectionQuality > 0 && !_ssrBroken && !GameWorldOff && !TransparentCapture;

	// The depth and the camera are kept for whichever reads them.
	private bool KeptDepthWanted => !_ssrBroken && (ScreenReflectionsOn || AmbientOcclusionOn || GlobalIlluminationOn);

	// StudioParams[20..27] (StudioParams.cs): [20] (steps, roughness in full, roughness gone, rays), [21] the kept frame's origin,
	// w = 1 while the reflections are valid, [22..25] its view-projection rows, [26] (P33, P43, P34, 0), [27]
	// (width, height, 0, the march's depth mip). [21..27] also serve the ambient occlusion.
	private void ScreenReflectionValues(Vector4[] values)
	{
		var level = ScreenReflectionLevels[Math.Clamp(ScreenReflectionQuality, 0, ScreenReflectionLevels.Length - 1)];
		bool on = ScreenReflectionsOn && _depthKept && _colourKept && level.Steps > 0;
		values[20] = on ? new Vector4(level.Steps, level.Full, level.Gone, level.Rays) : Vector4.Zero;
		Matrix4x4 m = _ssrFrameKept.ViewProjection;
		Matrix4x4 p = _ssrFrameKept.Projection;
		values[21] = new Vector4(_ssrFrameKept.Origin, on ? 1f : 0f);
		values[22] = new Vector4(m.M11, m.M12, m.M13, m.M14);
		values[23] = new Vector4(m.M21, m.M22, m.M23, m.M24);
		values[24] = new Vector4(m.M31, m.M32, m.M33, m.M34);
		values[25] = new Vector4(m.M41, m.M42, m.M43, m.M44);
		values[26] = new Vector4(p.M33, p.M43, p.M34, 0f);
		values[27] = new Vector4(_ssrSize.W, _ssrSize.H, 0f, 1f);
	}

	// End of a drawn frame, before the exposure and the bloom: keep its depth and camera, its colour while the
	// reflections are on, then the ambient occlusion and the global illumination of that depth.
	private void CaptureKeptFrame()
	{
		if (!KeptDepthWanted || (object?)_scene == null || (object?)_depthSource == null)
		{
			if (_colourKept && ScreenReflectionQuality == 0)
			{
				ReleaseKeptColour();
			}
			if (_depthKept && ScreenReflectionQuality == 0 && AmbientOcclusionLevel == 0 && GlobalIlluminationLevel == 0)
			{
				ReleaseKeptDepth();
			}
			ReleaseAmbientOcclusionWhenOff();
			ReleaseGlobalIlluminationWhenOff();
			return;
		}
		bool colour = ScreenReflectionsOn;
		try
		{
			Texture2DDescription d = _scene.Description;
			EnsureKeptDepth(d.Width, d.Height);
			if (colour)
			{
				EnsureKeptColour(d.Width, d.Height);
			}
			else if (_colourKept && ScreenReflectionQuality == 0)
			{
				ReleaseKeptColour();
			}
			Mark(GpuMark.CopyBegin);
			if (colour)
			{
				CaptureColour();
			}
			CaptureDepth(d.Width, d.Height);
			Mark(GpuMark.CopyEnd);
			_ssrFrameKept = _ssrFrameNow;
			ScreenReflectionCaptures++;
			bool first = !_depthKept || (colour && !_colourKept);
			_depthKept = true;
			_colourKept = colour;
			if (first)
			{
				// The first kept frame: one redraw so a still view shows its reflections and its occlusion.
				Touch();
			}
		}
		catch (Exception ex)
		{
			_ssrBroken = true;
			_depthKept = false;
			_colourKept = false;
			StudioLog.Error("reflections", "kept frame not captured: screen reflections and ambient occlusion off until Studio restarts", ex);
			return;
		}
		DrawAmbientOcclusion();
		DrawGlobalIllumination();
	}

	private void CaptureColour()
	{
		Context.PSSetShaderResource(110u, null!);
		Texture2DDescription d = _ssrColor!.Description;
		Context.OMSetRenderTargets(_ssrColorTarget!);
		Context.RSSetViewport(0f, 0f, d.Width, d.Height);
		Context.RSSetState(null);
		Context.OMSetBlendState(null);
		Context.OMSetDepthStencilState(null);
		Context.IASetInputLayout(null);
		Context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
		Context.VSSetShader(_ssrVs);
		Context.PSSetShader(_ssrLight);
		Context.PSSetConstantBuffer(4u, _materialFrame);
		Context.PSSetShaderResource(0u, SceneTexture);
		Context.Draw(3u, 0u);
		Context.PSSetShaderResource(0u, null!);
		Context.OMSetRenderTargets(_sceneView!);
		Context.GenerateMips(_ssrColorView!);
	}

	private void CaptureDepth(uint width, uint height)
	{
		Context.PSSetShaderResource(111u, null!);
		Context.OMSetRenderTargets(_ssrDepthTarget!);
		Context.RSSetViewport(0f, 0f, width, height);
		Context.RSSetState(null);
		Context.OMSetBlendState(null);
		Context.OMSetDepthStencilState(null);
		Context.IASetInputLayout(null);
		Context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
		Context.VSSetShader(_ssrVs);
		Context.PSSetShader(SampleCount > 1 ? _ssrResolveMs : _ssrResolve);
		Context.PSSetShaderResource(0u, _depthSource);
		Context.Draw(3u, 0u);
		Context.PSSetShaderResource(0u, null!);
		Context.PSSetShader(_ssrNearest);
		int mips = Math.Min(_ssrDepthMipTargets.Length, KeptDepthMipsWanted - 1);
		for (int i = 0; i < mips; i++)
		{
			Context.OMSetRenderTargets(_ssrDepthMipTargets[i]);
			Context.RSSetViewport(0f, 0f, Math.Max(width >> (i + 1), 1u), Math.Max(height >> (i + 1), 1u));
			Context.PSSetShaderResource(1u, _ssrDepthMipViews[i]);
			Context.Draw(3u, 0u);
			Context.PSSetShaderResource(1u, null!);
		}
		Context.OMSetRenderTargets(_sceneView!);
		Context.RSSetViewport(0f, 0f, width, height);
	}

	private void EnsureKeptDepth(uint width, uint height)
	{
		if (_ssrVs == null)
		{
			_ssrVs = Device.CreateVertexShader(ShaderCache.Compile(ResolveShader, "FullVS", "NCWE.Reflect", "vs_5_0").Span);
			_ssrResolve = Device.CreatePixelShader(ShaderCache.Compile(ResolveShader, "DepthPS", "NCWE.Reflect", "ps_5_0").Span);
			_ssrResolveMs = Device.CreatePixelShader(ShaderCache.Compile("#define DEPTH_MSAA 1\n" + ResolveShader, "DepthPS", "NCWE.ReflectMs", "ps_5_0").Span);
			_ssrNearest = Device.CreatePixelShader(ShaderCache.Compile(ResolveShader, "NearestPS", "NCWE.ReflectMip", "ps_5_0").Span);
		}
		EnsureReflectSampler();
		if (_ssrDepth != null && _ssrSize == (width, height))
		{
			return;
		}
		ReleaseKeptDepth();
		_ssrDepth = Device.CreateTexture2D(Format.R32_Float, width, height, 1u, DepthMips, null, BindFlags.ShaderResource | BindFlags.RenderTarget);
		_ssrDepthView = Device.CreateShaderResourceView(_ssrDepth);
		_ssrDepthTarget = Device.CreateRenderTargetView(_ssrDepth, new RenderTargetViewDescription
		{
			Format = Format.R32_Float,
			ViewDimension = RenderTargetViewDimension.Texture2D,
			Texture2D = new Texture2DRenderTargetView { MipSlice = 0u },
		});
		_ssrDepthMipTargets = new ID3D11RenderTargetView[DepthMips - 1];
		_ssrDepthMipViews = new ID3D11ShaderResourceView[DepthMips - 1];
		for (uint i = 0; i < DepthMips - 1; i++)
		{
			_ssrDepthMipTargets[i] = Device.CreateRenderTargetView(_ssrDepth, new RenderTargetViewDescription
			{
				Format = Format.R32_Float,
				ViewDimension = RenderTargetViewDimension.Texture2D,
				Texture2D = new Texture2DRenderTargetView { MipSlice = i + 1u },
			});
			_ssrDepthMipViews[i] = Device.CreateShaderResourceView(_ssrDepth, new ShaderResourceViewDescription
			{
				Format = Format.R32_Float,
				ViewDimension = ShaderResourceViewDimension.Texture2D,
				Texture2D = new Texture2DShaderResourceView { MostDetailedMip = i, MipLevels = 1u },
			});
		}
		_ssrSize = (width, height);
		StudioLog.Info("reflections", $"kept depth made for {width} x {height}, {DepthMips} mips ({width * height * 4 * 4 / 3 / 1048576.0:F1} MB)");
	}

	private void EnsureKeptColour(uint width, uint height)
	{
		if (_ssrColor != null && _ssrColorSize == (width, height))
		{
			return;
		}
		ReleaseKeptColour();
		_ssrColor = Device.CreateTexture2D(new Texture2DDescription
		{
			Width = width,
			Height = height,
			MipLevels = 0u,
			ArraySize = 1u,
			Format = Format.R16G16B16A16_Float,
			SampleDescription = new SampleDescription(1u, 0u),
			Usage = ResourceUsage.Default,
			BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget,
			MiscFlags = ResourceOptionFlags.GenerateMips,
		});
		_ssrColorView = Device.CreateShaderResourceView(_ssrColor);
		_ssrColorTarget = Device.CreateRenderTargetView(_ssrColor, new RenderTargetViewDescription
		{
			Format = Format.R16G16B16A16_Float,
			ViewDimension = RenderTargetViewDimension.Texture2D,
			Texture2D = new Texture2DRenderTargetView { MipSlice = 0u },
		});
		_ssrLight ??= Device.CreatePixelShader(ShaderCache.Compile(LightShader, "LightPS", "NCWE.ReflectLight", "ps_5_0").Span);
		_ssrColorSize = (width, height);
		StudioLog.Info("reflections", $"screen reflection colour made for {width} x {height} ({width * height * 8 * 4 / 3 / 1048576.0:F1} MB)");
	}

	private void EnsureReflectSampler()
	{
		_reflectSampler ??= Device.CreateSamplerState(new SamplerDescription
		{
			Filter = Filter.MinMagMipLinear,
			AddressU = TextureAddressMode.Clamp,
			AddressV = TextureAddressMode.Clamp,
			AddressW = TextureAddressMode.Clamp,
			MaxLOD = float.MaxValue,
		});
	}

	private void ReleaseKeptColour()
	{
		_ssrColorTarget?.Dispose();
		_ssrColorTarget = null;
		_ssrColorView?.Dispose();
		_ssrColor?.Dispose();
		_ssrColorView = null;
		_ssrColor = null;
		_ssrColorSize = (0u, 0u);
		_colourKept = false;
	}

	private void ReleaseKeptDepth()
	{
		_ssrDepthTarget?.Dispose();
		foreach (var view in _ssrDepthMipTargets)
		{
			view.Dispose();
		}
		foreach (var view in _ssrDepthMipViews)
		{
			view.Dispose();
		}
		_ssrDepthMipTargets = Array.Empty<ID3D11RenderTargetView>();
		_ssrDepthMipViews = Array.Empty<ID3D11ShaderResourceView>();
		_ssrDepthView?.Dispose();
		_ssrDepth?.Dispose();
		_ssrDepthTarget = null;
		_ssrDepthView = null;
		_ssrDepth = null;
		_ssrSize = (0u, 0u);
		_depthKept = false;
	}
}
