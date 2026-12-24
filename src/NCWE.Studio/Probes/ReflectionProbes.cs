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
// times a second keeps the ReflectionProbeState.MaxProbes boxes nearest the camera whose volume channels include LC_ChannelWorld (probes of
//   interiors only are left out: their room's light carries the reflection, AreaSpecular.cs). Inside a game
//   interior (InteriorFeed) no probe is used at all.
// - Each kept probe is decoded once (its 786 KB read, then dropped) and relit on the thread pool into a 64 x 64 cube in
//   view space: colour x (the sun, unless allInShadow, plus the sky's irradiance) by day, colour x the
//   night ambient in the lights-only view; sky texels take the sky colour x skyScale (none with hideSkyColor). With
//   ProbeGameRelight a surface texel follows the game's relight formula instead (GameSurface), and the node's simple fog
//   veils it by distance. One
//   probe is built at a time, again when the sun or the view's lighting changes. Its mips 1 to 5 are GGX-prefiltered on
// the same thread (Prefilter, below). The cubes sit in one TextureCubeArray (t108, R16G16B16A16, ReflectionProbeState.MaxProbes x 6 faces,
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
//   an interior channel takes none. Where no probe covers it the sky reflection stays.
// - Dimming (ProbeDimming), read in the same DXIL: the game multiplies each probe's sample by
//   saturate(luma(the pixel's GI diffuse) / luma(the probe's ambient cube at the normal) + bias), the bias
//   1 - reflectionDimming, no lower than the environment's reflectionCompensation (DimmingBias). A probe relit brighter than the light the pixel itself gets is dimmed to it, so a shaded floor
//   does not mirror a sunlit facade at the probe's brightness. Studio's pixel ambient stands in for the game's GI: the
//   open sky's ambient cube (SkyCube, in the probe's unit) times the pixel's sky visibility, plus the GI bounce when on.
//   Studio's own sky term is not the integral of its sky colours, so it is not used for the ratio.
// Not done: relighting by the local lights, the game's ambient cube and sky specular, the emission of probes with ambient,
// the height fog of global probes, the sky's occlusion, the game's neighbour modes.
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
using WolvenKit.RED4.Archive.CR2W;
using WolvenKit.RED4.Types;
using Quaternion = System.Numerics.Quaternion;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;
using NCWE.Render;
using NCWE.Formats;

namespace NCWE.Studio;

public static partial class ReflectionProbeFeed
{
	private const string Part = "reflections";

	private const string NodeType = "worldReflectionProbeNode";

	private const ulong WorldChannel = 256;

	// Probe boxes whose edge lies within this distance of the camera are candidates.
	private const float Reach = 150f;

	private readonly record struct Placement(int Node, string Id, PlacementTransform Transform, Matrix4x4 InverseBoxView, Matrix4x4 InverseGame);

	private static readonly ConditionalWeakTable<SectorSnapshot, Placement[]> Placements = new();

	private static readonly ConcurrentDictionary<(ulong Sector, int Node), ReflectionProbeState.ProbeNode?> Nodes = new();

	private static readonly ConcurrentDictionary<ulong, bool> Requested = new();

	internal static int _testing;

	public static int KnownProbes => Nodes.Count;

	// A probe node's values when read (GameVolumes.cs label data).
	internal static ReflectionProbeState.ProbeNode? TryNode(ulong sector, int node) => Nodes.TryGetValue((sector, node), out ReflectionProbeState.ProbeNode? p) ? p : null;

	public static int Skipped { get; private set; }

	// From FogFeed.Update (five times a second, UI thread): one test at a time on the thread pool.
	internal static void Update(EditorDocument document, object? index, Vector3 eye)
	{
		if (!D3DRenderer.ReflectionProbes || Interlocked.CompareExchange(ref _testing, 1, 0) != 0)
		{
			return;
		}
		SectorSnapshot[] resident = document.ResidentSectors.Values.ToArray();
		Task.Run(() =>
		{
			try
			{
				ReflectionProbeState.Chosen[] chosen = Choose(resident, index, eye);
				if (!chosen.AsSpan().SequenceEqual(Volatile.Read(ref ReflectionProbeState._chosen)))
				{
					Volatile.Write(ref ReflectionProbeState._chosen, chosen);
					D3DRenderer.Touch();
				}
			}
			catch (Exception ex)
			{
				StudioLog.Error(Part, "reflection probe choice failed", ex);
			}
			finally
			{
				Volatile.Write(ref _testing, 0);
			}
		});
	}

