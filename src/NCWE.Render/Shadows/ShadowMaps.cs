// SPDX-License-Identifier: GPL-3.0-only
// Shadows of the game's shadow-casting lights.
// Studio draws no shadow at all: a light shines through walls and plants. The game marks the
// lights that cast shadows (worldStaticLightNode.enableLocalShadows, 229 of 2 048 lights read
// around the Arasaka jungle), with a fade distance from the camera (shadowFadeDistance, 8 to 21 m
// read there). This draws, for up to MaximumShadowLights of those lights near the camera, a cube
// of depth maps (six 90-degree faces, the world's instanced meshes only, depth-only), and the
// lights-only shading looks each pixel up in its light's cube (the shader edits: w *=
// LightShadow(l, p)).
// - Which lights: UploadPreviewLights asks ShadowSlotFor for each light, nearest
//   first: a game light with shadows, within its fade distance (plus range) of the camera. Its
//   cube slot + 1 goes in Padding.Z; 0 means no shadow.
// - When drawn: a slot keeps its light; a cube is drawn when its light is new to the slot or what casts
//   in it changed since (streaming, edits), one cube per frame at most (after the lights are uploaded). The
//   world's stamp moves with every mesh loaded anywhere: when it does, the casters in the light's reach are compared with those
//   drawn (CastersNear), and the cube is kept when they are the same. A still scene draws no cube at all: the GPU and CPU stay idle.
//   Each face draws the casters in its own pyramid only (Core/CubeFaces.cs).
// - What draws: the world groups and placements whose bounds meet the light's sphere, at the level of
//   detail ShadowMeshQuality picks (the second at Medium), through Studio's own instance buffer (t0), vertex buffers and input
//   layout, with a vertex shader of their position only. Parts whose material cuts by alpha
//   (leaves, fences: AlphaThreshold > 0) draw with their base colour's alpha and UVs, as the scene
//   does; hidden, see-through, glass and decal parts cast nothing. A cube drawn while one of those
//   textures was still loading is redrawn a second later.
// - Faces: left-handed look-at and perspective (D3D's cube convention), standard depth 0 to 1,
//   near ShadowNear, far the light's radius; the shader compares max(|v|) mapped the same way.
// - Which placements cast: the game's castLocalShadows and the chunks' MCF_RenderInShadows when read (MeshShadowFlags.cs,
//   effects.mesh_shadow_flags); a placement not read yet casts.
// Switch: view_settings effects.shadows (default on), effects.shadow_mesh_quality (default medium); NCWE_SHADOW_SIZE (default 512).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using NCWE.Core;
using Vortice.D3DCompiler;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	public static bool Shadows { get; set; }

	// God rays: the fog lights' scattering (FogVolumes.cs) takes their shadow cubes, so a
	// beam stops where the light is blocked. view_settings effects.fog_shadows, default on.
	public static bool FogShadows { get; set; }

	public const int MaximumShadowLights = 24;

	public const float ShadowNear = 0.05f;

	private static readonly int ShadowSize = int.TryParse(Environment.GetEnvironmentVariable("NCWE_SHADOW_SIZE"), out int size) && size >= 64 && size <= 4096 ? size : 512;

	[StructLayout(LayoutKind.Sequential)]
	private struct ShadowFrameGpu
	{
		public Matrix4x4 ViewProjection;

		public Vector4 Origin;
	}

	private sealed class ShadowSlot
	{
		public Vector3 Light;

		public float Radius;

		public long Drawn;

		public int Frame = -1;

		// The world's prepared group count when the cube was drawn: another count redraws it.
		public int World = -1;

		// A cut-out texture was still loading when the cube was drawn: redrawn a second later.
		public bool Partial;

		// Drawn with each face's own casters, or with all of them in each (ShadowFaces).
		public bool Faces;

		// What cast in it when it was drawn (CastersNear).
		public long Casters;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct ShadowClipGpu
	{
		public Vector4 UvTransform;

		public Vector4 Cut;
	}

	private readonly ShadowSlot[] _shadowSlots = Enumerable.Range(0, MaximumShadowLights).Select(_ => new ShadowSlot()).ToArray();

	// Slots claimed this frame, and the one cube to draw after the upload.
	private int _shadowFrame;

	private int _shadowClaimed;

	private int _shadowPending = -1;

	private ID3D11Texture2D? _shadowTexture;

	private ID3D11DepthStencilView[]? _shadowFaces;

	private ID3D11ShaderResourceView? _shadowView;

	private ID3D11SamplerState? _shadowSampler;

	private ID3D11Buffer? _shadowConstants;

	private ID3D11Buffer? _shadowSlotStream;

	private int _shadowSlotCapacity;

	private ID3D11VertexShader? _shadowVs;

	private ID3D11VertexShader? _shadowClipVs;

	private ID3D11PixelShader? _shadowClipPs;

	private ID3D11Buffer? _shadowClipConstants;

	private ID3D11RasterizerState? _shadowRaster;

	private ID3D11DepthStencilState? _shadowDepth;

	private bool _shadowBroken;

	public int ShadowCubesDrawn { get; private set; }

	// For view_settings: lights given a shadow last frame, cubes drawn since start, and the
	// shadow-casting game lights the last frame saw with their distance and fade (nearest first).
	public static int LastShadowLights { get; private set; }

	public static int ShadowCubesTotal { get; private set; }

	// Cubes kept after a change of the world that did not touch them.
	public static int ShadowCubesKept { get; private set; }

	// Each face of a cube draws only what is in its pyramid. Switch: view_settings effects.shadow_faces, NCWE_PERF_OFF=shadow-faces.
	public static bool ShadowFaces { get; set; } = PerfSwitches.On("shadow-faces");

	// Cut-out parts (leaves, fences) in the last cube drawn.
	public static int ShadowCutParts { get; private set; }

	public static string NearestShadowCasters { get; private set; } = "";

	private readonly List<string> _casters = new();

	// Called for each preview light by UploadPreviewLights, nearest first (absolute view space).
	private float ShadowSlotFor(Vector3 light, float radius, Vector3 origin, in ViewFrustum view)
	{
		if (!Shadows || _shadowBroken || _shadowClaimed >= MaximumShadowLights)
		{
			return 0f;
		}
		// The Assets mode's stage lights (StageLights.cs) have no game node: they always cast, at any distance.
		bool stage = StageLights.IsStage(light);
		LightNodeState.LightNode? node = stage ? null : LightNodeState.AtView(light);
		if (!stage && node is not { Shadows: true })
		{
			return 0f;
		}
		float fade = stage ? float.MaxValue : node!.ShadowFadeDistance > 0 ? node.ShadowFadeDistance + Math.Max(node.ShadowFadeRange, 0f) : 30f;
		if (_casters.Count < 6)
		{
			_casters.Add($"{Vector3.Distance(light, origin):F1} m (fade {fade:F0}, radius {radius:F1})");
		}
		if (Vector3.Distance(light, origin) > fade + radius * 0.5f)
		{
			return 0f;
		}
		// One that reaches nothing in view leaves its slot to those that do; its cube stays for when it is seen again.
		if (!stage && !view.Intersects(new InstanceBounds(light, new Vector3(radius)), origin))
		{
			return 0f;
		}
		ShadowSlot? slot = _shadowSlots.FirstOrDefault(s => s.Light == light && s.Radius == radius);
		if (slot == null)
		{
			// The slot not claimed this frame that was drawn the longest ago.
			slot = _shadowSlots.Where(s => s.Frame != _shadowFrame).OrderBy(s => s.Drawn).First();
			slot.Light = light;
			slot.Radius = radius;
			slot.Drawn = 0;
		}
		slot.Frame = _shadowFrame;
		_shadowClaimed++;
		int index = Array.IndexOf(_shadowSlots, slot);
		// The nearest that is due, a light without a cube before one whose cube may be out of date.
		if (ShadowDue(slot) && (_shadowPending < 0 || (slot.Drawn == 0 && _shadowSlots[_shadowPending].Drawn != 0)))
		{
			_shadowPending = index;
		}
		return slot.Drawn > 0 || _shadowPending == index ? index + 1 : 0f;
	}

	// A cube is due when its light is new to the slot, or, at most twice a second while the world
	// streams (its prepared group count moves every frame then), when that count changed, or a
	// second after a draw that missed a cut-out texture.
	private bool ShadowDue(ShadowSlot slot)
	{
		long age = Environment.TickCount64 - slot.Drawn;
		return slot.Drawn == 0 || slot.Faces != ShadowFaces || (slot.World != ShadowStamp && age > 500) || (slot.Partial && age > 1000);
	}

	// For the still-frame gate: a claimed slot still has a cube to draw.
	private bool ShadowWork() => Shadows && !_shadowBroken && Array.Exists(_shadowSlots, s => s.Frame == _shadowFrame && (s.Drawn == 0 || s.Partial || s.Faces != ShadowFaces || s.World != ShadowStamp));

	// Called by UploadPreviewLights before its loop: a new frame of slot claims.
	private void BeginShadowSlots()
	{
		LastShadowLights = _shadowClaimed;
		NearestShadowCasters = string.Join("; ", _casters);
		_casters.Clear();
		_shadowFrame++;
		_shadowClaimed = 0;
		_shadowPending = -1;
	}

	// Called by UploadPreviewLights after the lights are uploaded: draws the pending cube.
	private void DrawPendingShadow(CameraFrame frame)
	{
		if (_shadowPending < 0 || _shadowBroken)
		{
			return;
		}
		ShadowSlot slot = _shadowSlots[_shadowPending];
		_shadowPending = -1;
		long casters = CastersNear(slot.Light, slot.Radius);
		if (slot.Drawn != 0 && !slot.Partial && slot.Faces == ShadowFaces && slot.Casters == casters)
		{
			slot.World = ShadowStamp;
			ShadowCubesKept++;
			return;
		}
		try
		{
			EnsureShadowPipeline();
			Mark(GpuMark.ShadowBegin);
			DrawShadowCube(Array.IndexOf(_shadowSlots, slot), slot.Light, slot.Radius);
			Mark(GpuMark.ShadowEnd);
			slot.Drawn = Environment.TickCount64;
			slot.World = ShadowStamp;
			slot.Casters = casters;
			slot.Faces = ShadowFaces;
			ShadowCubesDrawn++;
			ShadowCubesTotal++;
		}
		catch (Exception ex)
		{
			_shadowBroken = true;
			StudioLog.Error("shadows", "shadow cube not drawn: shadows off until Studio restarts", ex);
		}
		finally
		{
			// The scene pass carries on where RenderScene left it.
			Context.OMSetRenderTargets(_sceneView, _depthView);
			Context.RSSetViewport(0f, 0f, SceneWidth, SceneHeight);
			Context.RSSetState(_rasterizer);
			Context.OMSetDepthStencilState(_depthState);
			Context.PSSetShaderResource(121u, _shadowView);
			Context.PSSetSampler(7u, _shadowSampler);
			// t125 held a cut-out's colour during the cube: the game LUT goes back (GradeLut.cs).
			Context.PSSetShaderResource(125u, _gradeView);
			Context.PSSetSampler(6u, _gradeSampler);
		}
	}

	// The placements that cast in a light's sphere.
	private IEnumerable<PreparedPlacement> CastersIn(Vector3 light, float radius) => _worldGroups
		.Where(g => g.Items.Length > 0 && !g.Released && Meets(g.Bounds, light, radius))
		.SelectMany(g => g.Items)
		.Where(p => p.Slot >= 0 && !p.Source.StandsIn && Meets(p.Bounds, light, radius) && _worldLods.ContainsKey(p.Source.MeshHash) && CastsLocal(p.Source));

	// All that a light's cube depends on, whatever the order the world lists it in: each caster's mesh, place, look and level of
	// detail, and whether its materials and flags are read.
	private long CastersNear(Vector3 light, float radius)
	{
		long sum = MeshShadowFlagsOn ? 1 : 2;
		foreach (PreparedPlacement p in CastersIn(light, radius))
		{
			ulong mesh = p.Source.MeshHash;
			uint lod = ShadowLod(_worldLods[mesh]);
			int state = (_lodParts.ContainsKey((mesh, lod)) ? 1 : 0) | (ReadySurface(mesh) != null ? 2 : 0) | (MeshShadowFlagsOn && MeshShadowFlags.MeshFlagsOf(mesh) != null ? 4 : 0);
			long item = HashCode.Combine(mesh, lod, state, p.Source.Appearance, p.Source.Transform) * 0x9E3779B1L;
			sum = unchecked(sum + (item ^ (item >> 29)));
		}
		return sum;
	}

	private void DrawShadowCube(int slot, Vector3 light, float radius)
	{
		BeginCasterCount();
		// The casters by (mesh, level of detail, appearance), each with the faces that see it.
		var batches = CastersIn(light, radius)
			.GroupBy(p => (Mesh: p.Source.MeshHash, Lod: ShadowLod(_worldLods[p.Source.MeshHash]), Appearance: p.Source.Appearance))
			.Where(g => _lodParts.ContainsKey((g.Key.Mesh, g.Key.Lod)))
			.Select(g => (Parts: ShadowParts(g.Key.Mesh, _lodParts[(g.Key.Mesh, g.Key.Lod)], g.Key.Appearance),
				Casters: g.Select(p => (p.Slot, Faces: ShadowFaces ? CubeFaces.Seen(p.Bounds.Center - light, p.Bounds.Extents) : 63)).ToArray()))
			.ToArray();
		CubeCastersSkipped = EndCasterCount();
		// The slots face by face: where each batch starts in a face, and how many of it.
		var ranges = new (int Start, int Count)[6, batches.Length];
		var slots = new List<int>();
		for (int face = 0; face < 6; face++)
		{
			for (int i = 0; i < batches.Length; i++)
			{
				int start = slots.Count;
				foreach (var (at, faces) in batches[i].Casters)
				{
					if ((faces & 1 << face) != 0)
					{
						slots.Add(at);
					}
				}
				ranges[face, i] = (start, slots.Count - start);
			}
		}
		int total = slots.Count;
		if (total > _shadowSlotCapacity)
		{
			_shadowSlotStream?.Dispose();
			_shadowSlotCapacity = Math.Max(4096, total * 3 / 2);
			_shadowSlotStream = Device.CreateBuffer((uint)(_shadowSlotCapacity * 4), BindFlags.VertexBuffer, ResourceUsage.Dynamic, CpuAccessFlags.Write);
		}
		if (total > 0)
		{
			MappedSubresource mapped = Context.Map(_shadowSlotStream!, 0u, MapMode.WriteDiscard);
			try
			{
				Marshal.Copy(slots.ToArray(), 0, mapped.DataPointer, total);
			}
			finally
			{
				Context.Unmap(_shadowSlotStream!, 0u);
			}
		}
		// Solid parts first, then the cut-out ones (leaves, fences): one pipeline switch per face.
		var solid = batches.SelectMany((b, i) => b.Parts.Where(s => s.Skip == false && s.Base == null).Select(s => (Part: s, Batch: i))).ToArray();
		var cut = batches.SelectMany((b, i) => b.Parts.Where(s => s.Skip == false && s.Base != null).Select(s => (Part: s, Batch: i))).ToArray();
		_shadowSlots[slot].Partial = batches.Any(b => b.Parts.Any(s => s.Pending));
		ShadowCutParts = cut.Length;
		Context.IASetPrimitiveTopology(Vortice.Direct3D.PrimitiveTopology.TriangleList);
		Context.VSSetShaderResource(0u, _instanceStaticView);
		Context.VSSetConstantBuffer(0u, _shadowConstants);
		Context.RSSetState(_shadowRaster);
		Context.OMSetDepthStencilState(_shadowDepth);
		Context.RSSetViewport(0f, 0f, ShadowSize, ShadowSize);
		if (total > 0)
		{
			Context.IASetVertexBuffer(1u, _shadowSlotStream!, 4u);
		}
		Context.PSSetSampler(8u, _materialSampler);
		Context.PSSetConstantBuffer(6u, _shadowClipConstants);
		Matrix4x4 projection = Matrix4x4.CreatePerspectiveFieldOfViewLeftHanded(MathF.PI / 2f, 1f, ShadowNear, Math.Max(radius, ShadowNear * 4f));
		Enumerable.Range(0, 6).ToList().ForEach(face =>
		{
			ID3D11DepthStencilView target = _shadowFaces![slot * 6 + face];
			Context.OMSetRenderTargets((ID3D11RenderTargetView?)null, target);
			Context.ClearDepthStencilView(target, DepthStencilClearFlags.Depth, 1f, 0);
			var (forward, up) = CubeFace(face);
			var constants = new ShadowFrameGpu
			{
				ViewProjection = Matrix4x4.CreateLookAtLeftHanded(Vector3.Zero, forward, up) * projection,
				Origin = new Vector4(light, 0f),
			};
			Context.UpdateSubresource(in constants, _shadowConstants!);
			Context.IASetInputLayout(_instanceLayout);
			Context.VSSetShader(_shadowVs);
			Context.PSSetShader(null);
			Array.ForEach(solid, d => DrawShadowPart(d.Part.Part, ranges[face, d.Batch].Count, ranges[face, d.Batch].Start));
			if (cut.Length == 0)
			{
				return;
			}
			Context.IASetInputLayout(_surfaceInstanceLayout);
			Context.VSSetShader(_shadowClipVs);
			Context.PSSetShader(_shadowClipPs);
			Array.ForEach(cut, d =>
			{
				if (ranges[face, d.Batch].Count == 0)
				{
					return;
				}
				var clip = new ShadowClipGpu { UvTransform = d.Part.UvTransform, Cut = new Vector4(d.Part.Threshold, d.Part.Alpha, 0f, 0f) };
				Context.UpdateSubresource(in clip, _shadowClipConstants!);
				Context.PSSetShaderResource(125u, d.Part.Base);
				Context.IASetVertexBuffer(2u, d.Part.Uv!, 8u);
				DrawShadowPart(d.Part.Part, ranges[face, d.Batch].Count, ranges[face, d.Batch].Start);
			});
		});
		// The scene's own shaders own these slots: nothing of the shadow pass stays bound.
		Context.PSSetShaderResource(125u, null!);
		Context.PSSetConstantBuffer(6u, null);
	}

	private void DrawShadowPart(GpuPart part, int count, int start)
	{
		if (count == 0)
		{
			return;
		}
		Context.IASetVertexBuffer(0u, part.Vertices, 24u);
		Context.IASetIndexBuffer(part.Indices, Format.R32_UInt, 0u);
		Context.DrawIndexedInstanced(part.Count, (uint)count, 0u, 0, (uint)start);
		DrawCalls++;
	}

	// What each part of a mesh draws in a shadow: solid, cut out by its base colour's alpha as the
	// scene does (AlphaThreshold > 0, StandardPS clip), or nothing (hidden and see-through parts).
	// A cut-out part whose texture is still loading draws solid and marks the cube Partial.
	private readonly record struct ShadowPart(GpuPart Part, bool Skip, ID3D11ShaderResourceView? Base, ID3D11Buffer? Uv, Vector4 UvTransform, float Threshold, float Alpha, bool Pending);

	private ShadowPart[] ShadowParts(ulong mesh, GpuPart[] parts, string? appearance)
	{
		SurfaceEntry? entry = ReadySurface(mesh);
		GpuMaterial?[]? materials = entry?.Surface != null ? MaterialsFor(entry, appearance) : null;
		ushort[]? chunkMasks = ShadowChunkMasks(mesh, parts);
		return Array.ConvertAll(parts, part =>
		{
			// A chunk the game draws in the scene only (no MCF_RenderInShadows) casts nothing (MeshShadowFlags.cs).
			if (chunkMasks != null && (chunkMasks[part.Index] & 2) == 0)
			{
				ShadowChunksSkipped++;
				return new ShadowPart(part, true, null, null, default, 0f, 1f, false);
			}
			GpuMaterial? material = materials != null && part.Index < materials.Length ? materials[part.Index] : null;
			SurfaceMaterial? source = material?.Source;
			if (source == null)
			{
				return new ShadowPart(part, false, null, null, default, 0f, 1f, false);
			}
			if ((source.Kind == SurfaceKind.Hidden && Holograms.Get(source) == null) || Holograms.IsTransparent(source) || source.Transparent)
			{
				return new ShadowPart(part, true, null, null, default, 0f, 1f, false);
			}
			ID3D11Buffer? uv = part.Index < entry!.Uvs.Length ? entry.Uvs[part.Index] : null;
			if (source.AlphaThreshold <= 0f || source.BaseColor == 0L || uv == null)
			{
				return new ShadowPart(part, false, null, null, default, 0f, 1f, false);
			}
			ID3D11ShaderResourceView? view = TextureView(source.BaseColor, mask: false, out bool pending, source.Backdrop);
			return new ShadowPart(part, false, view, view != null ? uv : null, source.UvTransform, source.AlphaThreshold, source.BaseColorScale.W, view == null && pending);
		});
	}

	// D3D's cube faces: +X, -X, +Y, -Y, +Z, -Z with their up vectors.
	private static (Vector3 Forward, Vector3 Up) CubeFace(int face) => face switch
	{
		0 => (Vector3.UnitX, Vector3.UnitY),
		1 => (-Vector3.UnitX, Vector3.UnitY),
		2 => (Vector3.UnitY, -Vector3.UnitZ),
		3 => (-Vector3.UnitY, Vector3.UnitZ),
		4 => (Vector3.UnitZ, Vector3.UnitY),
		_ => (-Vector3.UnitZ, Vector3.UnitY),
	};

	public static readonly string[] ShadowMeshQualityNames = { "low", "medium", "high" };

	private static int _shadowMeshQuality = 1;

	// The game's ShadowMeshQuality (Low, Medium, High; options.json default Medium): the level of detail the sun's map and the
	// light cubes draw. High the first, Medium the second (the earlier default), Low the third, each the last one a mesh
	// has when it has fewer [inferred from the setting's name: what the engine picks per value is in no file read]. A change
	// redraws the maps (ShadowStamp). view_settings effects.shadow_mesh_quality.
	public static int ShadowMeshQuality
	{
		get => _shadowMeshQuality;
		set
		{
			value = Math.Clamp(value, 0, ShadowMeshQualityNames.Length - 1);
			if (value != _shadowMeshQuality)
			{
				_shadowMeshQuality = value;
				Touch();
			}
		}
	}

	// High draws the first level only for casters near the map's centre (HighLodReach; a light cube's sphere is near as a
	// whole): the sun's map spans 160 m, and the first levels of every caster in it could make one map draw long enough to stall
	// the GPU. Farther casters keep the second level, whose shadow is a few texels anyway.
	private const float HighLodReach = 40f;

	private static uint ShadowLod(uint[] lods, bool near = true) =>
		lods[Math.Min(_shadowMeshQuality == 2 && !near ? 1 : 2 - _shadowMeshQuality, lods.Length - 1)];

	// The sky's occlusion maps (SkyOcclusion.cs) stand in for the game's sky shadowing, not a shadow map the setting
	// names: they keep the second level of detail.
	private static uint SkyLod(uint[] lods) => lods[Math.Min(1, lods.Length - 1)];

	private static bool Meets(InstanceBounds bounds, Vector3 centre, float radius)
	{
		Vector3 outside = Vector3.Max(Vector3.Abs(centre - bounds.Center) - bounds.Extents, Vector3.Zero);
		return outside.LengthSquared() <= radius * radius;
	}

	private void EnsureShadowPipeline()
	{
		if (_shadowVs != null)
		{
			return;
		}
		_shadowVs = Device.CreateVertexShader(ShaderCache.Compile(ShadowShader, "ShadowVS", "NCWE.Shadow", "vs_5_0").Span);
		_shadowConstants = Device.CreateBuffer((uint)Marshal.SizeOf<ShadowFrameGpu>(), BindFlags.ConstantBuffer);
		_shadowClipVs = Device.CreateVertexShader(ShaderCache.Compile(ShadowShader, "ShadowClipVS", "NCWE.ShadowClip", "vs_5_0").Span);
		_shadowClipPs = Device.CreatePixelShader(ShaderCache.Compile(ShadowShader, "ShadowClipPS", "NCWE.ShadowClip", "ps_5_0").Span);
		_shadowClipConstants = Device.CreateBuffer((uint)Marshal.SizeOf<ShadowClipGpu>(), BindFlags.ConstantBuffer);
		_shadowTexture = Device.CreateTexture2D(new Texture2DDescription
		{
			Width = (uint)ShadowSize,
			Height = (uint)ShadowSize,
			MipLevels = 1u,
			ArraySize = (uint)(6 * MaximumShadowLights),
			Format = Format.R32_Typeless,
			SampleDescription = new SampleDescription(1u, 0u),
			Usage = ResourceUsage.Default,
			BindFlags = BindFlags.DepthStencil | BindFlags.ShaderResource,
			MiscFlags = ResourceOptionFlags.TextureCube,
		});
		_shadowFaces = Enumerable.Range(0, 6 * MaximumShadowLights).Select(i => Device.CreateDepthStencilView(_shadowTexture, new DepthStencilViewDescription
		{
			Format = Format.D32_Float,
			ViewDimension = DepthStencilViewDimension.Texture2DArray,
			Texture2DArray = new Texture2DArrayDepthStencilView { MipSlice = 0u, FirstArraySlice = (uint)i, ArraySize = 1u },
		})).ToArray();
		_shadowView = Device.CreateShaderResourceView(_shadowTexture, new ShaderResourceViewDescription
		{
			Format = Format.R32_Float,
			ViewDimension = Vortice.Direct3D.ShaderResourceViewDimension.TextureCubeArray,
			TextureCubeArray = new TextureCubeArrayShaderResourceView { MostDetailedMip = 0u, MipLevels = 1u, First2DArrayFace = 0u, NumCubes = (uint)MaximumShadowLights },
		});
		_shadowSampler = Device.CreateSamplerState(new SamplerDescription
		{
			Filter = Filter.ComparisonMinMagLinearMipPoint,
			AddressU = TextureAddressMode.Clamp,
			AddressV = TextureAddressMode.Clamp,
			AddressW = TextureAddressMode.Clamp,
			ComparisonFunc = ComparisonFunction.LessEqual,
			MaxLOD = float.MaxValue,
		});
		_shadowRaster = Device.CreateRasterizerState(new RasterizerDescription
		{
			FillMode = FillMode.Solid,
			CullMode = CullMode.None,
			DepthClipEnable = true,
			DepthBias = 200,
			SlopeScaledDepthBias = 2f,
		});
		_shadowDepth = Device.CreateDepthStencilState(new DepthStencilDescription
		{
			DepthEnable = true,
			DepthWriteMask = DepthWriteMask.All,
			DepthFunc = ComparisonFunction.Less,
		});
		StudioLog.Info("shadows", $"shadow cubes ready: {MaximumShadowLights} x 6 faces of {ShadowSize} px");
	}

	private const string ShadowShader = @"
cbuffer ShadowFrame : register(b0) { row_major float4x4 VP; float4 Origin; };
struct Instance { float4 r0, r1, r2, t, n0, n1, n2, color; };
StructuredBuffer<Instance> Instances : register(t0);
struct VSIn { float3 position:POSITION; float3 normal:NORMAL; uint slot:ISLOT; };
float4 ShadowVS(VSIn v) : SV_POSITION {
  Instance i = Instances[v.slot];
  float3 world = v.position.x*i.r0.xyz + v.position.y*i.r1.xyz + v.position.z*i.r2.xyz + (i.t.xyz - Origin.xyz);
  return mul(float4(world, 1), VP);
}
// Cut-out parts: the scene's input layout with UVs (slot 2), clipped like StandardPS.
cbuffer ShadowClip : register(b6) { float4 UvXform; float4 Cut; };
Texture2D ShadowBase : register(t125);
SamplerState ShadowSampler : register(s8);
struct ClipIn { float3 position:POSITION; float3 normal:NORMAL; uint slot:ISLOT; float2 uv:TEXCOORD1; };
struct ClipOut { float4 position:SV_POSITION; float2 uv:TEXCOORD0; };
ClipOut ShadowClipVS(ClipIn v) {
  Instance i = Instances[v.slot];
  float3 world = v.position.x*i.r0.xyz + v.position.y*i.r1.xyz + v.position.z*i.r2.xyz + (i.t.xyz - Origin.xyz);
  ClipOut o; o.position = mul(float4(world, 1), VP); o.uv = v.uv*UvXform.xy + UvXform.zw;
  return o;
}
void ShadowClipPS(ClipOut v) {
  clip(ShadowBase.Sample(ShadowSampler, v.uv).a*Cut.y - Cut.x);
}
";
}
