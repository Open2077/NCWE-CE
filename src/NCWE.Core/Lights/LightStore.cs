// SPDX-License-Identifier: GPL-3.0-only
// The light settings, their store.
// Studio keeps eight fields of a light in ElementProperties: type, colour, temperature, intensity (lm), radius, the
// two angles and shadows. The 46 other fields of worldStaticLightNode, the unit and the look ride in the light's
// ElementProperties.Appearance, as "lp1:" + compact JSON, the carrier. Studio never reads Appearance for a light
// (ElementProperties.Validated, ElementNodes.Create and the Outliner use it for doors and entities only), and a string
// field of the record travels with no hook: undo keeps whole ChangeSet snapshots, the collaboration delta compares the
// records, the project, prefab and clipboard serialise them. An original Studio keeps it too.
// Carrier: {"v":1,"f":{the fields the light sets},"base":{a copied game node's values},"look":{"id","name","v":{…}}}.
// A field's value: f, else base, else the exporter's NewLight() default (ElementNodes.NewLight, 1.0.0).
// Units: in another unit than lumen, f.intensity holds the typed number and Studio's Intensity its lumen equivalent,
// f.lm the lumen value written; an Intensity that no longer matches f.lm was changed elsewhere and wins.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using NCWE.Core;

namespace NCWE.Core;

public enum LightTab { Light, Shadows, Affects, Flicker, Advanced }

public enum FieldKind { Number, Whole, Flag, Choice, Channels, Resource, Colour }

// Which lights a field applies to; a field that does not apply is hidden: one type at a time has no use for the others.
[Flags]
public enum Fits { Point = 1, Spot = 2, Sphere = 4, Capsule = 8, Area = Sphere | Capsule, All = Point | Spot | Area }

// What the 3D view draws of a field: Drawn, NotDrawn (eye-off mark) or Unknown ("?": no source explains its use).
public enum Mark { Drawn, NotDrawn, Unknown }

public sealed record LightField(string Key, string Label, LightTab Tab, string Group, FieldKind Kind, double Min, double Max, object Default,
	string Unit = "", Fits Fits = Fits.All, Mark Mark = Mark.Drawn, bool Studio = false, string[]? Choices = null, string? Hint = null, bool Log = false)
{
	// −1 means "auto" for this field (shadow angle and radius, ray tracing distances).
	public bool Auto => Kind == FieldKind.Number && Default is double d && d == -1d && Min == -1d;
}

public sealed record LightLook(string Id, string Name, IReadOnlyDictionary<string, object> Values);

public sealed class LightCarrier
{
	public Dictionary<string, object> Own { get; } = new(StringComparer.Ordinal);

	public Dictionary<string, object> Base { get; } = new(StringComparer.Ordinal);

	public LightLook? Look { get; set; }

	public LightCarrier Clone()
	{
		var c = new LightCarrier { Look = Look };
		foreach (var (k, v) in Own)
		{
			c.Own[k] = v;
		}
		foreach (var (k, v) in Base)
		{
			c.Base[k] = v;
		}
		return c;
	}
}

public static class LightStore
{
	public const string Prefix = "lp1:";

	public const string Lumen = "LU_Lumen", Watt = "LU_Watt", Lux = "LU_Lux", Nit = "LU_Nit", Ev100 = "LU_EV100";

	private const double Tau = 2d * Math.PI;

	// Every field of worldStaticLightNode the section shows, in the order of the tabs.
	public static readonly IReadOnlyList<LightField> Fields = BuildFields();

	private static readonly Dictionary<string, LightField> ByKey = Fields.ToDictionary(f => f.Key, StringComparer.Ordinal);

	public static LightField Field(string key) => ByKey[key];

	public static bool Has(string key) => ByKey.ContainsKey(key);

