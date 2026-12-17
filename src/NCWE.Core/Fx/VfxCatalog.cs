// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;

namespace NCWE.Core.Fx;

public enum VfxStage { Spawn, Update }
public enum VfxParamType { Value, Number, Integer, Toggle, Vector }

// Where a parameter goes in the simulation's module (FxModule).
public enum VfxSlot
{
    A, B, C, Scale, WorldSpace, Modulate, Absolute, SurfaceOnly, Outward, BySpeed, Interval, Duration, ToPosition,
    NearStart, NearEnd, FarStart, FarEnd, NearMultiplier, FarMultiplier,
    SidePositiveX, SideNegativeX, SidePositiveY, SideNegativeY, SidePositiveZ, SideNegativeZ, CircleNormal
}

// A parameter of a module. Value: a VfxValue of Channels channels (Color: shown as a color);
// Number/Integer: one number in Min..Max; Vector: three numbers; Toggle: on or off (Default [1] on).
public sealed record VfxParam(string Key, string Label, VfxParamType Type, VfxSlot Slot, int Channels = 1, float[]? Default = null, string Hint = "",
    float Min = -1e5f, float Max = 1e5f, bool Color = false, string Unit = "")
{
    public VfxValue? DefaultValue { get; init; }
}

public sealed record VfxModuleDef(FxModuleKind Kind, string Key, string Label, VfxStage Stage, string Glyph, string Description, VfxParam[] Params)
{
    public VfxParam? Param(string key) => Params.FirstOrDefault(p => p.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
    // Whether the editor's simulation plays it (the game has a few more it keeps for itself).
    public bool Simulated => Kind is not (FxModuleKind.Orbit or FxModuleKind.Collision);
}

// A material parameter of a particle template the editor draws, with the template's own default.
public sealed record VfxMaterialParam(string Name, string Label, string Kind, float[] Default, string Hint = "", float Min = -1e4f, float Max = 1e4f);

// What the VFX workspace offers: the modules (with their parameters, labels and defaults), the
// drawers and the material templates, in one place the interface, the MCP server's tools and the
// conversions all read.
public static class VfxCatalog
{
    public const string BlackbodyTemplate = @"base\fx\shaders\blackbodyradiation.mt";
    public const string GenericTemplate = @"base\fx\shaders\particles_generic_expanded.mt";
    public const string MeshTemplate = @"engine\materials\metal_base.remt";

    public static string DefaultTemplate(FxShader shader, FxDrawer drawer) => drawer == FxDrawer.Mesh || shader == FxShader.Mesh ? MeshTemplate : shader == FxShader.Blackbody ? BlackbodyTemplate : GenericTemplate;

    private static VfxParam V(string key, string label, VfxSlot slot, int channels, VfxValue value, string hint = "", bool color = false, string unit = "")
        => new(key, label, VfxParamType.Value, slot, channels, null, hint, Color: color, Unit: unit) { DefaultValue = value };
    private static VfxParam N(string key, string label, VfxSlot slot, float value, float min, float max, string hint = "", string unit = "")
        => new(key, label, VfxParamType.Number, slot, 1, [value], hint, min, max, Unit: unit);
    private static VfxParam T(string key, string label, VfxSlot slot, bool on, string hint = "")
        => new(key, label, VfxParamType.Toggle, slot, 1, [on ? 1 : 0], hint, 0, 1);

    private static readonly VfxParam WorldSpace = T("world_space", "World axes", VfxSlot.WorldSpace, false, "Directions in the world's axes (Z up) instead of the emitter's");

