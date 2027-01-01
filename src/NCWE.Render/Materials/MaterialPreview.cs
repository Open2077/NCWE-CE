// SPDX-License-Identifier: GPL-3.0-only
// The renderer entry point of the material preview.
// RenderMaterialPreview replaces Studio's RenderMaterialBall for the preview window and the Materials tab: same target
// (the renderer's scene texture, read back with Capture(sceneOnly: true)), same return value (true once every texture
// of the material is loaded), but the shape, the lighting, the background and the floor shadow are the caller's.
// - Shapes: a sphere, a cube, a plane, a face (a standing quad) or a mesh given by a provider (MaterialPreviewMeshes).
//   Each rests on the floor y = 0 and is framed by its bounding sphere when the distance is 0 or less.
// - The material goes through the renderer's own surface path (BindMaterial, PixelShaderFor, the hologram and screen
//   stages), so a multilayer, its microblends, a hologram or a screen look as in the 3D view. One layer alone is the
//   material with that layer as its only layer and no mask.
// - The stage is the Assets mode's (AssetsMode.cs): the two-colour background, the shader grid, and a floor that
//   draws only the shadow it receives. Both modes go through StageSettings, DrawBackground and DrawStage.
// - Lighting: Studio, Neutral and Day are rigs of one key light (the sun term, shadowed by a depth map of the shape), a
//   sky gradient, and for Studio a fill and a rim (StudioParams[14..17]). The rig is tied to the camera's
//   heading; LightYaw turns the key about the vertical.
// - Nothing here reads a static switch of the 3D view (game render, hour, fog, exposure, bloom): the lighting, material
//   frame and Studio values are written from the options alone.
// - Cost: no resource exists until the first call. A frame is one depth-only pass of the shape (1024 px map), the
//   background, the shape, the floor and the multisample resolve. 
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using NCWE.Core;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace NCWE.Render;

public enum PreviewShape { Sphere, Cube, Plane, Face, Mesh }

public enum StageLighting { Studio, Neutral, Day }

// The placed object whose mesh is drawn, and the slot that takes the previewed material; the other slots keep their own.
public sealed record MaterialPreviewMesh(string ObjectId, int Slot);

public sealed record MaterialPreviewOptions(
	PreviewShape Shape = PreviewShape.Sphere,
	StageLighting Lighting = StageLighting.Studio,
	Vector3 BackgroundTop = default,
	Vector3 BackgroundBottom = default,
	bool FloorShadow = true,
	bool Grid = false,
	float UvScale = 1f,
	float LightYaw = 0f,
	int Layer = -1,
	object? Mesh = null);

// One drawable piece of a preview mesh: its triangles in the renderer's space (Y up), its UVs, the slot it belongs to
// and its own material (null: the previewed one).
public sealed record MaterialPreviewPart(MeshVertex[] Vertices, Vector2[] Uvs, uint[] Indices, int Slot, SurfaceMaterial? Material);

public sealed record MaterialPreviewGeometry(string Key, IReadOnlyList<MaterialPreviewPart> Parts);

// Who turns a MaterialPreviewMesh into triangles: Studio's session knows the placed objects, the renderer does not.
public static class MaterialPreviewMeshes
{
	public static Func<MaterialPreviewMesh, MaterialPreviewGeometry?>? Provider { get; set; }
}

public sealed partial class D3DRenderer
{
	// The hologram and transparent-screen pixel stages, created and released with the renderer's other shaders.
	private ID3D11PixelShader? _hologramPs;

	private ID3D11PixelShader? _screenPs;

	private const string PreviewPart = "material-preview";

	private const int PreviewShadowSize = 1024;

	// The camera's half field of view, the projection of RenderMaterialBall.
	private static readonly float PreviewHalfFov = MathF.PI / 10f;

	private sealed class PreviewDraw
	{
		public ID3D11Buffer Vertices = null!, Uvs = null!, Indices = null!;

		public uint IndexCount;

		public Vector2[] Unit = Array.Empty<Vector2>();

		public float Scale = 1f;

		public int Slot;

		public SurfaceMaterial? Own;
	}

	private sealed class PreviewModel
	{
		public string Key = "";

		public readonly List<PreviewDraw> Draws = new();

		public Vector3 Center, Min, Max;

		public float Radius = 1f;

		public bool Round;

		public bool CastsShadow = true;

		public bool FloorCoplanar;
	}

	private readonly PreviewModel?[] _previewShapes = new PreviewModel?[4];