	private static List<LightField> BuildFields()
	{
		const string shape = "Shape", intensity = "Intensity", colour = "Colour";
		string[] types = { "LT_Point", "LT_Spot", "LT_Area" };
		var list = new List<LightField>
		{
			// Light ▸ the diagram header and Shape.
			new("type", L.T("Type"), LightTab.Light, shape, FieldKind.Choice, 0, 0, "LT_Point", Studio: true, Choices: types),
			new("areaShape", L.T("Area shape"), LightTab.Light, shape, FieldKind.Choice, 0, 0, "ALS_Capsule", Fits: Fits.Area, Choices: new[] { "ALS_Sphere", "ALS_Capsule" }),
			new("radius", L.T("Radius"), LightTab.Light, shape, FieldKind.Number, 0.01, 1000, 6d, "m", Studio: true, Log: true, Hint: L.T("Where the light stops. The game fades it to nothing at this distance.")),
			new("outerAngle", L.T("Outer angle"), LightTab.Light, shape, FieldKind.Number, 1, 179, 45d, "°", Fits: Fits.Spot | Fits.Capsule, Studio: true),
			new("innerAngle", L.T("Inner angle"), LightTab.Light, shape, FieldKind.Number, 0, 179, 30d, "°", Fits: Fits.Spot | Fits.Capsule, Studio: true, Hint: L.T("Full brightness inside this cone, fading to the outer angle.")),
			new("sourceRadius", L.T("Source radius"), LightTab.Light, shape, FieldKind.Number, 0.01, 10, 0.05, "m", Hint: L.T("Softens the light, and sizes it in nit and EV100.")),
			new("capsuleLength", L.T("Capsule length"), LightTab.Light, shape, FieldKind.Number, 0, 200, 1d, "m", Fits: Fits.Capsule),
			new("spotCapsule", L.T("Capsule lights a cone"), LightTab.Light, shape, FieldKind.Flag, 0, 0, false, Fits: Fits.Spot | Fits.Capsule, Mark: Mark.NotDrawn, Hint: L.T("Area capsule: light the cone above instead of all around.")),
			new("areaTwoSided", L.T("Two-sided"), LightTab.Light, shape, FieldKind.Flag, 0, 0, true, Fits: Fits.Area),
			new("attenuation", L.T("Falloff"), LightTab.Light, shape, FieldKind.Choice, 0, 0, "LA_InverseSquare", Choices: new[] { "LA_InverseSquare", "LA_Linear" }),
			// Light ▸ Intensity.
			new("unit", L.T("Unit"), LightTab.Light, intensity, FieldKind.Choice, 0, 0, Lumen, Choices: new[] { Lumen, Watt, Lux, Nit, Ev100 }),
			new("intensity", L.T("Intensity"), LightTab.Light, intensity, FieldKind.Number, 0, 1000000, 100d, "lm", Studio: true, Log: true),
			new("EV", L.T("Exposure offset"), LightTab.Light, intensity, FieldKind.Number, -10, 10, 0d, "EV", Hint: L.T("Multiplies the brightness by 2 per stop.")),
			// Light ▸ Colour.
			new("temperature", L.T("Temperature"), LightTab.Light, colour, FieldKind.Number, 1000, 40000, -1d, "K", Studio: true, Hint: L.T("Multiplies the colour filter, as the game does.")),
			new("color", L.T("Colour filter"), LightTab.Light, colour, FieldKind.Colour, 0, 0, "#FFFFFF", Studio: true),
			new("envColorGroup", L.T("Colour group"), LightTab.Light, colour, FieldKind.Choice, 0, 0, "ECG_Default", Mark: Mark.NotDrawn,
				Choices: new[] { "ECG_Default", "ECG_Sky" }.Concat(Enumerable.Range(0, 16).Select(i => "ECG_Group" + i)).ToArray()),
			// Shadows.
			new("enableLocalShadows", L.T("Cast shadows"), LightTab.Shadows, "Shadow map", FieldKind.Flag, 0, 0, false, Studio: true),
			new("enableLocalShadowsForceStaticsOnly", L.T("Statics only"), LightTab.Shadows, "Shadow map", FieldKind.Flag, 0, 0, false, Mark: Mark.NotDrawn, Hint: L.T("Only static objects cast this light's shadow.")),
			new("shadowSoftnessMode", L.T("Edge softness"), LightTab.Shadows, "Shadow map", FieldKind.Choice, 0, 0, "LSSM_Default",
				Choices: new[] { "LSSM_ExtraSoft", "LSSM_Soft", "LSSM_Default", "LSSM_Sharp", "LSSM_ExtraSharp" }),
			new("shadowFadeDistance", L.T("Fade distance"), LightTab.Shadows, "Distance", FieldKind.Number, 0, 500, 10d, "m", Hint: L.T("Distance from the camera where the shadow starts to fade.")),
			new("shadowFadeRange", L.T("Fade range"), LightTab.Shadows, "Distance", FieldKind.Number, 0, 500, 5d, "m"),
			new("contactShadows", L.T("Contact shadows"), LightTab.Shadows, "Contact", FieldKind.Choice, 0, 0, "CSR_None", Mark: Mark.NotDrawn, Choices: new[] { "CSR_None", "CSR_CharacterOnly", "CSR_All" }),
			new("shadowAngle", L.T("Shadow angle"), LightTab.Shadows, "Contact", FieldKind.Number, -1, 180, -1d, "°", Mark: Mark.Unknown),
			new("shadowRadius", L.T("Shadow radius"), LightTab.Shadows, "Contact", FieldKind.Number, -1, 100, -1d, "m", Mark: Mark.Unknown),
			// Affects.
			new("lightChannel", L.T("Light channels"), LightTab.Affects, "Light channels", FieldKind.Channels, 0, 65535, (double)0x87FF),
			new("sceneDiffuse", L.T("Diffuse"), LightTab.Affects, "Surfaces", FieldKind.Flag, 0, 0, true),
			new("sceneSpecularScale", L.T("Specular"), LightTab.Affects, "Surfaces", FieldKind.Whole, 0, 255, 100d, "%"),
			new("roughnessBias", L.T("Roughness bias"), LightTab.Affects, "Surfaces", FieldKind.Whole, -128, 127, 0d, Mark: Mark.NotDrawn),
			new("useInTransparents", L.T("Transparent surfaces"), LightTab.Affects, "Surfaces", FieldKind.Flag, 0, 0, true, Mark: Mark.NotDrawn),
			new("useInParticles", L.T("Particles"), LightTab.Affects, "Surfaces", FieldKind.Flag, 0, 0, true, Mark: Mark.NotDrawn),
			new("scaleVolFog", L.T("Volumetric fog"), LightTab.Affects, "Fog, GI and probes", FieldKind.Whole, 0, 255, 100d, "%"),
			new("scaleGI", L.T("Global illumination"), LightTab.Affects, "Fog, GI and probes", FieldKind.Whole, 0, 255, 100d, "%"),
			new("scaleEnvProbes", L.T("ENV probes"), LightTab.Affects, "Fog, GI and probes", FieldKind.Whole, 0, 255, 100d, "%", Mark: Mark.NotDrawn),
			// Flicker.
			new("flickerStrength", L.T("Strength"), LightTab.Flicker, "Flicker", FieldKind.Number, 0, 1, 0d),
			new("flickerPeriod", L.T("Period"), LightTab.Flicker, "Flicker", FieldKind.Number, 0.01, 10, 0.2, "s"),
			new("positionOffset", L.T("Position offset"), LightTab.Flicker, "Flicker", FieldKind.Number, 0, 1, 0d, Mark: Mark.NotDrawn),
			// Advanced.
			new("autoHideDistance", L.T("Autohide distance"), LightTab.Advanced, "Visibility", FieldKind.Number, -1, 5000, -1d, "m", Mark: Mark.Drawn,
				Hint: L.T("Auto: 8 times the radius, at least 30 m, as Studio exports it.")),
			// The game's distant-lights system, beside the autohide distance (not indirect light).
			new("allowDistantLight", L.T("Distant light"), LightTab.Advanced, "Visibility", FieldKind.Flag, 0, 0, true, Mark: Mark.NotDrawn),
			new("group", L.T("Light group"), LightTab.Advanced, "Visibility", FieldKind.Choice, 0, 0, "LG_Group0", Mark: Mark.NotDrawn, Choices: Enumerable.Range(0, 8).Select(i => "LG_Group" + i).ToArray()),
			new("colorGroupSaturation", L.T("Colour group saturation"), LightTab.Advanced, "Visibility", FieldKind.Whole, 0, 255, 100d, "%", Mark: Mark.NotDrawn),
			new("clampAttenuation", L.T("Clamp falloff"), LightTab.Advanced, "Visibility", FieldKind.Flag, 0, 0, true, Mark: Mark.NotDrawn),
			new("iesProfile", L.T("IES profile"), LightTab.Advanced, "Light profile", FieldKind.Resource, 0, 0, "", Mark: Mark.NotDrawn),
			new("areaRectSideA", L.T("Rectangle side A"), LightTab.Advanced, "Stored, use unknown", FieldKind.Number, 0, 50, 1d, "m", Fits: Fits.Area, Mark: Mark.Unknown),
			new("areaRectSideB", L.T("Rectangle side B"), LightTab.Advanced, "Stored, use unknown", FieldKind.Number, 0, 50, 1d, "m", Fits: Fits.Area, Mark: Mark.Unknown),
			new("softness", L.T("Softness"), LightTab.Advanced, "Stored, use unknown", FieldKind.Number, 0, 10, 2d, Mark: Mark.Unknown),
			new("directional", L.T("Directional"), LightTab.Advanced, "Stored, use unknown", FieldKind.Flag, 0, 0, false, Mark: Mark.Unknown),
			new("portalAngleCutoff", L.T("Portal angle cutoff"), LightTab.Advanced, "Stored, use unknown", FieldKind.Whole, 0, 255, 0d, Mark: Mark.Unknown),
			new("rayTracedShadowsPlatform", L.T("Ray-traced shadows on"), LightTab.Advanced, "Ray and path tracing", FieldKind.Choice, 0, 0, "RLSP_All", Mark: Mark.NotDrawn, Choices: new[] { "RLSP_All", "RLSP_PC", "RLSP_Consoles" }),
			new("rayTracingIntensityScale", L.T("Ray tracing intensity"), LightTab.Advanced, "Ray and path tracing", FieldKind.Number, 0, 10, 1d, "×", Mark: Mark.NotDrawn),
			new("rayTracingLightSourceRadius", L.T("Ray tracing source radius"), LightTab.Advanced, "Ray and path tracing", FieldKind.Number, -1, 10, -1d, "m", Mark: Mark.NotDrawn),
			new("rayTracingContactShadowRange", L.T("Ray tracing contact range"), LightTab.Advanced, "Ray and path tracing", FieldKind.Number, -1, 100, -1d, "m", Mark: Mark.NotDrawn),
			new("pathTracingLightUsage", L.T("Path tracing usage"), LightTab.Advanced, "Ray and path tracing", FieldKind.Choice, 0, 0, "PTLU_Everywhere", Mark: Mark.NotDrawn,
				Choices: new[] { "PTLU_Everywhere", "PTLU_OnlyInPathTracing", "PTLU_ExcludeFromPathTracing" }),
			new("pathTracingOverrideScaleGI", L.T("Path tracing overrides GI"), LightTab.Advanced, "Ray and path tracing", FieldKind.Flag, 0, 0, true, Mark: Mark.NotDrawn),
			new("rtxdiShadowStartingDistance", L.T("RTXDI shadow start"), LightTab.Advanced, "Ray and path tracing", FieldKind.Number, -1, 1000, -1d, "m", Mark: Mark.NotDrawn),
		};
		return list;
	}

