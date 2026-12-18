// SPDX-License-Identifier: GPL-3.0-only
// The sun's shadows in the game render (D2b).
// Studio draws no sun shadow: a plaza under tall buildings stays sunlit, and in the game render the auto exposure
// settles on it. At 18:30 the game gilds the City Hall front while the plaza lies in shade; Studio's front read 0.19
// against the game's 0.53. 
// - One orthographic depth map, SunMapSize² texels, SunHalf x 2 metres across, centred on the camera and seen
//   from SunBack metres up the sun's direction. Casters: the world's groups and placements within SunReach of
//   the centre, drawn through the light cube pass's batching (ShadowMaps.cs): solid parts depth-only,
//   cut-out parts alpha-tested.
// - When drawn: in the game render's day view only (DayLights), when the sun's direction moves, when the camera
//   leaves the map's middle half, or, two seconds apart, when the world's prepared groups changed or a cut-out
//   texture was still loading. A still scene draws no map. Called after the light cubes, at most once a frame.
// - Shading: SunSky() multiplies its direct sun term by SunShadow(world), 3 x 3 PCF through the
//   lights' comparison sampler (s7). The map is at t118; StudioParams[6..9] hold its view-projection rows and
//   StudioParams[10] its centre (absolute view space) with w = 1 while the map is valid.
// - GPU time: frame_rate.sun_gpu_ms (marks SunBegin, SunEnd).
// - The Assets mode's empty stage (GameWorldOff) under a sun (the Day preset, or any view not lights-only): the map
//   is fitted to the casters left on the stage instead of following the camera, so a prop's floor shadow gets
//   millimetre texels and a short depth range. It is drawn from DrawBackground, before the world, because the
//   lights' upload that draws it in the world is skipped when no light is gathered (the work view, an empty stage).
// Switch: view_settings effects.sun_shadows (on in the game render).
using System;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using NCWE.Core;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	public static bool SunShadows { get; set; } = true;

	public static long SunTriangles { get; private set; }

	private const int SunMapSize = 2048;

	private const float SunHalf = 80f;

	private const float SunBack = 400f;

	private const float SunReach = 120f;

	// Parts under 2 m across cast within this distance of the map centre only.
	private const float SmallCasterReach = 40f;

	private ID3D11Texture2D? _sunTexture;

	private ID3D11DepthStencilView? _sunTarget;

	private ID3D11ShaderResourceView? _sunView;

	private Vector3 _sunCentre;

	private Vector3 _sunDrawnDirection;

	private Vector3 _sunLastEye;

	private Matrix4x4 _sunViewProjection;

	private long _sunDrawn;

	private int _sunWorld = -1;

	private bool _sunPartial;

	private bool _sunValid;

	private bool _sunBroken;

	// For view_settings: maps drawn since start, and the casters of the last one.
	public static int SunMapsDrawn { get; private set; }

	public static int SunCasters { get; private set; }

	// The last sun map's CPU time: caster lists, batches, draw calls (effects.mesh_shadows.sun_map_cpu_ms).
	public static double LastSunCpuMs { get; private set; }

	// The last map's fit, for view_settings (effects.sun_fit).
	public static string SunFitText { get; private set; } = "";

	private float _sunHalf = SunHalf;

	private float _sunBack = SunBack;

	// The world by day in the game render, or the Assets mode's stage under a sun.
	private bool SunActive => SunShadows && !_sunBroken && !LightsOnly && ((GameRender && Hour.HasValue) || GameWorldOff);

	// The sun's direction as UpdateLighting hands it to the shaders (view space): Studio's or the hour's, turned by
	// Studio's sun yaw.
	private Vector3 SunLightDirection() =>
		Vector3.Transform(SunDirection(Vector3.Normalize(new Vector3(0.45f, 0.78f, 0.42f))), System.Numerics.Quaternion.CreateFromAxisAngle(Vector3.UnitY, _sunYaw));

	// Where the map is centred, its half width and how far back the sun's eye stands. In the world: on the camera.
	// On the stage: on the casters' bounds. The projection runs along the sun, so a caster's shadow on the floor
	// (view y = 0) falls on the caster's own texels: the width covers the casters, the depth reaches the floor.
	private (Vector3 Centre, float Half, float Back) SunFit(Vector3 eye, Vector3 direction)
	{
		if (!GameWorldOff)
		{
			return (eye, SunHalf, SunBack);
		}
		Vector3 min = new(float.MaxValue), max = new(float.MinValue);
		foreach (var g in _worldGroups)
		{
			if (g.Items.Length > 0 && !g.Released && g.Mesh != 0L)
			{
				min = Vector3.Min(min, g.Bounds.Center - g.Bounds.Extents);
				max = Vector3.Max(max, g.Bounds.Center + g.Bounds.Extents);
			}
		}
		if (min.X > max.X)
		{
			return (Vector3.Zero, 2f, 10f);
		}
		Vector3 centre = (min + max) * 0.5f;
		float radius = ((max - min) * 0.5f).Length();
		float half = Math.Clamp(radius * 1.1f + 0.25f, 1f, SunHalf);
		float back = Math.Clamp(radius * 2f + (MathF.Abs(centre.Y) + radius) / MathF.Max(direction.Y, 0.05f) + 5f, 10f, SunBack);
		return (centre, half, back);
	}

	private bool SunDue(Vector3 eye, Vector3 direction)
	{
		if (!SunActive)
		{
			return false;
		}
		long age = Environment.TickCount64 - _sunDrawn;
		if (GameWorldOff)
		{
			var (centre, half, _) = SunFit(eye, direction);
			return !_sunValid
				|| Vector3.Dot(direction, _sunDrawnDirection) < 0.99999f
				|| Vector3.DistanceSquared(centre, _sunCentre) > 1e-4f
				|| MathF.Abs(half - _sunHalf) > 1e-3f
				|| _sunWorld != ShadowStamp
				|| (_sunPartial && age > 1000);
		}
		Vector3 offset = eye - _sunCentre;
		return !_sunValid
			|| Vector3.Dot(direction, _sunDrawnDirection) < 0.99999f
			|| MathF.Max(MathF.Abs(offset.X), MathF.Max(MathF.Abs(offset.Y), MathF.Abs(offset.Z))) > SunHalf * 0.5f
			|| (_sunWorld != ShadowStamp && age > 2000)
			|| (_sunPartial && age > 1000);
	}

	// For the still-frame gate (StillFrames.cs): a map is due.
	private bool SunWork() => SunDue(_sunLastEye, SunLightDirection());

	// StudioParams[6..10] for the shaders (StudioParams.cs).
	private void SunParams(Vector4[] values)
	{
		bool on = SunActive && _sunValid;
		Matrix4x4 m = _sunViewProjection;
		values[6] = new Vector4(m.M11, m.M12, m.M13, m.M14);
		values[7] = new Vector4(m.M21, m.M22, m.M23, m.M24);
		values[8] = new Vector4(m.M31, m.M32, m.M33, m.M34);
		values[9] = new Vector4(m.M41, m.M42, m.M43, m.M44);
		values[10] = new Vector4(_sunCentre, on ? 1f : 0f);
	}

	// Called after the light cube (after DrawPendingShadow): draws the sun's map when it is due.
	private void DrawSunShadow(CameraFrame frame) => DrawSunShadow(frame.Origin);

	// The stage's map, from DrawBackground (AssetsMode.cs): the stage's fit does not depend on the camera.
	private void DrawStageSun()
	{
		if (GameWorldOff)
		{
			DrawSunShadow(_sunLastEye);
		}
	}

	private void DrawSunShadow(Vector3 eye)
	{
		Vector3 direction = SunLightDirection();
		_sunLastEye = eye;
		if (!SunDue(eye, direction))
		{
			return;
		}
		long started = System.Diagnostics.Stopwatch.GetTimestamp();
		try
		{
			EnsureShadowPipeline();
			EnsureSunTarget();
			var (centre, half, back) = SunFit(eye, direction);
			_sunHalf = half;
			_sunBack = back;
			Mark(GpuMark.SunBegin);
			DrawSunMap(centre, direction);
			Mark(GpuMark.SunEnd);
			_sunCentre = centre;
			_sunDrawnDirection = direction;
			_sunDrawn = Environment.TickCount64;
			_sunWorld = ShadowStamp;
			_sunValid = true;
			SunMapsDrawn++;
			SunFitText = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"centre {centre:0.##}, half {half:0.##}, back {back:0.##}, direction {direction:0.###}, casters {SunCasters}");
			double ms = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
			LastSunCpuMs = ms;
			if (ms > 20)
			{
				StudioLog.Debug("sun-shadow", $"sun map took {ms:F1} ms of CPU: {SunCasters} caster instances");
			}
		}
		catch (Exception ex)
		{
			_sunBroken = true;
			_sunValid = false;
			StudioLog.Error("sun-shadow", "sun shadow map not drawn: sun shadows off until Studio restarts", ex);
		}
		finally
		{
			RestoreScenePass();
		}
	}

	// The scene pass carries on where RenderScene left it, with every Studio resource bound again. Also after a probe's world
	// sun map (ProbeWorldSun.cs).
	private void RestoreScenePass()
	{
		Context.OMSetRenderTargets(_sceneView, _depthView);
		Context.RSSetViewport(0f, 0f, SceneWidth, SceneHeight);
		Context.RSSetState(_rasterizer);
		Context.OMSetDepthStencilState(_depthState);
		Context.PSSetShaderResource(121u, _shadowView);
		Context.PSSetSampler(7u, _shadowSampler);
		Context.PSSetShaderResource(125u, _gradeView);
		Context.PSSetSampler(6u, _gradeSampler);
		Context.PSSetShaderResource(118u, _sunView);
		Context.PSSetShaderResource(117u, _skyView);
		Context.PSSetShaderResource(116u, _skyBufferView);
	}

	// The third level of detail (the Low shadow quality's) where its parts are loaded, else the quality's own: for the probes'
	// world sun map, whose casters stand hundreds of metres away (ProbeWorldSun.cs).
	private uint CoarseLod(ulong mesh, uint[] lods)
	{
		uint coarse = lods[Math.Min(2, lods.Length - 1)];
		return _lodParts.ContainsKey((mesh, coarse)) ? coarse : ShadowLod(lods, false);
	}

	private void EnsureSunTarget()
	{
		if (_sunTexture != null)
		{
			return;
		}
		_sunTexture = Device.CreateTexture2D(new Texture2DDescription
		{
			Width = SunMapSize,
			Height = SunMapSize,
			MipLevels = 1u,
			ArraySize = 1u,
			Format = Format.R32_Typeless,
			SampleDescription = new SampleDescription(1u, 0u),
			Usage = ResourceUsage.Default,
			BindFlags = BindFlags.DepthStencil | BindFlags.ShaderResource,
		});
		_sunTarget = Device.CreateDepthStencilView(_sunTexture, new DepthStencilViewDescription
		{
			Format = Format.D32_Float,
			ViewDimension = DepthStencilViewDimension.Texture2D,
		});
		_sunView = Device.CreateShaderResourceView(_sunTexture, new ShaderResourceViewDescription
		{
			Format = Format.R32_Float,
			ViewDimension = Vortice.Direct3D.ShaderResourceViewDimension.Texture2D,
			Texture2D = new Texture2DShaderResourceView { MostDetailedMip = 0u, MipLevels = 1u },
		});
		StudioLog.Info("sun-shadow", $"sun shadow map ready: {SunMapSize} px, {SunHalf * 2f:F0} m across");
	}

	private void DrawSunMap(Vector3 centre, Vector3 direction)
	{
		BeginCasterCount();
		// The cube pass's batching, around the map's centre.
		var batches = _worldGroups
			.Where(g => g.Items.Length > 0 && !g.Released && g.Mesh != 0L && Meets(g.Bounds, centre, SunReach))
			.SelectMany(g => g.Items)
			.Where(p => p.Slot >= 0 && !p.Source.Proxy && Meets(p.Bounds, centre, SunReach) && _worldLods.ContainsKey(p.Source.MeshHash) && CastsSun(p.Source)
				// Small parts (under 2 m) cast only near the camera: farther, their shadow is a few texels.
				&& (MathF.Max(p.Bounds.Extents.X, MathF.Max(p.Bounds.Extents.Y, p.Bounds.Extents.Z)) >= 1f || Meets(p.Bounds, centre, SmallCasterReach)))
			.GroupBy(p => (Mesh: p.Source.MeshHash, Lod: ShadowLod(_worldLods[p.Source.MeshHash], Meets(p.Bounds, centre, HighLodReach)), Appearance: p.Source.Appearance))
			.Where(g => _lodParts.ContainsKey((g.Key.Mesh, g.Key.Lod)))
			.Select(g => (Parts: ShadowParts(g.Key.Mesh, _lodParts[(g.Key.Mesh, g.Key.Lod)], g.Key.Appearance), Slots: g.Select(p => p.Slot).ToArray()))
			.ToArray();
		int total = batches.Sum(b => b.Slots.Length);
		SunCasters = total;
		SunCastersSkipped = EndCasterCount();
		if (total > _shadowSlotCapacity)
		{
			_shadowSlotStream?.Dispose();
			_shadowSlotCapacity = Math.Max(4096, total * 3 / 2);
			_shadowSlotStream = Device.CreateBuffer((uint)(_shadowSlotCapacity * 4), BindFlags.VertexBuffer, ResourceUsage.Dynamic, CpuAccessFlags.Write);
		}
		int[] starts = new int[batches.Length];
		if (total > 0)
		{
			MappedSubresource mapped = Context.Map(_shadowSlotStream!, 0u, MapMode.WriteDiscard);
			try
			{
				int at = 0;
				for (int i = 0; i < batches.Length; i++)
				{
					starts[i] = at;
					Marshal.Copy(batches[i].Slots, 0, mapped.DataPointer + at * 4, batches[i].Slots.Length);
					at += batches[i].Slots.Length;
				}
			}
			finally
			{
				Context.Unmap(_shadowSlotStream!, 0u);
			}
		}
		var solid = batches.SelectMany((b, i) => b.Parts.Where(s => !s.Skip && s.Base == null).Select(s => (Part: s, Batch: i))).ToArray();
		var cut = batches.SelectMany((b, i) => b.Parts.Where(s => !s.Skip && s.Base != null).Select(s => (Part: s, Batch: i))).ToArray();
		_sunPartial = batches.Any(b => b.Parts.Any(s => s.Pending));
		// The triangles this map draws (effects.sun_triangles): the shadow mesh quality's cost on the GPU.
		SunTriangles = solid.Sum(d => (long)d.Part.Part.Count * batches[d.Batch].Slots.Length) / 3 + cut.Sum(d => (long)d.Part.Part.Count * batches[d.Batch].Slots.Length) / 3;
		Vector3 up = MathF.Abs(direction.Y) > 0.99f ? Vector3.UnitZ : Vector3.UnitY;
		_sunViewProjection = Matrix4x4.CreateLookAtLeftHanded(direction * _sunBack, Vector3.Zero, up)
			* Matrix4x4.CreateOrthographicLeftHanded(_sunHalf * 2f, _sunHalf * 2f, 0.1f, _sunBack * 2f);
		Context.IASetPrimitiveTopology(Vortice.Direct3D.PrimitiveTopology.TriangleList);
		Context.PSSetShaderResource(118u, null!);
		Context.VSSetShaderResource(0u, _instanceStaticView);
		Context.VSSetConstantBuffer(0u, _shadowConstants);
		Context.RSSetState(_shadowRaster);
		Context.OMSetDepthStencilState(_shadowDepth);
		Context.RSSetViewport(0f, 0f, SunMapSize, SunMapSize);
		Context.OMSetRenderTargets((ID3D11RenderTargetView?)null, _sunTarget);
		Context.ClearDepthStencilView(_sunTarget!, DepthStencilClearFlags.Depth, 1f, 0);
		if (total > 0)
		{
			Context.IASetVertexBuffer(1u, _shadowSlotStream!, 4u);
		}
		Context.PSSetSampler(8u, _materialSampler);
		Context.PSSetConstantBuffer(6u, _shadowClipConstants);
		var constants = new ShadowFrameGpu { ViewProjection = _sunViewProjection, Origin = new Vector4(centre, 0f) };
		Context.UpdateSubresource(in constants, _shadowConstants!);
		Context.IASetInputLayout(_instanceLayout);
		Context.VSSetShader(_shadowVs);
		Context.PSSetShader(null);
		Array.ForEach(solid, d => DrawShadowPart(d.Part.Part, batches[d.Batch].Slots.Length, starts[d.Batch]));
		if (cut.Length > 0)
		{
			Context.IASetInputLayout(_surfaceInstanceLayout);
			Context.VSSetShader(_shadowClipVs);
			Context.PSSetShader(_shadowClipPs);
			Array.ForEach(cut, d =>
			{
				var clip = new ShadowClipGpu { UvTransform = d.Part.UvTransform, Cut = new Vector4(d.Part.Threshold, d.Part.Alpha, 0f, 0f) };
				Context.UpdateSubresource(in clip, _shadowClipConstants!);
				Context.PSSetShaderResource(125u, d.Part.Base);
				Context.IASetVertexBuffer(2u, d.Part.Uv!, 8u);
				DrawShadowPart(d.Part.Part, batches[d.Batch].Slots.Length, starts[d.Batch]);
			});
		}
		Context.PSSetConstantBuffer(6u, null);
	}
}
