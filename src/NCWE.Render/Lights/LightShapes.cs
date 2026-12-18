// SPDX-License-Identifier: GPL-3.0-only
// The game lights' shape and falloff (plan B3).
// Studio lights every pixel from the light's centre with window x 1 / (d^2 + 1): a point of fixed
// 1 m softness, whatever the light's type, area shape, source radius or attenuation law. For each
// preview light, UploadPreviewLights stamps here what its game node says, in the
// order of the uploaded lights (t127, LightShapes[i] beside PreviewLights[i]):
// - a.xyz: half the capsule's axis, camera-space, for an area light (LT_Area) of shape
//   ALS_Capsule: capsuleLength along the node's local X (hypothesis: the axis the Blender add-on
//   lays a capsule along, importers/entity/handlers/lights.py; no source gives the engine's).
//   The shading takes the vector to the nearest point of that segment instead of the centre.
// - a.w: sourceRadius; the falloff becomes window x 1 / (d^2 + r^2), r at least 5 cm, and for an area
//   light (LT_Area) with clampAttenuation at least LightMinRadius. Most game lights carry a source radius
//   of a few centimetres, so a lamp beside a wall or a sign burns it white within a metre; the game clamps
//   the attenuation of those that set the flag and shows no such burn. Fitted on two game captures, so a
//   calibration, not the game's formula: 2 m matches the City Hall seal at midnight (six clamped 1 m area
//   capsules of 3 000 to 5 000 lumens), and any floor on the other lights, even 3 % of their reach,
//   flattens the Arasaka jungle's lit bushes (view_settings effects.light_min_radius, 0.05 to 4 m).
// - b.x: 1 for LA_Linear, whose falloff is the window alone (the RED wiki: it drops "according to
//   the set radius", without inverse square); b.y: sceneSpecularScale / 100; b.z: 1 when set;
//   b.w: sceneDiffuse.
// A light without a game node (project, effect) has b.z = 0 and keeps Studio's shading. The light
// grid (LightGrid.cs) widens a capsule's sphere by its half-length. Spot softness, IES
// profiles and rectangles (areaRectSideA/B) are not drawn yet.
// Switch: view_settings effects.light_shapes (default on).
// - d.x: the source's own radius (AreaSpecular.cs).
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

		// x: shadow softness, the filter radius in shadow-map texels (B4). y: 1 for a one-sided area
		// light (LT_Area, areaTwoSided false): it emits on its front side only, with a cosine falloff
		// about the light's forward axis (Studio's Direction, local +Y: hypothesis, the spots' axis).
		public Vector4 C;

		// x: the source's physical radius (A.w may be raised by the clamp), for the area specular.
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

	// Called for each preview light by UploadPreviewLights, i its index (absolute view space).
	private void StampLightShape(int i, Vector3 absolute)
	{
		LightNodeState.LightNode? found = LightNodeState.AtView(absolute);
		Vector4 flicker = Flicker(found, absolute);
		if (!LightShapes || found is not { } node)
		{
			_lightShapes[i] = new LightShapeGpu { C = flicker };
			return;
		}
		bool capsule = node.Type == "LT_Area" && node.AreaShape == "ALS_Capsule" && node.CapsuleLength > 0f;
		bool linear = node.Attenuation == "LA_Linear";
		_capsules += capsule ? 1 : 0;
		_linearLights += linear ? 1 : 0;
		_lightShapes[i] = new LightShapeGpu
		{
			D = new Vector4(node.SourceRadius, 0f, 0f, 0f),
			A = new Vector4(capsule ? node.AxisView * (node.CapsuleLength * 0.5f) : Vector3.Zero, node.ClampAttenuation && node.Type == "LT_Area" ? MathF.Max(node.SourceRadius, LightMinRadius) : node.SourceRadius),
			B = new Vector4(linear ? 1f : 0f, node.SceneSpecularScale / 100f, 1f, node.SceneDiffuse ? 1f : 0f),
			C = new Vector4(ShadowSoftness ? SoftnessTexels(node.ShadowSoftnessMode) : 1.5f, node.Type == "LT_Area" && !node.AreaTwoSided ? 1f : 0f, flicker.Z, flicker.W),
		};
	}

	// An area light (LT_Area) with spotCapsule set lights a cone, by its innerAngle and outerAngle, about its
	// forward axis (local +Y, as Studio's spots and as the WolvenKit Blender add-on turns spot and area
	// lights). Without the flag the angles are leftovers and the light lights every side: the City Hall
	// seal's capsules carry 30/165 and 140/160 degrees with spotCapsule off, and coning them dimmed the
	// Arasaka jungle's lit bushes, which the game shows lit. The angles read as full cone angles like
	// Studio's (cos of angle x pi / 360). Called from UploadPreviewLights before the light's
	// position becomes camera-relative.
	// In the game render a clamped area light also takes AreaLightGain on its colour: at full strength the
	// City Hall seal and canopy capsules (3 000 to 5 000 lumens) burned white beside the game's capture,
	// while the same scale on every light dimmed the Arasaka jungle's lit bushes, lit by spots. Fitted on
	// those two captures, so a calibration, not the game's lumen conversion for area lights.
	private static void AreaCone(ref PreviewLight light)
	{
		if (!LightShapes || LightNodeState.AtView(light.Position) is not { } node || node.Type != "LT_Area")
		{
			return;
		}
		if (GameRender && node.ClampAttenuation)
		{
			light.Color *= AreaLightGain;
		}
		if (!node.SpotCapsule || node.OuterAngle >= 179f || node.ForwardView == default)
		{
			return;
		}
		light.Spot = 1f;
		light.Direction = node.ForwardView;
		light.CosOuter = MathF.Cos(node.OuterAngle * MathF.PI / 360f);
		light.CosInner = MathF.Cos(MathF.Min(node.InnerAngle, node.OuterAngle) * MathF.PI / 360f);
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