	// Group titles, shown through L.T at their use (the keys are English).
	public static string GroupTitle(string group) => group switch
	{
		"Shape" => L.T("Shape"),
		"Intensity" => L.T("Intensity"),
		"Colour" => L.T("Colour"),
		"Shadow map" => L.T("Shadow map"),
		"Distance" => L.T("Distance"),
		"Contact" => L.T("Contact"),
		"Light channels" => L.T("Light channels"),
		"Surfaces" => L.T("Surfaces"),
		"Fog, GI and probes" => L.T("Fog, GI and probes"),
		"Flicker" => L.T("Flicker"),
		"Visibility" => L.T("Visibility"),
		"Light profile" => L.T("Light profile"),
		"Stored, use unknown" => L.T("Stored, use unknown"),
		"Ray and path tracing" => L.T("Ray and path tracing"),
		_ => group,
	};

	// Each group's icon (Segoe Fluent Icons): a ruler for sizes, a bulb for what the light gives, a palette for colour,
	// a shadow for shadows, an eye for what shows, a "?" warning for the fields no source explains.
	public static string GroupGlyph(string group) => group switch
	{
		"Shape" or "Distance" => "",
		"Colour" or "Fog, GI and probes" => "",
		"Shadow map" or "Contact" => "",
		"Light channels" => "",
		"Visibility" => "",
		"Stored, use unknown" => "",
		_ => "",
	};

