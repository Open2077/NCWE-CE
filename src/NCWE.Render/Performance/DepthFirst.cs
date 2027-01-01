// SPDX-License-Identifier: GPL-3.0-only
// The depth of the opaque world, drawn before its colour.
// The pixel stages are long in the game render: every layer of a material, the lamps of the cell with their soft shadows, the probes,
// the screen reflections, the baked light. The draws come in no order of depth, so a pixel ran them for each surface that was the
// nearest so far: in a building, the rooms behind a wall were shaded before the wall was drawn over them.
// - First pass: each solid part writes its depth and its stencil mark, without a pixel stage, or with one that only cuts
//   (ClipFar: the draw distance) where a part of the batch may be cut.
// - Second pass: the same parts with the same vertex shaders, the depth and the stencil only read (_depthKeep): a pixel is shaded
//   once, for the surface that shows. Parts on the same plane keep their order, the last one drawn shows, as before.
// - Parts cut by a picture's alpha, baked surfaces and the sky of the orbital station stay out of the first pass and write their
//   depth with their colour, as before; what is behind a solid part is still not shaded.
// The picture is the same with and without it. Switch: view_settings effects.depth_first, NCWE_PERF_OFF=depth-first.
using NCWE.Core;
using Vortice.Direct3D11;

namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	public static bool DepthFirst { get; set; } = PerfSwitches.On("depth-first");

	// For view_settings: the parts of the last frame's first pass.
	public static int DepthFirstDraws { get; private set; }

	// Solid: no pixel stage; Cut: the one that cuts; None: depth written with the colour.
	private enum FirstPass : byte { None, Solid, Cut }

	private ID3D11PixelShader? _depthCutPs;

	private ID3D11DepthStencilState? _depthKeep;

	// Whether the first pass can be drawn; its stages are made the first time it is asked for.
	private bool DepthFirstReady()
	{
		if (!DepthFirst)
		{
			return false;
		}
		if (_depthKeep is null)
		{
			_depthCutPs = Device.CreatePixelShader(ShaderCache.Compile(DepthCutShader, "PS", "NCWE.DepthFirst", "ps_5_0").Span);
			_depthKeep = Device.CreateDepthStencilState(new DepthStencilDescription { DepthEnable = true, DepthWriteMask = DepthWriteMask.Zero, DepthFunc = ComparisonFunction.GreaterEqual });
		}
		return true;
	}

	private FirstPass FirstPassOf(Batch batch, DrawKind kind, GpuMaterial? material) =>
		kind == DrawKind.Baked || material is { Source.AlphaThreshold: > 0 } || SkyBackdrop.IsMesh(batch.Mesh) ? FirstPass.None
		: batch.Fades ? FirstPass.Cut : FirstPass.Solid;

	private void DisposeDepthFirst()
	{
		_depthCutPs?.Dispose();
		_depthKeep?.Dispose();
		_depthCutPs = null;
		_depthKeep = null;
	}

	private const string DepthCutShader = """
	cbuffer Lighting : register(b1) { row_major float4x4 InverseVP; float4 EyeFog; float4 Sun; float4 Horizon; float4 Zenith; float4 Ground; float4 LightInfo; };
	""" + ClipFarFunction + """

	struct In { float4 position:SV_POSITION; float3 normal:NORMAL; float4 color:COLOR; float3 world:TEXCOORD0; };
	void PS(In v) { ClipFar(v.world); }
	""";
}
