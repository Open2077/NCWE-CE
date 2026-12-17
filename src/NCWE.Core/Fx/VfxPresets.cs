// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;

namespace NCWE.Core.Fx;

// Starting points of the VFX workspace: emitters made of the game's own pictures and templates
// (they play in the editor as they do in game), and whole effects built from them.
public static class VfxPresets
{
    public sealed record Preset(string Key, string Label, string Glyph, string Description, Func<VfxEmitter> Make);

    public static readonly Preset[] Emitters =
    [
        new("empty", "Empty sprite", "", "A plain emitter of glowing dots to start from.", Empty),
        new("fire", "Fire", "", "Flames rising from a disc (blackbody fire).", Fire),
        new("smoke", "Smoke", "", "Slow, growing puffs of smoke.", Smoke),
        new("sparks", "Sparks", "", "Fast streaks thrown up and falling back.", Sparks),
        new("embers", "Embers", "", "Small glowing points drifting up and flickering.", Embers),
        new("glow", "Glow", "", "A soft halo of light that pulses.", Glow),
        new("magic_burst", "Magic burst", "", "Bright particles thrown out of a sphere, once.", MagicBurst),
        new("shockwave", "Shockwave ring", "", "A flat ring that grows and fades on the ground.", Shockwave),
        new("orbit_motes", "Floating motes", "", "Points wandering around a centre: a magic aura.", Motes),
        new("electric", "Electric crackle", "", "Short electric sparks around a point.", Electric),
    ];

    public static Preset? Emitter(string key) => Emitters.FirstOrDefault(p => p.Key.Equals(key, StringComparison.OrdinalIgnoreCase));

    public sealed record EffectPreset(string Key, string Label, string Glyph, string Description, Func<VfxAsset> Make);

    public static readonly EffectPreset[] Effects =
    [
        new("empty", "Empty effect", "", "One emitter of glowing dots.", () => Asset("New effect", true, 2, Empty())),
        new("campfire", "Campfire", "", "Fire, smoke and embers, looping.", () => Asset("Campfire", true, 4, Fire(), Smoke(), Embers())),
        new("magic_orb", "Magic orb", "", "A glowing core with wandering motes: a spell in the hand or a projectile.", () =>
        {
            var a = Asset("Magic orb", true, 3, Glow(), Motes(), Embers());
            a.Emitters[2].Name = "Trail sparks";
            Tint(a.Emitters[0], .35f, .7f, 1); Tint(a.Emitters[1], .5f, .85f, 1); Tint(a.Emitters[2], .4f, .75f, 1);
            a.Lights.Add(new() { Name = "Orb light", Color = [.4f, .7f, 1], Radius = VfxValue.Of(5), Intensity = VfxValue.Of(1), Ev = 3, Offset = [0, 0, 0] });
            return a;
        }),
        new("impact", "Spell impact", "", "A flash, a burst of sparks and a ring on the ground, once.", () =>
        {
            var a = Asset("Spell impact", false, 2.5f, Glow(), MagicBurst(), Shockwave(), Sparks());
            var flash = a.Emitters[0]; flash.Name = "Flash"; flash.Loops = 1; flash.Duration = .1f; flash.SpawnRate = VfxValue.Of(0); flash.Bursts = [new() { Time = 0, Count = 3 }];
            flash.Find(FxModuleKind.LifeTime)!.Set("lifetime", VfxValue.Random(.25f, .35f));
            flash.Find(FxModuleKind.Size)!.Set("size", VfxValue.Random(1.2f, 1.6f).AsUniform());
            var sparks = a.Emitters[3]; sparks.Loops = 1; sparks.Duration = .1f; sparks.SpawnRate = VfxValue.Of(0); sparks.Bursts = [new() { Time = 0, Count = 40 }];
            a.Lights.Add(new() { Name = "Flash light", Color = [1, .8f, .5f], Duration = .6f, Radius = VfxValue.Of(8), Intensity = VfxValue.Ramp(1, 0), Ev = 5, Offset = [0, 0, .5f] });
            return a;
        }),
    ];