    public static readonly VfxModuleDef[] Modules =
    [
        // --- Spawn: when a particle is born ---
        new(FxModuleKind.LifeTime, "lifetime", "Lifetime", VfxStage.Spawn, "", "How long each particle lives.",
            [V("lifetime", "Lifetime", VfxSlot.A, 1, VfxValue.Random(.8f, 1.2f), unit: "s")]),
        new(FxModuleKind.Position, "position", "Position offset", VfxStage.Spawn, "", "Moves where particles are born.",
            [V("offset", "Offset", VfxSlot.A, 3, VfxValue.Of(0, 0, 0), unit: "m"), WorldSpace]),
        new(FxModuleKind.SpawnBox, "spawn_box", "Shape: box", VfxStage.Spawn, "", "Particles are born inside a box (half sizes).",
            [V("extents", "Half size", VfxSlot.A, 3, VfxValue.Of(.5f, .5f, .5f), unit: "m"), T("surface_only", "Surface only", VfxSlot.SurfaceOnly, false), WorldSpace]),
        new(FxModuleKind.SpawnSphere, "spawn_sphere", "Shape: sphere", VfxStage.Spawn, "", "Particles are born in a sphere or a shell; they can be pushed out from its centre.",
            [V("inner_radius", "Inner radius", VfxSlot.A, 1, VfxValue.Of(0), unit: "m"), V("outer_radius", "Outer radius", VfxSlot.B, 1, VfxValue.Of(.5f), unit: "m"),
             T("outward", "Push outward", VfxSlot.Outward, false, "Gives each particle a speed away from the centre"), V("outward_speed", "Outward speed", VfxSlot.C, 1, VfxValue.Of(1), unit: "m/s"),
             T("surface_only", "Surface only", VfxSlot.SurfaceOnly, false),
             T("positive_x", "+X half", VfxSlot.SidePositiveX, true), T("negative_x", "-X half", VfxSlot.SideNegativeX, true), T("positive_y", "+Y half", VfxSlot.SidePositiveY, true),
             T("negative_y", "-Y half", VfxSlot.SideNegativeY, true), T("positive_z", "+Z half", VfxSlot.SidePositiveZ, true), T("negative_z", "-Z half", VfxSlot.SideNegativeZ, true), WorldSpace]),
        new(FxModuleKind.SpawnCircle, "spawn_circle", "Shape: ring", VfxStage.Spawn, "", "Particles are born on a disc or a ring.",
            [V("inner_radius", "Inner radius", VfxSlot.A, 1, VfxValue.Of(0), unit: "m"), V("outer_radius", "Outer radius", VfxSlot.B, 1, VfxValue.Of(.5f), unit: "m"),
             new("normal", "Facing (normal)", VfxParamType.Vector, VfxSlot.CircleNormal, 3, [0, 0, 1], "The axis the ring turns around", -1, 1),
             T("surface_only", "Edge only", VfxSlot.SurfaceOnly, false), WorldSpace]),
        new(FxModuleKind.Velocity, "velocity", "Initial velocity", VfxStage.Spawn, "", "The speed and direction particles are born with.",
            [V("velocity", "Velocity", VfxSlot.A, 3, VfxValue.Random(new Vector3(-.3f, -.3f, 1), new Vector3(.3f, .3f, 2)), unit: "m/s"), N("scale", "Multiplier", VfxSlot.Scale, 1, -100, 100), WorldSpace]),
        new(FxModuleKind.VelocitySpread, "velocity_spread", "Velocity cone", VfxStage.Spawn, "", "Spreads the direction of the speed given so far, keeping its strength (0: none, 1: wide).",
            [V("spread", "Spread", VfxSlot.A, 1, VfxValue.Of(.3f))]),
        new(FxModuleKind.Size, "size", "Initial size", VfxStage.Spawn, "", "Half the width and height of each particle (metres).",
            [V("size", "Half size", VfxSlot.A, 3, VfxValue.Random(.2f, .4f).AsUniform(), unit: "m"), N("scale", "Multiplier", VfxSlot.Scale, 1, 0, 100)]),
        new(FxModuleKind.Rotation, "rotation", "Initial rotation", VfxStage.Spawn, "", "The angle of each quad at birth, in turns (1 = 360°).",
            [V("rotation", "Rotation", VfxSlot.A, 1, VfxValue.Random(0, 1), unit: "turns")]),
        new(FxModuleKind.RotationRate, "rotation_rate", "Initial spin", VfxStage.Spawn, "", "How fast each quad turns, in turns per second.",
            [V("rate", "Spin", VfxSlot.A, 1, VfxValue.Random(-.2f, .2f), unit: "turns/s")]),
        new(FxModuleKind.Rotation3D, "rotation_3d", "Initial 3D rotation", VfxStage.Spawn, "", "Mesh particles: their angles at birth, in turns.",
            [V("rotation", "Rotation", VfxSlot.A, 3, VfxValue.Random(Vector3.Zero, Vector3.One), unit: "turns")]),
        new(FxModuleKind.RotationRate3D, "rotation_rate_3d", "Initial 3D spin", VfxStage.Spawn, "", "Mesh particles: how fast they tumble, in turns per second.",
            [V("rate", "Spin", VfxSlot.A, 3, VfxValue.Random(new Vector3(-1), new Vector3(1)), unit: "turns/s")]),
        new(FxModuleKind.Alpha, "alpha", "Initial opacity", VfxStage.Spawn, "", "Opacity at birth (0 to 1).",
            [V("alpha", "Opacity", VfxSlot.A, 1, VfxValue.Of(1))]),
        new(FxModuleKind.Color, "color", "Initial color", VfxStage.Spawn, "", "Color at birth. Fire (blackbody): red scales the temperature, green the light scattered.",
            [V("color", "Color", VfxSlot.A, 3, VfxValue.Of(1, 1, 1), color: true)]),

        // --- Update: over a particle's life ---
        new(FxModuleKind.Acceleration, "acceleration", "Acceleration", VfxStage.Update, "", "A constant push: gravity (0, 0, -9.8), wind, buoyancy.",
            [V("direction", "Direction", VfxSlot.A, 3, VfxValue.Of(0, 0, 1)), V("strength", "Strength", VfxSlot.B, 1, VfxValue.Of(1), unit: "m/s²"), WorldSpace]),
        new(FxModuleKind.Drag, "drag", "Air drag", VfxStage.Update, "", "Slows particles down, like air.",
            [V("drag", "Air drag", VfxSlot.A, 1, VfxValue.Of(1)), N("scale", "Multiplier", VfxSlot.Scale, 1, 0, 100)]),
        new(FxModuleKind.VelocityOverLife, "velocity_over_life", "Velocity over life", VfxStage.Update, "", "Multiplies the speed (or adds to it, or replaces it) along the particle's life.",
            [V("velocity", "Velocity", VfxSlot.A, 3, VfxValue.Ramp(Vector3.One, new Vector3(.2f))), N("scale", "Multiplier", VfxSlot.Scale, 1, -100, 100),
             T("modulate", "Multiply", VfxSlot.Modulate, true, "On: multiplies the speed; off: adds to it"), T("absolute", "Replace", VfxSlot.Absolute, false, "The speed becomes this value")]),
        new(FxModuleKind.SizeOverLife, "size_over_life", "Size over life", VfxStage.Update, "", "Scales the size along the particle's life.",
            [V("size", "Size", VfxSlot.A, 3, VfxValue.Curve((0, .4f), (.3f, 1), (1, 1.4f)).AsUniform()), N("scale", "Multiplier", VfxSlot.Scale, 1, 0, 100),
             T("modulate", "Multiply", VfxSlot.Modulate, true, "On: multiplies the initial size; off: replaces it")]),
        new(FxModuleKind.AlphaOverLife, "alpha_over_life", "Opacity over life", VfxStage.Update, "", "Fades particles in and out along their life.",
            [V("alpha", "Opacity", VfxSlot.A, 1, VfxValue.Curve((0, 0), (.15f, 1), (.7f, 1), (1, 0))), T("modulate", "Multiply", VfxSlot.Modulate, true)]),
        new(FxModuleKind.ColorOverLife, "color_over_life", "Color over life", VfxStage.Update, "", "Changes the color along the particle's life.",
            [V("color", "Color", VfxSlot.A, 3, VfxValue.Curve((0, new Vector3(1, 1, 1)), (1, new Vector3(1, .4f, .1f))), color: true), T("modulate", "Multiply", VfxSlot.Modulate, true)]),
        new(FxModuleKind.RotationOverLife, "rotation_over_life", "Rotation over life", VfxStage.Update, "", "Sets the quad's angle along its life (turns).",
            [V("rotation", "Rotation", VfxSlot.A, 1, VfxValue.Ramp(0, .25f), unit: "turns"), T("modulate", "Add to initial", VfxSlot.Modulate, true)]),
        new(FxModuleKind.RotationRateOverLife, "rotation_rate_over_life", "Spin over life", VfxStage.Update, "", "Scales the spin along the particle's life.",
            [V("rate", "Spin", VfxSlot.A, 1, VfxValue.Ramp(1, 0)), T("modulate", "Multiply", VfxSlot.Modulate, true)]),
        new(FxModuleKind.Rotation3DOverLife, "rotation_3d_over_life", "3D rotation over life", VfxStage.Update, "", "Mesh particles: their angles along their life (turns).",
            [V("rotation", "Rotation", VfxSlot.A, 3, VfxValue.Ramp(Vector3.Zero, new Vector3(0, 0, 1)), unit: "turns"), T("modulate", "Add to initial", VfxSlot.Modulate, true)]),
        new(FxModuleKind.RotationRate3DOverLife, "rotation_rate_3d_over_life", "3D spin over life", VfxStage.Update, "", "Mesh particles: scales their tumbling along their life.",
            [V("rate", "Spin", VfxSlot.A, 3, VfxValue.Ramp(Vector3.One, Vector3.Zero))]),
        new(FxModuleKind.TextureAnimation, "texture_animation", "Flipbook", VfxStage.Update, "", "Plays the frames of a sprite sheet (columns and rows are the material's).",
            [V("initial_frame", "First frame", VfxSlot.A, 1, VfxValue.Of(0)), V("speed", "Frames", VfxSlot.B, 1, VfxValue.Of(16), "Over the particle's life, or per second"),
             T("per_second", "Frames per second", VfxSlot.BySpeed, false)]),
        new(FxModuleKind.AlphaByDistance, "alpha_by_distance", "Fade by distance", VfxStage.Update, "", "Fades in between the near distances and out between the far ones (metres from the camera).",
            [N("near_start", "Near start", VfxSlot.NearStart, 0, 0, 10000, unit: "m"), N("near_end", "Near end", VfxSlot.NearEnd, 1, 0, 10000, unit: "m"),
             N("far_start", "Far start", VfxSlot.FarStart, 40, 0, 10000, unit: "m"), N("far_end", "Far end", VfxSlot.FarEnd, 50, 0, 10000, unit: "m")]),
        new(FxModuleKind.SizeByDistance, "size_by_distance", "Size by distance", VfxStage.Update, "", "Scales particles by their distance to the camera (keeps far sparks visible).",
            [N("near_start", "Near start", VfxSlot.NearStart, 0, 0, 10000, unit: "m"), N("near_end", "Near end", VfxSlot.NearEnd, 2, 0, 10000, unit: "m"),
             N("far_start", "Far start", VfxSlot.FarStart, 10, 0, 10000, unit: "m"), N("far_end", "Far end", VfxSlot.FarEnd, 40, 0, 10000, unit: "m"),
             N("near_multiplier", "Near multiplier", VfxSlot.NearMultiplier, 1, 0, 100), N("far_multiplier", "Far multiplier", VfxSlot.FarMultiplier, 2, 0, 100)]),
        new(FxModuleKind.AlphaOverEffect, "alpha_over_effect", "Opacity over effect", VfxStage.Update, "", "Lets the effect's own opacity curve fade the particles (the game's effect tracks).", []),
        new(FxModuleKind.VelocityTurbulize, "turbulence", "Turbulence", VfxStage.Update, "", "Random pushes, renewed every interval: flickering embers, swirling dust.",
            [V("strength", "Strength", VfxSlot.A, 3, VfxValue.Of(1, 1, 1), unit: "m/s"), V("until", "Until (life)", VfxSlot.B, 1, VfxValue.Of(1), "Only over the first part of the life (0..1)"),
             N("interval", "Interval", VfxSlot.Interval, .2f, .01f, 60, unit: "s"), N("duration", "Push time", VfxSlot.Duration, .2f, .01f, 60, unit: "s"), WorldSpace]),
        new(FxModuleKind.Noise, "noise", "Noise", VfxStage.Update, "", "A smooth noise field moving particles: wobbling smoke, floating magic.",
            [V("amplitude", "Amplitude", VfxSlot.A, 3, VfxValue.Of(.5f, .5f, .5f)), V("frequency", "Frequency", VfxSlot.B, 3, VfxValue.Of(1, 1, 1)), V("offset", "Offset", VfxSlot.C, 3, VfxValue.Of(0, 0, 0)),
             N("change_rate", "Change rate", VfxSlot.Interval, 1, 0, 100), T("to_position", "Move positions", VfxSlot.ToPosition, false, "On: shifts positions; off: changes the speed")]),
    ];