	// The type's icon, as Studio's Add ▸ Lights and the Outliner show a light.
	public static string TypeGlyph(string type) => type switch
	{
		"LT_Spot" => "",
		"LT_Area" => "",
		_ => "",
	};

	public static string ChoiceLabel(string value) => value switch
	{
		"LT_Point" => L.T("Point"),
		"LT_Spot" => L.T("Spot"),
		"LT_Area" => L.T("Area"),
		"ALS_Sphere" => L.T("Sphere"),
		"ALS_Capsule" => L.T("Capsule"),
		"LA_InverseSquare" => L.T("Inverse square"),
		"LA_Linear" => L.T("Linear"),
		Lumen => "lm",
		Watt => "W",
		Nit => "nit",
		Ev100 => "EV100",
		Lux => "lux",
		"ECG_Default" => L.T("Default"),
		"ECG_Sky" => L.T("Sky"),
		"LSSM_ExtraSoft" => L.T("Extra soft"),
		"LSSM_Soft" => L.T("Soft"),
		"LSSM_Default" => L.T("Default"),
		"LSSM_Sharp" => L.T("Sharp"),
		"LSSM_ExtraSharp" => L.T("Extra sharp"),
		"CSR_None" => L.T("None"),
		"CSR_CharacterOnly" => L.T("Characters"),
		"CSR_All" => L.T("All"),
		"RLSP_All" => L.T("All platforms"),
		"RLSP_PC" => "PC",
		"RLSP_Consoles" => L.T("Consoles"),
		"PTLU_Everywhere" => L.T("Everywhere"),
		"PTLU_OnlyInPathTracing" => L.T("Path tracing only"),
		"PTLU_ExcludeFromPathTracing" => L.T("Not in path tracing"),
		_ when value.StartsWith("ECG_Group", StringComparison.Ordinal) => L.F("Group {0}", value["ECG_Group".Length..]),
		_ when value.StartsWith("LG_Group", StringComparison.Ordinal) => L.F("Group {0}", value["LG_Group".Length..]),
		_ => value,
	};

