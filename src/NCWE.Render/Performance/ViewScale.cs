// SPDX-License-Identifier: GPL-3.0-only
// The 3D view in fewer pixels while it moves.
// The game render shades each pixel at length, so its cost goes with the pixels of the view: a view that fills a large screen
// draws slowly whatever the scene. While the camera moves, or something is dragged, the scene is drawn at the share of the
// view's size that keeps MotionFps, and enlarged (Catmull-Rom) under the overlays, which keep the full size. SettleMs after the
// last move it is drawn whole again. A scene that holds the rate at full size is never reduced.
// - The share: each reading of the GPU timer (GpuTimer.cs) gives what a whole view would cost at the size it was taken; the share
//   is the square root of the budget over the middle one of the last five (a shadow map redrawn or a load under way makes a frame slow,
//   not the view), in steps of a twentieth, never under half the view's size, or LeastPixels in a view so large that half of it is more.
// - The view keeps its own size for what depends on it: the camera's aspect, picking (ViewWidth, ViewHeight). The levels of detail go by the
//   size drawn (LodHeight): a mesh of triangles smaller than a pixel costs the most for the least.
// - A screenshot holds the full size (HoldFullView).
// Switches: the render menu's "Smooth while moving", view_settings frame_rate.motion_fps (0: always whole), NCWE_PERF_OFF=motion-scale.
using System;
using System.Runtime.InteropServices;
using System.Threading;
using NCWE.Core;
using Vortice.Direct3D;
using Vortice.Direct3D11;

namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	// The frames a second kept while the view moves; 0 draws it whole at all times.
	public static int MotionFps { get; set; } = PerfSwitches.On("motion-scale") ? 30 : 0;

	private const float SmallestScale = 0.5f;

	private const float LeastPixels = 600_000f;

	private const long SettleMs = 220;

	// The share of a frame's time the scene may take on the GPU: the rest is the interface's and a margin.
	private const double SceneShare = 0.8;

	// The size of the view the scene is shown in.
	public int ViewWidth { get; private set; }

	public int ViewHeight { get; private set; }

	// The height the levels of detail are chosen for.
	private int LodHeight => MotionLod ? SceneHeight : ViewHeight;

	private static readonly bool MotionLod = PerfSwitches.On("motion-lod");

	private float ViewAspect => ViewWidth / (float)Math.Max(1, ViewHeight);

	// For view_settings: the scene's size over the view's.
	public static float SceneScale { get; private set; } = 1f;

	private static int _fullViewHolds;

	private (System.Numerics.Vector3 Eye, float Yaw, float Pitch, float Fov) _motionPose;

	private long _movedAt = long.MinValue / 2, _scaledAt;

	private float _motionScale = 1f;

	// The view moves, or moved within SettleMs.
	private bool InMotion => Environment.TickCount64 - _movedAt < SettleMs;

	// The materials' filter while the scene is drawn smaller: fewer samples of each of the many textures a material reads.
	public static int MotionAnisotropy { get; set; } = 2;

	private readonly ID3D11SamplerState?[] _motionSamplers = new ID3D11SamplerState?[9];

	private ID3D11SamplerState SceneSampler => SceneScale >= 1f || MotionAnisotropy >= 8 ? _materialSampler : _motionSamplers[MotionAnisotropy] ??= Device.CreateSamplerState(new SamplerDescription
	{
		Filter = Filter.Anisotropic, AddressU = TextureAddressMode.Wrap, AddressV = TextureAddressMode.Wrap, AddressW = TextureAddressMode.Wrap,
		MaxAnisotropy = (uint)MotionAnisotropy, ComparisonFunc = ComparisonFunction.Never, MinLOD = 0, MaxLOD = float.MaxValue,
	});

	// What the whole view costs on the GPU, in ms, by the last readings.
	private double _wholeViewMs;

	private readonly double[] _wholeReadings = new double[5];

	private int _wholeRead;

	private readonly float[] _timerScale = new float[GpuRing];

	private ID3D11VertexShader? _enlargeVs;

	private ID3D11PixelShader? _enlargePs;

	private ID3D11SamplerState? _enlargeSampler;

	// The scene at its full size until disposed.
	public static IDisposable HoldFullView()
	{
		Interlocked.Increment(ref _fullViewHolds);
		return new FullViewHold();
	}

	private sealed class FullViewHold : IDisposable
	{
		private int _open = 1;

		public void Dispose()
		{
			if (Interlocked.Exchange(ref _open, 0) == 1)
			{
				Interlocked.Decrement(ref _fullViewHolds);
			}
		}
	}

	// The scene's textures for a view of this size: called each frame in place of ResizeScene. dragging: the user's hand holds the
	// view or an object.
	public void FitScene(SceneCamera camera, int width, int height, bool dragging)
	{
		long now = Environment.TickCount64;
		var pose = (camera.Eye, camera.Yaw, camera.Pitch, camera.FieldOfView);
		bool was = now - _movedAt < SettleMs;
		if (dragging || pose != _motionPose)
		{
			_motionPose = pose;
			_movedAt = now;
		}
		ViewWidth = Math.Clamp(width, 1, 8192);
		ViewHeight = Math.Clamp(height, 1, 8192);
		float scale = 1f;
		if (MotionFps > 0 && _fullViewHolds == 0 && now - _movedAt < SettleMs)
		{
			float want = WantedScale();
			if (!was || (want < _motionScale && now - _scaledAt > 150) || (want > _motionScale + 0.09f && now - _scaledAt > 400))
			{
				_motionScale = want;
				_scaledAt = now;
			}
			scale = _motionScale;
		}
		SceneScale = scale;
		MakeScene(Math.Max(1, (int)MathF.Round(ViewWidth * scale)), Math.Max(1, (int)MathF.Round(ViewHeight * scale)));
	}

	private float WantedScale()
	{
		double budget = 1000.0 / MotionFps * SceneShare;
		if (_wholeViewMs <= budget)
		{
			return 1f;
		}
		float want = MathF.Floor((float)Math.Sqrt(budget / _wholeViewMs) * 20f) / 20f;
		return want >= 0.95f ? 1f : Math.Max(want, Math.Min(SmallestScale, MathF.Sqrt(LeastPixels / (ViewWidth * (float)ViewHeight))));
	}

	// A reading of the scene's GPU time, with the scale it was drawn at.
	private void NoteSceneCost(double ms, float scale)
	{
		if (scale <= 0f || !(ms > 0))
		{
			return;
		}
		_wholeReadings[_wholeRead++ % _wholeReadings.Length] = ms / (scale * scale);
		Span<double> sorted = stackalloc double[_wholeReadings.Length];
		_wholeReadings.CopyTo(sorted);
		sorted = sorted[..Math.Min(_wholeRead, sorted.Length)];
		sorted.Sort();
		_wholeViewMs = sorted[sorted.Length / 2];
	}

	// The scene enlarged to the back buffer, which is bound.
	private void EnlargeScene()
	{
		if (_enlargeVs is null)
		{
			_enlargeVs = Device.CreateVertexShader(ShaderCache.Compile(EnlargeShader, "VS", "NCWE.Enlarge", "vs_5_0").Span);
			_enlargePs = Device.CreatePixelShader(ShaderCache.Compile(EnlargeShader, "PS", "NCWE.Enlarge", "ps_5_0").Span);
			_enlargeSampler = Device.CreateSamplerState(new SamplerDescription { Filter = Filter.MinMagMipLinear, AddressU = TextureAddressMode.Clamp, AddressV = TextureAddressMode.Clamp, AddressW = TextureAddressMode.Clamp, ComparisonFunc = ComparisonFunction.Never, MaxLOD = float.MaxValue });
		}
		Context.RSSetViewport(0, 0, Width, Height);
		Context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
		Context.VSSetShader(_enlargeVs);
		Context.PSSetShader(_enlargePs);
		Context.PSSetShaderResource(0, SceneTexture!);
		Context.PSSetSampler(0, _enlargeSampler);
		Context.Draw(3, 0);
		Context.PSSetShaderResource(0, null!);
	}

	private void DisposeViewScale()
	{
		_enlargeVs?.Dispose();
		_enlargePs?.Dispose();
		_enlargeSampler?.Dispose();
		foreach (ID3D11SamplerState? sampler in _motionSamplers)
		{
			sampler?.Dispose();
		}
	}

	// Still and heavy: a scene past a 50th of a second is not drawn again at each refresh for the sake of a hand on the mouse, but
	// as soon as something drawn over the world changes (the overlay's state) and a few times a second besides.
	private const double HeavyMs = 20;

	private int _overlayState;

	private bool OverlayChanged()
	{
		var hash = new HashCode();
		hash.AddBytes(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(SceneLines)));
		hash.AddBytes(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(OverlayLines)));
		hash.AddBytes(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(XrayLines)));
		hash.AddBytes(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(OverlayFills)));
		hash.AddBytes(MemoryMarshal.AsBytes(_staticVersion.AsSpan()));
		hash.AddBytes(MemoryMarshal.AsBytes(_fillVersions.AsSpan()));
		hash.Add(SceneDim); hash.Add(Shading); hash.Add(Wireframe); hash.Add(GameFaces); hash.Add(GameMaterials); hash.Add(ShowSurfaces); hash.Add(Atmosphere);
		hash.Add(DrawDistance); hash.Add(MaterialRange); hash.Add(EditDistantProxies); hash.Add(ShowDistantProxies);
		int state = hash.ToHashCode();
		bool changed = state != _overlayState;
		_overlayState = state;
		return changed;
	}

	// A heavy scene that nothing changed waits before it is drawn again. why: what would have it drawn ("", "input" or "particles" here; loads,
	// shadow maps and animation go on at each frame, they advance with it).
	private bool WaitsStill(string why, long now) => why is "" or "input" or "particles" && SceneScale >= 1f && LastSceneGpuMs > HeavyMs && now - _stillLastDraw < Math.Max(250, LastSceneGpuMs * 3);

	// How long a still view rests between the redraws that keep its screens and holograms moving: IdleFps of them a second, and in
	// a heavy scene IdleRest times what its last one took. Without that rest they alone keep a slow card busy and hot, and a hot
	// laptop card lowers its clocks: the view is then slow when the camera moves again.
	private const double IdleRest = 8;

	private static readonly bool IdleRests = PerfSwitches.On("idle-rest");

	private double IdleWait => Math.Max(1000.0 / IdleFps, IdleRests && !double.IsNaN(LastSceneGpuMs) ? LastSceneGpuMs * IdleRest : 0);

	private const string EnlargeShader = """
	Texture2D<float4> Scene : register(t0);
	SamplerState Linear : register(s0);
	struct V { float4 position:SV_POSITION; float2 uv:TEXCOORD0; };
	V VS(uint id:SV_VertexID) { V o; o.uv = float2((id << 1) & 2, id & 2); o.position = float4(o.uv*float2(2, -2) + float2(-1, 1), 0, 1); return o; }
	// Catmull-Rom over 4 x 4 texels in five bilinear reads (its corners weigh next to nothing).
	float4 PS(V v):SV_TARGET {
	  float2 size; Scene.GetDimensions(size.x, size.y);
	  float2 p = v.uv*size, c = floor(p - .5) + .5, f = p - c;
	  float2 w0 = f*(-.5 + f*(1 - .5*f)), w1 = 1 + f*f*(-2.5 + 1.5*f), w2 = f*(.5 + f*(2 - 1.5*f)), w3 = f*f*(-.5 + .5*f), w12 = w1 + w2;
	  float2 t0 = (c - 1)/size, t3 = (c + 2)/size, t12 = (c + w2/w12)/size;
	  float a = w12.x*w0.y, b = w0.x*w12.y, m = w12.x*w12.y, d = w3.x*w12.y, e = w12.x*w3.y;
	  float3 s = Scene.SampleLevel(Linear, float2(t12.x, t0.y), 0).rgb*a + Scene.SampleLevel(Linear, float2(t0.x, t12.y), 0).rgb*b
	    + Scene.SampleLevel(Linear, t12, 0).rgb*m + Scene.SampleLevel(Linear, float2(t3.x, t12.y), 0).rgb*d + Scene.SampleLevel(Linear, float2(t12.x, t3.y), 0).rgb*e;
	  return float4(saturate(s/(a + b + m + d + e)), 1);
	}
	""";
}