    private static readonly Dictionary<FxModuleKind, VfxModuleDef> ByKind = Modules.ToDictionary(m => m.Kind);
    private static readonly Dictionary<string, VfxModuleDef> ByKey = Modules.ToDictionary(m => m.Key, StringComparer.OrdinalIgnoreCase);
    public static bool Has(FxModuleKind kind) => ByKind.ContainsKey(kind);
    public static VfxModuleDef Module(FxModuleKind kind) => ByKind.TryGetValue(kind, out var d) ? d : throw new ArgumentException("No such module: " + kind);
    public static VfxModuleDef? Module(string key) => ByKey.TryGetValue(key, out var d) ? d : Enum.TryParse<FxModuleKind>(key, true, out var kind) && ByKind.TryGetValue(kind, out d) ? d : null;

    // --- Drawers and materials -----------------------------------------------------------------------

    public static readonly (FxDrawer Drawer, string Label, string Hint)[] Drawers =
    [
        (FxDrawer.Billboard, "Sprite (faces the camera)", "Camera-facing quads: fire, smoke, glows"),
        (FxDrawer.MotionBlur, "Sprite stretched by speed", "Quads stretched along their motion: sparks, rain, streaks"),
        (FxDrawer.EmitterOrientation, "Sprite in the emitter's plane", "Quads lying in a plane: shockwave rings, ground glows, magic circles"),
        (FxDrawer.Mesh, "Mesh", "Meshes of the game: debris, shards"),
        (FxDrawer.FacingTrail, "Ribbon (faces the camera)", "One ribbon through the particles in the order they are born: trails behind a moving effect, streams, wisps"),
        (FxDrawer.Trail, "Ribbon (game trail)", "The game's other trail, used mostly for marks on the ground and heat haze; drawn here like the facing ribbon"),
        (FxDrawer.Beam, "Beam (exported, not drawn here)", "Beams between points: the game draws them, the editor not yet"),
    ];