	// ---- The carrier ----

	public static bool IsLight(ElementProperties? p) => p is { Kind: ElementKind.Light };

	// Parsed carriers by their text instance: an unchanged light is parsed once, not at each frame or refresh. The
	// table holds its strings weakly, so a text no light holds any more leaves with it.
	private static readonly ConditionalWeakTable<string, LightCarrier> Parsed = new();

	private static readonly LightCarrier None = new();

	// The light's carrier, shared and read-only: never change it. Read gives a copy to change.
	public static LightCarrier Peek(ElementProperties p)
	{
		string? text = p.Appearance;
		if (text == null || !text.StartsWith(Prefix, StringComparison.Ordinal))
		{
			return None;
		}
		if (!Parsed.TryGetValue(text, out LightCarrier? c))
		{
			c = Parse(text);
			Parsed.AddOrUpdate(text, c);
		}
		return c;
	}

	// The light's carrier as a copy the caller may change and Write.
	public static LightCarrier Read(ElementProperties p) => Peek(p).Clone();

	private static LightCarrier Parse(string text)
	{
		var c = new LightCarrier();
		try
		{
			if (JsonNode.Parse(text[Prefix.Length..]) is not JsonObject root)
			{
				return c;
			}
			ReadValues(root["f"] as JsonObject, c.Own);
			ReadValues(root["base"] as JsonObject, c.Base);
			if (root["look"] is JsonObject look && look["id"]?.GetValue<string>() is { Length: > 0 } id)
			{
				var values = new Dictionary<string, object>(StringComparer.Ordinal);
				ReadValues(look["v"] as JsonObject, values);
				c.Look = new LightLook(id, look["name"]?.GetValue<string>() ?? id, values);
			}
		}
		catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
		{
			NCWE.Core.StudioLog.Warn("lights", $"light carrier not read, its values are the defaults: {ex.Message}");
		}
		return c;
	}

	public static ElementProperties Write(ElementProperties p, LightCarrier c)
	{
		if (c.Own.Count == 0 && c.Base.Count == 0 && c.Look == null)
		{
			return p.Appearance.StartsWith(Prefix, StringComparison.Ordinal) ? p with { Appearance = "" } : p;
		}
		var root = new JsonObject { ["v"] = 1 };
		if (c.Own.Count > 0)
		{
			root["f"] = WriteValues(c.Own);
		}
		if (c.Base.Count > 0)
		{
			root["base"] = WriteValues(c.Base);
		}
		if (c.Look is { } look)
		{
			root["look"] = new JsonObject { ["id"] = look.Id, ["name"] = look.Name, ["v"] = WriteValues(look.Values) };
		}
		return p with { Appearance = Prefix + root.ToJsonString() };
	}

	private static void ReadValues(JsonObject? o, Dictionary<string, object> into)
	{
		if (o == null)
		{
			return;
		}
		foreach (var (k, v) in o)
		{
			if (v is JsonValue value)
			{
				switch (value.GetValueKind())
				{
					case JsonValueKind.Number:
						into[k] = value.GetValue<double>();
						break;
					case JsonValueKind.True:
					case JsonValueKind.False:
						into[k] = value.GetValue<bool>();
						break;
					case JsonValueKind.String:
						into[k] = value.GetValue<string>();
						break;
				}
			}
		}
	}

	private static JsonObject WriteValues(IReadOnlyDictionary<string, object> values)
	{
		var o = new JsonObject();
		foreach (var (k, v) in values.OrderBy(kv => kv.Key, StringComparer.Ordinal))
		{
			o[k] = v switch
			{
				double d => JsonValue.Create(Math.Round(d, 6)),
				bool b => JsonValue.Create(b),
				string s => JsonValue.Create(s),
				_ => null,
			};
		}
		return o;
	}

	// ---- Values ----

	// The value of one field: Studio's own for its eight, else the carrier's, else the default. Numbers are double,
	// flags bool, choices, colours and resources string.
	public static object Get(ElementProperties p, string key) => Get(p, Peek(p), key);

