// SPDX-License-Identifier: GPL-3.0-only
// The light settings in the exported node. Studio's exporter
// (NCWE.Formats ElementNodes.Create, 1.0.0) writes 9 fields of a light: type, colour, temperature, intensity, radius,
// the two angles, shadows, and autoHideDistance for a new light. The rest is NewLight()'s value for a new light and the
// game node's for a copy. ElementNodes.Create hands each node it makes to Apply, so Apply
// runs on the node Studio built, after Studio's own writes.
// - A new light: every carrier field is written, so the fields NewLight() leaves to the class (EV, GI and fog scales,
//   distant light…) carry the value the section showed.
// - A copy of a game light: only the fields the light sets (the carrier's "f"); the others stay the game node's.
// - Intensity: in another unit than lumen, the node takes the unit and the typed number, not Studio's lumen value.
// - autoHideDistance: −1 (auto) leaves Studio's own value: max(30, 8 × radius) for a new light, the node's for a copy.
using System;
using System.Collections.Generic;
using NCWE.Core;
using WolvenKit.RED4.Types;

namespace NCWE.Formats;

public static class LightExport
{
	private const string Part = "lights";

	// Called by ElementNodes.Create. Never throws: a failure logs and leaves Studio's node as Studio built it.
	public static void Apply(worldNode node, AuthoredElement element)
	{
		if (node is not worldStaticLightNode light || element.Properties is not { Kind: ElementKind.Light } p)
		{
			return;
		}
		try
		{
			if (!p.Appearance.StartsWith(LightStore.Prefix, StringComparison.Ordinal))
			{
				return;
			}
			LightCarrier c = LightStore.Peek(p);
			bool copy = element.Template != null;
			int written = 0;
			foreach (LightField f in LightStore.Fields)
			{
				if (f.Studio && f.Key != "intensity")
				{
					continue;
				}
				if (copy && !c.Own.ContainsKey(f.Key) && !(f.Key == "intensity" && c.Own.ContainsKey("unit")))
				{
					continue;
				}
				if (Write(light, f.Key, LightStore.Get(p, c, f.Key)))
				{
					written++;
				}
			}
			// The exporter writes the colour and temperature as set; the light settings above go on top.
			StudioLog.Info(Part, $"export: {element.Name} ({element.Id}) {written} light fields written{(copy ? " over the game node" : "")}");
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, $"export: {element.Name} ({element.Id}) kept Studio's node", ex);
		}
	}

	// One field onto the node. False when the value means "leave it" (auto hide distance) or the key is Studio's.
	internal static bool Write(worldStaticLightNode n, string key, object value)
	{
		double d = value is double x ? x : value is bool b ? (b ? 1 : 0) : 0;
		bool on = value is true;
		string s = value as string ?? "";
		switch (key)
		{
			case "intensity": n.Intensity = (float)d; return true;
			case "unit": n.Unit = Enum.Parse<Enums.ELightUnit>(s); return true;
			case "EV": n.EV = (float)d; return true;
			case "areaShape": n.AreaShape = Enum.Parse<Enums.EAreaLightShape>(s); return true;
			case "sourceRadius": n.SourceRadius = (float)d; return true;
			case "capsuleLength": n.CapsuleLength = (float)d; return true;
			case "areaTwoSided": n.AreaTwoSided = on; return true;
			case "attenuation": n.Attenuation = Enum.Parse<Enums.rendLightAttenuation>(s); return true;
			case "envColorGroup": n.EnvColorGroup = Enum.Parse<Enums.EEnvColorGroup>(s); return true;
			case "enableLocalShadowsForceStaticsOnly": n.EnableLocalShadowsForceStaticsOnly = on; return true;
			case "shadowSoftnessMode": n.ShadowSoftnessMode = Enum.Parse<Enums.ELightShadowSoftnessMode>(s); return true;
			case "shadowFadeDistance": n.ShadowFadeDistance = (float)d; return true;
			case "shadowFadeRange": n.ShadowFadeRange = (float)d; return true;
			case "contactShadows": n.ContactShadows = Enum.Parse<Enums.rendContactShadowReciever>(s); return true;
			case "shadowAngle": n.ShadowAngle = (float)d; return true;
			case "shadowRadius": n.ShadowRadius = (float)d; return true;
			case "lightChannel": n.LightChannel = (Enums.rendLightChannel)(ushort)d; return true;
			case "sceneDiffuse": n.SceneDiffuse = on; return true;
			case "sceneSpecularScale": n.SceneSpecularScale = Byte(d); return true;
			case "roughnessBias": n.RoughnessBias = (sbyte)Math.Clamp(Math.Round(d), -128, 127); return true;
			case "useInTransparents": n.UseInTransparents = on; return true;
			case "useInParticles": n.UseInParticles = on; return true;
			case "scaleVolFog": n.ScaleVolFog = Byte(d); return true;
			case "scaleGI": n.ScaleGI = Byte(d); return true;
			case "scaleEnvProbes": n.ScaleEnvProbes = Byte(d); return true;
			case "allowDistantLight": n.AllowDistantLight = on; return true;
			case "flickerStrength": Flicker(n).FlickerStrength = (float)d; return true;
			case "flickerPeriod": Flicker(n).FlickerPeriod = (float)d; return true;
			case "positionOffset": Flicker(n).PositionOffset = (float)d; return true;
			case "autoHideDistance":
				if (d < 0)
				{
					return false;
				}
				n.AutoHideDistance = (float)d;
				return true;
			case "group": n.Group = Enum.Parse<Enums.rendLightGroup>(s); return true;
			case "colorGroupSaturation": n.ColorGroupSaturation = Byte(d); return true;
			case "clampAttenuation": n.ClampAttenuation = on; return true;
			case "iesProfile":
				if (s.Length == 0)
				{
					return false;
				}
				n.IesProfile = new CResourceAsyncReference<CIESDataResource>(s);
				return true;
			case "areaRectSideA": n.AreaRectSideA = (float)d; return true;
			case "areaRectSideB": n.AreaRectSideB = (float)d; return true;
			case "softness": n.Softness = (float)d; return true;
			case "spotCapsule": n.SpotCapsule = on; return true;
			case "directional": n.Directional = on; return true;
			case "portalAngleCutoff": n.PortalAngleCutoff = Byte(d); return true;
			case "rayTracedShadowsPlatform": n.RayTracedShadowsPlatform = Enum.Parse<Enums.rendRayTracedShadowsPlatform>(s); return true;
			case "rayTracingIntensityScale": n.RayTracingIntensityScale = (float)d; return true;
			case "rayTracingLightSourceRadius": n.RayTracingLightSourceRadius = (float)d; return true;
			case "rayTracingContactShadowRange": n.RayTracingContactShadowRange = (float)d; return true;
			case "pathTracingLightUsage": n.PathTracingLightUsage = Enum.Parse<Enums.rendEPathTracingLightUsage>(s); return true;
			case "pathTracingOverrideScaleGI": n.PathTracingOverrideScaleGI = on; return true;
			case "rtxdiShadowStartingDistance": n.RtxdiShadowStartingDistance = (float)d; return true;
			default: return false;
		}
	}

	private static byte Byte(double d) => (byte)Math.Clamp(Math.Round(d), 0, 255);

	private static rendSLightFlickering Flicker(worldStaticLightNode n) => n.Flicker ??= new rendSLightFlickering { FlickerPeriod = 0.2f };

	// For the checks (view_settings check_light export_preview): the node fields an element would export.
	internal static Dictionary<string, object> Preview(AuthoredElement element)
	{
		var node = ElementNodes.Create(element, null) as worldStaticLightNode ?? new worldStaticLightNode();
		var result = new Dictionary<string, object>(StringComparer.Ordinal);
		foreach (LightField f in LightStore.Fields)
		{
			if (!f.Studio || f.Key == "intensity")
			{
				result[f.Key] = LightStore.Get(element.Properties, f.Key);
			}
		}
		result["unit_exported"] = node.Unit.ToString();
		result["intensity_exported"] = (float)node.Intensity;
		result["spotCapsule_exported"] = (bool)node.SpotCapsule;
		result["lightChannel_exported"] = (double)(uint)(Enums.rendLightChannel)node.LightChannel;
		result["scaleGI_exported"] = (double)(byte)node.ScaleGI;
		result["allowDistantLight_exported"] = (bool)node.AllowDistantLight;
		return result;
	}
}