    public static readonly VfxMaterialParam[] BlackbodyParams =
    [
        new("Temperature", "Temperature", "scalar", [30.1f], "Heat of the fire; a particle's red scales it", 0, 200),
        new("AdditiveAlphaBlend", "Covers what is behind", "toggle", [1], "On: blends over the background (smoke, dust); off: adds light (fire, embers)"),
        new("subUVWidth", "Sheet columns", "scalar", [1], "Frames across the picture", 1, 64),
        new("subUVHeight", "Sheet rows", "scalar", [1], "Frames down the picture", 1, 64),
        new("MultiplierExponent", "Heat exponent", "scalar", [1], "", 0, 10),
        new("AlphaExponent", "Opacity exponent", "scalar", [1], "", 0, 10),
        new("maxAlpha", "Opacity limit", "scalar", [1], "", 0, 1),
        new("SoftAlpha", "Soft edges", "scalar", [0], "Fades where particles meet surfaces", 0, 1),
        new("ScatterAmount", "Scattered light", "scalar", [0], "Light the smoke scatters", 0, 10),
        new("ScatterPower", "Scatter power", "scalar", [.730769f], "", 0, 10),
        new("NoAlphaOnTexture", "Ignore the picture's alpha", "toggle", [0]),
        new("EatUpOrStraightAlpha", "Burn-away opacity", "toggle", [1], "Off: the picture's alpha is used as is"),
        new("Saturation", "Saturation", "scalar", [0], "", -1, 4),
        new("HueShift", "Hue shift", "scalar", [1], "", 0, 4),
        new("DoNotApplyLighting", "Unlit", "toggle", [0]),
        new("LightSmoke", "Lit smoke color", "color", [117 / 255f, 117 / 255f, 117 / 255f, 1]),
        new("DarkSmoke", "Shadowed smoke color", "color", [75 / 255f, 75 / 255f, 75 / 255f, 1]),
    ];

