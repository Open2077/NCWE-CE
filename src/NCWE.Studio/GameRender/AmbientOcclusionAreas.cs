// SPDX-License-Identifier: GPL-3.0-only
// The environment areas' ambient occlusion settings.
// A place changes the game's ambient occlusion with a
// worldTriggerAreaNode whose worldEnvAreaNotifier carries an SSAOAreaSettings in params.areaParameters (for example
// two such areas in the Arasaka tower, sector exterior_-3_0_0_3, nodes 163 and 165).
// - Read: AreaGrade's read of the trigger areas near the camera (AreaGrade.cs, one parse per sector on FogFeed's read
//   chain) hands each SSAOAreaSettings it meets to Keep: its outline, placement, priority, fades and the fields set.
// - Base: the world's own values (the master environment, AmbientOcclusion.cs AoDiffuseStrength, AoSpecularStrength).
//   Every curve read is one key, a constant [read]: the base stays two constants, no hour table.
// - In force (InForce, once per drawn frame, from the camera's game position): the highest-priority area holding the camera,
//   faded in over its horizontalFadeDistance and verticalFadeDistance from its outline (every area read has 0: a hard edge).
//   Its set fields replace the base, blended by the fade: enable off takes the occlusion off (both strengths to 0, and no pass
//   once fully inside), coneAoDiffuseStrength, coneAoSpecularStrength (a curve evaluated at the hour, linearly between keys,
//   wrapping at 24). qualityLevel and hierarchyDepth cap the menu's level once the area is more than half in force:
//   VeryLow and Low cap it at Low, Medium at Medium, High and VeryHigh leave High [inferred: what the engine does with them
//   is in no file read]; hierarchyDepth caps the levels of the hierarchy.
// - Not mapped: the tolerances and rejectionFalloff (null in every file read), normalsEnable (Studio has no normal buffer),
//   coneAoSpecularTreshold (meaning unknown), lightAoDiffuseStrength (null in the master environment: the lamps' diffuse is
//   not occluded), foliageDimDiffuse and foliageDimSpecular (Studio marks no foliage). lightAoSpecularStrength is mapped like
//   coneAoSpecularStrength: the lamps' specular occlusion.
// - Cost: a walk over the areas kept (a handful) per drawn frame, constants only; nothing on the GPU.
// Key: effects.ao_areas (default on; off: the base values everywhere). Reply: effects.ao_state.area, diffuse, specular.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using WolvenKit.RED4.Types;
using Quaternion = System.Numerics.Quaternion;
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using NCWE.Core;
using NCWE.Render;

namespace NCWE.Studio;

public static class AmbientOcclusionAreas
{
	private const string Part = "ambient-occlusion";

	// From AreaGrade's read (FogFeed's read chain): keep an area's SSAOAreaSettings.
	internal static void Keep(string sector, ulong sectorHash, int node, Vector3 position, Quaternion rotation, Vector3 scale, AreaShapeOutline outline,
		worldEnvAreaNotifier env, SSAOAreaSettings settings)
	{
		Quaternion turn = rotation == default ? Quaternion.Identity : Quaternion.Normalize(rotation);
		int quality = (int)(Enums.ESSAOQualityLevel)settings.QualityLevel;
		var area = new AmbientOcclusionAreaState.Area($"{System.IO.Path.GetFileNameWithoutExtension(sector)} node {node}", position, Quaternion.Inverse(turn),
			scale == default ? Vector3.One : scale, outline.Points.Select(p => new Vector2(p.X, p.Y)).ToArray(), outline.Points.Min(p => (float)p.Z),
			outline.Height, env.Priority, env.HorizontalFadeDistance, env.VerticalFadeDistance, settings.Enable,
			quality <= 1 ? 1 : quality == 2 ? 2 : 3, Math.Max(1, (int)settings.HierarchyDepth), Keys(settings.ConeAoDiffuseStrength), Keys(settings.ConeAoSpecularStrength),
			Keys(settings.LightAoSpecularStrength));
		AmbientOcclusionAreaState.Known[(sectorHash, node)] = area;
		StudioLog.Debug(Part, $"{area.Name}: enable {area.Enable}, priority {area.Priority}, level cap {area.LevelCap}, depth {area.DepthCap}, "
			+ $"diffuse {Describe(area.Diffuse)}, specular {Describe(area.Specular)}, lamp specular {Describe(area.LightSpecular)}");
	}

	private static (float, float)[]? Keys(CLegacySingleChannelCurve<CFloat>? curve)
	{
		if (curve == null)
		{
			return null;
		}
		var keys = new List<(float, float)>();
		foreach (IRedCurvePoint point in curve)
		{
			if (point is CurvePoint<CFloat> key)
			{
				keys.Add(((float)key.Point, (float)key.Value));
			}
		}
		return keys.Count == 0 ? null : keys.OrderBy(k => k.Item1).ToArray();
	}

	private static string Describe((float Hour, float Value)[]? keys) => keys == null ? "base" : string.Join(" ", keys.Select(k => $"{k.Hour:0.##}h={k.Value:0.###}"));

}