	private PreviewModel? _previewMeshModel;

	private ID3D11Texture2D? _previewShadowTexture;

	private ID3D11DepthStencilView? _previewShadowTarget;

	private ID3D11ShaderResourceView? _previewShadowView;

	private ID3D11SamplerState? _previewCompare;

	private ID3D11RasterizerState? _previewShadowRaster;

	private ID3D11DepthStencilState? _previewShadowDepth;

	private readonly Dictionary<(string Key, int Layer), SurfaceMaterial> _previewLayers = new();

	private int _previewFailures;

	private bool _previewStopped;

	// The distance the last preview was drawn from: the caller's, or the framing distance when it asked for 0.
	public float LastPreviewDistance { get; private set; }

	// ---- the rigs ---------------------------------------------------------------------------------

	// Directions are in the camera's heading frame (x right, y up, z toward the viewer); colours of the sky are display-encoded.
	private readonly record struct PreviewRig(Vector3 Key, Vector3 KeyColor, Vector3 Fill, Vector3 FillColor, Vector3 Rim, Vector3 RimColor,
		Vector3 Horizon, Vector3 Zenith, Vector3 Ground, float StageAmbient, float ShadowStrength);

	private static PreviewRig RigFor(StageLighting lighting) => lighting switch
	{
		StageLighting.Neutral => new PreviewRig(
			new Vector3(0f, 1f, 0.2f), new Vector3(0.4f, 0.39f, 0.37f),
			Vector3.UnitZ, Vector3.Zero, -Vector3.UnitZ, Vector3.Zero,
			new Vector3(0.66f, 0.66f, 0.66f), new Vector3(0.66f, 0.66f, 0.66f), new Vector3(0.60f, 0.60f, 0.60f), 1.6f, 0.16f),
		StageLighting.Day => new PreviewRig(
			new Vector3(-0.48f, 0.62f, 0.62f), new Vector3(2.7f, 2.58f, 2.38f),
			Vector3.UnitZ, Vector3.Zero, -Vector3.UnitZ, Vector3.Zero,
			new Vector3(0.66f, 0.70f, 0.76f), new Vector3(0.30f, 0.44f, 0.66f), new Vector3(0.34f, 0.33f, 0.32f), 0.55f, 0.50f),
		_ => new PreviewRig(
			new Vector3(-0.55f, 0.65f, 0.55f), new Vector3(2.2f, 2.1f, 1.95f),
			new Vector3(0.75f, 0.15f, 0.45f), new Vector3(0.7f, 0.7f, 0.72f),
			new Vector3(0.3f, 0.5f, -0.8f), new Vector3(1.4f, 1.4f, 1.5f),
			new Vector3(0.58f, 0.60f, 0.64f), new Vector3(0.52f, 0.55f, 0.62f), new Vector3(0.44f, 0.44f, 0.46f), 0.9f, 0.40f),
	};

	// ---- shapes -----------------------------------------------------------------------------------

	private sealed class ShapeBuilder
	{
		public readonly List<MeshVertex> Vertices = new();

		public readonly List<Vector2> Uvs = new();

		public readonly List<uint> Indices = new();