    public static readonly VfxMaterialParam[] GenericParams =
    [
        new("Color", "Tint", "color", [1, 1, 1, 1], "Multiplies the picture's color"),
        new("ColorMultiplier", "Brightness", "scalar", [1], "Glow strength (above 1 for bright magic)", 0, 1000),
        new("AdditiveAlphaBlend", "Covers what is behind", "toggle", [0], "On: blends over the background (dust, debris); off: adds light (glows, sparks, magic)"),
        new("SubUVWidth", "Sheet columns", "scalar", [2], "Frames across the picture", 1, 64),
        new("SubUVHeight", "Sheet rows", "scalar", [2], "Frames down the picture", 1, 64),
        new("ColorPower", "Contrast", "scalar", [1], "", 0, 10),
        new("Desaturate", "Desaturate", "scalar", [0], "", 0, 1),
        new("AlphaGlobal", "Opacity", "scalar", [1], "", 0, 10),
        new("AlphaSoft", "Soft edges", "scalar", [.5f], "Fades where particles meet surfaces", 0, 10),
        new("UseOneChannel", "Picture is a mask (red)", "toggle", [0], "The tint gives the color, the picture's red its opacity"),
        new("EVCompensation", "Exposure (EV)", "scalar", [0], "", -10, 20),
    ];