	private static ReflectionProbeState.Chosen[] Choose(SectorSnapshot[] resident, object? index, Vector3 eye)
	{
		var near = resident
			.SelectMany(sector => PlacementsOf(sector).Select(p => (sector.Resource, p)))
			.Select(e => (e.Resource, e.p, Distance: BoxDistance(e.p, eye)))
			.Where(e => e.Distance <= Reach)
			.ToArray();
		Array.ForEach(near.Where(e => !Requested.ContainsKey(e.Resource.Hash)).Select(e => e.Resource).DistinctBy(r => r.Hash).ToArray(), r => Load(index, r));
		var usable = near
			.Select(e => (e.Resource, e.p, e.Distance, Node: Nodes.TryGetValue((e.Resource.Hash, e.p.Node), out ReflectionProbeState.ProbeNode? n) ? n : null))
			.Where(e => e.Node != null && e.Node.Data.Length > 0)
			.ToArray();
		var world = usable.Where(e => e.Node!.VolumeChannels == 0 || (e.Node.VolumeChannels & WorldChannel) != 0).ToArray();
		Skipped = usable.Length - world.Length;
		ReflectionProbeState.Chosen[] chosen = world
			.OrderBy(e => e.Distance)
			.ThenByDescending(e => e.Node!.Priority)
			.Take(ReflectionProbeState.MaxProbes)
			.Select(e => new ReflectionProbeState.Chosen(e.Resource.Hash, e.p.Node, e.Node!, e.p.Transform, e.p.InverseBoxView, e.Distance))
			.ToArray();
		Array.ForEach(chosen, c => LoadData(index, c.Probe.Data));
		return chosen;
	}

	// The camera's distance to the probe's box (0 inside), in metres along the box's own axes.
	private static float BoxDistance(Placement p, Vector3 eye)
	{
		Vector3 local = Vector3.Transform(eye, p.InverseGame);
		Vector3 outside = Vector3.Max(Vector3.Abs(local) - Vector3.One, Vector3.Zero) * Vector3.Abs(p.Transform.Scale);
		return outside.Length();
	}

	internal static void IndexSector(SectorSnapshot sector) => PlacementsOf(sector);

	private static Placement[] PlacementsOf(SectorSnapshot sector)
	{
		return Placements.GetValue(sector, s => s.Placements
			.Where(p => p.Source.NodeType == NodeType)
			.Select(p =>
			{
				Matrix4x4.Invert(p.Transform.BoxViewMatrix, out Matrix4x4 inverseBoxView);
				Matrix4x4.Invert(p.Transform.GameMatrix, out Matrix4x4 inverseGame);
				return new Placement(p.Source.NodeIndex, p.Id, p.Transform, inverseBoxView, inverseGame);
			})
			.ToArray());
	}

	private static void Load(object? index, ResourceIdentity sector)
	{
		if (index == null || !Requested.TryAdd(sector.Hash, true))
		{
			return;
		}
		FogFeed.QueueRead(() =>
		{
			if (Read(index, sector.Path) is not byte[] bytes)
			{
				StudioLog.Warn(Part, $"{sector.Path}: not in the archives");
				return;
			}
			using var input = new System.IO.MemoryStream(bytes);
			using var reader = new WolvenKit.RED4.Archive.IO.CR2WReader(input);
			reader.ParsingError += SectorReading.Tolerate;
			if (reader.ReadFile(out CR2WFile? file) != WolvenKit.RED4.Archive.IO.EFileReadErrorCodes.NoError || file?.RootChunk is not worldStreamingSector streaming)
			{
				StudioLog.Warn(Part, $"{sector.Path}: not readable as a streaming sector");
				return;
			}
			int read = 0;
			for (int i = 0; i < streaming.Nodes.Count; i++)
			{
				if (streaming.Nodes[i].Chunk is worldReflectionProbeNode node)
				{
					Nodes[(sector.Hash, i)] = ToProbe(node);
					read++;
				}
			}
			if (read > 0)
			{
				StudioLog.Debug(Part, $"{sector.Path}: {read} reflection probe(s) read");
				FogFeed.FeedChanged();
			}
		}, $"{sector.Path}: reflection probes not read");
	}

