// SPDX-License-Identifier: GPL-3.0-only
// The game's fog volumes (worldStaticFogVolumeNode) in the 3D view.
// Studio lists these nodes as placements but reads none of their values and draws nothing.
// FogFeed reads the fog nodes of each sector near the camera once (in the background, from the game
// archives, after streaming settles, kept on disk by FogDiskCache), and
// every frame hands the renderer the boxes near the camera. D3DRenderer.DrawFogVolumes draws each
// box after the decals: the view ray is cut by the box and by the scene's depth, and the light the fog
// scatters and the share it hides are added up along it (GameFogArea.cs has the game's amounts). The boxes
// go to a light buffer of their own; one pass then puts it over the picture, in light, not in screen colours.
// That buffer is half the scene's size each way, one ray for four pixels: fog has no detail of its own, and the game's is coarser
// still. The pass over the picture takes, of the four nearest rays, those that end about where the pixel does, so that fog behind a
// thing does not run over its edge. NCWE_PERF_OFF=fog-half: a ray for each pixel.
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

// One fog node's values, read from its sector. Absorption: under 0 when the node has none of its own.
public sealed record FogParams(Vector3 Color, float DensityFactor, bool Absolute, float DensityFalloff, float BlendFalloff, float AmbientScale, bool Visible,
	float Absorption, bool Thins, int Priority);

// One box to draw, in game space.
public readonly record struct FogBox(Vector3 Position, Quaternion Rotation, Vector3 HalfExtents, FogParams Params);

public sealed partial class D3DRenderer
{
	[StructLayout(LayoutKind.Sequential)]
	private struct FogGpu
	{
		public Vector4 M0, M1, M2, I0, I1, I2, Color, Shape, Extra, Over;
	}

	private const int MaximumFogBoxes = 256;

	private FogBox[] _fogBoxes = Array.Empty<FogBox>();

	private FogBox[] _fogGiven = Array.Empty<FogBox>();

	private readonly FogGpu[] _fogScratch = new FogGpu[MaximumFogBoxes];

	// Each box's lights: the preview lights whose sphere meets the box, at most FogLightsPerBox,
	// indices into t3 laid end to end (t15); a box's first index and count in Extra.z and Extra.w.
	// The fog pixel shader then visits only those, not all 256 lights for every box it crosses.
	private const int FogLightsPerBox = 32;

	// After the lights, the boxes that come before each box where they overlap: at most FogOverPerBox.
	private const int FogOverPerBox = 8;

	private const int FogOverFirst = MaximumFogBoxes * FogLightsPerBox;

	private readonly int[] _fogLightIndices = new int[FogOverFirst + MaximumFogBoxes * FogOverPerBox];

	private readonly int[] _fogOverCounts = new int[MaximumFogBoxes];

	// The lamps that light the air at all. Two thirds of the game's have a scaleVolFog of 0: eight samples each, in every box and at
	// every pixel, for nothing, and a place of the box's list taken from one that does.
	private readonly bool[] _fogLamps = new bool[MaximumPreviewLights];

	private static readonly bool FogLampsOnly = PerfSwitches.On("fog-lamps");

	private void KeepFogLamp(int index, in PreviewLight lamp) => _fogLamps[index] = !FogLampsOnly || (lamp.Padding.Y > 0f && lamp.Color != Vector3.Zero);

	private static readonly bool FogHalf = PerfSwitches.On("fog-half");

	private ID3D11PixelShader? _fogHalfPs, _fogHalfMixPs;

	private ID3D11Texture2D? _fogAir, _fogCopy;

	private ID3D11RenderTargetView? _fogAirTarget;

	private ID3D11ShaderResourceView? _fogAirView, _fogCopyView;

	private ID3D11VertexShader? _fogMixVs;

	private ID3D11PixelShader? _fogMixPs;