    public static readonly VfxMaterialParam[] MeshParams =
    [
        new("BaseColorScale", "Color", "color", [.42f, .40f, .38f, 1]),
        new("RoughnessScale", "Roughness", "scalar", [.8f], "", 0, 1),
        new("MetalnessScale", "Metalness", "scalar", [0], "", 0, 1),
        new("EmissiveColor", "Glow color", "color", [0, 0, 0, 1]),
        new("EmissiveEV", "Glow (EV)", "scalar", [0], "", -4, 12),
    ];

    public static VfxMaterialParam[] MaterialParams(FxShader shader) => shader switch { FxShader.Blackbody => BlackbodyParams, FxShader.Mesh => MeshParams, _ => GenericParams };

    // Texture slots of each template (the first is the main picture).
    public static string[] TextureSlots(FxShader shader) => shader switch
    {
        FxShader.Blackbody => ["FireScatterAlpha", "MaskTexture"],
        FxShader.Generic => ["Diffuse", "AlphaMask", "Distortion"],
        _ => []
    };

    public static string TextureLabel(string slot) => slot switch
    {
        "FireScatterAlpha" => "Fire picture (R heat, G scatter, B shade, A opacity)", "MaskTexture" => "Mask", "Diffuse" => "Picture", "AlphaMask" => "Opacity mask", "Distortion" => "Distortion", _ => slot
    };