	public static object Get(ElementProperties p, LightCarrier c, string key)
	{
		switch (key)
		{
			case "type":
				return p.LightType switch { LightKind.Spot => "LT_Spot", LightKind.Area => "LT_Area", _ => "LT_Point" };
			case "color":
				return Hex(p.Color);
			case "temperature":
				return (double)p.Temperature;
			case "radius":
				return (double)p.Radius;
			case "innerAngle":
				return (double)p.InnerAngle;
			case "outerAngle":
				return (double)p.OuterAngle;
			case "enableLocalShadows":
				return p.Shadows;
			case "intensity":
				return IntensityInUnit(p, c);
		}
		if (c.Own.TryGetValue(key, out object? own))
		{
			return own;
		}
		if (FromSettings(p.Light, key) is { } fromLight)
		{
			return fromLight;
		}
		if (c.Base.TryGetValue(key, out object? b))
		{
			return b;
		}
		return Field(key).Default;
	}

	private static object? FromSettings(LightSettings? light, string key) => light is null ? null : key switch
	{
		"unit" => light.Unit,
		"spotCapsule" => light.SpotCapsule is { } sc ? (object)sc : null,
		"lightChannel" => light.Channels is { } ch ? (object)(double)ch : null,
		"scaleGI" => light.ScaleGI is { } gi ? (object)(double)gi : null,
		"allowDistantLight" => light.AllowDistantLight is { } dl ? (object)dl : null,
		_ => null,
	};

	private static LightSettings? ClearSetting(LightSettings? light, string key)
	{
		if (light is null) return null;
		LightSettings next = key switch
		{
			"unit" => light with { Unit = null },
			"spotCapsule" => light with { SpotCapsule = null },
			"lightChannel" => light with { Channels = null },
			"scaleGI" => light with { ScaleGI = null },
			"allowDistantLight" => light with { AllowDistantLight = null },
			_ => light,
		};
		return next.IsEmpty ? null : next;
	}

	// Clears carrier overrides for keys explicitly updated via ElementProperties.Light (e.g. MCP).
	public static ElementProperties ClearCarrierKeys(ElementProperties p, IEnumerable<string> keys)
	{
		if (!p.Appearance.StartsWith(Prefix, StringComparison.Ordinal)) return p;
		LightCarrier c = Read(p);
		bool changed = false;
		foreach (string k in keys)
		{
			if (c.Own.Remove(k)) changed = true;
			if (k == "unit")
			{
				if (c.Own.Remove("intensity")) changed = true;
				if (c.Own.Remove("lm")) changed = true;
			}
		}
		return changed ? Write(p, c) : p;
	}

	public static double Number(ElementProperties p, LightCarrier c, string key) => Get(p, c, key) switch { double d => d, bool b => b ? 1 : 0, _ => 0 };

	public static string Text(ElementProperties p, LightCarrier c, string key) => Get(p, c, key) as string ?? "";

	public static bool Flag(ElementProperties p, LightCarrier c, string key) => Get(p, c, key) is true;

	// Every field's value, for the export, the preview and the table.
	public static Dictionary<string, object> Effective(ElementProperties p)
	{
		LightCarrier c = Peek(p);
		return Fields.ToDictionary(f => f.Key, f => Get(p, c, f.Key), StringComparer.Ordinal);
	}

	public static Fits FitsOf(ElementProperties p, LightCarrier c) => p.LightType switch
	{
		LightKind.Spot => Fits.Spot,
		LightKind.Area => Text(p, c, "areaShape") == "ALS_Sphere" ? Fits.Sphere : Fits.Capsule,
		_ => Fits.Point,
	};

	// Sets one field. Studio's eight go to ElementProperties, the rest to the carrier; a value equal to what the light
	// would have anyway (its base, else the default) leaves the carrier. The result is not validated: the writer is.
	public static ElementProperties Set(ElementProperties p, string key, object value, bool keepNumber = false)
	{
		LightCarrier c = Read(p);
		switch (key)
		{
			case "type":
				return p with { LightType = (string)value switch { "LT_Spot" => LightKind.Spot, "LT_Area" => LightKind.Area, _ => LightKind.Point } };
			case "color":
				return p with { Color = ParseHex((string)value) ?? p.Color };
			case "temperature":
				return p with { Temperature = (float)(double)value };
			case "radius":
				return p with { Radius = (float)(double)value };
			case "innerAngle":
				return p with { InnerAngle = (float)(double)value };
			case "outerAngle":
				return p with { OuterAngle = (float)(double)value };
			case "enableLocalShadows":
				return p with { Shadows = (bool)value };
			case "intensity":
				return SetIntensity(p, c, (double)value);
			case "unit":
				return SetUnit(p with { Light = ClearSetting(p.Light, "unit") }, c, (string)value, keepNumber);
		}
		p = p with { Light = ClearSetting(p.Light, key) };
		SetOwn(c, key, value);
		p = Write(p, c);
		// The source size scales a nit or EV100 light: keep the typed number, so its lumen equivalent follows.
		if (key is "sourceRadius" or "capsuleLength" or "areaShape" && Text(p, c, "unit") is Nit or Ev100 && c.Own.TryGetValue("intensity", out object? typed))
		{
			return SetIntensity(p, c, (double)typed);
		}
		return p;
	}