	private (int, int) _fogAirSize, _fogCopySize;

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
		if (!boxes.AsSpan().SequenceEqual(_fogGiven))
		{
			Touch();
			_fogBoxes = boxes.OrderByDescending(b => b.Params.Priority).ThenBy(b => b.HalfExtents.X * b.HalfExtents.Y * b.HalfExtents.Z).Take(MaximumFogBoxes).ToArray();
			FogOverlaps(_fogBoxes);
			_fogGiven = boxes;
		}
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
			// A box without a size keeps its place: the lists of overlaps count the boxes.
			FogGpu g = ToGpu(box, origin) ?? default;
			g.Over = new Vector4(FogOverFirst + count * FogOverPerBox, _fogOverCounts[count], box.Params.BlendFalloff, 0f);
			_fogScratch[count++] = g;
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
		{
			MappedSubresource indices = Context.Map(_fogLightBuffer!, 0u, MapMode.WriteDiscard);
			try
			{
				Marshal.Copy(_fogLightIndices, 0, indices.DataPointer, _fogLightIndices.Length);
			}
			finally
			{
				Context.Unmap(_fogLightBuffer!, 0u);
			}
		}
		EnsureFogAir();
		Context.ClearRenderTargetView(_fogAirTarget!, new Vortice.Mathematics.Color4(0f, 0f, 0f, 0f));
		Context.OMSetRenderTargets(_fogAirTarget!);
		BindStudioResources(Context);
		Context.OMSetBlendState(_premultiplied);
		Context.OMSetDepthStencilState(_fogDepth);
		Context.RSSetState(_decalBoxRasterizer);
		Context.IASetInputLayout(null);
		Context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
		Context.VSSetShader(_fogVs);
		bool half = FogHalf;
		Context.PSSetShader(half ? _fogHalfPs : _fogPs);
		if (half)
		{
			Context.RSSetViewport(0, 0, _fogAirSize.Item1, _fogAirSize.Item2);
		}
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
		// The fog's light over the picture: the pixel goes back to light, takes the fog, and through the screen's curve again.
		Context.OMSetRenderTargets(_sceneView!);
		if (_multisampled != null)
		{
			Context.ResolveSubresource(_fogCopy!, 0u, _multisampled, 0u, Format.B8G8R8A8_UNorm);
		}
		else
		{
			Context.CopyResource(_fogCopy!, _scene!);
		}
		Context.OMSetBlendState(null);
		Context.RSSetState(_rasterizer);
		if (half)
		{
			Context.RSSetViewport(0, 0, SceneWidth, SceneHeight);
		}
		Context.VSSetShader(_fogMixVs);
		Context.PSSetShader(half ? _fogHalfMixPs : _fogMixPs);
		Context.PSSetShaderResource(14u, _fogCopyView);
		Context.PSSetShaderResource(15u, _fogAirView);
		Context.Draw(3u, 0u);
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
	// the axis lengths), is under its radius. In the lights-only view and the game render by day, with fog lights on.
	private int FogLightLists(int count, Vector3 origin)
	{
		int listed = 0;
		bool lit = (LightsOnly || DayLights) && FogLights && _worldInstances != null;
		ReadOnlySpan<PreviewLight> lights = _previewLights.AsSpan(0, lit ? _previewCount : 0);
		for (int b = 0; b < count; b++)
		{
			ref FogGpu g = ref _fogScratch[b];
			int first = listed;
			Vector3 size = new(new Vector3(g.M0.X, g.M1.X, g.M2.X).Length(), new Vector3(g.M0.Y, g.M1.Y, g.M2.Y).Length(), new Vector3(g.M0.Z, g.M1.Z, g.M2.Z).Length());
			for (int i = 0; i < lights.Length && listed - first < FogLightsPerBox; i++)
			{
				if (!_fogLamps[i])
				{
					continue;
				}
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

	// The boxes ahead of each box, by the order they are given in, that reach into it.
	private void FogOverlaps(FogBox[] boxes)
	{
		for (int i = 0; i < boxes.Length; i++)
		{
			int found = 0;
			for (int j = 0; j < i && found < FogOverPerBox; j++)
			{
				if (Apart(boxes[i], boxes[j]) || Apart(boxes[j], boxes[i]))
				{
					continue;
				}
				_fogLightIndices[FogOverFirst + i * FogOverPerBox + found++] = j;
			}
			_fogOverCounts[i] = found;
		}

		// True when a face of a has the whole of b on its far side.
		static bool Apart(in FogBox a, in FogBox b)
		{
			Quaternion qa = a.Rotation == default ? Quaternion.Identity : Quaternion.Normalize(a.Rotation);
			Quaternion qb = b.Rotation == default ? Quaternion.Identity : Quaternion.Normalize(b.Rotation);
			Quaternion back = Quaternion.Conjugate(qa);
			Vector3 at = Vector3.Abs(Vector3.Transform(b.Position - a.Position, back));
			Quaternion turn = Quaternion.Concatenate(qb, back);
			Vector3 reach = Vector3.Abs(Vector3.Transform(new Vector3(b.HalfExtents.X, 0, 0), turn)) + Vector3.Abs(Vector3.Transform(new Vector3(0, b.HalfExtents.Y, 0), turn))
				+ Vector3.Abs(Vector3.Transform(new Vector3(0, 0, b.HalfExtents.Z), turn));
			return at.X >= reach.X + a.HalfExtents.X || at.Y >= reach.Y + a.HalfExtents.Y || at.Z >= reach.Z + a.HalfExtents.Z;
		}
	}

	private void EnsureFogAir()
	{
		(int, int) size = FogHalf ? ((SceneWidth + 1) / 2, (SceneHeight + 1) / 2) : (SceneWidth, SceneHeight);
		if (_fogAir != null && _fogAirSize == size && _fogCopySize == (SceneWidth, SceneHeight))
		{
			return;
		}
		DisposeFogAir();
		_fogAirSize = size;
		_fogCopySize = (SceneWidth, SceneHeight);
		_fogAir = Device.CreateTexture2D(Format.R16G16B16A16_Float, (uint)size.Item1, (uint)size.Item2, 1u, 1u, null, BindFlags.ShaderResource | BindFlags.RenderTarget);
		_fogAirTarget = Device.CreateRenderTargetView(_fogAir);
		_fogAirView = Device.CreateShaderResourceView(_fogAir);
		_fogCopy = Device.CreateTexture2D(Format.B8G8R8A8_UNorm, (uint)SceneWidth, (uint)SceneHeight, 1u, 1u, null, BindFlags.ShaderResource);
		_fogCopyView = Device.CreateShaderResourceView(_fogCopy);
	}

	private void DisposeFogAir()
	{
		_fogAirView?.Dispose();
		_fogAirTarget?.Dispose();
		_fogAir?.Dispose();
		_fogCopyView?.Dispose();
		_fogCopy?.Dispose();
		_fogAir = _fogCopy = null;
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
		FogAir air = GameFogArea.Of(p.DensityFactor, p.Absorption, p.AmbientScale, p.Absolute, p.Thins, box.Position.Z, Hour ?? 12f);
		return new FogGpu
		{
			M0 = new Vector4(ax.X, ay.X, az.X, t.X),
			M1 = new Vector4(ax.Y, ay.Y, az.Y, t.Y),
			M2 = new Vector4(ax.Z, ay.Z, az.Z, t.Z),
			I0 = new Vector4(ix, -Vector3.Dot(ix, t)),
			I1 = new Vector4(iy, -Vector3.Dot(iy, t)),
			I2 = new Vector4(iz, -Vector3.Dot(iz, t)),
			Color = new Vector4(p.Color, air.Ambient),
			Shape = new Vector4(FogDebug ? -1f : Math.Min(air.Density * FogGain, 10f), p.DensityFalloff, p.BlendFalloff, air.Absorption),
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
		_fogHalfPs = Device.CreatePixelShader(ShaderCache.Compile("#define FOG_HALF 1\n" + source, "FogPS", "NCWE.Fog", "ps_5_0").Span);
		_fogHalfMixPs = Device.CreatePixelShader(ShaderCache.Compile("#define FOG_HALF 1\n" + (SampleCount > 1 ? "#define FOG_MSAA 1\n" : "") + FogMixShader, "MixPS", "NCWE.FogMix", "ps_5_0").Span);
		_fogMixVs = Device.CreateVertexShader(ShaderCache.Compile(FogMixShader, "MixVS", "NCWE.FogMix", "vs_5_0").Span);
		_fogMixPs = Device.CreatePixelShader(ShaderCache.Compile(FogMixShader, "MixPS", "NCWE.FogMix", "ps_5_0").Span);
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
struct FogBox { float4 m0, m1, m2, i0, i1, i2, color, shape, extra, over; };
struct PreviewLight { float3 position; float radius; float3 color; float spot; float3 direction; float cosOuter; float cosInner; float3 pad; };
StructuredBuffer<PreviewLight> PreviewLights : register(t3);
StructuredBuffer<FogBox> Fogs : register(t14);
StructuredBuffer<uint> FogLightIndex : register(t15);
struct LightShape { float4 a, b, c, d; };
StructuredBuffer<LightShape> LightShapes : register(t127);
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
StructuredBuffer<float4> StudioParams : register(t126);
float LightFlicker(LightShape s) { if (s.c.z <= 0 || StudioParams[1].y < .5) return 1; float p = max(floor(s.c.w)/1000, .01); float t = frac(StudioParams[1].x/p + frac(s.c.w)); return 1 - s.c.z*(1 - abs(1 - 2*t)); }
" + LampFunctions + @"
// How far inside a box a point is: 0 at its faces, 1 at its middle.
float Inside(FogBox b, float3 at) {
  float3 q = abs(float3(dot(at, b.i0.xyz) + b.i0.w, dot(at, b.i1.xyz) + b.i1.w, dot(at, b.i2.xyz) + b.i2.w))*2;
  return saturate(1 - max(q.x, max(q.y, q.z)));
}
float Thickness(FogBox b, float3 at) { float e = Inside(b, at); return saturate(e/max(b.shape.y, 1e-7))*saturate(e/max(b.shape.z, 1e-7)); }
// The density left to a box at a point, once the boxes ahead of it have taken their share of the air there.
// ahead: where the ray enters and leaves each of them, t: how far along it the point is.
float Share(FogBox b, float3 at, float t, float2 ahead[8], uint count) {
  float left = Thickness(b, at);
  [loop] for (uint k = 0; k < count; k++) {
    if (t < ahead[k].x || t > ahead[k].y) continue;
    FogBox o = Fogs[FogLightIndex[(uint)b.over.x + k]]; left *= o.shape.z <= 0 ? 0 : 1 - saturate(Inside(o, at)/o.shape.z);
  }
  return left;
}
// The light of the probes at a point of the air (ProbeAir, in the materials' shader, takes a whole way). a: how much of it they cover.
StructuredBuffer<uint4> AmbientProbes : register(t115);
float4 AmbientOf(uint k, uint value) { return asfloat(AmbientProbes[k*18 + value]); }
float4 ProbeAirAt(float3 at) {
  float3 light = 0; float cover = 0, previous = -1; uint count = min((uint)AmbientOf(0, 4).y, 32u);
  [loop] for (uint k = 0; k < count; k++) {
    float4 i0 = AmbientOf(k, 0), i1 = AmbientOf(k, 1), i2 = AmbientOf(k, 2), falloff = AmbientOf(k, 3);
    if (AmbientOf(k, 4).x < .5) continue;
    float3 d = (1 - abs(.95*float3(dot(at, i0.xyz) + i0.w, dot(at, i1.xyz) + i1.w, dot(at, i2.xyz) + i2.w)))*falloff.xyz;
    float w = saturate(min(d.x, min(d.y, d.z)));
    if (w <= 0) continue;
    float keep = 1 - saturate(falloff.w - previous)*w, under = previous > 0 ? previous : falloff.w; previous = under + (falloff.w - under)*w;
    cover = cover*keep + w; light = light*keep + w*AmbientOf(k, 17).rgb;
  }
  return float4(light/max(cover, 1), min(cover, 1));
}
float3 Lin(float3 c) { return pow(saturate(c), 2.2); }
" + GradeFunction + @"
float4 FogPS(FOut v
) : SV_TARGET {
  FogBox b = Fogs[v.box];
  if (b.shape.x < 0) return float4(.5, 0, .5, .5);
  // Clear air: a volume with nothing in it only takes the place of others.
  if (b.shape.x <= 0) discard;
  int2 pixel = int2(v.position.xy); float2 spot = v.position.xy;
#ifdef FOG_HALF
  pixel *= 2; spot = pixel + .5;
#endif
#ifdef FOG_MSAA
  float depth = SceneDepth.Load(pixel, 0); uint mark = SceneStencil.Load(pixel, 0).g;
#else
  float depth = SceneDepth.Load(int3(pixel, 0)); uint mark = SceneStencil.Load(int3(pixel, 0)).g;
#endif
  float3 eye = EyeFog.xyz;
  float2 ndc = spot*float2(Eye.w, Origin.w)*float2(2, -2) + float2(-1, 1);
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
  // Density: full inside, down to nothing at the faces over the share DensityFalloff of the half size; the volume's own share of the
  // air goes the same way over BlendFalloff, and what is left goes to the volumes it overlaps, by priority (Share).
  float span = leave - enter, jitter = frac(52.9829189*frac(dot(v.position.xy, float2(.06711056, .00583715))));
  // Where the ray is in each volume ahead of this one; one without a soft edge that holds the whole way leaves nothing.
  float2 ahead[8]; uint overs = min((uint)b.over.y, 8u);
  [loop] for (uint w = 0; w < overs; w++) {
    FogBox a = Fogs[FogLightIndex[(uint)b.over.x + w]];
    float3 ao = float3(dot(eye, a.i0.xyz) + a.i0.w, dot(eye, a.i1.xyz) + a.i1.w, dot(eye, a.i2.xyz) + a.i2.w);
    float3 ad = float3(dot(dir, a.i0.xyz), dot(dir, a.i1.xyz), dot(dir, a.i2.xyz)); ad = 1/(abs(ad) > 1e-8 ? ad : 1e-8);
    float3 a0 = (-.5 - ao)*ad, a1 = (.5 - ao)*ad, an = min(a0, a1), af = max(a0, a1);
    ahead[w] = float2(max(max(an.x, an.y), an.z), min(min(af.x, af.y), af.z));
    if (a.shape.z <= 0 && ahead[w].x <= enter && ahead[w].y >= leave) discard;
  }
  float mean = 0;
  [unroll] for (uint n = 0; n < 6; n++) { float t = enter + span*(n + jitter)/6; mean += Share(b, eye + dir*t, t, ahead, overs); }
  mean /= 6;
  float amount = b.shape.x*mean*span, tau = amount*b.shape.w;
  float fog = 1 - exp(-tau), kept = tau > 1e-4 ? fog/tau : 1;
  // The room's probes light the air of a room, the sky the rest; in the lights-only view the rest is dark but for a faint sky.
  float3 sky = LightInfo.y > .5 ? float3(.02, .024, .035) : Lin(Horizon.rgb)*.215 + Lin(Zenith.rgb)*.785;
  float4 room = StudioParams[13].y > .5 ? ProbeAirAt(eye + dir*(enter + span*.5)) : 0;
  float3 c = (sky*(1 - room.a) + room.rgb)*(b.color.a*amount*kept);
  // The lamps: the same falloff and cone as on a surface (LampTo), an isotropic phase of 1/(4 pi) times the pi of a surface's light in
  // this unit. Eight samples at equal steps of the angle seen from the lamp (equiangular), shifted per pixel so steps do not band.
  [branch] if (b.extra.w > .5 && b.extra.x > 0) {
    float3 scatter = 0;
    uint first = (uint)b.extra.z, listed = (uint)b.extra.w;
    for (uint k = 0; k < listed; k++) {
      uint li = FogLightIndex[first + k]; PreviewLight l = PreviewLights[li];
      float3 toLight = l.position - eye;
      float tp = dot(toLight, dir), h2 = max(dot(toLight, toLight) - tp*tp, 0), r2 = l.radius*l.radius;
      if (h2 >= r2) continue;
      float reach = sqrt(r2 - h2), from = max(enter, tp - reach), to = min(leave, tp + reach);
      if (to <= from) continue;
      float q = sqrt(h2 + .0025), ta = atan((from - tp)/q), tb = atan((to - tp)/q), sum = 0;
      [unroll] for (uint m = 0; m < 8; m++) {
        float along = q*tan(lerp(ta, tb, (m + jitter)/8)); float3 at = eye + dir*(tp + along);
        // Out of the lamp's cone for most points: the volumes ahead and the shadow are looked up only where it shines.
        float light = LampTo(li, l, at).light*(q*q + along*along);
        [branch] if (light > 0) {
          light *= Share(b, at, tp + along, ahead, overs);
          [branch] if (light > 0 && b.extra.y > .5 && l.pad.z > .5) light *= LightShadow(l, at);
          sum += light;
        }
      }
      // The light's own share in the fog (the game's scaleVolFog / 100, in pad.y).
      scatter += l.color*(sum*(tb - ta)/(8*q)*l.pad.y);
    }
    c += scatter*(b.shape.x*b.extra.x*(LightInfo.y > .5 ? 1 : 1/max(StudioParams[1].w, 1))*.25*exp(-tau*.5));
  }
  c *= b.color.rgb;
  if (fog < 1e-4 && max(c.r, max(c.g, c.b)) < 1e-6) discard;
  return float4(c*Vignette(ndc), fog);
}
";

	private const string FogMixShader = @"
cbuffer MaterialFrame : register(b4) { float4 TimeExposure; float4 SunColor; };
Texture2D<float4> Shown : register(t14);
Texture2D<float4> Air : register(t15);
StructuredBuffer<float4> StudioParams : register(t126);
" + GradeFunction + @"
float4 MixVS(uint i : SV_VertexID) : SV_POSITION { return float4(i == 1 ? 3 : -1, i == 2 ? 3 : -1, 0, 1); }
#ifdef FOG_HALF
#ifdef FOG_MSAA
Texture2DMS<float> SceneDepth : register(t12);
float DepthOf(int2 p) { return SceneDepth.Load(p, 0); }
#else
Texture2D<float> SceneDepth : register(t12);
float DepthOf(int2 p) { return SceneDepth.Load(int3(p, 0)); }
#endif
// The four rays round a pixel, each by how near it is and by how near to the pixel's its end is (depth goes as one over the distance).
float4 AirOf(int2 pixel) {
  uint w, h; Air.GetDimensions(w, h);
  float2 at = pixel*.5; int2 base = int2(at); float2 part = at - base; float own = max(DepthOf(pixel), 1e-7); float4 sum = 0; float all = 0;
  [unroll] for (uint k = 0; k < 4; k++) {
    int2 o = int2(k & 1, k >> 1), q = min(base + o, int2(w, h) - 1); float2 s = lerp(1 - part, part, o);
    float there = max(DepthOf(q*2), 1e-7), apart = abs(there - own)/max(there, own), weight = (s.x*s.y + 1e-3)/(1e-3 + apart*apart*40);
    sum += Air.Load(int3(q, 0))*weight; all += weight;
  }
  return sum/all;
}
#else
float4 AirOf(int2 pixel) { return Air.Load(int3(pixel, 0)); }
#endif
float4 MixPS(float4 position : SV_POSITION) : SV_TARGET {
  int3 pixel = int3(position.xy, 0); float4 air = AirOf(pixel.xy);
  if (air.a < 1e-4 && max(air.r, max(air.g, air.b)) < 1e-6) discard;
  float4 shown = Shown.Load(pixel);
  // What the search for the light misses by falls out, since only the change it makes is drawn.
  float3 light = LightBehind(shown);
  return float4(saturate(shown.rgb + Display(light*(1 - air.a) + air.rgb) - Display(light)), shown.a);
}
";
}
