// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json.Serialization;

namespace NCWE.Core;

// Non-mesh world elements the editor can place and edit: lights, particle systems, effects,
// sound emitters and decals. Each becomes one node of its game type at export.
// Door: an entity node (worldEntityNode) from a door template (.ent) with an appearance.
// Entity: any other entity template (props, devices, vehicles…) placed with an appearance.
// Occluder: a worldStaticOccluderMeshNode (box or plane occluder mesh, scaled by its transform).
// CustomSound: an audio file of the user's custom sound library, played by Open77 (no game node:
// only an Open77 export carries it, as resource files and a generated Lua script).
// Interior: a box the game takes for an interior (InteriorSettings): its sound, its air, its
// flag. Up to three nodes at export.
// Zone: a place that changes what the player may do (ZoneSettings): an area with rules, a security
// area or a police-free area. New kinds go last: the kind is stored as a number.
// PlantClearing: a box whose game plants (worldFoliageNode stances) the export leaves out
// (PlantClearings); no node of its own.
// SpawnPoint: a worldStaticMarkerNode carrying a worldSpawnPointMarker and redTagList tags,
// exported in an AlwaysLoaded sector (as the game's shipping spawn markers are).
public enum ElementKind { Light, Particle, Effect, Sound, Decal, Door, Entity, Occluder, CustomSound, Interior, Zone, NativeInteraction, Workspot, NpcSpawner, Community, CrowdExclusion, ReflectionProbe, PlantClearing, SpawnPoint }
public enum LightKind { Point, Spot, Area }