    public static EffectPreset? Effect(string key) => Effects.FirstOrDefault(p => p.Key.Equals(key, StringComparison.OrdinalIgnoreCase));

    private static VfxAsset Asset(string name, bool loop, float length, params VfxEmitter[] emitters)
    {
        var a = new VfxAsset { Name = name, Loop = loop, Length = length };
        foreach (var e in emitters) { e.Name = a.UniqueEmitterName(e.Name); a.Emitters.Add(e); }
        return a.Validated();
    }

    public static void Tint(VfxEmitter e, float r, float g, float b)
    {
        if (e.Renderer.Shader == FxShader.Generic) e.Renderer.Vectors["Color"] = [r, g, b, 1];
        else (e.Find(FxModuleKind.Color) ?? Add(e, new VfxModule(FxModuleKind.Color))).Set("color", VfxValue.Of(r, g, b));
    }

    private static VfxModule Add(VfxEmitter e, VfxModule m) { e.Modules.Add(m); return m; }

    // covers: blended over the background (AdditiveAlphaBlend 1, the templates' own word); otherwise light is added.
    private static VfxRenderer Generic(string texture, int columns, int rows, bool covers, float brightness, Vector3 tint, FxDrawer drawer = FxDrawer.Billboard) => new()
    {
        Drawer = drawer, Shader = FxShader.Generic,
        Scalars = new(StringComparer.OrdinalIgnoreCase) { ["AdditiveAlphaBlend"] = covers ? 1 : 0, ["ColorMultiplier"] = brightness, ["SubUVWidth"] = columns, ["SubUVHeight"] = rows, ["AlphaSoft"] = .5f },
        Vectors = new(StringComparer.OrdinalIgnoreCase) { ["Color"] = [tint.X, tint.Y, tint.Z, 1] },
        Textures = new(StringComparer.OrdinalIgnoreCase) { ["Diffuse"] = texture }
    };

    private static VfxRenderer Blackbody(string texture, int columns, int rows, bool covers, float temperature) => new()
    {
        Drawer = FxDrawer.Billboard, Shader = FxShader.Blackbody,
        Scalars = new(StringComparer.OrdinalIgnoreCase)
        {
            ["AdditiveAlphaBlend"] = covers ? 1 : 0, ["Temperature"] = temperature, ["subUVWidth"] = columns, ["subUVHeight"] = rows, ["MultiplierExponent"] = .6f,
            ["AlphaExponent"] = 1, ["maxAlpha"] = 1, ["SoftAlpha"] = .5f, ["EatUpOrStraightAlpha"] = 1, ["NoAlphaOnTexture"] = covers ? 0 : 1
        },
        Textures = new(StringComparer.OrdinalIgnoreCase) { ["FireScatterAlpha"] = texture }
    };

    public static VfxEmitter Empty() => new()
    {
        Name = "Sprites", MaxParticles = 60, SpawnRate = VfxValue.Of(12),
        Modules =
        [
            new VfxModule(FxModuleKind.LifeTime).Set("lifetime", VfxValue.Random(1, 1.5f)),
            new VfxModule(FxModuleKind.Velocity).Set("velocity", VfxValue.Random(new Vector3(-.3f, -.3f, .6f), new Vector3(.3f, .3f, 1.2f))),
            new VfxModule(FxModuleKind.Size).Set("size", VfxValue.Random(.08f, .14f).AsUniform()),
            new VfxModule(FxModuleKind.AlphaOverLife),
        ],
        Renderer = Generic(@"base\fx\_textures\flares\fx_round_flare_01_d.xbm", 1, 1, false, 4, new(1, .85f, .6f))
    };

