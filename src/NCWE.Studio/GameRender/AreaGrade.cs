// SPDX-License-Identifier: GPL-3.0-only
// The colour grading LUT of the place the camera stands in (game render).
// The game grades a frame through the LUT of its environment (GradeLut.cs); a place overrides it with a
// worldTriggerAreaNode whose worldEnvAreaNotifier carries a ColorGradingAreaSettings in params.areaParameters
//. AreaGrade reads those notifiers from the resident sectors near the
// camera, on FogFeed's read chain, once per sector, and keeps each one that sets an LDR LUT: its outline (node
// space points and height), its placement and its priority. AreaGradeState.Current gives the LUT of the highest-priority area
// the camera stands in, with its input and output mapping, else null (the environment's own LUT).
// Not drawn: the fades at the area's edges (horizontal and vertical fade distances, blend times) and the
// notifier's other grading values (lift, gamma, gain, contrast, saturation): an area switches its LUT at its edge.
// The same read hands each SSAOAreaSettings it meets to AmbientOcclusionAreas.cs: one parse per sector serves both.
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Numerics;
using NCWE.Core;
using WolvenKit.RED4.Archive.CR2W;
using WolvenKit.RED4.Types;
using Quaternion = System.Numerics.Quaternion;
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using NCWE.Render;
using NCWE.Formats;

namespace NCWE.Studio;

public static class AreaGrade
{
	private const string Part = "area-grade";

	// Trigger areas whose placement is farther than this from the camera are not read.
	private const float ReadReach = 400f;

	private static readonly ConcurrentDictionary<ulong, bool> Requested = new();

	// From LightNodeFeed's request scan (thread pool): queue the read of a sector that holds trigger areas near the camera.
	internal static void Load(object index, SectorSnapshot sector, Vector3 eye)
	{
		var areas = sector.Placements
			.Where(p => p.Source.NodeType == "worldTriggerAreaNode" && Vector3.Distance(p.Transform.Position, eye) <= ReadReach)
			.Select(p => (Node: p.Source.NodeIndex, p.Transform.Position, p.Transform.Rotation, Scale: Vector3.Abs(p.Transform.Scale)))
			.ToArray();
		if (areas.Length == 0 || !Requested.TryAdd(sector.Resource.Hash, true))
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
			foreach (var a in areas)
			{
				if (a.Node < 0 || a.Node >= streaming.Nodes.Count || streaming.Nodes[a.Node].Chunk is not worldTriggerAreaNode node
					|| node.Outline?.Chunk is not AreaShapeOutline outline || outline.Points.Count < 3)
				{
					continue;
				}
				foreach (var handle in node.Notifiers)
				{
					if (handle?.Chunk is not worldEnvAreaNotifier env || env.Params?.AreaParameters == null)
					{
						continue;
					}
					foreach (var setting in env.Params.AreaParameters)
					{
						if (setting?.Chunk is SSAOAreaSettings ssao)
						{
							AmbientOcclusionAreas.Keep(resource.Path, resource.Hash, a.Node, a.Position, a.Rotation, a.Scale, outline, env, ssao);
							added++;
							continue;
						}
						if (setting?.Chunk is not ColorGradingAreaSettings grading || !grading.Enable)
						{
							continue;
						}
						ResourcePath path = grading.LdrLut.LUT.DepotPath;
						if (path == ResourcePath.Empty)
						{
							continue;
						}
						string lut = path.GetResolvedText() ?? "";
						if (lut.Length == 0)
						{
							StudioLog.Warn(Part, $"{resource.Path} node {a.Node}: LUT hash {(ulong)path} has no known path, left out");
							continue;
						}
						Quaternion rotation = a.Rotation == default ? Quaternion.Identity : Quaternion.Normalize(a.Rotation);
						Vector2[] points = outline.Points.Select(p => new Vector2(p.X, p.Y)).ToArray();
						float bottom = outline.Points.Min(p => (float)p.Z);
						AreaGradeState.Known[(resource.Hash, a.Node)] = new AreaGradeState.Area(a.Position, Quaternion.Inverse(rotation), a.Scale == default ? Vector3.One : a.Scale,
							points, bottom, outline.Height, env.Priority, lut, (int)(Enums.EColorMappingFunction)grading.LdrLut.InputMapping, (int)(Enums.EColorMappingFunction)grading.LdrLut.OutputMapping);
						added++;
						StudioLog.Debug(Part, $"{resource.Path} node {a.Node}: {lut} ({grading.LdrLut.InputMapping} to {grading.LdrLut.OutputMapping}), priority {env.Priority}");
					}
				}
			}
			if (added > 0)
			{
				D3DRenderer.Touch();
			}
		}, $"{resource.Path}: colour grading areas not read");
	}

}