		public void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 normal, Vector2 ua, Vector2 ub, Vector2 uc, Vector2 ud)
		{
			uint at = (uint)Vertices.Count;
			Vertices.Add(new MeshVertex(a, normal));
			Vertices.Add(new MeshVertex(b, normal));
			Vertices.Add(new MeshVertex(c, normal));
			Vertices.Add(new MeshVertex(d, normal));
			Uvs.Add(ua);
			Uvs.Add(ub);
			Uvs.Add(uc);
			Uvs.Add(ud);
			Indices.AddRange(new[] { at, at + 1, at + 2, at, at + 2, at + 3 });
		}
	}

	private static ShapeBuilder BuildSphere()
	{
		var b = new ShapeBuilder();
		const int rings = 48, segments = 96;
		for (int i = 0; i <= rings; i++)
		{
			float v = i / (float)rings;
			float theta = v * MathF.PI;
			for (int j = 0; j <= segments; j++)
			{
				float u = j / (float)segments;
				float phi = u * MathF.Tau;
				var n = new Vector3(MathF.Sin(theta) * MathF.Cos(phi), MathF.Cos(theta), MathF.Sin(theta) * MathF.Sin(phi));
				b.Vertices.Add(new MeshVertex(n + Vector3.UnitY, n));
				b.Uvs.Add(new Vector2(u * 2f, v));
			}
		}
		for (int i = 0; i < rings; i++)
		{
			for (int j = 0; j < segments; j++)
			{
				uint a = (uint)(i * (segments + 1) + j), c = a + (uint)segments + 1;
				b.Indices.AddRange(new[] { a, c, a + 1, a + 1, c, c + 1 });
			}
		}
		return b;
	}

	private static ShapeBuilder BuildCube()
	{
		var b = new ShapeBuilder();
		const float h = 0.75f;
		var up = new Vector3(0f, h, 0f);
		// Each face: its normal, then the two axes that span it (u to the right, v down the picture).
		(Vector3 N, Vector3 U, Vector3 V)[] faces =
		{
			(Vector3.UnitZ, Vector3.UnitX, -Vector3.UnitY),
			(-Vector3.UnitZ, -Vector3.UnitX, -Vector3.UnitY),
			(Vector3.UnitX, -Vector3.UnitZ, -Vector3.UnitY),
			(-Vector3.UnitX, Vector3.UnitZ, -Vector3.UnitY),
			(Vector3.UnitY, Vector3.UnitX, Vector3.UnitZ),
			(-Vector3.UnitY, Vector3.UnitX, -Vector3.UnitZ),
		};
		foreach (var (n, u, v) in faces)
		{
			Vector3 o = n * h + up;
			b.Quad(o - u * h - v * h, o + u * h - v * h, o + u * h + v * h, o - u * h + v * h, n,
				new Vector2(0, 0), new Vector2(1, 0), new Vector2(1, 1), new Vector2(0, 1));
		}
		return b;
	}

	private static ShapeBuilder BuildPlane()
	{
		var b = new ShapeBuilder();
		const float h = 1.2f, y = 0.002f;
		b.Quad(new Vector3(-h, y, -h), new Vector3(h, y, -h), new Vector3(h, y, h), new Vector3(-h, y, h), Vector3.UnitY,
			new Vector2(0, 0), new Vector2(1, 0), new Vector2(1, 1), new Vector2(0, 1));
		return b;
	}

	private static ShapeBuilder BuildFace()
	{
		var b = new ShapeBuilder();
		const float h = 0.9f;
		b.Quad(new Vector3(-h, 0f, 0f), new Vector3(h, 0f, 0f), new Vector3(h, 2 * h, 0f), new Vector3(-h, 2 * h, 0f), Vector3.UnitZ,
			new Vector2(0, 1), new Vector2(1, 1), new Vector2(1, 0), new Vector2(0, 0));
		return b;
	}

	private PreviewDraw UploadDraw(MeshVertex[] vertices, Vector2[] uvs, uint[] indices, int slot, SurfaceMaterial? own)
	{
		return new PreviewDraw
		{
			Vertices = Device.CreateBuffer(vertices, BindFlags.VertexBuffer),
			Uvs = Device.CreateBuffer(uvs, BindFlags.VertexBuffer),
			Indices = Device.CreateBuffer(indices, BindFlags.IndexBuffer),
			IndexCount = (uint)indices.Length,
			Unit = uvs,
			Slot = slot,
			Own = own,
		};
	}

	private static void Measure(PreviewModel model, IEnumerable<MeshVertex[]> parts)
	{
		Vector3 min = new(float.MaxValue), max = new(float.MinValue);
		foreach (MeshVertex[] part in parts)
		{
			foreach (MeshVertex v in part)
			{
				min = Vector3.Min(min, v.Position);
				max = Vector3.Max(max, v.Position);
			}
		}
		model.Min = min;
		model.Max = max;
		model.Center = (min + max) * 0.5f;
		float radius = 0.01f;
		foreach (MeshVertex[] part in parts)
		{
			foreach (MeshVertex v in part)
			{
				radius = MathF.Max(radius, Vector3.Distance(v.Position, model.Center));
			}
		}
		model.Radius = radius;
	}

	private PreviewModel ShapeModel(PreviewShape shape)
	{
		int index = (int)shape;
		if (_previewShapes[index] is { } cached)
		{
			return cached;
		}
		ShapeBuilder b = shape switch
		{
			PreviewShape.Cube => BuildCube(),
			PreviewShape.Plane => BuildPlane(),
			PreviewShape.Face => BuildFace(),
			_ => BuildSphere(),
		};
		var model = new PreviewModel { Key = shape.ToString(), Round = shape == PreviewShape.Sphere, FloorCoplanar = shape == PreviewShape.Plane, CastsShadow = shape != PreviewShape.Plane };
		MeshVertex[] vertices = b.Vertices.ToArray();
		model.Draws.Add(UploadDraw(vertices, b.Uvs.ToArray(), b.Indices.ToArray(), -1, null));
		Measure(model, new[] { vertices });
		return _previewShapes[index] = model;
	}

	private PreviewModel? MeshModel(object? request)
	{
		if (request is not MaterialPreviewMesh mesh || MaterialPreviewMeshes.Provider is not { } provider)
		{
			return null;
		}
		MaterialPreviewGeometry? geometry = provider(mesh);
		if (geometry == null || geometry.Parts.Count == 0)
		{
			return null;
		}
		string key = geometry.Key + "#" + mesh.Slot;
		if (_previewMeshModel is { } current && current.Key == key)
		{
			return current;
		}
		DisposeModel(_previewMeshModel);
		var model = new PreviewModel { Key = key };
		var all = new List<MeshVertex[]>();
		foreach (MaterialPreviewPart part in geometry.Parts)
		{
			model.Draws.Add(UploadDraw(part.Vertices, part.Uvs, part.Indices, part.Slot, part.Material));
			all.Add(part.Vertices);
		}
		Measure(model, all);
		return _previewMeshModel = model;
	}

	private static void DisposeModel(PreviewModel? model)
	{
		if (model == null)
		{
			return;
		}
		foreach (PreviewDraw d in model.Draws)
		{
			d.Vertices.Dispose();
			d.Uvs.Dispose();
			d.Indices.Dispose();
		}
		model.Draws.Clear();
	}

	// Called from Dispose.
	private void DisposePreview()
	{
		foreach (PreviewModel? m in _previewShapes)
		{
			DisposeModel(m);
		}
		DisposeModel(_previewMeshModel);
		_previewShadowTarget?.Dispose();
		_previewShadowView?.Dispose();
		_previewShadowTexture?.Dispose();
		_previewCompare?.Dispose();
		_previewShadowRaster?.Dispose();
		_previewShadowDepth?.Dispose();
	}

	// ---- the draw ---------------------------------------------------------------------------------

	// True once every texture of the material is loaded; false while some are still on their way (call again).
	public bool RenderMaterialPreview(SurfaceMaterial material, MaterialPreviewOptions options, float yaw, float pitch, float distance)
	{
		if ((object)_sceneView == null || _previewStopped)
		{
			return true;
		}
		try
		{
			return DrawMaterialPreview(material, options, yaw, pitch, distance);
		}
		catch (Exception ex)
		{
			StudioLog.Error(PreviewPart, "material preview not drawn", ex);
			if (++_previewFailures >= 3)
			{
				_previewStopped = true;
				StudioLog.Error(PreviewPart, "material preview stopped on this renderer after 3 failures");
			}
			return true;
		}
	}

	private bool DrawMaterialPreview(SurfaceMaterial material, MaterialPreviewOptions options, float yaw, float pitch, float distance)
	{
		PumpMaterials();
		PreviewModel model = (options.Shape == PreviewShape.Mesh ? MeshModel(options.Mesh) : null) ?? ShapeModel(options.Shape == PreviewShape.Mesh ? PreviewShape.Sphere : options.Shape);
		EnsureBall();
		EnsurePreviewShadow();
		EnsureStage();
		SurfaceMaterial drawn = LayerOf(material, options.Layer);
		BeginSceneTimer();
		float scale = options.UvScale > 0f ? options.UvScale : 1f;
		foreach (PreviewDraw d in model.Draws)
		{
			if (MathF.Abs(d.Scale - scale) > 1e-6f)
			{
				var scaled = new Vector2[d.Unit.Length];
				for (int i = 0; i < scaled.Length; i++)
				{
					scaled[i] = d.Unit[i] * scale;
				}
				Context.UpdateSubresource(scaled, d.Uvs);
				d.Scale = scale;
			}
		}

		// The camera: the shape's bounding sphere framed inside the view, or the caller's distance.
		float aspect = (float)SceneWidth / SceneHeight;
		Vector3 toEye = new(MathF.Cos(pitch) * MathF.Sin(yaw), MathF.Sin(pitch), MathF.Cos(pitch) * MathF.Cos(yaw));
		float eyeDistance = distance > 0f ? distance : FramingDistance(model, toEye, aspect);
		LastPreviewDistance = eyeDistance;
		// Aimed a little below the middle, so the floor shadow has room under the shape.
		Vector3 target = model.Center - new Vector3(0f, model.FloorCoplanar ? 0f : 0.1f * model.Radius, 0f);
		Vector3 eye = target + eyeDistance * toEye;
		Matrix4x4 view = Matrix4x4.CreateLookAt(eye, target, Vector3.UnitY);
		float near = 0.05f, far = 100f;
		float yScale = Math.Min(1f, aspect) / MathF.Tan(PreviewHalfFov);
		var frame = new CameraFrame(Vector3.Zero, view, new Matrix4x4(yScale / aspect, 0f, 0f, 0f, 0f, yScale, 0f, 0f, 0f, 0f, near / (far - near), -1f, 0f, 0f, near * far / (far - near), 0f));

		// The rig, in the camera's heading frame, turned by the caller's light yaw for the key.
		PreviewRig rig = RigFor(options.Lighting);
		Vector3 across = new(MathF.Cos(yaw), 0f, -MathF.Sin(yaw)), toward = new(MathF.Sin(yaw), 0f, MathF.Cos(yaw));
		Vector3 World(Vector3 d) => Vector3.Normalize(across * d.X + Vector3.UnitY * d.Y + toward * d.Z);
		Vector3 key = Vector3.Transform(World(rig.Key), Quaternion.CreateFromAxisAngle(Vector3.UnitY, options.LightYaw));
		Vector3 fill = World(rig.Fill), rim = World(rig.Rim);

		bool floor = options.FloorShadow && !model.FloorCoplanar;
		Matrix4x4 shadowVp = model.CastsShadow ? DrawPreviewShadow(model, key, drawn) : Matrix4x4.Identity;

		Context.ClearState();
		Context.OMSetRenderTargets(_sceneView, _depthView);
		Vector3 top = options.BackgroundTop == default ? PreviewGrey : options.BackgroundTop;
		Vector3 bottom = options.BackgroundBottom == default ? PreviewGrey : options.BackgroundBottom;
		Context.ClearRenderTargetView(_sceneView, new Color4(bottom.X, bottom.Y, bottom.Z, 1f));
		Context.ClearDepthStencilView(_depthView, DepthStencilClearFlags.Depth | DepthStencilClearFlags.Stencil, 0f, 0);
		Context.RSSetViewport(0f, 0f, SceneWidth, SceneHeight);

		Matrix4x4.Invert(frame.ViewProjection, out Matrix4x4 inverse);
		Context.UpdateSubresource<Lighting>(new Lighting
		{
			InverseViewProjection = inverse,
			EyeFog = new Vector4(eye, 0f),
			Sun = new Vector4(key, 0f),
			Horizon = new Vector4(rig.Horizon, 1f),
			Zenith = new Vector4(rig.Zenith, 1f),
			Ground = new Vector4(rig.Ground, 1f),
			LightInfo = Vector4.Zero
		}, _lighting);
		Context.UpdateSubresource<MaterialFrame>(new MaterialFrame
		{
			TimeExposure = new Vector4((float)(Stopwatch.GetElapsedTime(_startTicks).TotalSeconds % 3600.0), 1f, 0f, 0f),
			SunColor = new Vector4(rig.KeyColor, 0f)
		}, _materialFrame);
		UploadPreviewParams(shadowVp, model.CastsShadow, fill, rig.FillColor, rim, rig.RimColor);

		var stage = new StageSettings(top, bottom, options.Grid, 14f, floor, rig.ShadowStrength, rig.StageAmbient, true, 0);
		DrawBackground(in stage);

		var cameraConstants = new InstanceFrame { ViewProjection = frame.ViewProjection, Eye = new Vector4(eye, 0f), Origin = default };
		Context.UpdateSubresource<InstanceFrame>(cameraConstants, _instanceFrame);
		if ((object)_partColor == null)
		{
			_partColor = Device.CreateBuffer(16u, BindFlags.ConstantBuffer);
		}
		Context.UpdateSubresource<Vector4>(new Vector4(0.35f, 0.35f, 0.35f, 1f), _partColor);

		int missing = 0;
		BindPreviewPass();
		DrawPreviewDraws(model, drawn, transparent: false, ref missing);
		if (floor || options.Grid)
		{
			DrawStage(frame, in stage, _previewShadowView, _previewCompare);
			Context.UpdateSubresource<InstanceFrame>(cameraConstants, _instanceFrame);
			BindPreviewPass();
		}
		DrawPreviewDraws(model, drawn, transparent: true, ref missing);

		Context.OMSetBlendState(null);
		if ((object)_multisampled != null)
		{
			Context.ResolveSubresource(_scene, 0u, _multisampled, 0u, Format.B8G8R8A8_UNorm);
		}
		_frameNumber++;
		EndSceneTimer();
		return missing == 0 && _textureLoads == 0;
	}

	// The distance at which the shape's bounds fit the view with a margin: a sphere by its radius, anything else by the
	// corners of its box, seen from where the camera is.
	private static float FramingDistance(PreviewModel model, Vector3 toEye, float aspect)
	{
		const float margin = 1.1f;
		float tan = MathF.Tan(PreviewHalfFov), narrow = MathF.Min(1f, aspect);
		float tanY = tan / narrow, tanX = tan * aspect / narrow;
		if (model.Round)
		{
			return model.Radius * margin / MathF.Sin(MathF.Atan(MathF.Min(tanX, tanY)));
		}
		Vector3 right = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, toEye));
		Vector3 up = Vector3.Cross(toEye, right);
		float need = 0.1f;
		for (int i = 0; i < 8; i++)
		{
			Vector3 c = new Vector3((i & 1) == 0 ? model.Min.X : model.Max.X, (i & 2) == 0 ? model.Min.Y : model.Max.Y, (i & 4) == 0 ? model.Min.Z : model.Max.Z) - model.Center;
			float along = Vector3.Dot(c, toEye);
			need = MathF.Max(need, along + MathF.Abs(Vector3.Dot(c, right)) * margin / tanX);
			need = MathF.Max(need, along + MathF.Abs(Vector3.Dot(c, up)) * margin / tanY);
		}
		return need;
	}

	// #3d3d3d, linear.
	private static readonly Vector3 PreviewGrey = new(0.0467f);

	// The preview's own material of one layer: that layer alone, no mask, so its weight is 1 whatever the shape's UVs.
	private SurfaceMaterial LayerOf(SurfaceMaterial material, int layer)
	{
		if (layer < 0 || material.Kind != SurfaceKind.Multilayer || layer >= material.Layers.Length)
		{
			return material;
		}
		if (!_previewLayers.TryGetValue((material.Key, layer), out SurfaceMaterial? solo))
		{
			solo = material with { Key = material.Key + "#layer" + layer, Mask = 0, Layers = ImmutableArray.Create(material.Layers[layer]) };
			_previewLayers[(material.Key, layer)] = solo;
		}
		return solo;
	}

	// The state every draw of the preview shares, bound again after the stage pass resets it.
	private void BindPreviewPass()
	{
		Context.RSSetState(_rasterizer);
		Context.OMSetDepthStencilState(_depthState);
		Context.OMSetBlendState(null);
		Context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
		Context.IASetInputLayout(_surfaceInstanceLayout);
		Context.VSSetShader(_materialVs);
		Context.VSSetConstantBuffer(0u, _instanceFrame);
		Context.VSSetConstantBuffer(2u, _partColor);
		Context.VSSetShaderResource(0u, _ballInstanceView);
		Context.PSSetConstantBuffer(0u, _instanceFrame);
		Context.PSSetConstantBuffer(1u, _lighting);
		Context.PSSetConstantBuffer(4u, _materialFrame);
		Context.PSSetShaderResource(3u, _previewLightView);
		Context.PSSetShaderResource(118u, _previewShadowView);
		Context.PSSetShaderResource(126u, _studioParamView);
		Context.PSSetSampler(0u, _materialSampler);
		Context.PSSetSampler(7u, _previewCompare);
		Context.IASetVertexBuffer(1u, _ballSlot, 4u);
		_boundMaterial = null;
	}

	private GpuMaterial GpuFor(SurfaceMaterial material)
	{
		if (!_gpuMaterials.TryGetValue(material.Key, out GpuMaterial? gpu))
		{
			gpu = _gpuMaterials[material.Key] = new GpuMaterial(material);
		}
		return gpu;
	}

	private void DrawPreviewDraws(PreviewModel model, SurfaceMaterial preview, bool transparent, ref int missing)
	{
		foreach (PreviewDraw d in model.Draws)
		{
			SurfaceMaterial material = d.Own ?? preview;
			bool holo = Holograms.Get(material) != null;
			if (material.Kind == SurfaceKind.Hidden && !holo)
			{
				continue;
			}
			// Glass, water, holograms and screens draw in the transparent pass over the opaque scene and the background.
			bool blended = Holograms.IsTransparent(material);
			if (blended != transparent)
			{
				continue;
			}
			Context.IASetVertexBuffer(0u, d.Vertices, 24u);
			Context.IASetVertexBuffer(2u, d.Uvs, 8u);
			Context.IASetIndexBuffer(d.Indices, Format.R32_UInt, 0u);
			if (transparent)
			{
				Context.OMSetBlendState(_premultiplied);
				Context.OMSetDepthStencilState(_transparentDepth);
			}
			GpuMaterial gpu = GpuFor(material);
			Context.PSSetShader(holo ? _hologramPs : TransparentScreens.Get(material) != null ? _screenPs : PixelShaderFor(material.Kind));
			_boundMaterial = null;
			BindMaterial(gpu);
			Context.DrawIndexedInstanced(d.IndexCount, 1u, 0u, 0, 0u);
			missing += gpu.Missing == 0 ? 0 : 1;
			if (transparent)
			{
				Context.OMSetBlendState(null);
				Context.OMSetDepthStencilState(_depthState);
			}
		}
	}

	// ---- the key light's depth map ----------------------------------------------------------------

	private void EnsurePreviewShadow()
	{
		if (_previewShadowTexture != null)
		{
			return;
		}
		_previewShadowTexture = Device.CreateTexture2D(new Texture2DDescription
		{
			Width = PreviewShadowSize,
			Height = PreviewShadowSize,
			MipLevels = 1u,
			ArraySize = 1u,
			Format = Format.R32_Typeless,
			SampleDescription = new SampleDescription(1u, 0u),
			Usage = ResourceUsage.Default,
			BindFlags = BindFlags.DepthStencil | BindFlags.ShaderResource,
		});
		_previewShadowTarget = Device.CreateDepthStencilView(_previewShadowTexture, new DepthStencilViewDescription
		{
			Format = Format.D32_Float,
			ViewDimension = DepthStencilViewDimension.Texture2D,
		});
		_previewShadowView = Device.CreateShaderResourceView(_previewShadowTexture, new ShaderResourceViewDescription
		{
			Format = Format.R32_Float,
			ViewDimension = ShaderResourceViewDimension.Texture2D,
			Texture2D = new Texture2DShaderResourceView { MostDetailedMip = 0u, MipLevels = 1u },
		});
		_previewCompare = Device.CreateSamplerState(new SamplerDescription
		{
			Filter = Filter.ComparisonMinMagLinearMipPoint,
			AddressU = TextureAddressMode.Clamp,
			AddressV = TextureAddressMode.Clamp,
			AddressW = TextureAddressMode.Clamp,
			ComparisonFunc = ComparisonFunction.LessEqual,
			MaxLOD = float.MaxValue,
		});
		_previewShadowRaster = Device.CreateRasterizerState(new RasterizerDescription
		{
			FillMode = FillMode.Solid,
			CullMode = CullMode.None,
			DepthClipEnable = true,
			DepthBias = 400,
			SlopeScaledDepthBias = 2.5f,
		});
		_previewShadowDepth = Device.CreateDepthStencilState(new DepthStencilDescription
		{
			DepthEnable = true,
			DepthWriteMask = DepthWriteMask.All,
			DepthFunc = ComparisonFunction.Less,
		});
		StudioLog.Info(PreviewPart, $"preview shadow map ready: {PreviewShadowSize} px");
	}

	// One depth-only pass of the shape from the key light; returns the map's view-projection.
	private Matrix4x4 DrawPreviewShadow(PreviewModel model, Vector3 toLight, SurfaceMaterial preview)
	{
		float back = model.Radius * 4f, half = model.Radius * 2.6f;
		Vector3 up = MathF.Abs(toLight.Y) > 0.99f ? Vector3.UnitZ : Vector3.UnitY;
		Matrix4x4 vp = Matrix4x4.CreateLookAtLeftHanded(model.Center + toLight * back, model.Center, up)
			* Matrix4x4.CreateOrthographicLeftHanded(half * 2f, half * 2f, 0.1f, back * 2f);
		Context.ClearState();
		Context.OMSetRenderTargets((ID3D11RenderTargetView?)null, _previewShadowTarget);
		Context.ClearDepthStencilView(_previewShadowTarget!, DepthStencilClearFlags.Depth, 1f, 0);
		Context.RSSetViewport(0f, 0f, PreviewShadowSize, PreviewShadowSize);
		Context.RSSetState(_previewShadowRaster);
		Context.OMSetDepthStencilState(_previewShadowDepth);
		Context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
		Context.IASetInputLayout(_surfaceInstanceLayout);
		Context.UpdateSubresource<InstanceFrame>(new InstanceFrame { ViewProjection = vp, Eye = default, Origin = default }, _instanceFrame);
		if ((object)_partColor == null)
		{
			_partColor = Device.CreateBuffer(16u, BindFlags.ConstantBuffer);
		}
		Context.VSSetShader(_materialVs);
		Context.PSSetShader(null);
		Context.VSSetConstantBuffer(0u, _instanceFrame);
		Context.VSSetConstantBuffer(2u, _partColor);
		Context.VSSetShaderResource(0u, _ballInstanceView);
		Context.IASetVertexBuffer(1u, _ballSlot, 4u);
		Mark(GpuMark.SunBegin);
		foreach (PreviewDraw d in model.Draws)
		{
			SurfaceMaterial own = d.Own ?? preview;
			if (own.Kind == SurfaceKind.Hidden || own.Transparent)
			{
				continue;
			}
			Context.IASetVertexBuffer(0u, d.Vertices, 24u);
			Context.IASetVertexBuffer(2u, d.Uvs, 8u);
			Context.IASetIndexBuffer(d.Indices, Format.R32_UInt, 0u);
			Context.DrawIndexedInstanced(d.IndexCount, 1u, 0u, 0, 0u);
		}
		Mark(GpuMark.SunEnd);
		return vp;
	}

	// The Studio values of a preview: only the rig and the shadow map are set, every other switch of the 3D view stays at zero.
	private void UploadPreviewParams(Matrix4x4 shadowVp, bool shadow, Vector3 fill, Vector3 fillColor, Vector3 rim, Vector3 rimColor)
	{
		if (_studioParamBuffer == null)
		{
			_studioParamBuffer = Device.CreateBuffer(new BufferDescription((uint)_studioParamValues.Length * 16u, BindFlags.ShaderResource, ResourceUsage.Dynamic, CpuAccessFlags.Write, ResourceOptionFlags.BufferStructured, 16u));
			_studioParamView = Device.CreateShaderResourceView(_studioParamBuffer);
		}
		Array.Clear(_studioParamValues);
		_studioParamValues[0] = new Vector4(1f, 1f, 1f, 0f);
		_studioParamValues[1] = new Vector4((float)(Stopwatch.GetElapsedTime(_startTicks).TotalSeconds % 3600.0), 1f, 1f, 1f);
		_studioParamValues[6] = new Vector4(shadowVp.M11, shadowVp.M12, shadowVp.M13, shadowVp.M14);
		_studioParamValues[7] = new Vector4(shadowVp.M21, shadowVp.M22, shadowVp.M23, shadowVp.M24);
		_studioParamValues[8] = new Vector4(shadowVp.M31, shadowVp.M32, shadowVp.M33, shadowVp.M34);
		_studioParamValues[9] = new Vector4(shadowVp.M41, shadowVp.M42, shadowVp.M43, shadowVp.M44);
		_studioParamValues[10] = new Vector4(0f, 0f, 0f, shadow ? 4f : 0f);
		_studioParamValues[14] = new Vector4(fill, 1f);
		_studioParamValues[15] = new Vector4(fillColor, 0f);
		_studioParamValues[16] = new Vector4(rim, 0f);
		_studioParamValues[17] = new Vector4(rimColor, 0f);
		MapCopy(_studioParamBuffer, MemoryMarshal.AsBytes(_studioParamValues.AsSpan()));
		// The 3D view's own upload compares against these: make it write again.
		_studioParamsUploaded = new Vector4(float.NaN);
	}

	private byte[]? _previewReadback;

	// The scene as RGBA bytes with straight alpha 255, for a caller that writes a file (the check route).
	internal (byte[] Rgba, int Width, int Height) CapturePreviewRgba()
	{
		(int width, int height) = CaptureSceneInto(ref _previewReadback);
		byte[] pixels = _previewReadback!;
		if (width == 0 || height == 0)
		{
			(pixels, width, height) = Capture(sceneOnly: true);
		}
		var rgba = new byte[width * height * 4];
		for (int i = 0; i < rgba.Length; i += 4)
		{
			rgba[i] = pixels[i + 2];
			rgba[i + 1] = pixels[i + 1];
			rgba[i + 2] = pixels[i];
			rgba[i + 3] = 255;
		}
		return (rgba, width, height);
	}

	internal static void WritePreviewPng(string path, byte[] rgba, int width, int height) => WritePng(path, rgba, width, height);
}
