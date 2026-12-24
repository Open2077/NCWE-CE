// SPDX-License-Identifier: GPL-3.0-only
// Emissive surfaces that light their surroundings.
// The game's screens, billboards, signs and holograms light the street around them; Studio draws their
// emission and nothing else. EmissiveLights turns each emissive part of a placed mesh into a one-sided area
// light (LT_Area, areaTwoSided false), registered with LightNodeFeed under its game position and appended
// to the preview lights by AdLights.Append (the hook StudioSession.UpdatePreviewLights already calls), so the
// lights' shapes, channels, flicker and fog scattering treat it like any game light.
// - Census (thread pool, from LightNodeFeed's request scan): for each placed mesh within reach, once per
//   (mesh, appearance) on FogFeed's read chain: the surface's materials, then for each emissive part of a
//   category the mesh's triangles give the part's area, facing (area-weighted vertex normal), principal axes
//   and extents, and the material gives the emitted radiance: EmissiveColor x EmissiveIntensity x the mean of
//   the texture the shader multiplies by (the base picture for the emissive kinds, else the emissive map),
//   read at its smallest mip. A hologram's radiance comes from its look. A screen emits the mean of the picture
//   Studio draws on it (a whole atlas sheet) times its gain; a UI screen (metal_base_ui.mt, whose picture the
//   game renders at play time) or an unreadable picture emits a fixed screen light (ScreenFallback) instead.
// - Light: a planar part faces its normal, colour = radiance x area / pi (the shading's colour x falloff x pi
//   is the illuminance, and a Lambert emitter of area A gives L x A x cos / d^2); a curved or two-sided part
//   is isotropic, colour = radiance x area / 4 pi. The capsule runs along the long axis, its source radius is
//   half the short extent. The reach is where the colour / d^2 falls under 0.004.
// - Selection: the instances strongest for the camera (colour over the squared distance to the edge of the pool
//   they light), at most Max, categories on, none within 2.5 m of an advertisement node's authored light
//   (AdLights): that node already lights its street. A light whose pool holds the camera sorts ahead of the
//   game's in Studio's 256-light list; the others take their place in its distance sort.
// Categories by the mesh's file name and the material's name (a folder name alone does not make a screen: the game's
// advertising folder holds the neon signs too): screens and billboards (or a mesh under advertising\digital or
// advertising\frames), large signs (area of 2 m2 or more), small signs, holograms. Other emissives (diodes, windows,
// decals) do not light, nor do lamp fixtures (a lighting folder or lamp in the path: an authored light lights them).
// Left out as well: proxy meshes (the distant stand-ins, whose single material averages a whole object), effect
// primitives, parts under MinArea (indicator diodes) and curved parts longer than MaxCurvedLength (a merged set of
// scattered emitters, such as a megabuilding's numbers, is no single light).
// Switches: view_settings effects.emissive_lights (master), effects.emissive_lights_screens, _large_signs,
// _small_signs, _holograms, effects.emissive_light_gain (0 to 2), effects.emissive_light_max (0 to 128).
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using BCnEncoder.Decoder;
using BCnEncoder.Shared;
using NCWE.Core;
using NCWE.Formats;
using NCWE.Render;

namespace NCWE.Studio;

public enum EmitterCategory : byte { Screen, LargeSign, SmallSign, Hologram }

public static class EmissiveLights
{
	private const string Part = "emissive-lights";

	// The unit of a synthetic light's node: its colour is the preview light's final colour.
	public const string DirectUnit = LightNodeState.DirectUnit;

	// Placements farther than this from the camera are not read.
	private const float ReadReach = 150f;

	private const float LargeSignArea = 2f;

	private const int BatchSize = 96;

	private const float AuthoredLightRadius = 2.5f;

	private const float MinArea = 0.02f;

	private const float MaxCurvedLength = 40f;

	// Selection: a light is a candidate up to SelectMargin metres past its reach, and kept above MinScore
	// (a monitor of 0.24 m2 stays selected about 5 m past its reach).
	private const float SelectMargin = 30f;

	private const float MinScore = 0.0005f;

	private static bool _enabled, _screens = true, _largeSigns = true, _smallSigns = true, _holograms = true;

	private static float _gain = 1f;

	private static int _max = 48;

	private static bool _broken;

	public static bool Enabled { get => _enabled; set => Set(ref _enabled, value); }

	public static bool Screens { get => _screens; set => Set(ref _screens, value); }

	public static bool LargeSigns { get => _largeSigns; set => Set(ref _largeSigns, value); }

	public static bool SmallSigns { get => _smallSigns; set => Set(ref _smallSigns, value); }

	public static bool HologramLights { get => _holograms; set => Set(ref _holograms, value); }

	public static float Gain { get => _gain; set { _gain = value; Changed(); } }

	public static int Max { get => _max; set { _max = value; Changed(); } }

