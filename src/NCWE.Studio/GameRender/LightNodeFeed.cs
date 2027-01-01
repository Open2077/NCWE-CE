// SPDX-License-Identifier: GPL-3.0-only
// The game lights' own channels.
// Studio reads a game light's colour, radius, angles and intensity, not its `lightChannel`
// (worldStaticLightNode, a rendLightChannel mask). Read around the Arasaka jungle:
// the room's lights carry LC_Channel6 (32) like the volume that holds the room; many lights carry
// only LC_Character and LC_Player (1536), so they light characters, not the set; a few add
// LC_ChannelWorld (256). LightNodeFeed reads the lights of the resident sectors near the camera,
// once per sector and only in the lights-only view (where channels matter), on FogFeed's read
// chain, and keys each light's mask by its game position to the centimetre: Studio's preview
// light is built at that same position (StudioSession.UpdatePreviewLights). A light no node
// matches (placed by the project, or from an effect) takes the channels of the volumes it stands
// in (LightChannels.cs). A mask of 0 is taken as the world channel (inferred).
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using NCWE.Core;
using WolvenKit.RED4.Archive.CR2W;
using WolvenKit.RED4.Types;
using Vector3 = System.Numerics.Vector3;
using NCWE.Render;
using NCWE.Formats;
using NCWE.Studio.Session;

namespace NCWE.Studio;

public static class LightNodeFeed
{
	private const string Part = "light-channels";

	// Studio gathers preview lights within 150 m of the camera, plus their radius.
	private const float ReadReach = 250f;

	private readonly record struct LightPlacement(int Node, Vector3 Position, System.Numerics.Quaternion Rotation);

	private static readonly ConditionalWeakTable<SectorSnapshot, LightPlacement[]> Placements = new();

	private static (long Revision, long Draft) _projectKey = (-1, -1);

	// D3 hook R2: every field of each game light node read so far, by (sector hash, node index),
	// keyed by the node's camelCase field names (LightStore.Fields): enums as their names, numbers as
	// double, flags as bool, the colour as #RRGGBB, the light channels as a number.
	private static readonly ConcurrentDictionary<(ulong Sector, int Node), IReadOnlyDictionary<string, object>> Full = new();

	private static readonly ConcurrentDictionary<ulong, bool> RequestedFull = new();