	private static void SetOwn(LightCarrier c, string key, object value)
	{
		object fallback = c.Base.TryGetValue(key, out object? b) ? b : Field(key).Default;
		if (Same(fallback, value))
		{
			c.Own.Remove(key);
		}
		else
		{
			c.Own[key] = value;
		}
	}

	public static bool Same(object? a, object? b) => (a, b) switch
	{
		(double x, double y) => Math.Abs(x - y) <= 1e-6 * Math.Max(1d, Math.Max(Math.Abs(x), Math.Abs(y))),
		(string x, string y) => string.Equals(x, y, StringComparison.OrdinalIgnoreCase),
		_ => Equals(a, b),
	};

	// ---- Units (the preview's formula, LightUnits.cs; the game's own is not documented) ----

	// The light's luminous intensity in candela from a number in a unit. Nit and EV100 scale with the source's
	// projected area: a sphere pi r², a capsule (area lights only) pi r² + 2 r length, r at least 1 cm.
	public static double CandelaOf(double number, string unit, double sourceRadius, double capsuleLength, bool capsule)
	{
		double r = Math.Max(sourceRadius, 0.01);
		double area = Math.PI * r * r + (capsule ? 2d * r * Math.Max(capsuleLength, 0d) : 0d);
		return unit switch
		{
			Lumen => number / (2d * Tau),
			Watt => number * 683d / (2d * Tau),
			Lux => number,
			Nit => number * area,
			Ev100 => Math.Pow(2d, number - 3d) * area,
			_ => double.NaN,
		};
	}

	public static double NumberOf(double candela, string unit, double sourceRadius, double capsuleLength, bool capsule)
	{
		double one = CandelaOf(1d, unit, sourceRadius, capsuleLength, capsule);
		return unit == Ev100 ? Math.Log2(candela / CandelaOf(3d, Ev100, sourceRadius, capsuleLength, capsule)) + 3d : candela / one;
	}

	private static bool IsCapsule(ElementProperties p, LightCarrier c) => p.LightType == LightKind.Area && Text(p, c, "areaShape") == "ALS_Capsule";

	public static double Candela(ElementProperties p, LightCarrier c) => p.Intensity / (2d * Tau);

	private static double IntensityInUnit(ElementProperties p, LightCarrier c)
	{
		string unit = c.Own.TryGetValue("unit", out object? u) ? (string)u
			: p.Light?.Unit
			?? (c.Base.TryGetValue("unit", out object? bu) ? (string)bu : Lumen);
		if (unit == Lumen)
		{
			return p.Intensity;
		}
		if (c.Own.TryGetValue("intensity", out object? typed) && c.Own.TryGetValue("lm", out object? lm) && Same((double)lm, (double)p.Intensity))
		{
			return (double)typed;
		}
		// Changed elsewhere (MCP, Studio's own field): the lumen value wins, shown in the light's unit.
		return NumberOf(Candela(p, c), unit, Number(p, c, "sourceRadius"), Number(p, c, "capsuleLength"), IsCapsule(p, c));
	}

	private static ElementProperties SetIntensity(ElementProperties p, LightCarrier c, double number)
	{
		string unit = Text(p, c, "unit");
		if (unit is Lumen or "")
		{
			c.Own.Remove("intensity");
			c.Own.Remove("lm");
			return Write(p with { Intensity = (float)number }, c);
		}
		double cd = CandelaOf(number, unit, Number(p, c, "sourceRadius"), Number(p, c, "capsuleLength"), IsCapsule(p, c));
		float lm = (float)Math.Clamp(cd * 2d * Tau, 0d, 1000000d);
		c.Own["intensity"] = number;
		c.Own["lm"] = (double)lm;
		return Write(p with { Intensity = lm }, c);
	}

	// Choosing a unit converts the number so the light keeps its brightness; keepNumber (Alt+choose) keeps it.
	private static ElementProperties SetUnit(ElementProperties p, LightCarrier c, string unit, bool keepNumber)
	{
		double typed = IntensityInUnit(p, c);
		double cd = Candela(p, c);
		SetOwn(c, "unit", unit);
		ElementProperties q = Write(p, c);
		LightCarrier qc = Read(q);
		double number = keepNumber ? typed : NumberOf(cd, unit, Number(q, qc, "sourceRadius"), Number(q, qc, "capsuleLength"), IsCapsule(q, qc));
		return SetIntensity(q, qc, Math.Round(number, unit == Ev100 ? 2 : 3));
	}

	// The number this light would show in another unit, for the unit menu.
	public static double InUnit(ElementProperties p, string unit)
	{
		LightCarrier c = Peek(p);
		return NumberOf(Candela(p, c), unit, Number(p, c, "sourceRadius"), Number(p, c, "capsuleLength"), IsCapsule(p, c));
	}