	public static bool Active => _enabled && !_broken && _max > 0 && _gain > 0f && (_screens || _largeSigns || _smallSigns || _holograms);

	private static void Set(ref bool field, bool value)
	{
		field = value;
		Changed();
	}

	private static void Changed()
	{
		Interlocked.Increment(ref _settingsVersion);
		FogFeed.FeedChanged();
		D3DRenderer.Touch();
	}

	private static int _settingsVersion;

	// An emissive part of a mesh, in the mesh's own (view-axes) space.
	internal sealed record Emitter(EmitterCategory Category, Vector3 Centre, Vector3 Normal, Vector3 LongAxis, Vector3 ShortAxis,
		float Length, float Width, float Area, bool Planar, Vector3 Radiance);

	// One emitter of one placement, in view space.
	internal sealed record Instance(EmitterCategory Category, Vector3 Game, Vector3 View, Vector3 Normal, Vector3 Axis,
		float CapsuleLength, float SourceRadius, float Area, Vector3 Colour, float Reach, bool OneSided);

	private readonly record struct MeshPlacement(ulong Hash, string Appearance, string Path, Matrix4x4 View, Vector3 Game);

	private sealed class SectorState
	{
		public readonly HashSet<int> Done = new();

		public bool Complete;
	}

	private static readonly ConditionalWeakTable<SectorSnapshot, MeshPlacement[]> Placements = new();

	private static readonly ConcurrentDictionary<ulong, SectorState> Sectors = new();

	private static readonly ConcurrentDictionary<(ulong Hash, string Appearance), Emitter[]> Profiles = new();

	internal static readonly ConcurrentDictionary<(ulong Hash, string Appearance), byte> Pending = new();

	private static readonly ConcurrentDictionary<ulong, Mean?> TextureMeans = new();

	private static readonly List<Instance> All = new();

	private static Instance[] _snapshot = Array.Empty<Instance>();

	private static int _generation;

	// Counts for view_settings.
	private static int _profilesDone, _profilesWithEmitters, _meshFailures, _skippedInstanced, _screensRead, _screensFallback, _textureMeans, _selections;

	// Profile: the read chain's time on texture means, the last and the slowest selection (Stopwatch ticks).
	private static long _textureMeanTicks, _lastSelectTicks, _maxSelectTicks;

	private static readonly ConcurrentDictionary<string, int> Skipped = new();

	// Matched against the mesh's file name and the material's name.
	private static readonly Regex ScreenName = new("screen|billboard|television|monitor|display|digital|(^|[^a-z])tv([^a-z]|$)|(^|[^a-z])ads?([^a-z]|$)|advert|parallax|metal_base_ui|poster", RegexOptions.Compiled | RegexOptions.IgnoreCase);

	// Matched against the mesh's folders: the digital billboards and the screen frames.
	private static readonly Regex ScreenFolder = new(@"\\advertising\\(digital|frames)\\", RegexOptions.Compiled | RegexOptions.IgnoreCase);

	// Matched against the whole path: a sign wins over a screen name (a sign's letters use font materials).
	private static readonly Regex SignName = new("sign|neon|logo|letter|font|marquee|lightbox|billboard_frame|shopfront|storefront|_numbers", RegexOptions.Compiled | RegexOptions.IgnoreCase);

	// Proxy meshes and effect primitives: never read.
	private static readonly Regex NotAnEmitter = new(@"\\proxy\\|_proxyhelper\\|mproxy\.mesh$|_proxy\.mesh$|\\fx\\meshes\\primitives\\", RegexOptions.Compiled | RegexOptions.IgnoreCase);

	// Lamps and light fixtures (a lighting folder, or lamp in the path): their authored lights light them, even with a
	// sign-coloured or billboard material.
	private static readonly Regex Lamp = new(@"\\lighting\\|[\\_]lamp",RegexOptions.Compiled | RegexOptions.IgnoreCase);

	private static readonly Regex NotASign = new("diode|(^|[^a-z])led([^a-z]|$)|light|lamp|emergency|window|decal|lantern", RegexOptions.Compiled | RegexOptions.IgnoreCase);

	private static MeshPlacement[] PlacementsOf(SectorSnapshot sector)
	{
		return Placements.GetValue(sector, s => s.Placements
			.Where(p => p.Mesh != null && !p.IsCollisionActor && (p.InstanceOffsets.IsDefaultOrEmpty) && !NotAnEmitter.IsMatch(p.Mesh.Path))
			.Select(p => new MeshPlacement(p.Mesh!.Hash, p.Mesh.Appearance ?? "default", p.Mesh.Path, p.Transform.ViewMatrix, p.Transform.Position))
			.ToArray());
	}

