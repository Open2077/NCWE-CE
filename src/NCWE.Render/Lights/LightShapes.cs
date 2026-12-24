// SPDX-License-Identifier: GPL-3.0-only
// What each lamp's node says of its shape and its falloff, for the shading (LampFunctions.cs): UploadPreviewLights stamps it in the
// order of the uploaded lights (t127, LightShapes[i] beside PreviewLights[i]).
// - a.xyz: half the capsule's axis, camera-space: capsuleLength along the node's local X, for an area light of shape ALS_Capsule.
//   a.w: sourceRadius.
// - b.x: 1 for LA_Linear; b.y: sceneSpecularScale / 100; b.z: 1 for a light with a node, 2 for an area light; b.w: sceneDiffuse.
// - c.y: the falloff under twice this runs out to 0.
// - d: the source's radius, the cone's softness, the bias of the surface's roughness, the most the falloff reaches (0: no limit).
// A light without a node (effect) has b.z = 0 and keeps Studio's point falloff. The light grid (LightGrid.cs) widens a capsule's
// sphere by its half-length. IES profiles are not drawn yet.
// Switch: view_settings effects.light_shapes (default on).
// - c.z, c.w: the light's flicker, stamped whatever the shapes switch:
//   c.z flickerStrength (0 to 1), c.w floor(flickerPeriod in ms) + a phase in [0, 1) from the light's
//   position, so lights flicker apart. The shading dims the light by a triangle wave, from 1 down to
//   1 - strength at half the period (the WolvenKit Blender add-on's animate_flicker); the game's
//   own curve is not documented. Off with the animations (AnimateMaterials).
using System;
using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using NCWE.Core;

namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	public static bool LightShapes { get; set; }

	// B4: each shadowed light's edge softness from its shadowSoftnessMode (five steps, ExtraSoft to
	// ExtraSharp, CGR:15039): the shading averages 8 cube taps on a ring of that many texels
	// (one tap for ExtraSharp). The texel counts are Studio's, chosen so Default stays close to
	// the former single 2x2-filtered tap; the engine's own kernel is not documented.
	// Switch: view_settings effects.shadow_softness (default on; off = Default for every light).
	public static bool ShadowSoftness { get; set; }

	private static float SoftnessTexels(string mode) => mode switch
	{
		"LSSM_ExtraSoft" => 4f,
		"LSSM_Soft" => 2.5f,
		"LSSM_Sharp" => 0.75f,
		"LSSM_ExtraSharp" => 0f,
		_ => 1.5f,
	};

	[StructLayout(LayoutKind.Sequential)]
	private struct LightShapeGpu
	{
		public Vector4 A;

		public Vector4 B;

		// x: shadow softness, the filter radius in shadow-map texels (B4).
		public Vector4 C;

		public Vector4 D;
	}

	private readonly LightShapeGpu[] _lightShapes = new LightShapeGpu[256];

	private ID3D11Buffer? _lightShapeBuffer;

	private ID3D11ShaderResourceView? _lightShapeView;

	private bool _lightShapesBroken;

	// For view_settings: capsules and linear lights stamped last frame.
	public static int LastCapsules { get; private set; }

	public static int LastLinearLights { get; private set; }

	private int _capsules, _linearLights;

	// Called for each preview light by UploadPreviewLights, i its index (absolute view space), once its colour is set.
	private void StampLightShape(int i, in PreviewLight light)
	{
		LightNodeState.LightNode? found = LightNodeState.AtView(light.Position);
		Vector4 flicker = Flicker(found, light.Position);
		if (!LightShapes || found is not { } node)
		{
			_lightShapes[i] = new LightShapeGpu { C = flicker };
			return;
		}
		bool area = node.Type == "LT_Area", capsule = area && node.AreaShape == "ALS_Capsule" && node.CapsuleLength > 0f;
		bool linear = node.Attenuation == "LA_Linear";
		_capsules += capsule ? 1 : 0;
		_linearLights += linear ? 1 : 0;
		float sum = light.Color.X + light.Color.Y + light.Color.Z;
		_lightShapes[i] = new LightShapeGpu
		{
			A = new Vector4(capsule ? node.AxisView * (node.CapsuleLength * 0.5f) : Vector3.Zero, node.SourceRadius),
			B = new Vector4(linear ? 1f : 0f, node.SceneSpecularScale / 100f, area ? 2f : 1f, node.SceneDiffuse ? 1f : 0f),
			C = new Vector4(ShadowSoftness ? SoftnessTexels(node.ShadowSoftnessMode) : 1.5f, sum > 0f ? 0.01f * CandelaColour / sum : 0f, flicker.Z, flicker.W),
			D = new Vector4(area ? node.SourceRadius : 0f, node.Softness, node.RoughnessBias / 127f, node.ClampAttenuation ? LampClamp : 0f),
		};
	}

	// An area light with spotCapsule set lights a cone, by its innerAngle and outerAngle (full angles), about its local +Y; without
	// the flag the angles are leftovers. A screen's stand-in (EmissiveLights) that shines from its front only is a cone of its whole
	// half-space, by the cosine. Called from UploadPreviewLights before the light's position becomes camera-relative.
	private static void AreaCone(ref PreviewLight light)
	{
		if (!LightShapes || LightNodeState.AtView(light.Position) is not { } node || node.Type != "LT_Area" || node.ForwardView == default)
		{
			return;
		}
		bool front = node is { Unit: LightNodeState.DirectUnit, AreaTwoSided: false };
		if (!front && !node.SpotCapsule)
		{
			return;
		}
		light.Spot = 1f;
		light.Direction = node.ForwardView;
		light.CosOuter = front ? 0f : MathF.Cos(node.OuterAngle * MathF.PI / 360f);
		light.CosInner = front ? 1f : MathF.Cos(MathF.Min(node.InnerAngle, node.OuterAngle) * MathF.PI / 360f);
	}

	// For view_settings: game lights that flicker, stamped last frame.
	public static int LastFlickering { get; private set; }

	// For view_settings: up to 6 flickering lights of the last frame, (game x, y, z, strength, period s).
	public static float[][] LastFlickerSamples { get; private set; } = Array.Empty<float[]>();

	private readonly System.Collections.Generic.List<float[]> _flickerSamples = new();

	private int _flickering;

	// (0, 0, strength, packed period and phase), or zero for a steady light.
	// Diagnostic (view_settings debug.flicker_all): every game light flickers at full strength, 1 s.
	public static bool FlickerAll { get; set; }

	private Vector4 Flicker(LightNodeState.LightNode? node, Vector3 absolute)
	{
		if (FlickerAll && node != null)
		{
			_flickering++;
			return new Vector4(0f, 0f, 1f, 1000f);
		}
		if (node == null || node.FlickerStrength <= 0f || node.FlickerPeriod <= 0f)
		{
			return default;
		}
		_flickering++;
		if (_flickerSamples.Count < 6)
		{
			Vector3 game = NCWE.Core.Coordinates.ViewToGame(absolute);
			_flickerSamples.Add(new[] { game.X, game.Y, game.Z, node.FlickerStrength, node.FlickerPeriod });
		}
		float phase = MathF.Abs(MathF.Sin(absolute.X * 12.9898f + absolute.Y * 78.233f + absolute.Z * 37.719f) * 43758.547f) % 1f;
		return new Vector4(0f, 0f, Math.Min(node.FlickerStrength, 1f), MathF.Floor(Math.Clamp(node.FlickerPeriod, 0.01f, 60f) * 1000f) + phase);
	}

	// Half-length of light i's capsule (0 for others): the light grid widens its sphere by it.
	private float CapsuleReach(int i) => new Vector3(_lightShapes[i].A.X, _lightShapes[i].A.Y, _lightShapes[i].A.Z).Length();

	// Called by UploadPreviewLights after its loop: the stamps to t127.
	private void UploadLightShapes()
	{
		if (_lightShapesBroken)
		{
			return;
		}
		try
		{
			if (_lightShapeBuffer == null)
			{
				_lightShapeBuffer = Device.CreateBuffer(new BufferDescription((uint)(_lightShapes.Length * Marshal.SizeOf<LightShapeGpu>()), BindFlags.ShaderResource, ResourceUsage.Dynamic, CpuAccessFlags.Write, ResourceOptionFlags.BufferStructured, (uint)Marshal.SizeOf<LightShapeGpu>()));
				_lightShapeView = Device.CreateShaderResourceView(_lightShapeBuffer);
			}
			MapCopy(_lightShapeBuffer, MemoryMarshal.AsBytes(_lightShapes.AsSpan(0, Math.Max(_previewCount, 1))));
			(LastCapsules, LastLinearLights, _capsules, _linearLights) = (_capsules, _linearLights, 0, 0);
			(LastFlickering, _flickering) = (_flickering, 0);
			LastFlickerSamples = _flickerSamples.ToArray();
			_flickerSamples.Clear();
		}
		catch (Exception ex)
		{
			_lightShapesBroken = true;
			StudioLog.Error("light-shapes", "light shapes not uploaded: lights keep Studio's point falloff", ex);
		}
	}
}
