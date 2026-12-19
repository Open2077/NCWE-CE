// SPDX-License-Identifier: GPL-3.0-only
// Wireframe on solid. Studio's own wireframe swaps the
// scene's rasterizer for a wireframe one, so the surfaces disappear. This one keeps the mesh
// editor's look: the solid picture with each triangle's edges drawn over it.
// After the world's opaque, transparent and particle passes (RenderWorld to call
// DrawWireOverlay), every visible part within WireRange metres is drawn a second time with a
// wireframe rasterizer pulled towards the camera by a depth bias, depth tested against the solid
// picture without writing, in one colour that fades out between WireRange - WireFade and WireRange.
// Cost: one more draw call per visible part in range, no per-frame allocation.
// Keys: view_settings view.wireframe_on_solid (bool), view.wireframe_range (10 to 1000 m).
using System;
using System.Numerics;
using System.Runtime.InteropServices;
using NCWE.Core;
using Vortice.D3DCompiler;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	public static bool WireOverlay { get; set; }

	public static float WireRange { get; set; } = 80f;

	// Draw calls the overlay added to the last frame, for the readout.
	public static int WireOverlayDraws { get; private set; }

	private ID3D11PixelShader? _wirePs;

	private ID3D11RasterizerState? _wireRaster;

	private ID3D11Buffer? _wireConstants;

	private bool _wireBroken;

	[StructLayout(LayoutKind.Sequential)]
	private struct WireGpu
	{
		public Vector4 Color;

		public Vector4 Range;
	}

	private const string WireShader = @"
cbuffer Frame : register(b0) { row_major float4x4 VP; float4 Eye; float4 Origin; };
cbuffer Wire : register(b7) { float4 WireColor; float4 WireRange; };
struct Input { float4 position:SV_POSITION; float3 normal:NORMAL; float4 color:COLOR; float3 world:TEXCOORD0; };
float4 WirePS(Input i) : SV_Target {
  float d = length(i.world - Eye.xyz);
  float a = WireColor.a * saturate((WireRange.x - d) / max(WireRange.y, 1e-3));
  return float4(WireColor.rgb * a, a);
}";

	private void DrawWireOverlay()
	{
		WireOverlayDraws = 0;
		if (!WireOverlay || TransparentCapture || Wireframe || _wireBroken || _activeBatches.Count == 0 || (object?)_slotStream == null || (object?)_instanceStaticView == null)
		{
			return;
		}
		try
		{
			if (_wirePs == null)
			{
				_wirePs = Device.CreatePixelShader(ShaderCache.Compile(WireShader, "WirePS", "NCWE.WireOverlay", "ps_5_0").Span);
				_wireRaster = Device.CreateRasterizerState(new RasterizerDescription
				{
					FillMode = FillMode.Wireframe,
					CullMode = CullMode.None,
					DepthClipEnable = true,
					DepthBias = 16,
					SlopeScaledDepthBias = 1f,
					// Plain lines, multisampled like the scene: alpha-antialiased lines are the slow path.
					MultisampleEnable = SampleCount > 1,
				});
				_wireConstants = Device.CreateBuffer((uint)Marshal.SizeOf<WireGpu>(), BindFlags.ConstantBuffer);
				StudioLog.Info("wire", "wireframe on solid ready");
			}
			float range = Math.Clamp(WireRange, 10f, 1000f);
			var constants = new WireGpu { Color = new Vector4(0.02f, 0.02f, 0.025f, 0.85f), Range = new Vector4(range, range * 0.4f, 0f, 0f) };
			Context.UpdateSubresource(in constants, _wireConstants!);
			Context.IASetInputLayout(_instanceLayout);
			Context.VSSetShader(_instanceVs);
			Context.VSSetConstantBuffer(0u, _instanceFrame);
			Context.VSSetConstantBuffer(2u, _partColor);
			Context.VSSetShaderResource(0u, _instanceStaticView);
			Context.IASetVertexBuffer(1u, _slotStream, 4u);
			Context.PSSetShader(_wirePs);
			Context.PSSetConstantBuffer(0u, _instanceFrame);
			Context.PSSetConstantBuffer(7u, _wireConstants);
			Context.RSSetState(_wireRaster);
			Context.OMSetBlendState(_premultiplied);
			Context.OMSetDepthStencilState(_transparentDepth);
			int draws = 0;
			foreach (Batch batch in _activeBatches)
			{
				if (batch.Distance > range)
				{
					continue;
				}
				foreach (GpuPart part in batch.Parts)
				{
					if ((object?)part?.Vertices == null || (object?)part.Indices == null)
					{
						continue;
					}
					Context.IASetVertexBuffer(0u, part.Vertices, 24u);
					Context.IASetIndexBuffer(part.Indices, Format.R32_UInt, 0u);
					Context.DrawIndexedInstanced(part.Count, (uint)batch.Count, 0u, 0, (uint)batch.Start);
					draws++;
				}
			}
			DrawCalls += draws;
			WireOverlayDraws = draws;
			Context.OMSetBlendState(null);
			Context.OMSetDepthStencilState(_depthState);
			Context.RSSetState(_rasterizer);
			Context.PSSetConstantBuffer(7u, null);
		}
		catch (Exception ex)
		{
			_wireBroken = true;
			StudioLog.Error("wire", "wireframe on solid failed: turned off until Studio restarts", ex);
		}
	}
}