	// From LightNodeFeed's request scan (thread pool): instantiate the known profiles of the placements
	// within reach and queue the unknown meshes, nearest first.
	internal static void Load(object index, SectorSnapshot sector, Vector3 eye)
	{
		if (!Active || index is not GameArchiveIndex archive)
		{
			return;
		}
		try
		{
			MeshPlacement[] all = PlacementsOf(sector);
			SectorState state = Sectors.GetOrAdd(sector.Resource.Hash, _ => new SectorState());
			if (all.Length == 0 || state.Complete)
			{
				return;
			}
			var wanted = new List<(float Distance, (ulong, string) Key, string Path)>();
			bool added = false;
			for (int i = 0; i < all.Length; i++)
			{
				if (state.Done.Contains(i))
				{
					continue;
				}
				float distance = Vector3.Distance(all[i].Game, eye);
				if (distance > ReadReach)
				{
					continue;
				}
				var key = (all[i].Hash, all[i].Appearance);
				if (Profiles.TryGetValue(key, out Emitter[]? profile))
				{
					state.Done.Add(i);
					foreach (Emitter e in profile)
					{
						Add(Instantiate(e, all[i]));
						added = true;
					}
				}
				else if (!Pending.ContainsKey(key))
				{
					wanted.Add((distance, key, all[i].Path));
				}
			}
			state.Complete = state.Done.Count == all.Length;
			if (added)
			{
				Publish();
			}
			if (wanted.Count > 0)
			{
				var batch = wanted.OrderBy(w => w.Distance).DistinctBy(w => w.Key).Take(BatchSize).ToArray();
				foreach (var w in batch)
				{
					Pending[w.Key] = 0;
				}
				FogFeed.QueueRead(() => ReadBatch(archive, batch.Select(b => (b.Key, b.Path)).ToArray()), "emissive census batch failed");
			}
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "emissive census failed: no emissive lights from now on", ex);
			_broken = true;
		}
	}

	// On FogFeed's read chain: the profile of each mesh of the batch.
	private static void ReadBatch(GameArchiveIndex index, ((ulong Hash, string Appearance) Key, string Path)[] batch)
	{
		long started = System.Diagnostics.Stopwatch.GetTimestamp();
		int withEmitters = 0;
		foreach (var item in batch)
		{
			Emitter[] profile = Array.Empty<Emitter>();
			try
			{
				profile = ProfileOf(index, item.Key.Hash, item.Key.Appearance, item.Path);
			}
			catch (Exception ex)
			{
				Interlocked.Increment(ref _meshFailures);
				StudioLog.Warn(Part, $"{item.Path}: emissive parts not read ({ex.GetType().Name}: {ex.Message})");
			}
			Profiles[item.Key] = profile;
			Pending.TryRemove(item.Key, out _);
			Interlocked.Increment(ref _profilesDone);
			if (profile.Length > 0)
			{
				withEmitters++;
				Interlocked.Increment(ref _profilesWithEmitters);
			}
		}
		double ms = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
		StudioLog.Debug(Part, $"census batch: {batch.Length} mesh(es), {withEmitters} with emitters, {ms:F0} ms on the read chain; skipped emissive kinds {string.Join(", ", Skipped.OrderByDescending(s => s.Value).Take(6).Select(s => $"{s.Key} x{s.Value}"))}");
		FogFeed.FeedChanged();
	}

	private static Emitter[] ProfileOf(GameArchiveIndex index, ulong hash, string appearance, string path)
	{
		MeshSurface? surface = index.ReadSurfaceAsync(hash).GetAwaiter().GetResult();
		SurfaceMaterial?[]? materials = surface?.For(appearance);
		if (materials == null)
		{
			return Array.Empty<Emitter>();
		}
		var categories = new EmitterCategory?[materials.Length];
		bool any = false;
		for (int i = 0; i < materials.Length; i++)
		{
			if (materials[i] is { } m)
			{
				categories[i] = CategoryOf(m, path);
				any |= categories[i].HasValue;
			}
		}
		if (!any)
		{
			return Array.Empty<Emitter>();
		}
		MeshAsset asset = index.ReadMeshConcurrentAsync(hash, default, 48L * 1024 * 1024, 96L * 1024 * 1024).GetAwaiter().GetResult();
		bool hasFirstLod = asset.Parts.Any(p => (p.LodMask & 1u) != 0u);
		var result = new List<Emitter>();
		for (int i = 0; i < asset.Parts.Length && i < materials.Length; i++)
		{
			MeshPart part = asset.Parts[i];
			if (categories[i] is not { } category || (hasFirstLod && (part.LodMask & 1u) == 0u))
			{
				continue;
			}
			Vector3 radiance = RadianceOf(index, materials[i]!, category);
			if (radiance.X + radiance.Y + radiance.Z <= 0f)
			{
				continue;
			}
			if (Measure(part, category, radiance) is { } emitter)
			{
				if (emitter.Area < MinArea || (!emitter.Planar && emitter.Length > MaxCurvedLength))
				{
					Skipped.AddOrUpdate((emitter.Area < MinArea ? "small:" : "merged:") + System.IO.Path.GetFileNameWithoutExtension(path), 1, (_, n) => n + 1);
					continue;
				}
				result.Add(emitter);
				StudioLog.Debug(Part, $"emitter {category}: {path} part {i} {materials[i]!.Key}, area {emitter.Area:F2} m2, {emitter.Length:F2} x {emitter.Width:F2} m, planar {emitter.Planar}, radiance {emitter.Radiance.X:F2} {emitter.Radiance.Y:F2} {emitter.Radiance.Z:F2}, template {TransparentTemplates.TemplateOf(materials[i]!) ?? "?"}");
			}
		}
		return result.ToArray();
	}

	private static EmitterCategory? CategoryOf(SurfaceMaterial m, string meshPath)
	{
		if (Holograms_Get(m) != null)
		{
			return EmitterCategory.Hologram;
		}
		bool emits = m.Kind == SurfaceKind.Emissive || (m.EmissiveIntensity > 0f && m.EmissiveColor != Vector3.Zero);
		if (!emits || m.Kind is SurfaceKind.Decal or SurfaceKind.Hidden or SurfaceKind.Glass or SurfaceKind.Water)
		{
			return null;
		}
		if (Lamp.IsMatch(meshPath))
		{
			Skipped.AddOrUpdate("lamp:" + System.IO.Path.GetFileNameWithoutExtension(meshPath), 1, (_, n) => n + 1);
			return null;
		}
		string names = System.IO.Path.GetFileNameWithoutExtension(meshPath) + " " + m.Key;
		bool sign = SignName.IsMatch(meshPath + " " + m.Key);
		if (IsUiScreen(m) || TransparentScreens.Get(m) != null || m.Screen != default || ScreenFolder.IsMatch(meshPath) || (!sign && ScreenName.IsMatch(names)))
		{
			return EmitterCategory.Screen;
		}
		if (sign || (m.Kind == SurfaceKind.Emissive && !NotASign.IsMatch(names)))
		{
			return EmitterCategory.SmallSign;
		}
		Skipped.AddOrUpdate(m.Kind + ":" + System.IO.Path.GetFileNameWithoutExtension(m.Key), 1, (_, n) => n + 1);
		return null;
	}

	private static HologramLook? Holograms_Get(SurfaceMaterial m) => NCWE.Core.Holograms.Get(m);

	// A screen whose picture cannot be read emits this: the median linear luminance of the game's advert atlases
	// (0.155, nine atlases of the reference library, 0.03 to 0.33) in a cool white (a 7500 K white, luminance 1).
	private static readonly Vector3 ScreenFallback = new Vector3(0.929f, 1.007f, 1.144f) * 0.155f;

	// metal_base_ui.mt shows the UI the game renders at play time (UIRenderTexture, a dynamic texture whose
	// default is engine\ink\textures\4x4_transparent.xbm): Studio draws no picture there, only a dim tint.
	private const string UiScreenTemplate = "metal_base_ui";

	// The brightness the game gives that picture: metal_base_ui.mt's default EmissiveEV, read in the template
	// (CMaterialParameterScalar EmissiveEV, register 4, 6.02741). An instance's own EmissiveEV is not kept by
	// Studio's surface cache, so every UI screen takes the template's.
	private const float UiScreenEv = 6.02741f;

	private static bool IsUiScreen(SurfaceMaterial m) =>
		TransparentTemplates.TemplateOf(m) is string t && t.StartsWith(UiScreenTemplate, StringComparison.OrdinalIgnoreCase);

	// Studio's own map from a material's EmissiveEV to the intensity it draws (NCWE.Formats
	// GameArchiveIndex.Intensity), the one every other emissive kind is drawn and lit with.
	private static float EvIntensity(float ev) => Math.Clamp(0.25f + ev * 0.15f, 0.1f, 4f);

	private static Vector3 RadianceOf(GameArchiveIndex index, SurfaceMaterial m, EmitterCategory category)
	{
		if (Holograms_Get(m) is { } look)
		{
			return look.SurfaceColor * (look.Opacity * (1f + look.GlowStrength) * 0.4f);
		}
		if (category == EmitterCategory.Screen)
		{
			return ScreenRadiance(index, m);
		}
		// A sign's picture only picks its colors: its own stands for them.
		ulong texture = m.Sign is not null ? 0 : m.Kind == SurfaceKind.Emissive ? m.BaseColor : m.Emissive;
		Vector3 mean = texture != 0 ? (TextureMean(index, texture)?.Rgb ?? new Vector3(0.5f)) : Vector3.One;
		return m.EmissiveColor * m.EmissiveIntensity * mean;
	}

	// A screen emits the mean colour of the picture Studio draws on it (an atlas's whole sheet: the smallest mip
	// averages every frame) times the material's gain. A UI screen, or a picture that cannot be read, emits
	// ScreenFallback times the game's gain for it.
	private static Vector3 ScreenRadiance(GameArchiveIndex index, SurfaceMaterial m)
	{
		if (IsUiScreen(m))
		{
			Interlocked.Increment(ref _screensFallback);
			return ScreenFallback * EvIntensity(UiScreenEv);
		}
		ulong texture = m.Kind == SurfaceKind.Emissive ? m.BaseColor : m.Emissive;
		if (texture == 0 && m.Kind == SurfaceKind.Standard)
		{
			// A plain emissive colour: that colour is the picture.
			Interlocked.Increment(ref _screensRead);
			return m.EmissiveColor * m.EmissiveIntensity;
		}
		Vector3 gain = m.EmissiveColor * m.EmissiveIntensity;
		if ((texture != 0 ? TextureMean(index, texture) : null) is not { } mean)
		{
			Interlocked.Increment(ref _screensFallback);
			return ScreenFallback * m.EmissiveIntensity;
		}
		Interlocked.Increment(ref _screensRead);
		if (TransparentScreens.Get(m) is { } layers)
		{
			// The transparent screen's stacked copies (ScreenTransparentPS): their weights add up, and an
			// alpha-blended one shows by its coverage.
			float weights = MathF.Max(layers.Intensity.X, 0f) + MathF.Max(layers.Intensity.Y, 0f) + MathF.Max(layers.Intensity.Z, 0f) + MathF.Max(layers.Intensity.W, 0f);
			float coverage = layers.Additive > 0.5f ? 1f : Math.Clamp(mean.Alpha * weights * m.BaseColorScale.W, 0f, 1f);
			return gain * (m.Picture?.Shown(mean.Rgb) ?? mean.Rgb) * (weights * coverage);
		}
		return m.Picture is { } picture ? picture.Shown(mean.Rgb * m.EmissiveColor) * m.EmissiveIntensity : gain * mean.Rgb;
	}

	internal readonly record struct Mean(Vector3 Rgb, float Alpha);

	// The mean linear colour and alpha of a texture at its smallest mip; null when it cannot be read.
	private static Mean? TextureMean(GameArchiveIndex index, ulong hash)
	{
		if (TextureMeans.TryGetValue(hash, out Mean? known))
		{
			return known;
		}
		Mean? mean = null;
		long started = System.Diagnostics.Stopwatch.GetTimestamp();
		try
		{
			TextureData? data = index.ReadTextureAsync(hash, 16).GetAwaiter().GetResult();
			if (data != null && data.Mips.Length > 0)
			{
				int level = data.Mips.Length - 1;
				int w = Math.Max(1, data.Width >> level), h = Math.Max(1, data.Height >> level);
				mean = MeanOf(data, level, w, h);
			}
		}
		catch (Exception ex)
		{
			StudioLog.Warn(Part, $"texture {hash:x16}: mean colour not read ({ex.GetType().Name}: {ex.Message})");
		}
		TextureMeans[hash] = mean;
		Interlocked.Increment(ref _textureMeans);
		Interlocked.Add(ref _textureMeanTicks, System.Diagnostics.Stopwatch.GetTimestamp() - started);
		return mean;
	}

	private static Mean? MeanOf(TextureData data, int level, int w, int h)
	{
		byte[] bytes = data.Mips[level];
		float[] rgba = new float[4];
		int count = 0;
		void Take(byte r, byte g, byte b, byte a = 255)
		{
			float F(byte v) => data.Srgb ? MathF.Pow(v / 255f, 2.2f) : v / 255f;
			rgba[0] += F(r);
			rgba[1] += F(g);
			rgba[2] += F(b);
			rgba[3] += a / 255f;
			count++;
		}
		CompressionFormat? block = data.Encoding switch
		{
			TextureEncoding.BC1 => CompressionFormat.Bc1,
			TextureEncoding.BC2 => CompressionFormat.Bc2,
			TextureEncoding.BC3 => CompressionFormat.Bc3,
			TextureEncoding.BC4 => CompressionFormat.Bc4,
			TextureEncoding.BC5 => CompressionFormat.Bc5,
			TextureEncoding.BC7 => CompressionFormat.Bc7,
			_ => null,
		};
		if (block.HasValue)
		{
			ColorRgba32[] pixels = new BcDecoder().DecodeRaw(new MemoryStream(bytes), Math.Max(w, 4), Math.Max(h, 4), block.Value);
			foreach (ColorRgba32 p in pixels)
			{
				bool grey = block.Value == CompressionFormat.Bc4;
				Take(p.r, grey ? p.r : p.g, grey ? p.r : p.b, grey ? (byte)255 : p.a);
			}
		}
		else if (data.Encoding == TextureEncoding.R8)
		{
			for (int i = 0; i < w * h && i < bytes.Length; i++)
			{
				Take(bytes[i], bytes[i], bytes[i]);
			}
		}
		else
		{
			for (int i = 0; i + 3 < bytes.Length && i < w * h * 4; i += 4)
			{
				Take(bytes[i], bytes[i + 1], bytes[i + 2], bytes[i + 3]);
			}
		}
		return count == 0 ? null : new Mean(new Vector3(rgba[0], rgba[1], rgba[2]) / count, rgba[3] / count);
	}

	// The part's area, facing, principal axes and extents, from its triangles and vertex normals.
	private static Emitter? Measure(MeshPart part, EmitterCategory category, Vector3 radiance)
	{
		MeshVertex[] v = part.Vertices;
		uint[] ix = part.Indices;
		float area = 0f;
		Vector3 weighted = Vector3.Zero, min = new(float.MaxValue), max = new(float.MinValue);
		for (int t = 0; t + 2 < ix.Length; t += 3)
		{
			MeshVertex a = v[ix[t]], b = v[ix[t + 1]], c = v[ix[t + 2]];
			float triangle = Vector3.Cross(b.Position - a.Position, c.Position - a.Position).Length() * 0.5f;
			area += triangle;
			weighted += (a.Normal + b.Normal + c.Normal) * (triangle / 3f);
		}
		foreach (MeshVertex p in v)
		{
			min = Vector3.Min(min, p.Position);
			max = Vector3.Max(max, p.Position);
		}
		if (area <= 1e-4f || !float.IsFinite(area))
		{
			return null;
		}
		float coherence = weighted.Length() / area;
		Vector3 normal = coherence > 1e-4f ? weighted / weighted.Length() : Vector3.UnitY;
		bool planar = coherence >= 0.85f;
		Vector3 longAxis, shortAxis;
		if (planar)
		{
			Vector3 helper = MathF.Abs(normal.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
			Vector3 u = Vector3.Normalize(Vector3.Cross(helper, normal)), w = Vector3.Cross(normal, u);
			double suu = 0, svv = 0, suv = 0;
			Vector3 mean = Vector3.Zero;
			foreach (MeshVertex p in v)
			{
				mean += p.Position;
			}
			mean /= v.Length;
			foreach (MeshVertex p in v)
			{
				float du = Vector3.Dot(p.Position - mean, u), dv = Vector3.Dot(p.Position - mean, w);
				suu += du * du;
				svv += dv * dv;
				suv += du * dv;
			}
			double angle = 0.5 * Math.Atan2(2 * suv, suu - svv);
			longAxis = Vector3.Normalize(u * (float)Math.Cos(angle) + w * (float)Math.Sin(angle));
			shortAxis = Vector3.Cross(normal, longAxis);
			float lo = float.MaxValue, hi = float.MinValue, so = float.MaxValue, si = float.MinValue, no = 0f;
			foreach (MeshVertex p in v)
			{
				float l = Vector3.Dot(p.Position, longAxis), s = Vector3.Dot(p.Position, shortAxis);
				lo = MathF.Min(lo, l);
				hi = MathF.Max(hi, l);
				so = MathF.Min(so, s);
				si = MathF.Max(si, s);
				no += Vector3.Dot(p.Position, normal);
			}
			no /= v.Length;
			Vector3 centre = longAxis * ((lo + hi) * 0.5f) + shortAxis * ((so + si) * 0.5f) + normal * no;
			return new Emitter(category, centre, normal, longAxis, shortAxis, hi - lo, si - so, area, true, radiance);
		}
		Vector3 size = max - min;
		int axis = size.X >= size.Y && size.X >= size.Z ? 0 : size.Y >= size.Z ? 1 : 2;
		longAxis = axis == 0 ? Vector3.UnitX : axis == 1 ? Vector3.UnitY : Vector3.UnitZ;
		shortAxis = axis == 0 ? Vector3.UnitY : Vector3.UnitX;
		float length = axis == 0 ? size.X : axis == 1 ? size.Y : size.Z;
		float width = (size.X + size.Y + size.Z - length) * 0.5f;
		return new Emitter(category, (min + max) * 0.5f, normal, longAxis, shortAxis, length, width, area, false, radiance);
	}

	private static Instance Instantiate(Emitter e, MeshPlacement p)
	{
		Matrix4x4 m = p.View;
		Vector3 view = Vector3.Transform(e.Centre + e.Normal * 0.03f, m);
		Vector3 longV = Vector3.TransformNormal(e.LongAxis, m), shortV = Vector3.TransformNormal(e.ShortAxis, m);
		float su = longV.Length(), sv = shortV.Length();
		Vector3 normal = Vector3.Normalize(Vector3.TransformNormal(e.Normal, m));
		float length = e.Length * su, width = e.Width * MathF.Max(sv, 1e-4f), area = e.Area * su * sv;
		Vector3 colour = e.Radiance * (area / (e.Planar ? MathF.PI : 4f * MathF.PI));
		float reach = Math.Clamp(MathF.Sqrt(MathF.Max(colour.X, MathF.Max(colour.Y, colour.Z)) / 0.004f), 3f, 70f);
		EmitterCategory category = e.Category == EmitterCategory.SmallSign && area >= LargeSignArea ? EmitterCategory.LargeSign : e.Category;
		return new Instance(category, Coordinates.ViewToGame(view), view, normal, su > 1e-5f ? longV / su : Vector3.UnitX,
			MathF.Max(length - width, 0f), width * 0.5f, area, colour, reach, e.Planar);
	}

	private static void Add(Instance instance)
	{
		lock (All)
		{
			All.Add(instance);
		}
	}

	private static void Publish()
	{
		lock (All)
		{
			_snapshot = All.ToArray();
		}
		Interlocked.Increment(ref _generation);
		D3DRenderer.Touch();
	}

	// The instances kept for the camera, rebuilt when the camera moves 2 m, the census grows or a switch changes.
	private static Instance[] _selected = Array.Empty<Instance>();

	private static (int, int, int) _selectedKey = (-1, -1, -1);

	private static Vector3 _selectedEye = new(float.NaN);

	private static void Select(Vector3 eyeGame)
	{
		var key = (_generation, _settingsVersion, AdLights.Count);
		if (key == _selectedKey && Vector3.DistanceSquared(eyeGame, _selectedEye) < 4f)
		{
			return;
		}
		long started = System.Diagnostics.Stopwatch.GetTimestamp();
		_selectedKey = key;
		_selectedEye = eyeGame;
		Vector3 eyeView = Coordinates.GameToView(eyeGame);
		_selected = _snapshot
			.Where(i => i.Category switch { EmitterCategory.Screen => _screens, EmitterCategory.LargeSign => _largeSigns, EmitterCategory.SmallSign => _smallSigns, _ => _holograms })
			.Select(i => (Instance: i, Score: Score(i, eyeView)))
			.Where(s => s.Score > MinScore)
			.OrderByDescending(s => s.Score)
			.Where(s => !AdLights.Near(s.Instance.Game, AuthoredLightRadius))
			.Take(_max)
			.Select(s => s.Instance)
			.ToArray();
		foreach (Instance i in _selected)
		{
			LightNodeState.Register(i.Game, NodeOf(i));
		}
		_lastSelectTicks = System.Diagnostics.Stopwatch.GetTimestamp() - started;
		_maxSelectTicks = Math.Max(_maxSelectTicks, _lastSelectTicks);
		_selections++;
	}

	// The light's weight for the camera: its colour over the squared distance from the camera to the edge of the
	// pool it lights (its reach), so a small light (a monitor's desk, a sign's doorway) counts while the camera can
	// see that pool, not only while it stands inside it. Beyond SelectMargin past its reach a light is left out.
	private static float Score(Instance i, Vector3 eyeView)
	{
		float beyond = MathF.Max(Vector3.Distance(i.View, eyeView) - i.Reach, 0f);
		if (beyond >= SelectMargin)
		{
			return 0f;
		}
		float r = i.SourceRadius + i.CapsuleLength * 0.5f;
		float behind = i.OneSided && Vector3.Dot(eyeView - i.View, i.Normal) < 0f ? 0.3f : 1f;
		return MathF.Max(i.Colour.X, MathF.Max(i.Colour.Y, i.Colour.Z)) / (beyond * beyond + r * r + 1f) * behind;
	}

	private static LightNodeState.LightNode NodeOf(Instance i) => new(256u, false, false, 10f, 5f, 100f, i.SourceRadius, "ALS_Capsule", DirectUnit, 0f, 0f,
		i.CapsuleLength, -1f, Vector3.One, "ECG_Default", "LT_Area", "LA_InverseSquare", true, 100f, i.Axis, "LSSM_Default", !i.OneSided, 0f, 0f,
		0f, 180f, i.Normal, false, false);

	// From AdLights.Append, at each rebuild of Studio's light list (PollingGates lets it through when the camera
	// moves, a light node or advert light arrives, or a setting changes; Publish and Changed touch the settings):
	// the selected lights. A light whose pool the camera stands in sorts ahead of the game's; one the camera only
	// sees from outside its reach takes its place in the distance sort, so in a place that fills Studio's 256-light
	// list it does not push out a game light nearer the camera. Its node keeps the default autoHideDistance (-1),
	// so PollingGates.HideFar drops it past max(30 m, 8 x its reach), as a game light; a light sorted ahead has a
	// negative key and is never hidden.
	internal static void Append(List<(float, D3DRenderer.PreviewLight)> scratch)
	{
		if (!Active)
		{
			return;
		}
		try
		{
			Select(FogFeedState.LastEye);
			Vector3 eye = Coordinates.GameToView(FogFeedState.LastEye);
			float gain = _gain * D3DRenderer.EmissiveShown;
			foreach (Instance i in _selected)
			{
				float distance = Vector3.Distance(i.View, eye);
				scratch.Add((distance < i.Reach ? distance - 1000f : distance, new D3DRenderer.PreviewLight
				{
					Position = i.View,
					Radius = i.Reach,
					Color = i.Colour * gain,
					Spot = 0f,
					Direction = i.Normal,
					CosOuter = -1f,
					CosInner = 1f,
				}));
			}
		}
		catch (Exception ex)
		{
			_broken = true;
			StudioLog.Error(Part, "emissive lights left out of the preview from now on", ex);
		}
	}

	// The emitters near an authored light, counted again only when the census or the advert lights change.
	private static int _nearCount;

	private static double _nearRecountMs;

	private static (int, int) _nearCountKey = (-1, -1);

	// For view_settings.
	internal static JsonObject State()
	{
		Instance[] selected = _selected;
		long nearStarted = System.Diagnostics.Stopwatch.GetTimestamp();
		var nearKey = (_generation, AdLights.Count);
		if (nearKey != _nearCountKey)
		{
			_nearCount = _snapshot.Count(i => AdLights.Near(i.Game, AuthoredLightRadius));
			_nearCountKey = nearKey;
			_nearRecountMs = System.Diagnostics.Stopwatch.GetElapsedTime(nearStarted).TotalMilliseconds;
		}
		int nearAuthored = _nearCount;
		long nearEnded = System.Diagnostics.Stopwatch.GetTimestamp();
		var byCategory = new JsonObject();
		foreach (var g in _snapshot.GroupBy(i => i.Category))
		{
			byCategory[g.Key.ToString()] = g.Count();
		}
		var kept = new JsonObject();
		foreach (var g in selected.GroupBy(i => i.Category))
		{
			kept[g.Key.ToString()] = g.Count();
		}
		return new JsonObject
		{
			["on"] = Active,
			["instances"] = _snapshot.Length,
			["by_category"] = byCategory,
			["lights"] = selected.Length,
			["lights_by_category"] = kept,
			["meshes_read"] = _profilesDone,
			["meshes_with_emitters"] = _profilesWithEmitters,
			["mesh_failures"] = _meshFailures,
			["screens_picture_read"] = _screensRead,
			["screens_fallback"] = _screensFallback,
			["profile"] = new JsonObject
			{
				["texture_means"] = _textureMeans,
				["texture_means_ms"] = Math.Round(System.Diagnostics.Stopwatch.GetElapsedTime(0, _textureMeanTicks).TotalMilliseconds, 1),
				["selections"] = _selections,
				["select_last_ms"] = Math.Round(System.Diagnostics.Stopwatch.GetElapsedTime(0, _lastSelectTicks).TotalMilliseconds, 3),
				["select_max_ms"] = Math.Round(System.Diagnostics.Stopwatch.GetElapsedTime(0, _maxSelectTicks).TotalMilliseconds, 3),
			},
			["near_authored_light"] = nearAuthored,
			["near_authored_ms"] = Math.Round(System.Diagnostics.Stopwatch.GetElapsedTime(nearStarted, nearEnded).TotalMilliseconds, 3),
			["near_recount_ms"] = Math.Round(_nearRecountMs, 3),
			["skipped_kinds"] = new JsonObject(Skipped.OrderByDescending(s => s.Value).Take(12).Select(s => new KeyValuePair<string, JsonNode?>(s.Key, s.Value))),
			["eye_selected_at"] = new JsonArray(_selectedEye.X, _selectedEye.Y, _selectedEye.Z),
			["strongest"] = new JsonArray(_snapshot.OrderByDescending(i => Math.Max(i.Colour.X, Math.Max(i.Colour.Y, i.Colour.Z))).Take(6).Select(i => (JsonNode?)new JsonObject
			{
				["category"] = i.Category.ToString(),
				["game"] = new JsonArray(MathF.Round(i.Game.X, 1), MathF.Round(i.Game.Y, 1), MathF.Round(i.Game.Z, 1)),
				["area_m2"] = MathF.Round(i.Area, 2),
				["colour"] = new JsonArray(MathF.Round(i.Colour.X, 3), MathF.Round(i.Colour.Y, 3), MathF.Round(i.Colour.Z, 3)),
				["reach_m"] = MathF.Round(i.Reach, 1),
				["score"] = MathF.Round(Score(i, Coordinates.GameToView(_selectedEye)), 4),
			}).ToArray()),
			["nearest"] = new JsonArray(selected.Take(8).Select(i => (JsonNode?)new JsonObject
			{
				["category"] = i.Category.ToString(),
				["game"] = new JsonArray(MathF.Round(i.Game.X, 1), MathF.Round(i.Game.Y, 1), MathF.Round(i.Game.Z, 1)),
				["area_m2"] = MathF.Round(i.Area, 2),
				["colour"] = new JsonArray(MathF.Round(i.Colour.X, 2), MathF.Round(i.Colour.Y, 2), MathF.Round(i.Colour.Z, 2)),
				["reach_m"] = MathF.Round(i.Reach, 1),
				["one_sided"] = i.OneSided,
			}).ToArray()),
		};
	}
}
