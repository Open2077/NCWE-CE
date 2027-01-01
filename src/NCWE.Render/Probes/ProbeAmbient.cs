// SPDX-License-Identifier: GPL-3.0-only
// The reflection probes' ambient light in the material shading, on each surface by where it stands and whatever the camera is in.
// - Which probes: those of the coverage view (ProbeCoverageState: the game's with the project's edits, and the project's), up to 32.
// - What each gives: six colours, one for each way a surface can face (ProbeAmbient.Light in NCWE.Core, where the evidence is),
//   made from its .envprobe on the thread pool: the sun, the lamps uploaded to the view, the sky, and their bounces.
//   They are made again when the probe is moved or its capture, lamps or light change. The sky's part is kept apart, so
//   the sky scale and the box, edge, priority, mode and channels take effect on the next frame.
// - In the shader (ProbeAmbient in MaterialRendering.cs): the game's mix (ProbeMix) of those colours at the surface's normal.
//   It takes the place of the sky, the night ambient and the GI as far as the probes cover the surface; the rest keeps them.
//   The same colours along the reflected direction take the place of the sky's reflection, where no reflection probe's cube
//   or screen reflection is drawn: a rough surface gets what the game gives it, a glossy one a blurred stand-in.
// - The game's fog (ProbeAir): inside a probe's box the air is lit by the mean of its six colours, as m_volumetricFogLighting does in
//   the version without the baked GI (staticshader_final.cache, 2.5: the boxes a twentieth larger, the same edges and priorities);
//   what no probe covers keeps the sky's colour. The game marches the air in cells; here each box counts by the share of the
//   ray inside it, which is the same for an even fog. Left aside: the pass also asks a flag of the probe that was not read.
// - The sky is the hour's, the horizon's colour going on below it (ProbeAmbient.SkyAt) down to the face of the sky's cube the
//   game leaves black (SkyDrawn), without the game's clouds.
//   The camera standing in a game interior turns the view's own sky off, not the probes': a room then
//   looks the same from inside and from the street. At night, with the world light off or in the night preview, it is the
//   view's night ambient.
// Limits: the lamps are the 256 nearest the camera, without shadow (as in the game's relight) and without flicker; the sun is
// shadowed by what the capture saw; screens and signs do not light the probes (the captures' emission is not decoded);
// that the ambient occlusion cuts this light as it cuts the rest is this editor's choice, not read in the game.
// Each pixel visits only the probes whose box is drawn over it (ProbeTiles): a mask for each tile of the view, made every frame.
// Switch: view_settings probe_ambient, off by default. Off, one uniform branch in the shader and nothing else.
// GPU time: the light is added inside the material shading, so it has no pass to time: view_settings probe_ambient_cost draws
// the still view without and with it and compares the scene's time.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using NCWE.Core;
using Vortice.Direct3D11;

namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	[StructLayout(LayoutKind.Sequential)]
	private struct AmbientProbeGpu
	{
		// Falloff.W: the priority. Extra: the volume channels, the number of probes, the ambient mode, 1 when any probe
		// yields to the baked GI (the last two of the first probe count for all).
		public Vector4 I0, I1, I2, Falloff, Extra;

		// +X, -X, +Y, -Y, +Z, -Z (rgb): the light on a surface facing that way, and what is seen looking that way. A0.W: how much
		// of its reflection stays however dark the place (DimmingBias).
		public Vector4 A0, A1, A2, A3, A4, A5, M0, M1, M2, M3, M4, M5;

		// The mean of the first six, what the air takes.
		public Vector4 Air;
	}

	// What the probes' colours depend on, the view's side of it. Unit: what the sky and the sun are multiplied by.
	private readonly record struct AmbientSky(bool Dark, Vector3 SunDirection, Vector3 Sun, Vector3 Horizon, Vector3 Zenith, Vector3 Ground, Vector3 Night, float NightMirror, float Unit, string Faces);

	private readonly record struct AmbientKey(ProbeLight Light, Vector3 Position, Quaternion Rotation, AmbientSky Sky, ulong Lamps);

	private sealed record AmbientJob(string Id, AmbientKey Key, ReflectionProbeState.ProbeData Data, ProbeLamp[] Lamps);

	private static bool _probeAmbient;

	// view_settings probe_ambient.
	public static bool ProbeAmbientLight
	{
		get => _probeAmbient;
		set
		{
			if (_probeAmbient != value)
			{
				_probeAmbient = value;
				Touch();
			}
		}
	}

	private readonly ProbeLamp[] _ambientLamps = new ProbeLamp[MaximumPreviewLights];

	private readonly ulong[] _ambientLampHash = new ulong[MaximumPreviewLights];

	private readonly Dictionary<string, (AmbientKey Key, ProbeColors Colors)> _ambientBuilt = new(StringComparer.Ordinal);

	// Each capture in patches, and how far its farthest surface is, -1 when it saw nothing but sky.
	private static readonly ConcurrentDictionary<string, (ProbeSurfel[] Patches, float Far)> AmbientSurfels = new(StringComparer.OrdinalIgnoreCase);

	private readonly AmbientProbeGpu[] _ambientScratch = new AmbientProbeGpu[ProbeMix.MaxProbes];

	// After the probes in the same buffer: the view's clip x, y and w and one spare (ProbeTiles.Across x Down masks follow).
	private const int AmbientViewUints = 16;

	private readonly uint[] _ambientTiles = new uint[AmbientViewUints + ProbeTiles.Across * ProbeTiles.Down];

	// Both together, as they are uploaded.
	private readonly byte[] _ambientBytes = new byte[ProbeMix.MaxProbes * Marshal.SizeOf<AmbientProbeGpu>() + (AmbientViewUints + ProbeTiles.Across * ProbeTiles.Down) * sizeof(uint)];

	private Task<(string Id, AmbientKey Key, ProbeColors Colors)[]>? _ambientBuild;

	private ID3D11Buffer? _ambientBuffer;

	private ID3D11ShaderResourceView? _ambientView;

	private bool _ambientBroken;

	// For view_settings: the probes lighting the view, those whose capture is not read or relit yet, the last relight.
	public static int AmbientProbesShown { get; private set; }

	public static int AmbientProbesWaiting { get; private set; }

	public static double LastAmbientBuildMs { get; private set; }

	private static IReadOnlyDictionary<string, ProbeColors> _ambientShown = new Dictionary<string, ProbeColors>();

	// The six colours of a probe of the last drawn frame, null while they are not made.
	public static ProbeColors? AmbientColorsOf(string id) => System.Threading.Volatile.Read(ref _ambientShown).GetValueOrDefault(id);

	// StudioParams[13].y: whether the material shading asks the probes.
	private float ProbeAmbientValue => ProbeAmbientLight && !_ambientBroken && !GameWorldOff && !TransparentCapture && AmbientCostOn ? 1f : 0f;

	// From UploadPreviewLights, for each light once its colour, units, day switch, cone and shape are set.
	private void KeepProbeLamp(int i, in PreviewLight light)
	{
		if (!ProbeAmbientLight || (uint)i >= MaximumPreviewLights)
		{
			return;
		}
		LightNodeState.LightNode? node = LightNodeState.AtView(light.Position);
		LightShapeGpu shape = _lightShapes[i];
		bool shaped = shape.B.Z > 0.5f;
		// Not a light of the game's or the project's (LU_Direct: the stand-ins for screens and signs), or one that lights no surface.
		bool none = node is { Unit: LightNodeState.DirectUnit } || (shaped && shape.B.W < 0.5f) || !(light.Radius > 0f)
			|| !float.IsFinite(light.Radius + light.Position.X + light.Position.Y + light.Position.Z + light.Color.X + light.Color.Y + light.Color.Z);
		// The shader's own terms (LampFunctions.cs).
		var lamp = none ? default : new ProbeLamp(light.Position, light.Radius, light.Color * (DayLights ? 1f / MathF.Max(DayGainNow, 1f) : 1f),
			shaped ? 0f : 1f, light.Direction, light.CosInner, light.CosOuter, light.Spot > 0.5f, shaped && shape.B.X > 0.5f, light.Padding.X == 0f ? 256u : (uint)light.Padding.X,
			new Vector3(shape.A.X, shape.A.Y, shape.A.Z), shaped && shape.D.Y > 0f ? shape.D.Y : 1f, shape.D.W > 0f ? shape.D.W : float.PositiveInfinity);
		if (lamp != _ambientLamps[i] || _ambientLampHash[i] == 0)
		{
			_ambientLamps[i] = lamp;
			_ambientLampHash[i] = LampHash(lamp);
		}
	}

	// FNV-1a over the lamp's values, never 0. A probe adds up those of the lamps that reach it, so their order does not count.
	private static ulong LampHash(in ProbeLamp l)
	{
		ulong hash = 14695981039346656037;
		void Add(float v) => hash = (hash ^ BitConverter.SingleToUInt32Bits(v)) * 1099511628211;
		void AddVector(Vector3 v) { Add(v.X); Add(v.Y); Add(v.Z); }
		AddVector(l.Position); Add(l.Radius); AddVector(l.Color); Add(l.Source2); AddVector(l.Axis); Add(l.CosInner); Add(l.CosOuter);
		Add((l.Cone ? 1 : 0) + (l.Linear ? 2 : 0)); Add(l.Channels); AddVector(l.Half); Add(l.Softness); Add(l.Clamp);
		return (hash ^ (hash >> 29)) | 1;
	}

	private AmbientSky AmbientSkyNow()
	{
		// LightsOnly without its interior case (WorldLight.cs).
		bool dark = Hour.HasValue ? Night : NightPreview || !WorldLight;
		Vector4 sun = dark ? default : SunColorNow(new Vector4(2.7f, 2.58f, 2.38f, 0f));
		Vector3 Colour(Vector4 day, Vector4 night) => Lin(dark ? night : day);
		return new AmbientSky(dark, dark ? Vector3.UnitY : SunLightDirection(), new Vector3(sun.X, sun.Y, sun.Z),
			Colour(SkyHorizon(new Vector4(0.62f, 0.66f, 0.72f, 1f)), new Vector4(0.035f, 0.04f, 0.06f, 1f)),
			Colour(SkyZenith(new Vector4(0.2f, 0.31f, 0.47f, 1f)), new Vector4(0.01f, 0.013f, 0.025f, 1f)),
			Colour(SkyGround(new Vector4(0.2f, 0.19f, 0.19f, 1f)), new Vector4(0.02f, 0.02f, 0.025f, 1f)),
			// The shader's night ambient (Light) and its night sky reflection.
			AmbientSet ? AmbientColor * AmbientStrength : GameRender ? new Vector3(0.024f, 0.024f, 0.022f) : new Vector3(0.02f, 0.024f, 0.035f),
			0.5f * (GameRender ? NightSkyReflection : 1f),
			// By day the lamps count DayGainNow times less against the sun; seen from inside a game interior they count in full,
			// and the sky that much more.
			!dark && LightsOnly ? DayGainNow : 1f, ProbeFaceMap);
	}

	private static ProbeSky AmbientProbeSky(AmbientSky s)
	{
		var l = default(ProbeLighting) with { Horizon = s.Horizon, Zenith = s.Zenith, Ground = s.Ground };
		float day = s.Dark ? 0f : SkyStrength(l) * s.Unit;
		return s.Dark
			? new ProbeSky(d => Sky(d, l) * s.NightMirror, _ => s.Night, s.SunDirection, Vector3.Zero)
			: new ProbeSky(d => ProbeAmbient.SkyAt(d, s.Horizon, s.Zenith) * day, n => ProbeAmbient.SkyMean(n, s.Horizon, s.Zenith) * day, s.SunDirection, s.Sun * (s.Unit / MathF.PI));
	}

	// The street's ambient is this editor's own, brighter than the mean of its sky: the probes keep that strength, all six directions
	// together, and take from the sky how it is spread over them. What they reflect has the same strength: in the game both come
	// from the one relit cube.
	private static float SkyStrength(ProbeLighting l)
	{
		static float Luma(Vector3 c) => Vector3.Dot(c, new Vector3(0.2126f, 0.7152f, 0.0722f));
		float street = 0f, sky = 0f;
		foreach (Vector3 n in new[] { Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ })
		{
			street += Luma(SkyIrradiance(n, l));
			sky += Luma(ProbeAmbient.SkyMean(n, l.Horizon, l.Zenith));
		}
		return street / MathF.Max(sky, 1e-6f);
	}

	// After the lights' upload: this frame's probes, and the relight of those whose light changed.
	private void PrepareProbeAmbient(CameraFrame frame)
	{
		AmbientCostStep(frame);
		AmbientProbesShown = 0;
		if (!ProbeAmbientLight || _ambientBroken || GameWorldOff || TransparentCapture)
		{
			return;
		}
		try
		{
			// By day in the work view nothing else uploads the light channel volumes.
			if (!GatherLights || _previewCount == 0)
			{
				UploadChannelVolumes(frame);
			}
			if (_ambientBuild is { IsCompleted: true } build)
			{
				_ambientBuild = null;
				if (build.IsFaulted)
				{
					throw build.Exception!.GetBaseException();
				}
				foreach (var (id, key, colors) in build.Result)
				{
					_ambientBuilt[id] = (key, colors);
				}
				System.Threading.Volatile.Write(ref _ambientShown, _ambientBuilt.ToDictionary(e => e.Key, e => e.Value.Colors, StringComparer.Ordinal));
			}
			ProbeBox[] probes = ProbeCoverageState.Probes;
			AmbientSky sky = AmbientSkyNow();
			int lamps = GatherLights ? Math.Min(_previewCount, MaximumPreviewLights) : 0;
			var jobs = new List<AmbientJob>();
			int waiting = 0, shown = 0;
			_ambientScratch[0] = default;
			Array.Clear(_ambientTiles);
			ViewToTiles(_ambientTiles, frame.ViewProjection);
			bool yields = false;
			foreach (ProbeBox p in probes.Take(ProbeMix.MaxProbes))
			{
				if (p.Light is not { } light)
				{
					continue;
				}
				bool built = _ambientBuilt.TryGetValue(p.Id, out var known);
				if (ReflectionProbeState.DataOf(light.Capture) is { } data)
				{
					Vector3 at = CapturePoint(p);
					float far = AmbientSurfels.TryGetValue(SurfelsKey(sky.Faces, light.Capture), out var patches) ? patches.Far : float.PositiveInfinity;
					ulong hash = LampsAt(at, far, light.LightChannels, lamps, null);
					// The sky scale is applied below: it asks for no relight.
					var key = new AmbientKey(light with { Sky = 0f, Dimming = 0f }, p.Transform.Position, p.Transform.Rotation, sky, hash);
					if (!built || known.Key != key)
					{
						waiting++;
						if (_ambientBuild == null)
						{
							var reaching = new List<ProbeLamp>();
							LampsAt(at, far, light.LightChannels, lamps, reaching);
							jobs.Add(new AmbientJob(p.Id, key, data, reaching.ToArray()));
						}
					}
				}
				else
				{
					waiting++;
				}
				if (built)
				{
					ProbeTiles.Mark(_ambientTiles.AsSpan(AmbientViewUints), shown, frame.Relative(p.Transform.BoxViewMatrix) * frame.ViewProjection);
					_ambientScratch[shown++] = AmbientToGpu(p, light, known.Colors, frame.Origin);
					yields |= p.Ambient == 1;
				}
			}
			_ambientScratch[0].Extra.Y = shown;
			_ambientScratch[0].Extra.W = yields ? 1f : 0f;
			AmbientProbesShown = shown;
			AmbientProbesWaiting = waiting;
			if (_ambientBuilt.Count > probes.Length)
			{
				var here = probes.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
				foreach (string gone in _ambientBuilt.Keys.Where(k => !here.Contains(k)).ToArray())
				{
					_ambientBuilt.Remove(gone);
				}
			}
			if (jobs.Count > 0)
			{
				StartAmbientBuild(jobs);
			}
			if (_ambientBuffer == null)
			{
				_ambientBuffer = Device.CreateBuffer(new BufferDescription((uint)_ambientBytes.Length, BindFlags.ShaderResource, ResourceUsage.Dynamic, CpuAccessFlags.Write, ResourceOptionFlags.BufferStructured, 16u));
				_ambientView = Device.CreateShaderResourceView(_ambientBuffer);
			}
			Span<byte> probesPart = MemoryMarshal.AsBytes(_ambientScratch.AsSpan());
			probesPart.CopyTo(_ambientBytes);
			MemoryMarshal.AsBytes(_ambientTiles.AsSpan()).CopyTo(_ambientBytes.AsSpan(probesPart.Length));
			MapCopy(_ambientBuffer, _ambientBytes);
			Context.PSSetShaderResource(115u, _ambientView);
		}
		catch (Exception ex)
		{
			_ambientBroken = true;
			AmbientProbesShown = 0;
			_ambientView = null;
			Context.PSSetShaderResource(115u, null);
			StudioLog.Error("reflections", "probe ambient light not prepared: off until Studio restarts", ex);
		}
	}

	private static Vector3 CapturePoint(ProbeBox p) =>
		Coordinates.GameToView(p.Transform.Position + Vector3.Transform(p.Light!.CaptureOffset, p.Transform.Rotation) + ProbeCaptureShift);

	private static string SurfelsKey(string faces, string capture) => faces + "|" + capture;

	// The sum of the hashes of the lamps on the probe's channels that can reach what it saw, up to far metres away; the lamps
	// themselves into reaching.
	private ulong LampsAt(Vector3 at, float far, uint channels, int count, List<ProbeLamp>? reaching)
	{
		ulong hash = 0;
		for (int i = 0; far >= 0f && i < count; i++)
		{
			ref readonly ProbeLamp l = ref _ambientLamps[i];
			float reach = l.Radius + far;
			if (l.Radius > 0f && (l.Channels & channels) != 0 && l.Color != Vector3.Zero && Vector3.DistanceSquared(l.Position, at) < reach * reach)
			{
				hash += _ambientLampHash[i];
				reaching?.Add(l);
			}
		}
		return hash;
	}

	// The view's clip x, y and w of a point, as the shader's AmbientMask takes them.
	private static void ViewToTiles(Span<uint> tiles, Matrix4x4 m) =>
		MemoryMarshal.Cast<float, uint>([m.M11, m.M21, m.M31, m.M41, m.M12, m.M22, m.M32, m.M42, m.M14, m.M24, m.M34, m.M44]).CopyTo(tiles);

	private static AmbientProbeGpu AmbientToGpu(ProbeBox p, ProbeLight light, ProbeColors colors, Vector3 origin)
	{
		Matrix4x4 m = Matrix4x4.CreateTranslation(origin) * p.InverseBoxView;
		Vector4 A(int axis) => new(colors.Ambient(axis, light.Sky), 0f);
		Vector4 M(int axis) => new(colors.Mirror(axis, light.Sky), 0f);
		return new AmbientProbeGpu
		{
			I0 = new Vector4(m.M11, m.M21, m.M31, m.M41),
			I1 = new Vector4(m.M12, m.M22, m.M32, m.M42),
			I2 = new Vector4(m.M13, m.M23, m.M33, m.M43),
			Falloff = new Vector4(ProbeMix.Falloff(p.Edge), p.Priority),
			Extra = new Vector4(p.VolumeChannels, 0f, p.Ambient, 0f),
			A0 = A(0) with { W = DimmingBias(light.Dimming) }, A1 = A(1), A2 = A(2), A3 = A(3), A4 = A(4), A5 = A(5),
			M0 = M(0), M1 = M(1), M2 = M(2), M3 = M(3), M4 = M(4), M5 = M(5),
			Air = (A(0) + A(1) + A(2) + A(3) + A(4) + A(5)) / 6f,
		};
	}

	private void StartAmbientBuild(List<AmbientJob> jobs)
	{
		Vector3 shift = ProbeCaptureShift;
		_ambientBuild = Task.Run(() =>
		{
			long started = System.Diagnostics.Stopwatch.GetTimestamp();
			var built = jobs.Select(job =>
			{
				var (light, position, rotation, sky, _) = job.Key;
				var faces = ParseFaceMap(sky.Faces);
				DecodedProbe? decoded = null;
				string kept = SurfelsKey(sky.Faces, light.Capture);
				ProbeSurfel[] surfels;
				if (AmbientSurfels.TryGetValue(kept, out var known))
				{
					surfels = known.Patches;
				}
				else
				{
					if (AmbientSurfels.Count > 64)
					{
						AmbientSurfels.Clear();
					}
					decoded = Decode(job.Data.Texels, faces);
					surfels = Surfels(decoded, faces);
					AmbientSurfels[kept] = (surfels, surfels.Where(s => s.Sky < 1f).Select(s => s.Distance).DefaultIfEmpty(-1f).Max());
				}
				bool sunny = !sky.Dark && !light.InShadow && sky.Sun != Vector3.Zero && surfels.Any(s => s.Sky < 1f);
				float[]? sunlit = sunny ? SunlitSurfels(surfels, decoded ?? Decode(job.Data.Texels, faces), faces, Vector3.Transform(Coordinates.ViewToGame(sky.SunDirection), Quaternion.Inverse(rotation))) : null;
				Vector3 at = Coordinates.GameToView(position + Vector3.Transform(light.CaptureOffset, rotation) + shift);
				return (job.Id, job.Key, ProbeAmbient.Light(surfels, rotation, at, AmbientProbeSky(sky), job.Lamps, sunlit));
			}).ToArray();
			LastAmbientBuildMs = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
			// A still view draws no frame by itself: one more puts the colours on.
			Touch();
			return built;
		});
	}

	// The capture's 128 texels a face in blocks of 8: the light of a whole room needs no finer.
	private const int SurfelBlock = 8;

	private static ProbeSurfel[] Surfels(DecodedProbe d, (int U, float Su, int V, float Sv)[] faces)
	{
		int across = ProbeSource / SurfelBlock;
		var surfels = new ProbeSurfel[6 * across * across];
		for (int f = 0; f < 6; f++)
		{
			Vector3 u = Axis(faces[f].U, faces[f].Su), v = Axis(faces[f].V, faces[f].Sv);
			for (int b = 0; b < across * across; b++)
			{
				Vector3 way = Vector3.Zero, normal = Vector3.Zero, albedo = Vector3.Zero, f0 = Vector3.Zero;
				float solid = 0f, sky = 0f, surface = 0f, distance = 0f, rough = 0f;
				for (int i = 0; i < SurfelBlock * SurfelBlock; i++)
				{
					int x = b % across * SurfelBlock + i % SurfelBlock, y = b / across * SurfelBlock + i / SurfelBlock, k = (f * ProbeSource + y) * ProbeSource + x;
					Vector3 through = FaceAxis[f] + u * ((2f * x + 1f) / ProbeSource - 1f) + v * ((2f * y + 1f) / ProbeSource - 1f);
					float length = through.Length(), angle = 4f / (ProbeSource * ProbeSource) / (length * length * length);
					way += through / length * angle;
					solid += angle;
					sky += d.Sky[k] * angle;
					float share = (1f - d.Sky[k]) * angle;
					if (share <= 0f)
					{
						continue;
					}
					surface += share;
					distance += d.Depth[k] * length * share;
					normal += d.Normal[k] * share;
					// A metal has no diffuse colour (GameSurface takes the game's metalness the same way).
					albedo += d.Albedo[k] * ((1f - d.Metal[k]) * share);
					f0 += Vector3.Lerp(new Vector3(0.04f), d.Albedo[k], d.Metal[k]) * share;
					rough += d.Rough[k] * share;
				}
				way = Vector3.Normalize(way);
				surfels[(f * across * across) + b] = surface <= 0f ? new ProbeSurfel(way, 0f, -way, Vector3.Zero, 1f, solid)
					: new ProbeSurfel(way, distance / surface, normal.LengthSquared() > 1e-12f ? Vector3.Normalize(normal) : -way, albedo / surface, Math.Clamp(sky / solid, 0f, 0.9999f), solid, f0 / surface, rough / surface);
			}
		}
		return surfels;
	}

	// Whether the sun reaches each patch, through the capture's own depth (ProbeSunShadow).
	private static float[] SunlitSurfels(ProbeSurfel[] surfels, DecodedProbe d, (int U, float Su, int V, float Sv)[] faces, Vector3 sun)
	{
		var l = default(ProbeLighting) with { Faces = faces };
		return surfels.Select(s => s.Sky >= 1f || Vector3.Dot(s.Normal, sun) <= 0f ? 0f : ProbeSunShadow(d, l, s.Direction * s.Distance + s.Normal * 0.1f, sun)).ToArray();
	}

	// --- The GPU time --------------------------------------------------------------------------------

	// Frames drawn without the light, then as many with it; the first of each are left out, the timer reading a few frames late.
	private const int CostFrames = 30, CostSkipped = 10;

	private static int _costLeft;

	private static readonly List<double>[] CostSamples = { new(), new() };

	private readonly int[] _costSlots = new int[GpuRing];

	private Matrix4x4 _costView;

	// The scene's GPU time without and with the probes' light, medians in ms; NaN while never measured. AmbientCostState: "measured",
	// "measuring", "camera moved" (measured apart: the times are dropped) or "".
	public static double AmbientCostOffMs { get; private set; } = double.NaN;

	public static double AmbientCostOnMs { get; private set; } = double.NaN;

	public static string AmbientCostState { get; private set; } = "";

	// view_settings probe_ambient_cost.
	public static void MeasureAmbientCost()
	{
		if (!ProbeAmbientLight || _costLeft > 0)
		{
			return;
		}
		Array.ForEach(CostSamples, s => s.Clear());
		(AmbientCostOffMs, AmbientCostOnMs, AmbientCostState) = (double.NaN, double.NaN, "measuring");
		_costLeft = 2 * CostFrames;
		Touch();
	}

	// Off for the first half of a measurement.
	private static bool AmbientCostOn => _costLeft <= CostFrames;

	// The value just written (WriteStudioParams) is this frame's; here the frame is counted and the next one asked for.
	private void AmbientCostStep(CameraFrame frame)
	{
		_costSlots[_timerSlot] = 0;
		if (_costLeft <= 0)
		{
			return;
		}
		if (_costLeft == 2 * CostFrames)
		{
			_costView = frame.View;
		}
		if (!ProbeAmbientLight || frame.View != _costView)
		{
			_costLeft = 0;
			AmbientCostState = ProbeAmbientLight ? "camera moved" : "";
			return;
		}
		int into = (2 * CostFrames - _costLeft) % CostFrames;
		_costSlots[_timerSlot] = into < CostSkipped ? 0 : AmbientCostOn ? 2 : 1;
		if (--_costLeft == 0)
		{
			AmbientCostState = "measured";
		}
		Touch();
	}

	// From ReadSceneTimer: a frame's time, by what it was drawn with.
	private void NoteAmbientCost(int slot, double sceneMs)
	{
		int kind = _costSlots[slot];
		_costSlots[slot] = 0;
		if (kind == 0)
		{
			return;
		}
		List<double> samples = CostSamples[kind - 1];
		samples.Add(sceneMs);
		double median = samples.Order().ElementAt(samples.Count / 2);
		if (kind == 1)
		{
			AmbientCostOffMs = median;
		}
		else
		{
			AmbientCostOnMs = median;
		}
	}
}