    public static VfxEmitter Fire() => new()
    {
        Name = "Fire", MaxParticles = 24, SpawnRate = VfxValue.Of(9), Local = true,
        Modules =
        [
            new VfxModule(FxModuleKind.LifeTime).Set("lifetime", VfxValue.Random(.8f, 1.2f)),
            new VfxModule(FxModuleKind.Rotation).Set("rotation", VfxValue.Random(-.5f, .5f)),
            new VfxModule(FxModuleKind.RotationRate).Set("rate", VfxValue.Random(-.02f, .02f)),
            new VfxModule(FxModuleKind.Size).Set("size", VfxValue.Random(.25f, .5f).AsUniform()),
            new VfxModule(FxModuleKind.SpawnCircle).Set("outer_radius", VfxValue.Of(.2f)).Set("world_space", true),
            new VfxModule(FxModuleKind.Velocity).Set("velocity", VfxValue.Random(new Vector3(0, 0, .6f), new Vector3(0, 0, 1.4f))).Set("world_space", true),
            new VfxModule(FxModuleKind.Acceleration).Set("direction", VfxValue.Of(0, 0, 1)).Set("strength", VfxValue.Of(1.5f)).Set("world_space", true),
            new VfxModule(FxModuleKind.ColorOverLife).Set("color", VfxValue.Curve((0, new Vector3(.2f, 1, 1)), (.15f, new Vector3(1, 1, 1)), (.6f, new Vector3(.8f, 1, 1)), (1, new Vector3(.1f, 1, 1)))),
            new VfxModule(FxModuleKind.SizeOverLife).Set("size", VfxValue.Ramp(.85f, .8f).AsUniform()).Set("scale", 1.25f),
            new VfxModule(FxModuleKind.TextureAnimation).Set("speed", VfxValue.Of(64)),
            new VfxModule(FxModuleKind.Drag).Set("drag", VfxValue.Of(1)).Set("scale", 1.5f),
        ],
        Renderer = Blackbody(@"base\fx\_textures\fire\fx_gasalin_fire_detail_big_8x8.xbm", 8, 8, false, 35)
    };

    public static VfxEmitter Smoke() => new()
    {
        Name = "Smoke", MaxParticles = 40, SpawnRate = VfxValue.Of(5), Sorted = true,
        Modules =
        [
            new VfxModule(FxModuleKind.LifeTime).Set("lifetime", VfxValue.Random(3, 4.5f)),
            new VfxModule(FxModuleKind.Position).Set("offset", VfxValue.Of(0, 0, .8f)),
            new VfxModule(FxModuleKind.SpawnSphere).Set("outer_radius", VfxValue.Of(.25f)),
            new VfxModule(FxModuleKind.Velocity).Set("velocity", VfxValue.Random(new Vector3(-.15f, -.15f, .5f), new Vector3(.15f, .15f, .9f))).Set("world_space", true),
            new VfxModule(FxModuleKind.Size).Set("size", VfxValue.Random(.35f, .5f).AsUniform()),
            new VfxModule(FxModuleKind.Rotation),
            new VfxModule(FxModuleKind.RotationRate).Set("rate", VfxValue.Random(-.05f, .05f)),
            new VfxModule(FxModuleKind.Color).Set("color", VfxValue.Of(0, 0, 1)),
            new VfxModule(FxModuleKind.SizeOverLife).Set("size", VfxValue.Ramp(1, 3.2f).AsUniform()),
            new VfxModule(FxModuleKind.AlphaOverLife).Set("alpha", VfxValue.Curve((0, 0), (.2f, .55f), (1, 0))),
            new VfxModule(FxModuleKind.TextureAnimation).Set("speed", VfxValue.Of(63)),
            new VfxModule(FxModuleKind.Drag).Set("drag", VfxValue.Of(.4f)),
        ],
        Renderer = Blackbody(@"base\fx\_textures\smoke\fx_smoke_medium_8x8_d.xbm", 8, 8, true, 0)
    };