    // Pictures of the game that suit particles, to start from (the texture browser lists them all).
    public static readonly (string Path, string Label, FxShader Shader, int Columns, int Rows)[] SuggestedTextures =
    [
        (@"base\fx\_textures\fire\fx_gasalin_fire_detail_big_8x8.xbm", "Fire, big flames", FxShader.Blackbody, 8, 8),
        (@"base\fx\_textures\fire\fx_fire_dense_8x8.xbm", "Fire, dense", FxShader.Blackbody, 8, 8),
        (@"base\fx\_textures\fire\fx_explosion_v001_8x8_d.xbm", "Explosion", FxShader.Blackbody, 8, 8),
        (@"base\fx\_textures\smoke\fx_smoke_medium_8x8_d.xbm", "Smoke", FxShader.Blackbody, 8, 8),
        (@"base\fx\_textures\smoke\fx_smoke_puff_8x8.xbm", "Smoke puff", FxShader.Blackbody, 8, 8),
        (@"base\fx\_textures\smoke\fx_vent_steam__8x8.xbm", "Steam", FxShader.Blackbody, 8, 8),
        (@"base\fx\_textures\sparks\fx_sparks_motion_blur_01_2x2_d.xbm", "Sparks (streaks)", FxShader.Generic, 2, 2),
        (@"base\fx\_textures\sparks\fx_sparks_round_01_2x2_d.xbm", "Sparks (round)", FxShader.Generic, 2, 2),
        (@"base\fx\_textures\flares\fx_round_flare_01_d.xbm", "Glow", FxShader.Generic, 1, 1),
        (@"base\fx\_textures\flares\flare_intense_center.xbm", "Bright core", FxShader.Generic, 1, 1),
        (@"base\fx\_textures\flares\fx_anamorphic_flare_01_d.xbm", "Lens streak", FxShader.Generic, 1, 1),
        (@"base\fx\_textures\masks\shapes\fx_circle_01_d.xbm", "Ring", FxShader.Generic, 1, 1),
        (@"base\fx\_textures\masks\shapes\hexagon_tile.xbm", "Hexagons", FxShader.Generic, 1, 1),
        (@"base\fx\_textures\electricity\fx_electric_spark_tiny_2x2_d.xbm", "Electric sparks", FxShader.Generic, 2, 2),
        (@"base\fx\_textures\dust\fx_dust_motes_round_01_2x2_d.xbm", "Dust motes", FxShader.Generic, 2, 2),
        (@"base\fx\_textures\masks\noise\fx_starfield.xbm", "Star field", FxShader.Generic, 1, 1),
    ];

    // --- Modules to and from the simulation's ---------------------------------------------------------

    public static FxModule ToFx(VfxModule m, uint seed)
    {
        var def = m.Def;
        FxValue Value(VfxSlot slot)
        {
            var p = def.Params.FirstOrDefault(x => x.Slot == slot && x.Type == VfxParamType.Value);
            return p is null ? FxValue.Zero : m.Value(p.Key).ToFx(p.Channels);
        }
        float Number(VfxSlot slot, float fallback) { var p = def.Params.FirstOrDefault(x => x.Slot == slot && x.Type is VfxParamType.Number or VfxParamType.Integer); return p is null ? fallback : m.Number(p.Key); }
        bool Flag(VfxSlot slot, bool fallback) { var p = def.Params.FirstOrDefault(x => x.Slot == slot && x.Type == VfxParamType.Toggle); return p is null ? fallback : m.Flag(p.Key); }
        int sides = (Flag(VfxSlot.SidePositiveX, true) ? 1 : 0) | (Flag(VfxSlot.SideNegativeX, true) ? 2 : 0) | (Flag(VfxSlot.SidePositiveY, true) ? 4 : 0)
            | (Flag(VfxSlot.SideNegativeY, true) ? 8 : 0) | (Flag(VfxSlot.SidePositiveZ, true) ? 16 : 0) | (Flag(VfxSlot.SideNegativeZ, true) ? 32 : 0);
        var frame = Matrix4x4.Identity;
        if (def.Params.FirstOrDefault(p => p.Slot == VfxSlot.CircleNormal) is { } normalParam)
            frame = CircleFrame(new(m.Number(normalParam.Key, 0), m.Number(normalParam.Key, 1), m.Number(normalParam.Key, 2)));
        return new FxModule
        {
            Kind = m.Kind, A = Value(VfxSlot.A), B = Value(VfxSlot.B), C = Value(VfxSlot.C), Scale = Number(VfxSlot.Scale, 1), WorldSpace = Flag(VfxSlot.WorldSpace, false),
            Modulate = Flag(VfxSlot.Modulate, true), Absolute = Flag(VfxSlot.Absolute, false), SurfaceOnly = Flag(VfxSlot.SurfaceOnly, false), Outward = Flag(VfxSlot.Outward, false),
            BySpeed = Flag(VfxSlot.BySpeed, false), Interval = Number(VfxSlot.Interval, 0), Duration = Number(VfxSlot.Duration, 0), ToPosition = Flag(VfxSlot.ToPosition, false),
            Distances = new(Number(VfxSlot.NearStart, 0), Number(VfxSlot.NearEnd, 0), Number(VfxSlot.FarStart, 0), Number(VfxSlot.FarEnd, 0)),
            Multipliers = new(Number(VfxSlot.NearMultiplier, 1), Number(VfxSlot.FarMultiplier, 1)), Sides = sides, Frame = frame, Seed = seed
        };
    }