// The editable properties, in game units. Everything else comes from the template node (a
// game node copied at export) or from shipping defaults.
public sealed record ElementProperties(ElementKind Kind)
{
    public LightKind LightType { get; init; } = LightKind.Point;
    // Light color (sRGB 0..1), used when Temperature is not positive; decal tint.
    public Vector3 Color { get; init; } = Vector3.One;
    // Color temperature in kelvin; a positive value replaces the color (as in the game).
    public float Temperature { get; init; } = -1;
    public float Intensity { get; init; } = 100;   // lumen
    public float Radius { get; init; } = 6;        // light / sound reach, metres (custom sound: silent beyond)
    public float InnerAngle { get; init; } = 30;   // spot cone, degrees
    public float OuterAngle { get; init; } = 45;
    public bool Shadows { get; init; }
    // Light node settings beyond the ones above; null keeps the node's own (LightSettings). Not
    // written when unset, so projects that do not use it stay as they were.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public LightSettings? Light { get; init; }
    // .particle (Particle), .effect (Effect), decal material .mi (Decal) or entity template .ent (Door).
    public string Resource { get; init; } = "";
    // Door: the template appearance and the door behaviour.
    public string Appearance { get; init; } = "";
    public DoorSettings? Door { get; init; }
    public float Alpha { get; init; } = 1;         // decal opacity
    // Occluder: visWorldOccluderType and autohide distance scale (255 = default).
    public string OccluderType { get; init; } = "Default";
    public int AutohideScale { get; init; } = 255;
    // CustomSound: which sound and how Open77 plays it.
    public SoundSettings? Audio { get; init; }
    // Sound: the game event the emitter plays while it is active (read from the node it copies;
    // "" when it plays none). The editor plays it for listening; the export keeps the template's own.
    public string SoundEvent { get; init; } = "";
    // Interior: what the zone does (the element's scale is its size in metres).
    public InteriorSettings? Interior { get; init; }
    // Zone: what the zone does and its outline (the element's transform is its node's).
    public ZoneSettings? Zone { get; init; }
    public NifInteraction? Interaction { get; init; }
    public WorkspotSettings? Workspot { get; init; }
    public NpcSpawnSettings? Npc { get; init; }
    public CommunitySettings? Community { get; init; }
    public CrowdExclusionSettings? CrowdExclusion { get; init; }
    public ReflectionProbeSettings? Probe { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public SpawnPointSettings? SpawnPoint { get; init; }
    public static readonly string BoxOccluder = @"engine\meshes\editor\box_occluder.w2mesh", PlaneOccluder = @"engine\meshes\editor\plane_occluder_twosided.mesh";

    public static string NodeType(ElementKind kind) => kind switch
    {
        ElementKind.Light => "worldStaticLightNode",
        ElementKind.Particle => "worldStaticParticleNode",
        ElementKind.Effect => "worldEffectNode",
        ElementKind.Sound => "worldStaticSoundEmitterNode",
        ElementKind.Door or ElementKind.Entity => "worldEntityNode",
        ElementKind.Occluder => "worldStaticOccluderMeshNode",
        ElementKind.CustomSound or ElementKind.NativeInteraction or ElementKind.PlantClearing => "",
        // Its first node; the others are told by InteriorSettings.Parts.
        ElementKind.Interior => "worldAmbientAreaNode",
        // A new rules zone; a security area is a device, and a copied zone keeps its node's type (ZoneSettings.NodeTypes).
        ElementKind.Zone => "worldInteriorAreaNode",
        ElementKind.Workspot => "worldAISpotNode",
        ElementKind.NpcSpawner => "worldPopulationSpawnerNode",
        ElementKind.Community => "worldCompiledCommunityAreaNode_Streamable",
        ElementKind.CrowdExclusion => "worldCrowdNullAreaNode",
        ElementKind.ReflectionProbe => "worldReflectionProbeNode",
        ElementKind.SpawnPoint => "worldStaticMarkerNode",
        _ => "worldStaticDecalNode"
    };
    public string NodeType() => NodeType(Kind);

    public string ResourceExtension => Kind switch { ElementKind.Particle => ".particle", ElementKind.Effect => ".effect", ElementKind.Decal => ".mi", ElementKind.Door or ElementKind.Entity => ".ent", ElementKind.Workspot => ".workspot", ElementKind.ReflectionProbe => ".envprobe", _ => "" };

    public ElementProperties Validated()
    {
        static bool Finite(float v) => float.IsFinite(v);
        if (!Finite(Color.X) || !Finite(Color.Y) || !Finite(Color.Z) || Color.X < 0 || Color.Y < 0 || Color.Z < 0) throw new InvalidDataException("Element color must be finite and positive.");
        if (!Finite(Temperature) || Temperature > 40000) throw new InvalidDataException("Light temperature must be at most 40,000 K.");
        if (!Finite(Intensity) || Intensity < 0 || Intensity > 1_000_000) throw new InvalidDataException("Light intensity must be between 0 and 1,000,000 lm.");
        if (!Finite(Radius) || Radius <= 0 || Radius > 1000) throw new InvalidDataException("Radius must be between 0 and 1,000 m.");
        // Shipping lights use angles up to ~210° (area lights); only spots read them as a cone.
        if (!Finite(InnerAngle) || !Finite(OuterAngle) || InnerAngle < 0 || OuterAngle < 0 || InnerAngle > 360 || OuterAngle > 360) throw new InvalidDataException("Light angles must be between 0 and 360°.");
        if (!Finite(Alpha) || Alpha < 0 || Alpha > 1) throw new InvalidDataException("Decal opacity must be between 0 and 1.");
        if (ResourceExtension.Length > 0 && !Resource.EndsWith(ResourceExtension, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"A {Kind} element needs a {ResourceExtension} resource.");
        if (Kind == ElementKind.Occluder)
        {
            if (!Resource.EndsWith(".mesh", StringComparison.OrdinalIgnoreCase) && !Resource.EndsWith(".w2mesh", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("An occluder needs an occluder mesh.");
            _ = new MeshOccluder(OccluderType, AutohideScale).Validated();
        }
        if (Kind == ElementKind.Light) return Light is null || Light.IsEmpty ? this with { Light = null } : this with { Light = Light.Validated() };
        if (Kind == ElementKind.Door) return this with { Door = (Door ?? new DoorSettings()).Validated() };
        if (Kind == ElementKind.CustomSound) return this with { Audio = (Audio ?? throw new InvalidDataException("A custom sound needs a sound of the library.")).Validated(Radius) };
        if (Kind == ElementKind.Interior) return this with { Interior = (Interior ?? new InteriorSettings()).Validated() };
        if (Kind == ElementKind.Zone) return this with { Zone = (Zone ?? new ZoneSettings()).Validated() };
        if (Kind == ElementKind.NativeInteraction) return this with { Interaction = (Interaction ?? throw new InvalidDataException("An NIF interaction needs settings.")).Validated() };
        if (Kind == ElementKind.Workspot) return this with { Workspot = (Workspot ?? new WorkspotSettings()).Validated() };
        if (Kind == ElementKind.NpcSpawner) return this with { Npc = (Npc ?? new NpcSpawnSettings()).Validated() };
        if (Kind == ElementKind.Community) return this with { Community = (Community ?? new CommunitySettings()).Validated() };
        if (Kind == ElementKind.CrowdExclusion) return this with { CrowdExclusion = (CrowdExclusion ?? new CrowdExclusionSettings()).Validated() };
        if (Kind == ElementKind.ReflectionProbe) return this with { Probe = (Probe ?? new ReflectionProbeSettings()).Validated() };
        if (Kind == ElementKind.SpawnPoint) return this with { SpawnPoint = (SpawnPoint ?? new SpawnPointSettings()).Validated() };
        return this;
    }

    // Whether the light lights a cone: a spot, or an area light set as a spot capsule.
    [JsonIgnore] public bool UsesCone => Kind == ElementKind.Light && (LightType == LightKind.Spot || LightType == LightKind.Area && Light?.SpotCapsule == true);

    // Color the game uses: the temperature when positive, otherwise the color.
    public Vector3 DisplayColor => Kind == ElementKind.Light && Temperature > 0 ? Kelvin(Temperature) : Color;

    // Blackbody approximation (Tanner Helland), sRGB 0..1.
    public static Vector3 Kelvin(float kelvin)
    {
        float t = Math.Clamp(kelvin, 1000, 40000) / 100;
        float r = t <= 66 ? 255 : 329.698727446f * MathF.Pow(t - 60, -.1332047592f);
        float g = t <= 66 ? 99.4708025861f * MathF.Log(t) - 161.1195681661f : 288.1221695283f * MathF.Pow(t - 60, -.0755148492f);
        float b = t >= 66 ? 255 : t <= 19 ? 0 : 138.5177312231f * MathF.Log(t - 10) - 305.0447927307f;
        return Vector3.Clamp(new Vector3(r, g, b) / 255, Vector3.Zero, Vector3.One);
    }

    // Defaults for a new element of each kind.
    public static ElementProperties Preset(ElementKind kind, LightKind light = LightKind.Point) => kind switch
    {
        ElementKind.Light => new(kind) { LightType = light, Temperature = 4000, Intensity = light == LightKind.Spot ? 400 : 200, Radius = light == LightKind.Spot ? 10 : 6 },
        ElementKind.Sound => new(kind) { Radius = 5 },
        ElementKind.Occluder => new(kind) { Resource = BoxOccluder },
        ElementKind.Interior => new(kind) { Interior = new InteriorSettings() },
        ElementKind.Zone => new(kind) { Zone = new ZoneSettings { Restrictions = ["GameplayRestriction.NoCombat"] } },
        ElementKind.Workspot => new(kind) { Workspot = new() },
        ElementKind.NpcSpawner => new(kind) { Npc = new(), Appearance = "default" },
        ElementKind.Community => new(kind) { Community = new() },
        ElementKind.CrowdExclusion => new(kind) { CrowdExclusion = new() },
        ElementKind.ReflectionProbe => new(kind) { Probe = new() },
        ElementKind.SpawnPoint => new(kind) { SpawnPoint = new() },
        _ => new(kind)
    };
}

public sealed record AuthoredElement(string Id, string Name, ElementProperties Properties, PlacementTransform Transform)
{
    public string NodeReference { get; init; } = "";
    // A game node copied at export for every property not modelled here (sound settings,
    // light channels, flicker...). Sounds always need one.
    public SourceAnchor? Template { get; init; }
    // Identity of a native population template. Only a replacement keeps this identity;
    // copies get a new reference while retaining the source template's unmodeled settings.
    public ulong NativePopulationId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool ReplacesNativePopulation => NativePopulationId != 0 && Template is { } source && Replaces.Contains(source.ObjectId);
    // Game nodes this element replaces (they are deleted while it exists).
    public ImmutableArray<string> Replaces { get; init; } = [];

    public static string NewId() => "e:" + Guid.NewGuid().ToString("N");

    public AuthoredElement Validated()
    {
        if (NativePopulationId != 0 && (Template is null || !PopulationRules.IsPopulation(Properties.Kind)))
            throw new InvalidDataException("A native population identity needs a population source template.");
        if (!Id.StartsWith("e:", StringComparison.Ordinal) || Id.Length < 4) throw new InvalidDataException("An element needs an e: identity.");
        if (string.IsNullOrWhiteSpace(Name)) throw new InvalidDataException("An element needs a name.");
        var properties = Properties.Validated();
        if (properties.Kind == ElementKind.ReflectionProbe && (Transform.Scale.X <= 0 || Transform.Scale.Y <= 0 || Transform.Scale.Z <= 0))
            throw new InvalidDataException("A reflection probe needs positive box extents.");
        NodeReferences.Validate(NodeReference);
        if (properties.Kind == ElementKind.NativeInteraction && (Template is not null || NodeReference.Length > 0 || Transform.Scale != Vector3.One))
            throw new InvalidDataException("An NIF interaction is an unscaled workspot marker, without a game-node template or NodeRef of its own.");
        if (PopulationRules.Unscaled(properties.Kind) && NativePopulationId == 0 && Transform.Scale != Vector3.One)
            throw new InvalidDataException("NPCs, workspots and communities can be moved and rotated, but cannot be scaled.");
        if (properties.Kind == ElementKind.SpawnPoint && Vector3.Distance(Transform.Scale, Vector3.One) > 0.01f)
            throw new InvalidDataException("Spawn points can be moved and rotated, but cannot be scaled.");
        if (properties.Kind == ElementKind.CrowdExclusion)
        {
            var size = properties.CrowdExclusion!.Shape().Size(Transform.Scale);
            if (size.X < ZoneSettings.MinSize || size.Y < ZoneSettings.MinSize || size.Z < ZoneSettings.MinSize || size.X > ZoneSettings.MaxSize || size.Y > ZoneSettings.MaxSize || size.Z > ZoneSettings.MaxSize)
                throw new InvalidDataException("A crowd exclusion area is between 0.2 and 4,000 m a side.");
        }
        if (properties.Kind == ElementKind.Sound && Template is null) throw new InvalidDataException("A sound emitter is created from an existing one (its audio settings are copied).");
        if (properties.Kind == ElementKind.CustomSound && Template is not null) throw new InvalidDataException("A custom sound is not a copy of a game node.");
        if (properties.Kind == ElementKind.Interior)
        {
            if (Template is not null) throw new InvalidDataException("An interior zone is not a copy of a game node.");
            var size = Transform.Scale;
            if (!(size.X >= InteriorSettings.MinSize && size.Y >= InteriorSettings.MinSize && size.Z >= InteriorSettings.MinSize) || size.X > InteriorSettings.MaxSize || size.Y > InteriorSettings.MaxSize || size.Z > InteriorSettings.MaxSize)
                throw new InvalidDataException("An interior zone is a box between 0.2 and 2,000 m a side.");
        }
        if (properties.Kind == ElementKind.PlantClearing)
        {
            if (Template is not null || NodeReference.Length > 0) throw new InvalidDataException("A plant clearing is not a game node: it has no template or NodeRef.");
            var size = Transform.Scale;
            if (!(size.X >= PlantClearings.MinSize && size.Y >= PlantClearings.MinSize && size.Z >= PlantClearings.MinSize) || size.X > PlantClearings.MaxSize || size.Y > PlantClearings.MaxSize || size.Z > PlantClearings.MaxSize)
                throw new InvalidDataException("A plant clearing is a box between 0.2 and 2,000 m a side.");
        }
        if (properties.Kind == ElementKind.Zone)
        {
            var zone = properties.Zone!; var size = zone.Size(Transform.Scale);
            if (!(size.X >= ZoneSettings.MinSize && size.Y >= ZoneSettings.MinSize && size.Z >= ZoneSettings.MinSize) || size.X > ZoneSettings.MaxSize || size.Y > ZoneSettings.MaxSize || size.Z > ZoneSettings.MaxSize)
                throw new InvalidDataException("A zone is between 0.2 and 4,000 m a side.");
            if (Template is { } copied && !ZoneSettings.NodeTypes.Contains(copied.NodeType)) throw new InvalidDataException("The template node is not a zone.");
            if (Template is { } node && (zone.Kind == ZoneKind.Security) != (node.NodeType is "worldDeviceNode" or "worldEntityNode")) throw new InvalidDataException("A copied zone keeps its kind: a security area stays one, an area node stays one.");
        }
        else if (Template is { } template && template.NodeType != properties.NodeType() && !(properties.Kind is ElementKind.Door or ElementKind.Entity && template.NodeType == "worldDeviceNode")
            && !(properties.Kind == ElementKind.Community && template.NodeType == "worldCompiledCommunityAreaNode"))
            throw new InvalidDataException("The template node is not of the element's type.");
        return this with { Properties = properties, Transform = Transform.Validated(), Replaces = Replaces.IsDefault ? [] : Replaces };
    }
}

public enum SoundPlayback { Loop, Interval }

// How Open77 plays a custom sound: within MinDistance at full volume, fading linearly to silence
// at the element's Radius (Open77 PackageAudio). Looped, or played again after a random pause.
// Synced loops run on the server, one timeline for every player (Open77 allows 16 per resource);
// the others are started by each client near its player.
public sealed record SoundSettings
{
    public string Sound { get; init; } = "";        // custom sound library id
    public float Volume { get; init; } = 1;         // 0..1
    public float MinDistance { get; init; } = 1;    // metres
    public SoundPlayback Playback { get; init; } = SoundPlayback.Loop;
    public float IntervalMin { get; init; } = 10;   // seconds of silence between two plays (Interval)
    public float IntervalMax { get; init; } = 30;
    public bool Synced { get; init; }

    public SoundSettings Validated(float maxDistance)
    {
        if (!CustomMeshPaths.IsValidId(Sound)) throw new InvalidDataException("A custom sound needs a sound of the library.");
        if (!float.IsFinite(Volume) || Volume < 0 || Volume > 1) throw new InvalidDataException("Sound volume must be between 0 and 1.");
        if (!float.IsFinite(maxDistance) || maxDistance > Open77Audio.MaxDistance) throw new InvalidDataException($"A custom sound is heard up to {Open77Audio.MaxDistance:0} m at most.");
        if (!float.IsFinite(MinDistance) || MinDistance < 0 || MinDistance >= maxDistance) throw new InvalidDataException("The full-volume distance must be smaller than the reach.");
        if (Playback == SoundPlayback.Interval && (!float.IsFinite(IntervalMin) || !float.IsFinite(IntervalMax) || IntervalMin < 0 || IntervalMax < IntervalMin || IntervalMax > 3600))
            throw new InvalidDataException("Pauses between plays are 0 to 3,600 seconds, the shortest first.");
        if (!Enum.IsDefined(Playback)) throw new InvalidDataException("Unknown sound playback.");
        return this with { Synced = Synced && Playback == SoundPlayback.Loop };
    }
}