    public static VfxEmitter Sparks() => new()
    {
        Name = "Sparks", MaxParticles = 120, SpawnRate = VfxValue.Of(40),
        Modules =
        [
            new VfxModule(FxModuleKind.LifeTime).Set("lifetime", VfxValue.Random(.4f, .9f)),
            new VfxModule(FxModuleKind.Velocity).Set("velocity", VfxValue.Random(new Vector3(-2.5f, -2.5f, 2.5f), new Vector3(2.5f, 2.5f, 5.5f))).Set("world_space", true),
            new VfxModule(FxModuleKind.Size).Set("size", VfxValue.Random(.012f, .025f).AsUniform()),
            new VfxModule(FxModuleKind.Acceleration).Set("direction", VfxValue.Of(0, 0, -1)).Set("strength", VfxValue.Of(9.8f)).Set("world_space", true),
            new VfxModule(FxModuleKind.Drag).Set("drag", VfxValue.Of(.6f)),
            new VfxModule(FxModuleKind.AlphaOverLife).Set("alpha", VfxValue.Curve((0, 1), (.7f, 1), (1, 0))),
            new VfxModule(FxModuleKind.ColorOverLife).Set("color", VfxValue.Curve((0, new Vector3(1, .95f, .8f)), (1, new Vector3(1, .35f, .05f)))),
        ],
        Renderer = Generic(@"base\fx\_textures\sparks\fx_sparks_motion_blur_01_2x2_d.xbm", 2, 2, false, 12, new(1, .8f, .5f), FxDrawer.MotionBlur)
    };

    public static VfxEmitter Embers() => new()
    {
        Name = "Embers", MaxParticles = 60, SpawnRate = VfxValue.Of(10),
        Modules =
        [
            new VfxModule(FxModuleKind.LifeTime).Set("lifetime", VfxValue.Random(1.5f, 3)),
            new VfxModule(FxModuleKind.SpawnSphere).Set("outer_radius", VfxValue.Of(.3f)),
            new VfxModule(FxModuleKind.Velocity).Set("velocity", VfxValue.Random(new Vector3(-.2f, -.2f, .5f), new Vector3(.2f, .2f, 1.3f))).Set("world_space", true),
            new VfxModule(FxModuleKind.Size).Set("size", VfxValue.Random(.02f, .04f).AsUniform()),
            new VfxModule(FxModuleKind.VelocityTurbulize).Set("strength", VfxValue.Of(.8f, .8f, .4f)).Set("interval", .25f).Set("duration", .25f),
            new VfxModule(FxModuleKind.AlphaOverLife).Set("alpha", VfxValue.Curve((0, 0), (.1f, 1), (.8f, .8f), (1, 0))),
            new VfxModule(FxModuleKind.ColorOverLife).Set("color", VfxValue.Ramp(new Vector3(1, .7f, .3f), new Vector3(1, .25f, .05f))),
        ],
        Renderer = Generic(@"base\fx\_textures\flares\fx_round_flare_01_d.xbm", 1, 1, false, 14, new(1, .6f, .25f))
    };

    public static VfxEmitter Glow() => new()
    {
        Name = "Glow", MaxParticles = 8, SpawnRate = VfxValue.Of(4), Local = true,
        Modules =
        [
            new VfxModule(FxModuleKind.LifeTime).Set("lifetime", VfxValue.Random(.6f, .9f)),
            new VfxModule(FxModuleKind.Size).Set("size", VfxValue.Random(.35f, .5f).AsUniform()),
            new VfxModule(FxModuleKind.Rotation),
            new VfxModule(FxModuleKind.SizeOverLife).Set("size", VfxValue.Curve((0, .7f), (.5f, 1), (1, .8f)).AsUniform()),
            new VfxModule(FxModuleKind.AlphaOverLife).Set("alpha", VfxValue.Curve((0, 0), (.3f, .8f), (1, 0))),
        ],
        Renderer = Generic(@"base\fx\_textures\flares\fx_round_flare_01_d.xbm", 1, 1, false, 6, new(1, .75f, .45f))
    };