    public static VfxModule FromFx(FxModule f)
    {
        var m = new VfxModule(f.Kind);
        if (!Has(f.Kind)) return m;
        foreach (var p in m.Def.Params)
        {
            switch (p.Type)
            {
                case VfxParamType.Value:
                    m.Values[p.Key] = VfxValue.FromFx(p.Slot switch { VfxSlot.A => f.A, VfxSlot.B => f.B, _ => f.C }, p.Channels); break;
                case VfxParamType.Toggle:
                    m.Flags[p.Key] = p.Slot switch
                    {
                        VfxSlot.WorldSpace => f.WorldSpace, VfxSlot.Modulate => f.Modulate, VfxSlot.Absolute => f.Absolute, VfxSlot.SurfaceOnly => f.SurfaceOnly, VfxSlot.Outward => f.Outward,
                        VfxSlot.BySpeed => f.BySpeed, VfxSlot.ToPosition => f.ToPosition, VfxSlot.SidePositiveX => (f.Sides & 1) != 0, VfxSlot.SideNegativeX => (f.Sides & 2) != 0,
                        VfxSlot.SidePositiveY => (f.Sides & 4) != 0, VfxSlot.SideNegativeY => (f.Sides & 8) != 0, VfxSlot.SidePositiveZ => (f.Sides & 16) != 0, VfxSlot.SideNegativeZ => (f.Sides & 32) != 0,
                        _ => p.Default is [> .5f, ..]
                    };
                    break;
                case VfxParamType.Vector when p.Slot == VfxSlot.CircleNormal:
                {
                    var n = new Vector3(f.Frame.M31, f.Frame.M32, f.Frame.M33);
                    if (n.LengthSquared() < 1e-6f) n = Vector3.Cross(new(f.Frame.M11, f.Frame.M12, f.Frame.M13), new(f.Frame.M21, f.Frame.M22, f.Frame.M23));
                    n = n.LengthSquared() > 1e-6f ? Vector3.Normalize(n) : Vector3.UnitZ;
                    m.Numbers[p.Key] = [n.X, n.Y, n.Z]; break;
                }
                default:
                    m.Numbers[p.Key] = [p.Slot switch
                    {
                        VfxSlot.Scale => f.Scale, VfxSlot.Interval => f.Interval, VfxSlot.Duration => f.Duration, VfxSlot.NearStart => f.Distances.X, VfxSlot.NearEnd => f.Distances.Y,
                        VfxSlot.FarStart => f.Distances.Z, VfxSlot.FarEnd => f.Distances.W, VfxSlot.NearMultiplier => f.Multipliers.X, VfxSlot.FarMultiplier => f.Multipliers.Y, _ => p.Default![0]
                    }];
                    break;
            }
        }
        m.Validate();
        return m;
    }

    // The plane of a ring: its rows are the circle's two axes and its normal, in emitter space.
    public static Matrix4x4 CircleFrame(Vector3 normal)
    {
        normal = normal.LengthSquared() > 1e-6f ? Vector3.Normalize(normal) : Vector3.UnitZ;
        var u = MathF.Abs(normal.Z) < .9f ? Vector3.Normalize(Vector3.Cross(Vector3.UnitZ, normal)) : Vector3.UnitX;
        if (MathF.Abs(normal.Z) >= .9f && normal.Z < 0) u = -u;
        var v = Vector3.Cross(normal, u);
        return new(u.X, u.Y, u.Z, 0, v.X, v.Y, v.Z, 0, normal.X, normal.Y, normal.Z, 0, 0, 0, 0, 1);
    }
}
