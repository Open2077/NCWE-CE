// SPDX-License-Identifier: GPL-3.0-only
// Screen-space reflections on glossy surfaces.
// The game's raster path reflects what is on screen with a full-resolution SSR on the previous frame's colour, blurred by
// the roughness, over its reflection probes 
// Studio draws forward, with no G-buffer, so the reflection is traced in the material pixel shader itself, where the
// normal, the roughness and F0 are known (ScreenReflection):
// - At the end of each drawn frame (before the exposure and the bloom), CaptureKeptFrame keeps that frame for the next:
//   CaptureColour copies the resolved scene into a mip-mapped texture (t110), CaptureDepth copies the scene depth (sample
//   0 when multisampled) into an R32 texture (t111) whose next mips hold the nearest depth of each 2 x 2 block, and keeps
//   the frame's camera (view-projection, origin, projection terms). The depth and the camera are shared: they are kept
//   while the screen reflections or the ambient occlusion (AmbientOcclusion.cs) are on, the colour only for the
//   screen reflections. The ambient occlusion pass then runs on the kept depth.
// - The next frame's material shader marches the reflection vector from the pixel in world space, projects each step
//   into the kept frame, and compares its depth with the kept depth. A hit within a thickness reads the kept colour at
//   a mip set by the roughness.
// - Cost: Studio has no depth pre-pass, so hidden pixels are shaded too, and the trace was
//   their main cost. A pixel behind the kept depth at its own position skips the trace. The coarse march reads the
//   half-resolution depth, four steps per round; the crossing is found again at full resolution and refined. On Low the
//   four pixels of a 2 x 2 quad march interleaved steps and share the first crossing (a half-resolution trace), each
//   pixel then finding it on its own ray. The kept colour is display-referred (after the tone curve or the game's LUT): it is
//   brought back to linear light with a 2.2 power and the exposure, an approximation that underestimates the brightest
//   lamps. Edge, roughness and distance fades give the hit's weight; the probe or sky reflection fills the rest.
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

	// Per level: march steps, the roughest surface traced, the longest ray in metres, binary refinement steps, the depth
	// mip of the coarse march (0 full, 1 half resolution), the march shared by the 2 x 2 pixel quad.
	private static readonly (int Steps, float Roughness, float Distance, int Refine, int Mip, bool Quad)[] ScreenReflectionLevels =
	{
		(0, 0f, 0f, 0, 0, false),
		(12, 0.3f, 25f, 0, 1, true),
		(16, 0.4f, 35f, 2, 1, false),
		(24, 0.5f, 50f, 4, 1, false),
		(32, 0.6f, 70f, 6, 1, false),
	};

	// The kept depth's mips: full resolution, then the nearest of each 2 x 2 block of the mip above. The screen reflections read
	// mip 1, the ambient occlusion's hierarchy mips 1 to 3: only the mips wanted are drawn (KeptDepthMipsWanted).
	private const int DepthMips = 4;

	// 0 = off .. 4 = ultra.
	public static int ScreenReflectionQuality { get; set; }

	private ID3D11Texture2D? _ssrColor;

	private ID3D11ShaderResourceView? _ssrColorView;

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

	// StudioParams[20..27] (StudioParams.cs): [20] (steps, roughest, longest ray, 1), [21] the kept frame's origin,
	// w = 1 while the reflections are valid, [22..25] its view-projection rows, [26] (P33, P43, P34, refinement steps), [27]
	// (width, height, flags: 4 the quad-shared march, the coarse march's depth mip). [21..27] also serve the ambient occlusion.
	private void ScreenReflectionValues(Vector4[] values)
	{
		var level = ScreenReflectionLevels[Math.Clamp(ScreenReflectionQuality, 0, ScreenReflectionLevels.Length - 1)];
		bool on = ScreenReflectionsOn && _depthKept && _colourKept && level.Steps > 0;
		values[20] = on ? new Vector4(level.Steps, level.Roughness, level.Distance, 1f) : Vector4.Zero;
		Matrix4x4 m = _ssrFrameKept.ViewProjection;
		Matrix4x4 p = _ssrFrameKept.Projection;
		values[21] = new Vector4(_ssrFrameKept.Origin, on ? 1f : 0f);
		values[22] = new Vector4(m.M11, m.M12, m.M13, m.M14);
		values[23] = new Vector4(m.M21, m.M22, m.M23, m.M24);
		values[24] = new Vector4(m.M31, m.M32, m.M33, m.M34);
		values[25] = new Vector4(m.M41, m.M42, m.M43, m.M44);
		values[26] = new Vector4(p.M33, p.M43, p.M34, level.Refine);
		values[27] = new Vector4(_ssrSize.W, _ssrSize.H, level.Quad ? 4f : 0f, Math.Clamp(level.Mip, 0, DepthMips - 1));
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
		Context.CopySubresourceRegion(_ssrColor!, 0u, 0u, 0u, 0u, _scene, 0u);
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
			Format = Format.B8G8R8A8_UNorm,
			SampleDescription = new SampleDescription(1u, 0u),
			Usage = ResourceUsage.Default,
			BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget,
			MiscFlags = ResourceOptionFlags.GenerateMips,
		});
		_ssrColorView = Device.CreateShaderResourceView(_ssrColor);
		_ssrColorSize = (width, height);
		StudioLog.Info("reflections", $"screen reflection colour made for {width} x {height} ({width * height * 4 * 4 / 3 / 1048576.0:F1} MB)");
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