	private static ReflectionProbeState.ProbeNode ToProbe(worldReflectionProbeNode n)
	{
		Vector3 edge = new((float)n.EdgeScale.X, (float)n.EdgeScale.Y, (float)n.EdgeScale.Z);
		Enums.rendLightChannel volume = n.VolumeChannels, lamps = n.LightChannels;
		Enums.envUtilsReflectionProbeAmbientContributionMode ambient = n.AmbientMode;
		HDRColor fog = n.SimpleFogColor;
		float alpha = (float)fog.Alpha;
		return new ReflectionProbeState.ProbeNode(n.ProbeDataRef.DepotPath.GetResolvedText() ?? "", (bool)n.BoxProjection, (edge.X + edge.Y + edge.Z) / 3f,
			(byte)n.Priority, new Vector3((float)n.CaptureOffset.X, (float)n.CaptureOffset.Y, (float)n.CaptureOffset.Z),
			(float)n.SkyScale, (bool)n.HideSkyColor, (bool)n.AllInShadow, Convert.ToUInt64(volume), n.DebugName.GetResolvedText() ?? "", (float)n.ReflectionDimming,
			ambient == Enums.envUtilsReflectionProbeAmbientContributionMode.eNO_AMBIENT_CONTRIBUTION, (bool)n.GlobalProbe,
			new Vector4((float)fog.Red * alpha, (float)fog.Green * alpha, (float)fog.Blue * alpha, (float)n.SimpleFogDensity), edge, ReflectionProbeSettings.AmbientModes.IndexOf(ambient.ToString()), (uint)lamps);
	}

	private static void LoadData(object? index, string path)
	{
		if (index == null || ReflectionProbeState.Data.ContainsKey(path))
		{
			return;
		}
		ReflectionProbeState.Data[path] = null;
		FogFeed.QueueRead(() =>
		{
			if (Read(index, path) is not byte[] bytes)
			{
				StudioLog.Warn(Part, $"{path}: not in the archives");
				return;
			}
			using var input = new System.IO.MemoryStream(bytes);
			using var reader = new WolvenKit.RED4.Archive.IO.CR2WReader(input);
			reader.ParsingError += SectorReading.Tolerate;
			if (reader.ReadFile(out CR2WFile? file) != WolvenKit.RED4.Archive.IO.EFileReadErrorCodes.NoError || file?.RootChunk is not CReflectionProbeDataResource probe
				|| probe.TextureData?.RenderResourceBlobPC?.GetValue() is not rendRenderTextureBlobPC blob)
			{
				StudioLog.Warn(Part, $"{path}: not readable as a reflection probe");
				return;
			}
			var size = blob.Header.SizeInfo;
			var info = blob.Header.TextureInfo;
			byte[] texels = blob.TextureData.Buffer.GetBytes();
			if ((ushort)size.Width != 128 || (ushort)size.Height != 128 || (ushort)info.SliceCount != 12 || texels.Length != 12 * 128 * 128 * 4)
			{
				StudioLog.Warn(Part, $"{path}: a probe of {(ushort)size.Width} x {(ushort)size.Height} x {(ushort)info.SliceCount} slices, {texels.Length} bytes: not the layout read so far, not used");
				return;
			}
			float[] faceDepth = probe.FaceDepth.Select(v => (float)v).ToArray();
			ReflectionProbeState.Data[path] = new ReflectionProbeState.ProbeData(texels, faceDepth.Length == 6 ? faceDepth : Array.Empty<float>());
			// Keep the decoded probes of the last few choices only.
			if (ReflectionProbeState.Data.Count > 48)
			{
				var keep = ReflectionProbeState.Current.Select(c => c.Probe.Data).Concat(ProbeCoverageState.Probes.Select(p => p.Light?.Capture ?? "")).ToHashSet(StringComparer.OrdinalIgnoreCase);
				Array.ForEach(ReflectionProbeState.Data.Keys.Where(k => !keep.Contains(k)).ToArray(), k => ReflectionProbeState.Data.TryRemove(k, out _));
			}
			D3DRenderer.Touch();
		}, $"{path}: reflection probe not read");
	}

	private static byte[]? Read(object index, string path)
	{
		return ((GameArchiveIndex)index).ReadBytes(path) as byte[];
	}
}