	// A game node's values (LightNodeFeed.ReadNode) as the light's base: what a game light shows, and what a
	// copy keeps through paste and prefabs (Studio drops the template there). Studio reads a node's intensity raw and
	// calls it lumen: in another unit, the raw number becomes the typed one and Studio's Intensity its lumen equivalent.
	public static ElementProperties WithNode(ElementProperties p, IReadOnlyDictionary<string, object> node)
	{
		LightCarrier c = Read(p);
		foreach (LightField f in Fields)
		{
			if (!f.Studio && f.Key != "intensity" && node.TryGetValue(f.Key, out object? v) && v is double or bool or string)
			{
				c.Base[f.Key] = v;
			}
		}
		string unit = node.TryGetValue("unit", out object? u) && u is string us ? us : Lumen;
		if (unit is Lumen or Lux || c.Own.ContainsKey("intensity"))
		{
			return Write(p, c);
		}
		double raw = node.TryGetValue("intensity", out object? i) && i is double d ? d : p.Intensity;
		double cd = CandelaOf(raw, unit, Number(p, c, "sourceRadius"), Number(p, c, "capsuleLength"), p.LightType == LightKind.Area && Text(p, c, "areaShape") == "ALS_Capsule");
		float lm = (float)Math.Clamp(cd * 2d * Tau, 0d, 1000000d);
		c.Own["intensity"] = raw;
		c.Own["lm"] = (double)lm;
		return Write(p with { Intensity = lm }, c);
	}

	public static bool HasBase(ElementProperties p) => Peek(p).Base.Count > 0;

	// ---- Looks ----

	// The look a light follows, if any, and the fields it changes from it.
	public static LightLook? LookOf(ElementProperties p) => Peek(p).Look;

	public static IReadOnlyList<string> Changed(ElementProperties p)
	{
		LightCarrier c = Peek(p);
		if (c.Look == null)
		{
			return Array.Empty<string>();
		}
		return c.Look.Values.Where(kv => Has(kv.Key) && !Same(Get(p, c, kv.Key), kv.Value)).Select(kv => kv.Key).ToList();
	}

	// The values a look takes from a light: every field.
	public static Dictionary<string, object> Snapshot(ElementProperties p) => Effective(p);

	// Applies a look: every value of the look, and the link.
	public static ElementProperties ApplyLook(ElementProperties p, LightLook look)
	{
		foreach (var (k, v) in look.Values.OrderBy(kv => kv.Key == "intensity" ? 2 : kv.Key == "unit" ? 1 : 0))
		{
			if (Has(k))
			{
				p = Set(p, k, v, keepNumber: true);
			}
		}
		LightCarrier c = Read(p);
		c.Look = look;
		return Write(p, c);
	}

	public static ElementProperties Detach(ElementProperties p)
	{
		LightCarrier c = Read(p);
		c.Look = null;
		return Write(p, c);
	}

	public static ElementProperties ResetToLook(ElementProperties p, string key)
	{
		LightLook? look = Peek(p).Look;
		return look != null && look.Values.TryGetValue(key, out object? v) ? Set(p, key, v, keepNumber: true) : p;
	}

	// A look edited: each field of this light that still equals the old look value takes the new one, the others keep
	// the light's change. The light's snapshot becomes the new look.
	public static ElementProperties FollowLook(ElementProperties p, LightLook newer)
	{
		LightCarrier c = Read(p);
		LightLook? old = c.Look;
		foreach (var (k, v) in newer.Values.OrderBy(kv => kv.Key == "intensity" ? 2 : kv.Key == "unit" ? 1 : 0))
		{
			if (!Has(k))
			{
				continue;
			}
			bool follows = old == null || !old.Values.TryGetValue(k, out object? was) || Same(Get(p, k), was);
			if (follows)
			{
				p = Set(p, k, v, keepNumber: true);
			}
		}
		c = Read(p);
		c.Look = newer;
		return Write(p, c);
	}

	// ---- Helpers ----

	public static string Hex(Vector3 c) => "#" + Byte(c.X).ToString("X2") + Byte(c.Y).ToString("X2") + Byte(c.Z).ToString("X2");

	private static int Byte(float v) => (int)Math.Round(Math.Clamp(v, 0f, 1f) * 255f);

	public static Vector3? ParseHex(string? text)
	{
		string t = (text ?? "").Trim().TrimStart('#');
		if (t.Length != 6 || !int.TryParse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int v))
		{
			return null;
		}
		return new Vector3((v >> 16 & 255) / 255f, (v >> 8 & 255) / 255f, (v & 255) / 255f);
	}
}
