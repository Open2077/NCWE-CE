// SPDX-License-Identifier: GPL-3.0-only
// The lights of advertisement screens.
// A worldAdvertisementNode is a static mesh plus lightsData, an array of full light definitions
// (worldAdvertisementLightData: local transform, type, colour, radius, unit, intensity, EV,
// temperature, light channel, attenuation, area shape, shadows, flicker). The game draws those
// lights, so a screen lights the street around it; Studio reads the mesh only, and in its preview
// a screen lights nothing.
// AdLights reads the lightsData of the advertisement nodes of the resident sectors near the camera,
// on FogFeed's read chain, once per sector. Each light is placed by its node's placement and its own
// local transform, and its values are registered with LightNodeFeed under its game position, so the
// lights' units, shapes, channels, shadows and flicker draw it like any game light.
// StudioSession.UpdatePreviewLights calls Append right after it clears
// its list, so the advertisement lights enter the same distance sort and the same 256-light cap.
// What a screen shows (adGroupTDBID, resolved by the game at play time) is not drawn.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using NCWE.Core;
using WolvenKit.RED4.Archive.CR2W;
using WolvenKit.RED4.Types;
using Quaternion = System.Numerics.Quaternion;
using Vector3 = System.Numerics.Vector3;
using NCWE.Render;
using NCWE.Formats;

namespace NCWE.Studio;

public static class AdLights
{
	private const string Part = "ad-lights";

	// Sectors farther than this from the camera are not read: the preview keeps lights within 150 m.
	private const float ReadReach = 200f;

	private sealed record AdLight(Vector3 Game, Vector3 ViewDirection, float Radius, Vector3 Colour, float Intensity, bool Spot, float CosOuter, float CosInner);

	private static readonly ConcurrentDictionary<(ulong Sector, int Node, int Light), AdLight> Known = new();

	private static readonly ConcurrentDictionary<ulong, bool> Requested = new();

	private static bool _appendBroken;

	public static int Count => Known.Count;

	// The known lights' positions hashed by NearCell-metre cells, rebuilt once after each sector's lights are read:
	// Near reads only the cells its sphere overlaps (at most eight for the 2.5 m test) instead of copying and
	// scanning every light (Known.Values copies the dictionary at each call).
	private const float NearCell = 5f;

	private static Dictionary<(int, int, int), List<Vector3>> _nearCells = new Dictionary<(int, int, int), List<Vector3>>();

	private static int CellOf(float v) => (int)MathF.Floor(v / NearCell);

	private static void IndexNear()
	{
		var cells = new Dictionary<(int, int, int), List<Vector3>>();
		foreach (AdLight a in Known.Values)
		{
			var key = (CellOf(a.Game.X), CellOf(a.Game.Y), CellOf(a.Game.Z));
			if (!cells.TryGetValue(key, out List<Vector3>? list))
			{
				cells[key] = list = new List<Vector3>();
			}
			list.Add(a.Game);
		}
		_nearCells = cells;
	}

	// True when an advertisement light stands within this many metres of a game position.
	internal static bool Near(Vector3 game, float metres)
	{
		Dictionary<(int, int, int), List<Vector3>> cells = _nearCells;
		float r2 = metres * metres;
		for (int x = CellOf(game.X - metres), x1 = CellOf(game.X + metres); x <= x1; x++)
		{
			for (int y = CellOf(game.Y - metres), y1 = CellOf(game.Y + metres); y <= y1; y++)
			{
				for (int z = CellOf(game.Z - metres), z1 = CellOf(game.Z + metres); z <= z1; z++)
				{
					if (cells.TryGetValue((x, y, z), out List<Vector3>? list))
					{
						foreach (Vector3 p in list)
						{
							if (Vector3.DistanceSquared(p, game) <= r2)
							{
								return true;
							}
						}
					}
				}
			}
		}
		return false;
	}