	// Hook R2: all the fields of a game light node, or null while its sector is being read (ask again
	// later). Any view: the read is queued on FogFeed's read chain, never on the caller's thread.
	public static IReadOnlyDictionary<string, object>? ReadNode(SourceAnchor anchor)
	{
		try
		{
			if (Full.TryGetValue((anchor.Sector.Hash, anchor.NodeIndex), out IReadOnlyDictionary<string, object>? fields))
			{
				return fields;
			}
			if (LightNodeState.Index is { } index && RequestedFull.TryAdd(anchor.Sector.Hash, true))
			{
				FogFeed.QueueRead(() =>
				{
					if (ReadSector(index, anchor.Sector) is { } streaming)
					{
						StoreFull(anchor.Sector.Hash, streaming);
						StudioEvents.RaiseNodesRead();
					}
					else
					{
						RequestedFull.TryRemove(anchor.Sector.Hash, out _);
					}
				}, $"{anchor.Sector.Path}: light nodes not read in full");
			}
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "full light node read failed", ex);
		}
		return null;
	}

	private static worldStreamingSector? ReadSector(object index, ResourceIdentity sector)
	{
		if (((GameArchiveIndex)index).ReadBytes(sector.Path) is not byte[] bytes)
		{
			return null;
		}
		using var input = new System.IO.MemoryStream(bytes);
		using var reader = new WolvenKit.RED4.Archive.IO.CR2WReader(input);
		reader.ParsingError += SectorReading.Tolerate;
		if (reader.ReadFile(out CR2WFile? file) != WolvenKit.RED4.Archive.IO.EFileReadErrorCodes.NoError || file?.RootChunk is not worldStreamingSector streaming)
		{
			StudioLog.Warn(Part, $"{sector.Path}: not readable as a streaming sector");
			return null;
		}
		return streaming;
	}

	private static void StoreFull(ulong sector, worldStreamingSector streaming)
	{
		for (int i = 0; i < streaming.Nodes.Count; i++)
		{
			if (streaming.Nodes[i].Chunk is worldStaticLightNode n)
			{
				Full[(sector, i)] = FieldsOf(n);
			}
		}
	}

	private static IReadOnlyDictionary<string, object> FieldsOf(worldStaticLightNode n)
	{
		var fields = new Dictionary<string, object>(StringComparer.Ordinal);
		Type type = n.GetType();
		foreach (NCWE.Core.LightField field in NCWE.Core.LightStore.Fields)
		{
			object? raw = field.Key switch
			{
				"flickerStrength" => n.Flicker?.FlickerStrength,
				"flickerPeriod" => n.Flicker?.FlickerPeriod,
				"positionOffset" => n.Flicker?.PositionOffset,
				"lightChannel" => (double)Convert.ToUInt64((Enums.rendLightChannel)n.LightChannel),
				// Reflection stays: the other fields of WolvenKit's light node, by the field's name.
				_ => type.GetProperty(field.Key == "EV" ? "EV" : char.ToUpperInvariant(field.Key[0]) + field.Key[1..])?.GetValue(n),
			};
			if (Plain(raw) is { } value)
			{
				fields[field.Key] = value;
			}
		}
		return fields;
	}

	// A WolvenKit value as a plain one: double, bool, string (enum names, #RRGGBB).
	private static object? Plain(object? raw) => raw switch
	{
		null => null,
		double d => d,
		CBool b => (bool)b,
		CFloat f => (double)(float)f,
		CUInt8 u8 => (double)(byte)u8,
		CInt8 i8 => (double)(sbyte)i8,
		CUInt16 u16 => (double)(ushort)u16,
		CInt16 i16 => (double)(short)i16,
		CUInt32 u32 => (double)(uint)u32,
		CInt32 i32 => (double)(int)i32,
		CColor c => $"#{(byte)c.Red:X2}{(byte)c.Green:X2}{(byte)c.Blue:X2}",
		IRedEnum e => e.ToString(),
		_ => null,
	};

	// Hook R3, from FogFeed.Update (UI thread): rebuild the project lights when the document or a draft changed.
	internal static void UpdateProjectLights(StudioSession session, EditorDocument document)
	{
		try
		{
			var key = (document.Revision, NCWE.Studio.LightDraft.Version);
			if (key == _projectKey)
			{
				return;
			}
			_projectKey = key;
			var project = new Dictionary<(long, long, long), LightNodeState.LightNode>();
			if (session.Elements is System.Collections.IDictionary elements)
			{
				foreach (object value in elements.Values)
				{
					if (value is AuthoredElement element && element.Properties.Kind == ElementKind.Light)
					{
						ElementProperties properties = NCWE.Studio.LightDraft.PropertiesOf(element);
						project[LightNodeState.Key(element.Transform.Position)] = FromEffective(NCWE.Core.LightStore.Effective(properties), element.Transform.Rotation);
					}
				}
			}
			LightNodeState._project = project;
			Interlocked.Increment(ref LightNodeState._version);
			D3DRenderer.Touch();
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "project lights not read for the preview", ex);
		}
	}

	private static LightNodeState.LightNode FromEffective(Dictionary<string, object> v, System.Numerics.Quaternion rotation)
	{
		float F(string k, float fallback = 0f) => v.TryGetValue(k, out object? o) && o is double d ? (float)d : fallback;
		string S(string k, string fallback) => v.TryGetValue(k, out object? o) && o is string s ? s : fallback;
		bool B(string k, bool fallback) => v.TryGetValue(k, out object? o) && o is bool b ? b : fallback;
		uint channels = (uint)F("lightChannel");
		string hex = S("color", "#FFFFFF").TrimStart('#');
		Vector3 colour = hex.Length == 6 && int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out int rgb)
			? new Vector3((rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF) / 255f : Vector3.One;
		Vector3 axis = Vector3.Normalize(Coordinates.GameToView(Vector3.Transform(Vector3.UnitX, rotation == default ? System.Numerics.Quaternion.Identity : System.Numerics.Quaternion.Normalize(rotation))));
		return new LightNodeState.LightNode(channels == 0 ? 256u : channels, B("enableLocalShadows", false), B("enableLocalShadowsForceStaticsOnly", false),
			F("shadowFadeDistance", 10f), F("shadowFadeRange", 5f), F("scaleVolFog", 100f), F("sourceRadius", 0.05f), S("areaShape", "ALS_Capsule"),
			S("unit", "LU_Lumen"), F("intensity"), F("EV"), F("capsuleLength"), F("temperature", -1f), colour, S("envColorGroup", "ECG_Default"),
			S("type", "LT_Point"), S("attenuation", "LA_InverseSquare"), B("sceneDiffuse", true), F("sceneSpecularScale", 100f), axis,
			S("shadowSoftnessMode", "LSSM_Default"), B("areaTwoSided", true), F("flickerStrength"), F("flickerPeriod", 0.2f),
			F("innerAngle"), F("outerAngle", 180f), Vector3.Normalize(Coordinates.GameToView(Vector3.Transform(Vector3.UnitY, rotation == default ? System.Numerics.Quaternion.Identity : System.Numerics.Quaternion.Normalize(rotation)))),
			B("clampAttenuation", false), B("spotCapsule", false), F("autoHideDistance", -1f), F("scaleGI", 100f), F("softness", 2f), F("roughnessBias"));
	}

	private static readonly ConcurrentDictionary<ulong, bool> Requested = new();

	internal static int _scanning;

	// A pass came while a scan was running: the next pass scans again (FogFeed.FeedChanged).
	internal static int _dropped;

	// Called by FogFeed.Update (UI thread) when the view is lights-only.
	internal static void Update(EditorDocument document, object? index, Vector3 eye)
	{
		try
		{
			if (index == null)
			{
				return;
			}
			// The scan below takes up to 191 ms when the view goes to night at the city hall (267
			// resident sectors, logged as "request scan"). The UI thread only copies the resident list; one scan at a time runs on the thread pool.
			if (Interlocked.CompareExchange(ref _scanning, 1, 0) != 0)
			{
				Volatile.Write(ref _dropped, 1);
				return;
			}
			GradeFeed.Request(index);
			SectorSnapshot[] resident = document.ResidentSectors.Values.ToArray();
			System.Threading.Tasks.Task.Run(() =>
			{
				long started = System.Diagnostics.Stopwatch.GetTimestamp();
				try
				{
					var wanted = resident
						.Where(SectorIndex.Ready)
						.Select(sector => (sector, lights: LightsOf(sector)))
						.Where(e => e.lights.Length > 0 && !Requested.ContainsKey(e.sector.Resource.Hash)
							&& e.lights.Any(l => Vector3.Distance(l.Position, eye) <= ReadReach))
						.ToArray();
					Array.ForEach(wanted, e => Load(index, e.sector.Resource, e.lights));
					foreach (SectorSnapshot sector in resident)
					{
						if (SectorIndex.Ready(sector))
						{
							AdLights.Load(index, sector, eye);
							AreaGrade.Load(index, sector, eye);
							EmissiveLights.Load(index, sector, eye);
						}
					}
					double ms = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
					if (ms > 50)
					{
						StudioLog.Debug(Part, $"request scan took {ms:F1} ms off the UI thread: {resident.Length} resident, {wanted.Length} sector(s) requested");
					}
				}
				catch (Exception ex)
				{
					StudioLog.Error(Part, "light channel request scan failed", ex);
				}
				finally
				{
					Volatile.Write(ref _scanning, 0);
					if (Interlocked.Exchange(ref _dropped, 0) == 1)
					{
						FogFeed.FeedChanged();
					}
				}
			});
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "light channel requests failed", ex);
		}
	}

	// For the indexing worker (SectorIndex.cs).
	internal static void IndexSector(SectorSnapshot sector) => LightsOf(sector);

	private static LightPlacement[] LightsOf(SectorSnapshot sector)
	{
		return Placements.GetValue(sector, s => s.Placements
			.Where(p => p.Source.NodeType == "worldStaticLightNode")
			.Select(p => new LightPlacement(p.Source.NodeIndex, p.Transform.Position, p.Transform.Rotation))
			.ToArray());
	}

	private static void Load(object index, ResourceIdentity sector, LightPlacement[] lights)
	{
		if (!Requested.TryAdd(sector.Hash, true))
		{
			return;
		}
		FogFeed.QueueRead(() =>
		{
			if (((GameArchiveIndex)index).ReadBytes(sector.Path) is not byte[] bytes)
			{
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
			LightNodeState.LightNode[] read2 = lights
				.Where(l => l.Node >= 0 && l.Node < streaming.Nodes.Count && streaming.Nodes[l.Node].Chunk is worldStaticLightNode)
				.Select(l =>
				{
					var n = (worldStaticLightNode)streaming.Nodes[l.Node].Chunk!;
					ulong mask = Convert.ToUInt64((Enums.rendLightChannel)n.LightChannel);
					var node = new LightNodeState.LightNode(mask == 0 ? 256u : (uint)mask, n.EnableLocalShadows, n.EnableLocalShadowsForceStaticsOnly,
						n.ShadowFadeDistance, n.ShadowFadeRange, (byte)n.ScaleVolFog, n.SourceRadius, n.AreaShape.ToString(), n.Unit.ToString(), n.Intensity, n.EV, n.CapsuleLength,
						n.Temperature, new System.Numerics.Vector3(n.Color.Red, n.Color.Green, n.Color.Blue) / 255f, n.EnvColorGroup.ToString(),
						n.Type.ToString(), n.Attenuation.ToString(), n.SceneDiffuse, (byte)n.SceneSpecularScale,
						Vector3.Normalize(Coordinates.GameToView(Vector3.Transform(Vector3.UnitX, l.Rotation == default ? System.Numerics.Quaternion.Identity : System.Numerics.Quaternion.Normalize(l.Rotation)))), n.ShadowSoftnessMode.ToString(), n.AreaTwoSided,
						n.Flicker?.FlickerStrength ?? 0f, n.Flicker?.FlickerPeriod ?? 0f, n.InnerAngle, n.OuterAngle,
						Vector3.Normalize(Coordinates.GameToView(Vector3.Transform(Vector3.UnitY, l.Rotation == default ? System.Numerics.Quaternion.Identity : System.Numerics.Quaternion.Normalize(l.Rotation)))),
						n.ClampAttenuation, n.SpotCapsule, n.AutoHideDistance, (byte)n.ScaleGI, n.Softness, (sbyte)n.RoughnessBias);
					LightNodeState.Lights[LightNodeState.Key(l.Position)] = node;
					Interlocked.Increment(ref LightNodeState._version);
					return node;
				})
				.ToArray();
			StudioLog.Debug(Part, $"{sector.Path}: {read2.Length} of {lights.Length} light(s) read; "
				+ $"{read2.Count(n => n.Shadows)} cast shadows (fade {string.Join("/", read2.Where(n => n.Shadows).Select(n => $"{n.ShadowFadeDistance:G3}").Distinct().Take(4))}); "
				+ $"scaleVolFog {string.Join(", ", read2.GroupBy(n => n.ScaleVolFog).OrderByDescending(g => g.Count()).Take(5).Select(g => $"{g.Key} x{g.Count()}"))}; "
				+ $"shapes {string.Join(", ", read2.GroupBy(n => n.AreaShape).Select(g => $"{g.Key} x{g.Count()}"))}; "
				+ $"units {string.Join(", ", read2.GroupBy(n => n.Unit).Select(g => $"{g.Key} x{g.Count()}"))}; "
				+ $"source radius > 0: {read2.Count(n => n.SourceRadius > 0)}; "
				+ $"temperature set: {read2.Count(n => n.Temperature > 0)} (with a non-white colour: {read2.Count(n => n.Temperature > 0 && n.Color != System.Numerics.Vector3.One)}; "
				+ $"values {string.Join("/", read2.Where(n => n.Temperature > 0).Select(n => $"{n.Temperature:F0}").Distinct().Take(6))}); "
				+ $"non-white colour without temperature: {read2.Count(n => n.Temperature <= 0 && n.Color != System.Numerics.Vector3.One)}; "
				+ $"colour groups {string.Join(", ", read2.GroupBy(n => n.EnvColorGroup).Select(g => $"{g.Key} x{g.Count()}"))}; "
				+ $"types {string.Join(", ", read2.GroupBy(n => n.Type).Select(g => $"{g.Key} x{g.Count()}"))}; "
				+ $"attenuation {string.Join(", ", read2.GroupBy(n => n.Attenuation).Select(g => $"{g.Key} x{g.Count()}"))}; "
				+ $"area one-sided: {read2.Count(n => n.Type == "LT_Area" && !n.AreaTwoSided)} of {read2.Count(n => n.Type == "LT_Area")}");
		}, $"{sector.Path}: light channels not read");
	}
}
