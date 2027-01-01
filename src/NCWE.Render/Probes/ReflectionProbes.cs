// SPDX-License-Identifier: GPL-3.0-only
// The game's reflection probes in the game render.
// The game reflects its surroundings, where no ray tracing runs, from probes (worldReflectionProbeNode): a box placed
// in the sector, a priority, an edge fade, box projection, and a .envprobe (CReflectionProbeDataResource) holding a
// relightable capture, not a lit image: one texture blob of 12 slices of 128 x 128, one 32-bit word a texel, no mips,
// and faceDepth, six floats (each face's farthest surface depth below the sky's, in metres: probe 037 of the City Hall
// forecourt reads 70.0 and 296.5 where its down and up faces' deepest surface texels decode to 69.9 and 296.4).
// The words, as the game's relight pass reads them (m_reflectionProbeRelight, staticshader_final.cache 2.5, its DXIL):
// - slice f (0 to 5) is the colour of the face the pass calls f ^ 1, slice 6 + f its normal and depth.
// - colour word: bytes 0 to 2 the albedo, squared after / 255; bits 24-25 the metalness / 3 (F0 = lerp(0.04, albedo,
//   metalness)); bits 26-28 an emission level / 7, added by the pass as a colour from the albedo (not drawn: GameSurface); bits
//   29-31 the roughness / 7, clamped to 0.04 .. 1.
// - normal word: bytes 0 and 1 the normal's x and y, b / 127 - 1, in the face's own frame (x along the face's u, y
//   along its v up, z along its axis); z = sqrt(saturate(1 - x^2 - y^2)), negative when bit 16 is set; bits 17-18 the sky
//   share / 3 (3: sky, the pass pushes the point to 1000 m); bits 19-31 the depth, 2^(v x 0.001232922) - 1 metres along
//   the face's axis (planar, not radial), so 13 bits of a log scale up to about 1 096 m.
// - the faces look along -X, +X, -Y, +Y, -Z, +Z of the probe's frame (game axes, Z up), which turns with the node. Each
//   face's image axes are D3D's cube convention on those axes (u along +column, v along -row): -X: u +Z, v +Y; +X: u -Z,
//   v +Y; -Y: u +X, v +Z; +Y: u +X, v -Z; -Z: u -X, v +Y; +Z: u +X, v +Y. Found from the cube's seams (planar depth and
//   colour agree across all twelve edges only for this map) and inside each face from the normals (the surface normal
//   of the decoded points agrees with the stored one, median |cos| 0.97 to 0.99). The map is ProbeFaceMap (view_settings
//   debug.probe_faces), in Studio's notation: the axis the column runs along, then the row.
// The box: the node's transform scales a unit box from -1 to +1, like the light channel volumes (inferred).
// The capture point: the node's position plus its captureOffset turned with the node. Raycasts from that point agree
// with the decoded depth on four exterior probes of Heywood, three of them with a captureOffset of 15 m up, and no other
// height fits them. Some cubes were taken elsewhere than their node says (the City Hall forecourt's envprobe_037 about
// 40 m above its node, with no captureOffset): nothing in the node or its placement holds that height, so the game, which
// has only those, places the cube where the node says (inferred) and so does Studio. view_settings
// debug.probe_capture_offset moves every capture point to test such a cube.
// What Studio draws (the game with ray tracing off, and a closed room keeps its own lights' colour):
// - ReflectionProbeFeed reads the probe nodes of the resident sectors near the camera on FogFeed's read chain, and five
//   times a second keeps the MaxProbes boxes nearest the camera whose volume channels include LC_ChannelWorld (probes of
//   interiors only are left out: their room's light carries the reflection, AreaSpecular.cs). Inside a game
//   interior (InteriorFeed) no probe is used at all.
// - Each kept probe is decoded once (its 786 KB read, then dropped) and relit on the thread pool into a 64 x 64 cube in
//   view space: colour x (the sun, unless allInShadow, plus the sky's irradiance) by day, colour x the
//   night ambient in the lights-only view; sky texels take the sky colour x skyScale (none with hideSkyColor). With
//   ProbeGameRelight a surface texel follows the game's relight formula instead (GameSurface), and the node's simple fog
//   veils it by distance. One
//   probe is built at a time, again when the sun or the view's lighting changes. Its mips 1 to 5 are GGX-prefiltered on
//   the same thread (Prefilter, below). The cubes sit in one TextureCubeArray (t108, R16G16B16A16, MaxProbes x 6 faces,
//   6 mips: 2.6 MB); their boxes in t109.
// - The relit sun is shadowed through the probe's own depth (ProbeSunShadow): unshadowed, a facade in the shade of the
//   buildings around stood sunlit in the cube, and a glossy floor reflected it far brighter than the facade itself (City
//   Hall forecourt at noon, fixed exposure: the columns' red at display level about 30 in the scene, 170 in the cube).
//   Only surfaces the probe saw can shadow; the sky term keeps no occlusion. The game's relight reads its frame's sun
//   cascades at each texel's point instead, so the whole world shadows it: under a low sun (City Hall forecourt, 18:30)
//   Studio raycasts toward the sun from probe 037's texel points hit something for 97 % of its sun-facing texels, and
//   that visibility fed back through debug.probe_sun_mask brings the floor's streaks from 8.2 to 3.0 (game 4.4). So by
//   day each probe's texels take the world's sun visibility from a sun depth map drawn for that probe on the GPU
//   (ProbeWorldSun.cs, effects.probe_world_sun_shadow); the march stands in for texels it does not know and while
//   the mask is not back.
// - Shading (ProbeReflection): a pixel inside a box takes that probe's reflection, box-projected when the
//   node asks for it, along the game's dominant direction and at the game's mip for the roughness (both read in
//   m_shaderLightIntegrate's DXIL), faded by the node's edgeScale, highest priority first. A pixel of
//   an interior channel takes none. Where no probe covers it the sky reflection stays, dimmed by the light of the place (SkyMirror).
//   A probe covers what is mirrored by its own whole weight, also where the baked light silences its ambient.
// - Dimming (ProbeDimming), read in the same DXIL: the game multiplies each probe's sample by
//   saturate(luma(the pixel's GI diffuse) / luma(the probe's ambient cube at the normal) + bias), the bias
//   1 - reflectionDimming, at least the ambient's reflectionCompensation (DimmingBias). A probe relit brighter than the light the pixel itself gets is dimmed to it, so a shaded floor
//   does not mirror a sunlit facade at the probe's brightness. Studio's pixel ambient stands in for the game's GI: the
//   open sky's ambient cube (SkyCube, in the probe's unit) times the pixel's sky visibility, plus the GI bounce when on.
//   Studio's own sky term is not the integral of its sky colours, so it is not used for the ratio.
// Not done: relighting by the local lights, the emission of probes with ambient,
// the height fog of global probes, the game's neighbour modes.
// Switches: view_settings effects.reflection_probes, effects.reflection_strength, effects.probe_sun_shadows, effects.probe_dimming,
// effects.probe_game_relight, effects.probe_rough_ambient, effects.probe_world_sun_shadow; debug.probe_view draws the nearest
// probe's cube along the view instead of the shading (from the probe's centre it must match the scene).
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using NCWE.Core;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Quaternion = System.Numerics.Quaternion;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	public static bool ReflectionProbes { get; set; }

	// The probes' reflection, 1 = as relit (0 to 2).
	public static float ReflectionStrength { get; set; } = 1f;

	public static bool ProbeDebugView { get; set; }

	// debug.probe_dim_view: 1 draws the dimming factor of the first probe over each pixel in grey (white = not dimmed),
	// 2 the pixel's ambient, 3 that probe's ambient cube at the normal, both at half grey for the open sky's value.
	public static int ProbeDimView { get; set; }

	// The relit sun is shadowed through the probe's own depth (ProbeSunShadow in Relight). view_settings effects.probe_sun_shadows.
	public static bool ProbeSunShadows { get; set; } = true;

	// The game's reflection dimming (ProbeDimming in the shader): view_settings effects.probe_dimming. Off, every probe
	// takes a bias of 1 and the shader never computes the pixel's ambient.
	public static bool ProbeDimming { get; set; } = true;

	// The game's relight formula (GameSurface, the node's fog by distance): view_settings effects.probe_game_relight, off by
	// default. Off, a surface texel is its albedo times Studio's sun and sky. On, a probe without ambient keeps only its sunlit
	// surfaces, as in the game, but the game's lighting pass brings back light there by a step not read: at the City Hall
	// forecourt at noon its floor then reflects darker than the game's.
	public static bool ProbeGameRelight { get; set; }

	// Past mip 4 the game's lighting pass turns a probe's sample into its ambient cube along the same direction,
	// saturate((5 r (2 - r) - 4) 1.5) of it, the cube's ambient rows at the reflection direction weighed by its squared
	// components (m_shaderLightIntegrate's DXIL, the per-probe loop). view_settings effects.probe_rough_ambient, on by default.
	public static bool ProbeRoughAmbient { get; set; } = true;

	// Per face of the .envprobe (-X, +X, -Y, +Y, -Z, +Z): the axis its column runs along, then its row, each with a sign.
	public const string GameFaceMap = "z+y-,z-y-,x+z-,x+z+,x-y-,x+y-";

	public static string ProbeFaceMap { get; set; } = GameFaceMap;

	// debug.probe_sun_mask: a file of 64 bytes (the probe node's debug name, ASCII, zero padded) then one byte per .envprobe
	// texel (6 x 128 x 128, slice order): 1 sunlit, 0 in shadow, 255 unknown. It replaces the probe-depth sun shadow
	// (ProbeSunShadow) of that probe's texels, to test the relight with the world's sun visibility measured by scene raycasts
	// from each texel's surface point (the game's relight reads its frame's sun cascades there). "" clears it.
	public static string ProbeSunMask
	{
		get => _probeSunMaskPath;
		set
		{
			_probeSunMaskPath = value;
			_probeSunMask = null;
			if (value.Length == 0)
			{
				return;
			}
			try
			{
				if (value.StartsWith(@"\\", StringComparison.Ordinal) || value.StartsWith("//", StringComparison.Ordinal) || !System.IO.Path.IsPathFullyQualified(value))
				{
					StudioLog.Warn("reflections", $"probe sun mask {value}: rejected non-local or relative path");
					return;
				}
				const int expectedLength = 64 + 6 * ProbeSource * ProbeSource;
				var info = new System.IO.FileInfo(value);
				if (!info.Exists || info.Length != expectedLength)
				{
					StudioLog.Warn("reflections", $"probe sun mask {value}: {(info.Exists ? $"{info.Length} bytes" : "missing")}, {expectedLength} expected; not used");
					return;
				}
				byte[] raw = System.IO.File.ReadAllBytes(value);
				if (raw.Length != expectedLength)
				{
					StudioLog.Warn("reflections", $"probe sun mask {value}: {raw.Length} bytes, {expectedLength} expected; not used");
					return;
				}
				string name = System.Text.Encoding.ASCII.GetString(raw, 0, 64).TrimEnd('\0');
				_probeSunMask = (name, raw[64..]);
				StudioLog.Info("reflections", $"probe sun mask for {name} read from {value}");
			}
			catch (Exception ex)
			{
				StudioLog.Error("reflections", $"probe sun mask {value} not read", ex);
			}
		}
	}

	private static string _probeSunMaskPath = "";

	private static (string Name, byte[] Texels)? _probeSunMask;

	// debug.probe_capture_offset: metres (game axes) added to every probe's capture point, to test where a cube was taken.
	public static Vector3 ProbeCaptureShift { get; set; }

	private const int ProbeSize = 64;

	// Mips 0 to 5: the game's lighting pass reads its probes at mip 5 r (2 - r), r the roughness clamped to 0.04 .. 1, so
	// its chain ends at mip 5 (read in m_shaderLightIntegrate's DXIL, staticshader_final.cache 2.5).
	private const int ProbeMips = 6;

	[StructLayout(LayoutKind.Sequential)]
	private struct ProbeGpu
	{
		public Vector4 I0, I1, I2, Centre, Params;

		// The probe's ambient cube as Rec. 601 luma: Amb0 = (+X, -X, +Y, -Y), Amb1 = (+Z, -Z, dimming bias, 0). Sky0 and
		// Sky1: the same for the open sky alone, the unit the shader turns the pixel's ambient into (ProbeLocalAmbient).
		public Vector4 Amb0, Amb1, Sky0, Sky1;

		// The ambient cube in colour, +X, -X, +Y, -Y, +Z, -Z (rgb): what a rough surface reflects past mip 4 (ProbeRoughAmbient).
		public Vector4 C0, C1, C2, C3, C4, C5;
	}

	private ID3D11Texture2D? _probeCubes;

	private ID3D11ShaderResourceView? _probeView;

	private ID3D11Buffer? _probeBuffer;

	private ID3D11ShaderResourceView? _probeBufferView;

	private readonly ProbeGpu[] _probeGpu = new ProbeGpu[ReflectionProbeState.MaxProbes];

	// Per cube slot: the probe it holds (its data path and node), and the lighting it was relit for.
	private readonly string?[] _probeSlotProbe = new string?[ReflectionProbeState.MaxProbes];

	private readonly string?[] _probeSlotLight = new string?[ReflectionProbeState.MaxProbes];

	// Per cube slot: its ambient cube (AmbientCube), six rgb values, or null before its first build.
	private readonly float[]?[] _probeSlotAmbient = new float[]?[ReflectionProbeState.MaxProbes];

	// The open sky's ambient cube under the lighting of the last build (AmbientCube of SkyCube).
	private float[] _probeSkyAmbient = new float[18];

	private Task<(Half[][] Mips, float[] Ambient, float[] Sky)>? _probeBuild;

	private int _probeBuildSlot = -1;

	private string _probeBuildProbe = "", _probeBuildLight = "";

	private int _probeCount;

	private bool _probeBroken;

	public static int ProbesShown { get; private set; }

	public static int ProbesBuilt { get; private set; }

	public static double LastProbeBuildMs { get; private set; }

	public static double LastProbeGpuMs { get; private set; } = double.NaN;

	public static string ProbeNames { get; private set; } = "";

	// StudioParams[19] = (probes in t109, strength, mips, debug view).
	private void ProbeValues(Vector4[] values)
	{
		int count = ProbeDebugView ? _probeCount : (Interior ? 0 : _probeCount);
		values[19] = new Vector4(count, ReflectionStrength, ProbeMips, ProbeDebugView && _probeCount > 0 ? 1f : ProbeDimView > 0 ? 1f + ProbeDimView : 0f);
	}

	// After the lights' upload: the reflections' resources for this frame.
	private void PrepareReflections(CameraFrame frame)
	{
		_ssrFrameNow = frame;
		try
		{
			EnsureReflectSampler();
			Context.PSSetSampler(9u, _reflectSampler);
			Context.PSSetShaderResource(110u, _colourKept ? _ssrColorView : null);
			Context.PSSetShaderResource(111u, _depthKept ? _ssrDepthView : null);
			Context.PSSetShaderResource(112u, AmbientOcclusionValid ? _aoView : null);
		}
		catch (Exception ex)
		{
			_ssrBroken = true;
			StudioLog.Error("reflections", "screen reflection textures not bound: screen reflections off until Studio restarts", ex);
		}
		_probeCount = 0;
		ProbesShown = 0;
		if (!ReflectionProbes || _probeBroken || GameWorldOff || TransparentCapture)
		{
			return;
		}
		try
		{
			EnsureProbes();
			ReflectionProbeState.Chosen[] chosen = ReflectionProbeState.Current;
			string light = ProbeLightKey();
			FinishProbeBuild();
			// Slots: a chosen probe keeps its slot; the others take the slots no chosen probe holds.
			var wanted = chosen.Select(c => ProbeKey(c)).ToArray();
			int[] slotOf = wanted.Select(k => Array.IndexOf(_probeSlotProbe, k)).ToArray();
			for (int i = 0; i < chosen.Length; i++)
			{
				if (slotOf[i] < 0)
				{
					int free = Enumerable.Range(0, ReflectionProbeState.MaxProbes).FirstOrDefault(s => !slotOf.Contains(s) && s != _probeBuildSlot && !wanted.Contains(_probeSlotProbe[s]), -1);
					if (free >= 0)
					{
						_probeSlotProbe[free] = null;
						_probeSlotLight[free] = null;
						slotOf[i] = free;
					}
				}
			}
			// With the world's sun shadow (ProbeWorldSun.cs) a slot wants the lighting with its probe's mask. A probe not in
			// its slot yet is built at once with the depth march ("|m"); one already shown keeps its cube until its mask is back.
			// Off, nothing of it is computed and every slot wants the lighting alone.
			bool world = ProbeWorldSunShadow;
			bool[]? applies = world ? chosen.Select(c => WorldSunApplies(c)).ToArray() : null;
			string[]? wantedLight = world ? chosen.Select((c, i) => WantedLight(c, wanted[i], light, applies![i])).ToArray() : null;
			bool Stale(int i) => slotOf[i] >= 0 && (_probeSlotProbe[slotOf[i]] != wanted[i] || _probeSlotLight[slotOf[i]] != (wantedLight?[i] ?? light))
				&& ReflectionProbeState.DataOf(chosen[i].Probe.Data) != null;
			bool Waits(int i) => applies != null && applies[i] && wantedLight![i].EndsWith("|w?", StringComparison.Ordinal) && _probeSlotProbe[slotOf[i]] == wanted[i];
			ProbesStale = world ? Enumerable.Range(0, chosen.Length).Count(Stale) : 0;
			if (_probeBuild == null)
			{
				int next = Enumerable.Range(0, chosen.Length).FirstOrDefault(i => Stale(i) && !Waits(i), -1);
				if (next >= 0)
				{
					bool masked = applies != null && applies[next];
					var (ready, visibility) = masked ? MaskFor(wanted[next], light) : (false, null);
					StartProbeBuild(chosen[next], slotOf[next], wanted[next], masked && !ready ? light + "|m" : wantedLight?[next] ?? light, ready ? visibility : null);
				}
			}
			if (world)
			{
				UpdateProbeMasks(chosen, wanted, light);
			}
			else
			{
				ProbeMasksOff();
			}
			var shown = Enumerable.Range(0, chosen.Length)
				.Where(i => slotOf[i] >= 0 && _probeSlotProbe[slotOf[i]] == wanted[i])
				.OrderByDescending(i => chosen[i].Probe.Priority)
				.ToArray();
			for (int k = 0; k < shown.Length; k++)
			{
				_probeGpu[k] = ProbeToGpu(chosen[shown[k]], slotOf[shown[k]], frame.Origin);
			}
			_probeCount = shown.Length;
			ProbesShown = shown.Length;
			if (ProbeDebugView)
			{
				// The debug view draws the first probe: the one captured nearest the camera.
				Array.Sort(_probeGpu, 0, _probeCount, System.Collections.Generic.Comparer<ProbeGpu>.Create((x, y) => new Vector3(x.Centre.X, x.Centre.Y, x.Centre.Z).LengthSquared().CompareTo(new Vector3(y.Centre.X, y.Centre.Y, y.Centre.Z).LengthSquared())));
			}
			ProbeNames = string.Join("; ", shown.Select(i => FormattableString.Invariant($"{chosen[i].Probe.Name} p{chosen[i].Probe.Priority} {chosen[i].Distance:F0} m dim {chosen[i].Probe.ReflectionDimming:F2} at {chosen[i].Transform.Position.X:F1},{chosen[i].Transform.Position.Y:F1},{chosen[i].Transform.Position.Z:F1} box {chosen[i].Transform.Scale.X:F1},{chosen[i].Transform.Scale.Y:F1},{chosen[i].Transform.Scale.Z:F1} capture {chosen[i].Probe.CaptureOffset.X:F1},{chosen[i].Probe.CaptureOffset.Y:F1},{chosen[i].Probe.CaptureOffset.Z:F1} sky {chosen[i].Probe.SkyScale:F2}{(chosen[i].Probe.BoxProjection ? " boxproj" : "")}")));
			if (_probeCount > 0)
			{
				MapCopy(_probeBuffer!, MemoryMarshal.AsBytes(_probeGpu.AsSpan(0, _probeCount)));
			}
			Context.PSSetShaderResource(108u, _probeView);
			Context.PSSetShaderResource(109u, _probeBufferView);
		}
		catch (Exception ex)
		{
			_probeBroken = true;
			_probeCount = 0;
			StudioLog.Error("reflections", "reflection probes not prepared: probes off until Studio restarts", ex);
		}
	}

	private static string ProbeKey(ReflectionProbeState.Chosen c) => $"{c.Sector:x}#{c.Node}";

	// What a relit cube depends on: the view's lighting path, the sun and the sky's colours, the face map.
	private string ProbeLightKey()
	{
		Vector3 sun = SunLightDirection();
		Vector4 horizon = SkyHorizon(new Vector4(0.62f, 0.66f, 0.72f, 1f));
		return FormattableString.Invariant($"{(LightsOnly ? 1 : 0)}|{sun.X:F2},{sun.Y:F2},{sun.Z:F2}|{horizon.X:F2},{horizon.Y:F2},{horizon.Z:F2}|{ProbeFaceMap}|{(ProbeSunShadows ? 1 : 0)}|{(ProbeGameRelight ? 1 : 0)}|{ProbeSunMask}");
	}

	// How much of a mirrored probe or sky stays however dark the place: the ambient's reflectionCompensation (0.3 in the game's
	// master environment and its weathers). Without it, metal in a dim room goes black.
	internal const float ReflectionCompensation = 0.3f;

	// The game's bias for a probe: 1 - x clamped to max(reflectionCompensation, 0.01) .. 1, x a float of the probe's render proxy
	// (Cyberpunk2077.exe 2.5, the probe constants' fill at 0x14340cfc6 to 0x14340cfe4, row 1 w). That x is the node's
	// reflectionDimming is inferred from its name: the copy from node to proxy was not read. 1 when the dimming is off, which
	// leaves the reflection as relit.
	private static float DimmingBias(float dimming) => ProbeDimming ? Math.Clamp(1f - dimming, MathF.Max(ReflectionCompensation, 0.01f), 1f) : 1f;

	// An ambient cube (AmbientCube): the Rec. 601 luma of an axis, and an axis as rgb (zero before the probe's first build).
	private static float Luma(float[] rgb, int axis) => 0.299f * rgb[3 * axis] + 0.587f * rgb[3 * axis + 1] + 0.114f * rgb[3 * axis + 2];

	private static Vector4 Rgb(float[]? rgb, int axis) => rgb == null ? Vector4.Zero : new Vector4(rgb[3 * axis], rgb[3 * axis + 1], rgb[3 * axis + 2], 0f);

	private ProbeGpu ProbeToGpu(ReflectionProbeState.Chosen c, int slot, Vector3 origin)
	{
		float[]? ambient = _probeSlotAmbient[slot];
		Matrix4x4 m = Matrix4x4.CreateTranslation(origin) * c.InverseBoxView;
		Vector3 capture = c.Transform.Position + Vector3.Transform(c.Probe.CaptureOffset, c.Transform.Rotation) + ProbeCaptureShift;
		return new ProbeGpu
		{
			I0 = new Vector4(m.M11, m.M21, m.M31, m.M41),
			I1 = new Vector4(m.M12, m.M22, m.M32, m.M42),
			I2 = new Vector4(m.M13, m.M23, m.M33, m.M43),
			Centre = new Vector4(Coordinates.GameToView(capture) - origin, slot),
			Params = new Vector4(Math.Clamp(c.Probe.EdgeScale, 0f, 0.98f), c.Probe.BoxProjection ? 1f : 0f, c.Probe.Priority, ProbeRoughAmbient && ambient != null ? 1f : 0f),
			Amb0 = ambient is { } a ? new Vector4(Luma(a, 0), Luma(a, 1), Luma(a, 2), Luma(a, 3)) : Vector4.Zero,
			Amb1 = ambient is { } b ? new Vector4(Luma(b, 4), Luma(b, 5), DimmingBias(c.Probe.ReflectionDimming), 0f) : new Vector4(0f, 0f, 1f, 0f),
			Sky0 = new Vector4(Luma(_probeSkyAmbient, 0), Luma(_probeSkyAmbient, 1), Luma(_probeSkyAmbient, 2), Luma(_probeSkyAmbient, 3)),
			Sky1 = new Vector4(Luma(_probeSkyAmbient, 4), Luma(_probeSkyAmbient, 5), 0f, 0f),
			C0 = Rgb(ambient, 0),
			C1 = Rgb(ambient, 1),
			C2 = Rgb(ambient, 2),
			C3 = Rgb(ambient, 3),
			C4 = Rgb(ambient, 4),
			C5 = Rgb(ambient, 5),
		};
	}

	private void EnsureProbes()
	{
		if (_probeCubes != null)
		{
			return;
		}
		_probeCubes = Device.CreateTexture2D(new Texture2DDescription
		{
			Width = ProbeSize,
			Height = ProbeSize,
			MipLevels = ProbeMips,
			ArraySize = 6 * ReflectionProbeState.MaxProbes,
			Format = Format.R16G16B16A16_Float,
			SampleDescription = new SampleDescription(1u, 0u),
			Usage = ResourceUsage.Default,
			BindFlags = BindFlags.ShaderResource,
			MiscFlags = ResourceOptionFlags.TextureCube,
		});
		_probeView = Device.CreateShaderResourceView(_probeCubes, new ShaderResourceViewDescription
		{
			Format = Format.R16G16B16A16_Float,
			ViewDimension = Vortice.Direct3D.ShaderResourceViewDimension.TextureCubeArray,
			TextureCubeArray = new TextureCubeArrayShaderResourceView { MostDetailedMip = 0u, MipLevels = ProbeMips, First2DArrayFace = 0u, NumCubes = ReflectionProbeState.MaxProbes },
		});
		int stride = Marshal.SizeOf<ProbeGpu>();
		_probeBuffer = Device.CreateBuffer(new BufferDescription((uint)(ReflectionProbeState.MaxProbes * stride), BindFlags.ShaderResource, ResourceUsage.Dynamic, CpuAccessFlags.Write, ResourceOptionFlags.BufferStructured, (uint)stride));
		_probeBufferView = Device.CreateShaderResourceView(_probeBuffer);
		StudioLog.Info("reflections", $"reflection probe cubes ready: {ReflectionProbeState.MaxProbes} x 6 faces of {ProbeSize} px, {ProbeMips} mips");
	}

	// The relit faces of the probe and their prefiltered mips, built on the thread pool, uploaded into their slot.
	private void FinishProbeBuild()
	{
		if (_probeBuild is not { IsCompleted: true } build)
		{
			return;
		}
		_probeBuild = null;
		int slot = _probeBuildSlot;
		_probeBuildSlot = -1;
		if (build.IsFaulted)
		{
			StudioLog.Error("reflections", $"reflection probe {_probeBuildProbe} not relit", build.Exception?.GetBaseException() ?? new InvalidOperationException("no exception"));
			return;
		}
		(Half[][] mips, float[] ambient, float[] sky) = build.Result;
		_probeSlotAmbient[slot] = ambient;
		_probeSkyAmbient = sky;
		StudioLog.Debug("reflections", FormattableString.Invariant($"probe {_probeBuildProbe} ambient cube +X..-Z {string.Join(" ", ambient.Select(v => v.ToString("F4", System.Globalization.CultureInfo.InvariantCulture)))}; open sky {string.Join(" ", sky.Select(v => v.ToString("F4", System.Globalization.CultureInfo.InvariantCulture)))}"));
		Mark(GpuMark.ProbeBegin);
		for (int m = 0; m < ProbeMips; m++)
		{
			int size = ProbeSize >> m, face = size * size * 4;
			for (int f = 0; f < 6; f++)
			{
				uint subresource = (uint)((slot * 6 + f) * ProbeMips + m);
				Context.UpdateSubresource(new ReadOnlySpan<Half>(mips[m], f * face, face), _probeCubes!, subresource, (uint)(size * 8), 0u);
			}
		}
		Mark(GpuMark.ProbeEnd);
		_probeSlotProbe[slot] = _probeBuildProbe;
		_probeSlotLight[slot] = _probeBuildLight;
		ProbesBuilt++;
		Touch();
	}

	private void StartProbeBuild(ReflectionProbeState.Chosen c, int slot, string probe, string light, float[]? worldSun)
	{
		ReflectionProbeState.ProbeData data = ReflectionProbeState.DataOf(c.Probe.Data)!;
		var inputs = new ProbeLighting(LightsOnly, SunLightDirection(), SunColorNow(new Vector4(2.7f, 2.58f, 2.38f, 0f)),
			Lin(LightsOnly ? new Vector4(0.035f, 0.04f, 0.06f, 1f) : SkyHorizon(new Vector4(0.62f, 0.66f, 0.72f, 1f))),
			Lin(LightsOnly ? new Vector4(0.01f, 0.013f, 0.025f, 1f) : SkyZenith(new Vector4(0.2f, 0.31f, 0.47f, 1f))),
			Lin(LightsOnly ? new Vector4(0.02f, 0.02f, 0.025f, 1f) : SkyGround(new Vector4(0.2f, 0.19f, 0.19f, 1f))),
			AmbientSet ? AmbientColor * AmbientStrength : new Vector3(0.024f, 0.024f, 0.022f),
			c.Transform.Rotation, c.Probe.AllInShadow, c.Probe.HideSky ? 0f : c.Probe.SkyScale, ParseFaceMap(ProbeFaceMap),
			ProbeSunShadows, ProbeGameRelight, c.Probe.NoAmbient,
			ProbeGameRelight && !c.Probe.GlobalProbe && c.Probe.SimpleFog.W > 0f ? c.Probe.SimpleFog : Vector4.Zero,
			_probeSunMask is { } mask && mask.Name == c.Probe.Name ? mask.Texels : null, worldSun);
		_probeBuildSlot = slot;
		_probeBuildProbe = probe;
		_probeBuildLight = light;
		_probeBuild = Task.Run(() =>
		{
			long started = System.Diagnostics.Stopwatch.GetTimestamp();
			Half[] relit = Relight(data.Texels, inputs);
			Half[][] texels = Prefilter(relit);
			float[] ambient = AmbientCube(relit);
			float[] sky = AmbientCube(SkyCube(inputs));
			LastProbeBuildMs = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
			// A still view draws no frame by itself: one more frame uploads the cube.
			Touch();
			return (texels, ambient, sky);
		});
	}

	private static Vector3 Lin(Vector4 c) => new(MathF.Pow(c.X, 2.2f), MathF.Pow(c.Y, 2.2f), MathF.Pow(c.Z, 2.2f));

	// Game: the game's relight formula (ProbeGameRelight). NoAmbient: the node's ambientMode is eNO_AMBIENT_CONTRIBUTION.
	// Fog: the node's simple fog (colour, density per metre in w), zero when none applies. SunMask: the probe's measured sun
	// visibility per .envprobe texel (ProbeSunMask), or null. WorldSun: the world's sun visibility per relit texel, -1 where not
	// known (ProbeWorldSun.cs), or null.
	private readonly record struct ProbeLighting(bool Night, Vector3 Sun, Vector4 SunColor, Vector3 Horizon, Vector3 Zenith, Vector3 Ground, Vector3 Ambient,
		Quaternion Rotation, bool AllInShadow, float SkyScale, (int U, float Su, int V, float Sv)[] Faces, bool Shadows,
		bool Game, bool NoAmbient, Vector4 Fog, byte[]? SunMask, float[]? WorldSun);

	// "z+y-,..." into (u axis, sign, v axis, sign) per face; Studio's map when the text does not parse.
	private static (int, float, int, float)[] ParseFaceMap(string text)
	{
		static (int, float, int, float)? Face(string s) => s.Length == 4 && "xyz".Contains(s[0]) && "xyz".Contains(s[2]) && "+-".Contains(s[1]) && "+-".Contains(s[3])
			? ("xyz".IndexOf(s[0]), s[1] == '+' ? 1f : -1f, "xyz".IndexOf(s[2]), s[3] == '+' ? 1f : -1f) : null;
		var faces = text.Split(',').Select(s => Face(s.Trim())).ToArray();
		if (faces.Length == 6 && faces.All(f => f != null))
		{
			return faces.Select(f => f!.Value).ToArray();
		}
		StudioLog.Warn("reflections", $"probe face map \"{text}\" does not read as six faces like z+y-: the game's map is used");
		return ParseFaceMap(GameFaceMap);
	}

	// The decoded probe: per .envprobe texel its depth in metres along the face's axis (NaN for sky), its sky share
	// (0 to 1), its albedo (linear), its normal in the probe's frame, its metalness (0 to 1) and its roughness (0.04 to 1).
	private sealed record DecodedProbe(float[] Depth, float[] Sky, Vector3[] Albedo, Vector3[] Normal, float[] Metal, float[] Rough);

	private const float DepthLog2Step = 0.001232922077178955f;

	private static readonly Vector3[] FaceAxis = { -Vector3.UnitX, Vector3.UnitX, -Vector3.UnitY, Vector3.UnitY, -Vector3.UnitZ, Vector3.UnitZ };

	private static Vector3 Axis(int axis, float sign) => (axis == 0 ? Vector3.UnitX : axis == 1 ? Vector3.UnitY : Vector3.UnitZ) * sign;

	// The words of the 12 slices decoded as m_reflectionProbeRelight reads them (see the header). The normal goes from the
	// face's frame (u along +column, v along -row, z along the face's axis) into the probe's through the face map.
	private static DecodedProbe Decode(byte[] src, (int U, float Su, int V, float Sv)[] faces)
	{
		int n = 6 * ProbeSource * ProbeSource;
		var depth = new float[n];
		var sky = new float[n];
		var albedo = new Vector3[n];
		var normal = new Vector3[n];
		var metal = new float[n];
		var rough = new float[n];
		for (int f = 0; f < 6; f++)
		{
			Vector3 u = Axis(faces[f].U, faces[f].Su), up = -Axis(faces[f].V, faces[f].Sv), w = FaceAxis[f];
			for (int i = 0; i < ProbeSource * ProbeSource; i++)
			{
				int k = f * ProbeSource * ProbeSource + i;
				uint c = BitConverter.ToUInt32(src, k * 4), m = BitConverter.ToUInt32(src, (n + k) * 4);
				float x = (m & 255) / 127f - 1f, y = ((m >> 8) & 255) / 127f - 1f;
				float z = MathF.Sqrt(Math.Clamp(1f - x * x - y * y, 0f, 1f)) * ((m & 0x10000) != 0 ? -1f : 1f);
				Vector3 nProbe = x * u + y * up + z * w;
				normal[k] = nProbe.LengthSquared() > 1e-6f ? Vector3.Normalize(nProbe) : -w;
				sky[k] = ((m >> 17) & 3) / 3f;
				depth[k] = sky[k] >= 1f ? float.NaN : MathF.Pow(2f, (m >> 19) * DepthLog2Step) - 1f;
				float r = (c & 255) / 255f, g = ((c >> 8) & 255) / 255f, b = ((c >> 16) & 255) / 255f;
				albedo[k] = new Vector3(r * r, g * g, b * b);
				metal[k] = ((c >> 24) & 3) / 3f;
				rough[k] = Math.Clamp((c >> 29) / 7f, 0.04f, 1f);
			}
		}
		return new DecodedProbe(depth, sky, albedo, normal, metal, rough);
	}

	// The cube in view space (D3D's face order and orientation): per texel, the direction into the probe's frame, the
	// .envprobe texel it falls on, and that surface relit.
	private static Half[] Relight(byte[] src, ProbeLighting l)
	{
		var texels = new Half[6 * ProbeSize * ProbeSize * 4];
		Quaternion toProbe = Quaternion.Inverse(l.Rotation);
		bool shadowSun = !l.Night && !l.AllInShadow && l.Shadows;
		Vector3 sunProbe = Vector3.Transform(Coordinates.ViewToGame(l.Sun), toProbe);
		DecodedProbe d = Decode(src, l.Faces);
		for (int f = 0; f < 6; f++)
		{
			for (int y = 0; y < ProbeSize; y++)
			{
				for (int x = 0; x < ProbeSize; x++)
				{
					Vector3 view = CubeDirection(f, (2f * x + 1f) / ProbeSize - 1f, (2f * y + 1f) / ProbeSize - 1f);
					Vector3 local = Vector3.Transform(Coordinates.ViewToGame(view), toProbe);
					var (face, px, py, major) = ProbeTexel(local, l.Faces);
					int k = (face * ProbeSource + py) * ProbeSource + px;
					// The game's relight leaves the sky black in a box-projected local probe without ambient (ProbeGameRelight);
					// how its lighting pass fills that sky was not read, so the sky stays.
					Vector3 skyColour = Sky(view, l) * l.SkyScale, c = skyColour;
					if (d.Sky[k] < 1f)
					{
						Vector3 nProbe = d.Normal[k];
						Vector3 n = Coordinates.GameToView(Vector3.Transform(nProbe, l.Rotation));
						float lit = 1f;
						if (shadowSun && Vector3.Dot(nProbe, sunProbe) > 0f)
						{
							Vector3 p = local / major * d.Depth[k];
							float world = l.WorldSun?[(f * ProbeSize + y) * ProbeSize + x] ?? -1f;
							lit = world >= 0f ? world : l.SunMask is { } mask && mask[k] != 255 ? mask[k] : ProbeSunShadow(d, l, p + nProbe * 0.1f, sunProbe);
						}
						// A sky share between 0 and 1 (an edge texel) blends the surface into the sky, as the relight pass does.
						Vector3 surface = l.Game ? GameSurface(d.Albedo[k], d.Metal[k], d.Rough[k], n, -view, l, lit) : d.Albedo[k] * Irradiance(n, l, lit);
						c = Vector3.Lerp(surface, skyColour, d.Sky[k]);
					}
					if (l.Fog.W > 0f)
					{
						// The relight's fog by distance: the texel's distance from the capture point, 1 000 m for the sky.
						float distance = d.Sky[k] < 1f ? d.Depth[k] / major : 1000f;
						c = Vector3.Lerp(new Vector3(l.Fog.X, l.Fog.Y, l.Fog.Z), c, MathF.Exp(-l.Fog.W * distance));
					}
					int o = ((f * ProbeSize + y) * ProbeSize + x) * 4;
					texels[o] = (Half)c.X;
					texels[o + 1] = (Half)c.Y;
					texels[o + 2] = (Half)c.Z;
					texels[o + 3] = (Half)1f;
				}
			}
		}
		return texels;
	}

	// The relit cube's ambient cube, the six colours the game's lighting pass weighs by the squared normal: to dim a probe's
	// reflection (ProbeDimming, as luma) and, past mip 4, in place of the probe's sample (ProbeRoughAmbient). The game builds
	// them on the GPU and copies them into its probe constants (rows 257 + 6 slot, Cyberpunk2077.exe 2.5 0x14340d4c4, 0xc60
	// bytes at 0x1010) from a compute pass that draws 2 048 cosine-distributed directions per axis from the relit cube (mip
	// 2), weighs each by cos / pi and divides by the weights' sum: the radiance's mean weighted by cos^2 about the axis
	// (m_reflectionProbeNoSkySH's DXIL; a later pass blends the result over the previous frame's). Here the same mean over
	// every texel of the top mip, by solid angle. The order is +X, -X, +Y, -Y, +Z, -Z of the cube's own (view) axes, rgb.
	private static float[] AmbientCube(Half[] top)
	{
		var sums = new double[18];
		var weights = new double[6];
		Span<float> cos = stackalloc float[6];
		float texel = 2f / ProbeSize;
		for (int f = 0; f < 6; f++)
		{
			for (int y = 0; y < ProbeSize; y++)
			{
				for (int x = 0; x < ProbeSize; x++)
				{
					float s = (2f * x + 1f) / ProbeSize - 1f, t = (2f * y + 1f) / ProbeSize - 1f;
					Vector3 d = CubeDirection(f, s, t);
					int o = ((f * ProbeSize + y) * ProbeSize + x) * 4;
					double solid = texel * texel / MathF.Pow(1f + s * s + t * t, 1.5f);
					cos[0] = MathF.Max(d.X, 0f);
					cos[1] = MathF.Max(-d.X, 0f);
					cos[2] = MathF.Max(d.Y, 0f);
					cos[3] = MathF.Max(-d.Y, 0f);
					cos[4] = MathF.Max(d.Z, 0f);
					cos[5] = MathF.Max(-d.Z, 0f);
					for (int a = 0; a < 6; a++)
					{
						double w = solid * cos[a] * cos[a];
						weights[a] += w;
						sums[3 * a] += w * (float)top[o];
						sums[3 * a + 1] += w * (float)top[o + 1];
						sums[3 * a + 2] += w * (float)top[o + 2];
					}
				}
			}
		}
		return sums.Select((v, i) => (float)(v / Math.Max(weights[i / 3], 1e-12))).ToArray();
	}

	// The open sky alone as a cube (Sky, no probe surface, no skyScale): AmbientCube of it is what a pixel under a fully open
	// sky gets, in the probe's own unit.
	private static Half[] SkyCube(ProbeLighting l)
	{
		var texels = new Half[6 * ProbeSize * ProbeSize * 4];
		for (int f = 0; f < 6; f++)
		{
			for (int y = 0; y < ProbeSize; y++)
			{
				for (int x = 0; x < ProbeSize; x++)
				{
					Vector3 c = Sky(CubeDirection(f, (2f * x + 1f) / ProbeSize - 1f, (2f * y + 1f) / ProbeSize - 1f), l);
					int o = ((f * ProbeSize + y) * ProbeSize + x) * 4;
					texels[o] = (Half)c.X;
					texels[o + 1] = (Half)c.Y;
					texels[o + 2] = (Half)c.Z;
				}
			}
		}
		return texels;
	}

	// D3D's cube face order and orientation: the unit direction through (s, t), each from -1 to 1, of face f.
	private static Vector3 CubeDirection(int f, float s, float t) => Vector3.Normalize(f switch
	{
		0 => new Vector3(1f, -t, -s),
		1 => new Vector3(-1f, -t, s),
		2 => new Vector3(s, 1f, t),
		3 => new Vector3(s, -1f, -t),
		4 => new Vector3(s, -t, 1f),
		_ => new Vector3(-s, -t, -1f),
	});

	// The inverse of CubeDirection: the face a direction falls on and its (s, t).
	private static (int Face, float S, float T) CubeFace(Vector3 d)
	{
		Vector3 a = Vector3.Abs(d);
		if (a.X >= a.Y && a.X >= a.Z)
		{
			return d.X > 0 ? (0, -d.Z / a.X, -d.Y / a.X) : (1, d.Z / a.X, -d.Y / a.X);
		}
		if (a.Y >= a.Z)
		{
			return d.Y > 0 ? (2, d.X / a.Y, d.Z / a.Y) : (3, d.X / a.Y, -d.Z / a.Y);
		}
		return d.Z > 0 ? (4, d.X / a.Z, -d.Y / a.Z) : (5, -d.X / a.Z, -d.Y / a.Z);
	}

	// Mips 1 to 5 prefiltered like the game's m_reflectionProbePrefilterConvolution (read in its DXIL, staticshader_final.cache
	// 2.5): per output texel, a table of sample directions in the texel's tangent frame (the branchless frame of Duff et al.),
	// each read from the source cube at its own mip, weighted by its cosine to the texel's direction, the sum divided by the
	// weights. The table is the game's own, read in Cyberpunk2077.exe 2.5 (the function at 0x143404290, called per mip by
	// the convolution's dispatch at 0x1434053b0):
	// - mip m holds the GGX lobe of r = 1 - sqrt(1 - m / 5) (the inverse of the lighting's 5 r (2 - r)), alpha = r^2, the
	//   view along the normal;
	// - sample i takes the R2 sequence: phi = 2 pi frac(0.5 + 0.7548777 i), and frac(0.5 + 0.5698403 i) inverts the GGX
	//   distribution into cos^2 of the half vector;
	// - a sample is kept when its cosine to the normal is at least 0.0001. The game wants 8, 16, 32, 64 and 64 kept samples
	//   for mips 1 to 5: it draws that many, and draws one more each time until enough are kept;
	// - each sample's mip is max(0.5 log2(7822.784 / (n D / 4)) + 1, 0), n the samples drawn and D the GGX distribution at
	//   the half vector. 7822.784 is 6 x 128^2 / (4 pi): the mip counts in texels of a 128 px cube, the size the game relights
	//   its probes to. This cube is 64 px, so its level is the game's mip minus one, floored at 0.
	// The few samples of the low mips are each read at a coarse mip: that, not a wider lobe, is the game's soft gloss.
	// Faces are filtered apart: a sample near an edge reads the edge texel of its own face. The game filters into a dual
	// paraboloid of 256 px a hemisphere instead (not reproduced).
	private static readonly int[] PrefilterKept = { 8, 16, 32, 64, 64 };

	private static readonly (Vector3 L, float Lod)[][] PrefilterTables = Enumerable.Range(1, ProbeMips - 1).Select(PrefilterTable).ToArray();

	private static (Vector3 L, float Lod)[] PrefilterTable(int mip)
	{
		float r = 1f - MathF.Sqrt(1f - mip / (float)(ProbeMips - 1)), a2 = r * r * r * r;
		int kept = PrefilterKept[mip - 1];
		for (int drawn = kept; ; drawn++)
		{
			var table = new List<(Vector3 L, float Lod)>(kept);
			for (int i = 0; i < drawn; i++)
			{
				float u1 = Fraction(0.5f + i * 0.7548777f), u2 = Fraction(0.5f + i * 0.5698403f);
				float cos2 = (1f - u2) / (1f + (a2 - 1f) * u2);
				if (2f * cos2 < 1.0001f)
				{
					continue;
				}
				float cos = MathF.Sqrt(cos2), sin = MathF.Sqrt(1f - cos2), phi = 2f * MathF.PI * u1;
				float d = (a2 - 1f) * cos2 + 1f, ggx = a2 / (MathF.PI * d * d);
				float gameMip = MathF.Max(0.5f * MathF.Log2(7822.784f / (drawn * ggx * 0.25f)) + 1f, 0f);
				var l = new Vector3(2f * cos * sin * MathF.Cos(phi), 2f * cos * sin * MathF.Sin(phi), 2f * cos2 - 1f);
				table.Add((l, Math.Clamp(gameMip - 1f, 0f, ProbeMips)));
			}
			if (table.Count >= kept)
			{
				return table.ToArray();
			}
		}
	}

	private static float Fraction(float x) => x - MathF.Floor(x);

	// Mip 0 as relit, then mips 1 to 5 prefiltered from a box pyramid of it (64 down to 1 texel a face).
	private static Half[][] Prefilter(Half[] top)
	{
		int levels = BitOperations.Log2((uint)ProbeSize) + 1;
		var pyramid = new Vector3[levels][];
		pyramid[0] = Enumerable.Range(0, 6 * ProbeSize * ProbeSize).Select(i => new Vector3((float)top[i * 4], (float)top[i * 4 + 1], (float)top[i * 4 + 2])).ToArray();
		for (int k = 1; k < levels; k++)
		{
			int size = ProbeSize >> k, above = size * 2;
			Vector3[] up = pyramid[k - 1];
			pyramid[k] = Enumerable.Range(0, 6 * size * size).Select(i =>
			{
				int f = i / (size * size), y = i / size % size, x = i % size, o = (f * above + y * 2) * above + x * 2;
				return (up[o] + up[o + 1] + up[o + above] + up[o + above + 1]) * 0.25f;
			}).ToArray();
		}
		var mips = new Half[ProbeMips][];
		mips[0] = top;
		for (int m = 1; m < ProbeMips; m++)
		{
			int size = ProbeSize >> m;
			(Vector3 L, float Lod)[] table = PrefilterTables[m - 1];
			var texels = new Half[6 * size * size * 4];
			for (int i = 0; i < 6 * size * size; i++)
			{
				int f = i / (size * size), y = i / size % size, x = i % size;
				Vector3 n = CubeDirection(f, (2f * x + 1f) / size - 1f, (2f * y + 1f) / size - 1f);
				float sign = n.Z >= 0f ? 1f : -1f, a = -1f / (sign + n.Z), b = n.X * n.Y * a;
				var t = new Vector3(1f + sign * n.X * n.X * a, sign * b, -sign * n.X);
				var bt = new Vector3(b, sign + n.Y * n.Y * a, -n.Y);
				Vector3 sum = Vector3.Zero;
				float weight = 0f;
				foreach (var (l, lod) in table)
				{
					sum += SampleCube(pyramid, t * l.X + bt * l.Y + n * l.Z, lod) * l.Z;
					weight += l.Z;
				}
				Vector3 c = sum / MathF.Max(weight, 1e-6f);
				texels[i * 4] = (Half)c.X;
				texels[i * 4 + 1] = (Half)c.Y;
				texels[i * 4 + 2] = (Half)c.Z;
				texels[i * 4 + 3] = (Half)1f;
			}
			mips[m] = texels;
		}
		return mips;
	}

	// The pyramid read along a direction at a fractional level: bilinear within a face, linear between two levels.
	private static Vector3 SampleCube(Vector3[][] pyramid, Vector3 dir, float lod)
	{
		var (f, s, t) = CubeFace(dir);
		int k = Math.Min((int)lod, pyramid.Length - 1), k1 = Math.Min(k + 1, pyramid.Length - 1);
		Vector3 Level(int level)
		{
			int size = ProbeSize >> level;
			float x = Math.Clamp((s + 1f) * 0.5f * size - 0.5f, 0f, size - 1f), y = Math.Clamp((t + 1f) * 0.5f * size - 0.5f, 0f, size - 1f);
			int x0 = (int)x, y0 = (int)y, x1 = Math.Min(x0 + 1, size - 1), y1 = Math.Min(y0 + 1, size - 1), o = f * size * size;
			Vector3[] p = pyramid[level];
			Vector3 top = Vector3.Lerp(p[o + y0 * size + x0], p[o + y0 * size + x1], x - x0);
			Vector3 bottom = Vector3.Lerp(p[o + y1 * size + x0], p[o + y1 * size + x1], x - x0);
			return Vector3.Lerp(top, bottom, y - y0);
		}
		return k == k1 ? Level(k) : Vector3.Lerp(Level(k), Level(k1), lod - k);
	}

	// The .envprobe's faces are 128 texels wide.
	private const int ProbeSource = 128;

	// The .envprobe face and texel a direction of the probe's frame falls on, and the direction's major axis component.
	private static (int Face, int X, int Y, float Major) ProbeTexel(Vector3 local, (int U, float Su, int V, float Sv)[] faces)
	{
		Vector3 a = Vector3.Abs(local);
		int face = a.X >= a.Y && a.X >= a.Z ? (local.X < 0 ? 0 : 1) : a.Y >= a.Z ? (local.Y < 0 ? 2 : 3) : (local.Z < 0 ? 4 : 5);
		float major = MathF.Max(a.X, MathF.Max(a.Y, a.Z));
		var map = faces[face];
		float u = (map.Su * Component(local, map.U) / major + 1f) * 0.5f, v = (map.Sv * Component(local, map.V) / major + 1f) * 0.5f;
		return (face, Math.Clamp((int)(u * ProbeSource), 0, ProbeSource - 1), Math.Clamp((int)(v * ProbeSource), 0, ProbeSource - 1), major);
	}

	// Whether the sun reaches a probe surface at p (probe frame, metres from the capture point): steps toward the sun, each
	// tested against the probe's own depth like a shadow cube seen from the capture point. A step that lies behind the
	// surface the probe saw in its direction, within a thickness, is inside an occluder. Only what the probe saw can shadow.
	// Steps from 0.25 m, x1.35 each, out to about 75 m.
	private static float ProbeSunShadow(DecodedProbe d, ProbeLighting l, Vector3 p, Vector3 sun)
	{
		float step = 0.25f;
		for (int k = 0; k < 20; k++, step *= 1.35f)
		{
			Vector3 q = p + sun * step;
			var (face, px, py, major) = ProbeTexel(q, l.Faces);
			float seen = d.Depth[(face * ProbeSource + py) * ProbeSource + px];
			if (float.IsNaN(seen))
			{
				continue;
			}
			// The depth's 13-bit log step is 0.085 % of the depth: the margin covers a few of those and a texel's width.
			float margin = seen * 0.01f + 0.05f;
			if (major > seen + margin && major < seen + MathF.Max(2f, seen * 0.3f))
			{
				return 0f;
			}
		}
		return 1f;
	}

	private static float Component(Vector3 v, int axis) => axis == 0 ? v.X : axis == 1 ? v.Y : v.Z;

	// The light a surface of normal n (view space) gets: by night the ambient, by day the sun (times sunLit, its shadow
	// through the probe's depth) and the sky, as the material shader's day branch.
	private static Vector3 Irradiance(Vector3 n, ProbeLighting l, float sunLit)
	{
		if (l.Night)
		{
			return l.Ambient;
		}
		float sun = l.AllInShadow ? 0f : MathF.Max(Vector3.Dot(n, l.Sun), 0f) * sunLit;
		return new Vector3(l.SunColor.X, l.SunColor.Y, l.SunColor.Z) * (sun / MathF.PI) + SkyIrradiance(n, l);
	}

	private static Vector3 SkyIrradiance(Vector3 n, ProbeLighting l) => Vector3.Lerp(l.Ground * 0.8f, l.Zenith * 1.6f + l.Horizon * 0.6f, n.Y * 0.5f + 0.5f);

	// A surface texel as m_reflectionProbeRelight lights it (staticshader_final.cache 2.5, its DXIL; v toward the capture point):
	// - diffuse colour albedo x (1 - k metalness), F0 = lerp(0.04, albedo, metalness); k is a float of the render environment
	//   (its constants' row 15 x), not read: 1 here (inferred).
	// - the sun: colour x (diffuse colour x (1/pi - 0.1075 r) x FdL x FdV x NoL + F(VoH) x min(D x Vis x NoL, 100)) x the
	//   sun's visibility, with FdX = 1 + ((2 LoH^2 + 0.5) r - 1)(1 - NoX)^5, D GGX and Vis Smith height-correlated on
	//   alpha = r^2, F Schlick, NoV clamped to 1e-5. The game shadows it with its sun's cascades; Studio through the probe's
	//   depth (ProbeSunShadow). The pass scales the specular by a colour of its frame constants, taken as 1 here (inferred).
	// - the ambient: none when the node's ambientMode is eNO_AMBIENT_CONTRIBUTION (the pass's ambient scale is 0); else
	//   the game's ambient cube and sky specular, for which Studio's sky irradiance stands in.
	// The emission of bits 26-28 vanishes with the ambient scale (the pass clamps the scale to 1e-7), so these probes have
	// none; for the others it needs render environment values not read, and is not drawn. The local lights are not drawn.
	private static Vector3 GameSurface(Vector3 albedo, float metal, float rough, Vector3 n, Vector3 v, ProbeLighting l, float sunLit)
	{
		Vector3 diffuse = albedo * (1f - metal);
		Vector3 c = l.NoAmbient ? Vector3.Zero : diffuse * (l.Night ? l.Ambient : SkyIrradiance(n, l));
		float nol = Math.Clamp(Vector3.Dot(n, l.Sun), 0f, 1f);
		if (l.Night || l.AllInShadow || sunLit <= 0f || nol <= 0f)
		{
			return c;
		}
		Vector3 f0 = Vector3.Lerp(new Vector3(0.04f), albedo, metal);
		float nov = Math.Clamp(Vector3.Dot(n, v), 1e-5f, 1f);
		Vector3 h = Vector3.Normalize(l.Sun + v);
		float loh = Math.Clamp(Vector3.Dot(l.Sun, h), 0f, 1f), noh = Math.Clamp(Vector3.Dot(n, h), 0f, 1f), voh = Math.Clamp(Vector3.Dot(v, h), 0f, 1f);
		float a2 = rough * rough * rough * rough;
		float f90 = (2f * loh * loh + 0.5f) * rough - 1f;
		float fd = (1f / MathF.PI - 0.1075f * rough) * (1f + f90 * MathF.Pow(1f - nol, 5f)) * (1f + f90 * MathF.Pow(1f - nov, 5f));
		float den = noh * noh * (a2 - 1f) + 1f;
		float vis = 0.5f / (nol * MathF.Sqrt(nov * nov * (1f - a2) + a2) + nov * MathF.Sqrt(nol * nol * (1f - a2) + a2));
		float spec = MathF.Min(a2 / (MathF.PI * den * den) * vis * nol, 100f);
		Vector3 fresnel = f0 + (Vector3.One - f0) * MathF.Pow(1f - voh, 5f);
		return c + new Vector3(l.SunColor.X, l.SunColor.Y, l.SunColor.Z) * (diffuse * (fd * nol) + fresnel * spec) * sunLit;
	}

	private static Vector3 Sky(Vector3 dir, ProbeLighting l)
	{
		float up = dir.Y;
		return up >= 0 ? Vector3.Lerp(l.Horizon, l.Zenith, MathF.Pow(up, 0.55f)) : Vector3.Lerp(l.Horizon, l.Ground * 1.2f, Math.Clamp(-up * 3f, 0f, 1f));
	}
}