    public static VfxEmitter MagicBurst() => new()
    {
        Name = "Burst", MaxParticles = 160, SpawnRate = VfxValue.Of(0), Loops = 1, Duration = .2f, Bursts = [new() { Time = 0, Count = 120 }],
        Modules =
        [
            new VfxModule(FxModuleKind.LifeTime).Set("lifetime", VfxValue.Random(.5f, 1.1f)),
            new VfxModule(FxModuleKind.SpawnSphere).Set("outer_radius", VfxValue.Of(.15f)).Set("outward", true).Set("outward_speed", VfxValue.Random(2, 6)),
            new VfxModule(FxModuleKind.Size).Set("size", VfxValue.Random(.05f, .1f).AsUniform()),
            new VfxModule(FxModuleKind.Drag).Set("drag", VfxValue.Of(3)),
            new VfxModule(FxModuleKind.AlphaOverLife).Set("alpha", VfxValue.Curve((0, 1), (.6f, .9f), (1, 0))),
            new VfxModule(FxModuleKind.SizeOverLife).Set("size", VfxValue.Ramp(1, .3f).AsUniform()),
        ],
        Renderer = Generic(@"base\fx\_textures\flares\fx_round_flare_01_d.xbm", 1, 1, false, 18, new(.55f, .8f, 1))
    };

    public static VfxEmitter Shockwave() => new()
    {
        Name = "Shockwave", MaxParticles = 4, SpawnRate = VfxValue.Of(0), Loops = 1, Duration = .2f, Bursts = [new() { Time = 0, Count = 1 }],
        Modules =
        [
            new VfxModule(FxModuleKind.LifeTime).Set("lifetime", VfxValue.Of(.7f)),
            new VfxModule(FxModuleKind.Position).Set("offset", VfxValue.Of(0, 0, .05f)),
            new VfxModule(FxModuleKind.Size).Set("size", VfxValue.Of(.3f).AsUniform()),
            new VfxModule(FxModuleKind.SizeOverLife).Set("size", VfxValue.Curve((0, .2f), (.4f, 6), (1, 9)).AsUniform()),
            new VfxModule(FxModuleKind.AlphaOverLife).Set("alpha", VfxValue.Curve((0, 1), (.3f, .8f), (1, 0))),
        ],
        Renderer = Generic(@"base\fx\_textures\masks\shapes\fx_circle_01_d.xbm", 1, 1, false, 8, new(.55f, .8f, 1), FxDrawer.EmitterOrientation)
    };

    public static VfxEmitter Motes() => new()
    {
        Name = "Motes", MaxParticles = 80, SpawnRate = VfxValue.Of(20), Local = true,
        Modules =
        [
            new VfxModule(FxModuleKind.LifeTime).Set("lifetime", VfxValue.Random(1.2f, 2)),
            new VfxModule(FxModuleKind.SpawnSphere).Set("inner_radius", VfxValue.Of(.15f)).Set("outer_radius", VfxValue.Of(.35f)),
            new VfxModule(FxModuleKind.Size).Set("size", VfxValue.Random(.025f, .05f).AsUniform()),
            new VfxModule(FxModuleKind.Noise).Set("amplitude", VfxValue.Of(.6f, .6f, .6f)).Set("frequency", VfxValue.Of(2, 2, 2)).Set("change_rate", 1.5f),
            new VfxModule(FxModuleKind.AlphaOverLife).Set("alpha", VfxValue.Curve((0, 0), (.2f, 1), (1, 0))),
        ],
        Renderer = Generic(@"base\fx\_textures\flares\fx_round_flare_01_d.xbm", 1, 1, false, 16, new(.6f, .9f, 1))
    };

    public static VfxEmitter Electric() => new()
    {
        Name = "Crackle", MaxParticles = 30, SpawnRate = VfxValue.Of(18),
        Modules =
        [
            new VfxModule(FxModuleKind.LifeTime).Set("lifetime", VfxValue.Random(.06f, .15f)),
            new VfxModule(FxModuleKind.SpawnSphere).Set("outer_radius", VfxValue.Of(.4f)),
            new VfxModule(FxModuleKind.Size).Set("size", VfxValue.Random(.08f, .2f).AsUniform()),
            new VfxModule(FxModuleKind.Rotation),
            new VfxModule(FxModuleKind.TextureAnimation).Set("initial_frame", VfxValue.Random(0, 4)).Set("speed", VfxValue.Of(0)),
        ],
        Renderer = Generic(@"base\fx\_textures\electricity\fx_electric_spark_tiny_2x2_d.xbm", 2, 2, false, 14, new(.5f, .75f, 1))
    };
}