	// From LightNodeFeed's request scan (thread pool): queue the reads of the sectors that hold
	// advertisement nodes near the camera.
	internal static void Load(object index, SectorSnapshot sector, Vector3 eye)
	{
		var ads = sector.Placements
			.Where(p => p.Source.NodeType == "worldAdvertisementNode" && Vector3.Distance(p.Transform.Position, eye) <= ReadReach)
			.Select(p => (Node: p.Source.NodeIndex, p.Transform.Position, p.Transform.Rotation))
			.ToArray();
		if (ads.Length == 0 || !Requested.TryAdd(sector.Resource.Hash, true))
		{
			return;
		}
		ResourceIdentity resource = sector.Resource;
		FogFeed.QueueRead(() =>
		{
			if (((GameArchiveIndex)index).ReadBytes(resource.Path) is not byte[] bytes)
			{
				return;
			}
			using var input = new System.IO.MemoryStream(bytes);
			using var reader = new WolvenKit.RED4.Archive.IO.CR2WReader(input);
			reader.ParsingError += SectorReading.Tolerate;
			if (reader.ReadFile(out CR2WFile? file) != WolvenKit.RED4.Archive.IO.EFileReadErrorCodes.NoError || file?.RootChunk is not worldStreamingSector streaming)
			{
				StudioLog.Warn(Part, $"{resource.Path}: not readable as a streaming sector");
				return;
			}
			int added = 0;
			foreach (var ad in ads)
			{
				if (ad.Node < 0 || ad.Node >= streaming.Nodes.Count || streaming.Nodes[ad.Node].Chunk is not worldAdvertisementNode node)
				{
					continue;
				}
				Quaternion placement = ad.Rotation == default ? Quaternion.Identity : Quaternion.Normalize(ad.Rotation);
				for (int k = 0; k < node.LightsData.Count; k++)
				{
					worldAdvertisementLightData d = node.LightsData[k];
					if (!d.IsEnabled)
					{
						continue;
					}
					var local = new Vector3(d.Transform.Position.X, d.Transform.Position.Y, d.Transform.Position.Z);
					var turn = new Quaternion(d.Transform.Orientation.I, d.Transform.Orientation.J, d.Transform.Orientation.K, d.Transform.Orientation.R);
					Quaternion rotation = Quaternion.Normalize(placement * (turn == default ? Quaternion.Identity : Quaternion.Normalize(turn)));
					Vector3 game = ad.Position + Vector3.Transform(local, placement);
					ulong mask = Convert.ToUInt64((Enums.rendLightChannel)d.LightChannel);
					var colour = new Vector3(d.Color.Red, d.Color.Green, d.Color.Blue) / 255f;
					Vector3 axis = Vector3.Normalize(Coordinates.GameToView(Vector3.Transform(Vector3.UnitX, rotation)));
					LightNodeState.Register(game, new LightNodeState.LightNode(mask == 0 ? 256u : (uint)mask, d.EnableLocalShadows, d.EnableLocalShadowsForceStaticsOnly,
						d.ShadowFadeDistance, d.ShadowFadeRange, (byte)d.ScaleVolFog, d.SourceRadius, d.AreaShape.ToString(), d.Unit.ToString(), d.Intensity, d.EV, d.CapsuleLength,
						d.Temperature, colour, d.EnvColorGroup.ToString(), d.Type.ToString(), d.Attenuation.ToString(), d.SceneDiffuse, (byte)d.SceneSpecularScale,
						axis, d.ShadowSoftnessMode.ToString(), d.AreaTwoSided, d.Flicker?.FlickerStrength ?? 0f, d.Flicker?.FlickerPeriod ?? 0f,
						d.InnerAngle, d.OuterAngle, Vector3.Normalize(Coordinates.GameToView(Vector3.Transform(Vector3.UnitY, rotation))), d.ClampAttenuation, d.SpotCapsule, ScaleGI: (byte)d.ScaleGI, Softness: d.Softness, RoughnessBias: (sbyte)d.RoughnessBias));
					bool spot = d.Type.ToString() == "LT_Spot";
					Vector3 direction = Vector3.Normalize(Coordinates.GameToView(Vector3.Transform(Vector3.UnitY, rotation)));
					Known[(resource.Hash, ad.Node, k)] = new AdLight(game, direction, d.Radius, colour, d.Intensity, spot,
						MathF.Cos(Math.Min((float)d.OuterAngle, 179f) * MathF.PI / 360f), MathF.Cos(Math.Min((float)d.InnerAngle, 179f) * MathF.PI / 360f));
					added++;
				}
			}
			StudioLog.Debug(Part, $"{resource.Path}: {ads.Length} advertisement node(s), {added} light(s) read");
			if (added > 0)
			{
				IndexNear();
				D3DRenderer.Touch();
			}
		}, $"{resource.Path}: advertisement lights not read");
	}

	// From StudioSession.UpdatePreviewLights, right after it clears its list: the
	// advertisement lights within reach, with their view-space distance for the session's sort.
	// The colour follows Studio's own rule for a light (colour x intensity / 45); with the lights'
	// units on, UploadPreviewLights replaces it from the node registered above.
	public static void Append(List<(float, D3DRenderer.PreviewLight)> scratch)
	{
		StageLights.Append(scratch);
		EmissiveLights.Append(scratch);
		if (_appendBroken || Known.IsEmpty)
		{
			return;
		}
		try
		{
			Vector3 eye = Coordinates.GameToView(FogFeedState.LastEye);
			foreach (AdLight a in Known.Values)
			{
				Vector3 view = Coordinates.GameToView(a.Game);
				float distance = Vector3.Distance(view, eye);
				if (distance - a.Radius > 150f)
				{
					continue;
				}
				scratch.Add((distance, new D3DRenderer.PreviewLight
				{
					Position = view,
					Radius = a.Radius,
					Color = a.Colour * (a.Intensity / 45f),
					Spot = a.Spot ? 1 : 0,
					Direction = a.ViewDirection,
					CosOuter = a.Spot ? a.CosOuter : -1f,
					CosInner = a.Spot ? a.CosInner : 1f,
				}));
			}
		}
		catch (Exception ex)
		{
			_appendBroken = true;
			StudioLog.Error(Part, "advertisement lights left out of the preview from now on", ex);
		}
	}
}
