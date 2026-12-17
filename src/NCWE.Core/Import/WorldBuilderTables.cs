// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;

namespace NCWE.Core.Import;

// World Builder saves a collider's preset and material as places in these two lists
// (CP77_entSpawner d9680f4, modules/classes/spawn/collision/colliderBase.lua: the presets in its
// order, the materials in the order it sorts them).
public static partial class WorldBuilderReader
{
    public static readonly ImmutableArray<string> Presets =
    [
        "World Dynamic", "Player Collision", "Player Hitbox", "NPC Collision", "NPC Trace Obstacle", "NPC Hitbox",
        "Big NPC Collision", "Player Blocker", "Block Player and Vehicles", "Vehicle Blocker", "Block PhotoMode Camera", "Ragdoll",
        "Ragdoll Inner", "RagdollVehicle", "Terrain", "Sight Blocker", "Moving Kinematic", "Interaction Object",
        "Particle", "Destructible", "Debris", "Debris Cluster", "Foliage Debris", "ItemDrop",
        "Shooting", "Moving Platform", "Water", "Window", "Device transparent", "Device solid visible",
        "Vehicle Device", "Environment transparent", "Bullet logic", "World Static", "Simple Environment Collision", "Complex Environment Collision",
        "Foliage Trunk", "Foliage Trunk Destructible", "Foliage Low Trunk", "Foliage Crown", "Vehicle Part", "Vehicle Proxy",
        "Vehicle Part Query Only Exception", "Vehicle Chassis", "Chassis Bottom", "Chassis Bottom Traffic", "Vehicle Chassis Traffic", "AV Chassis",
        "Tank Chassis", "Vehicle Chassis LOD3", "Vehicle Chassis Traffic LOD3", "Tank Chassis LOD3", "Drone", "Prop Interaction",
        "Nameplate", "Road Barrier Simple Collision", "Road Barrier Complex Collision", "Lootable Corpse", "Spider Tank"
    ];

    public static readonly ImmutableArray<string> Materials =
    [
        "asphalt.physmat", "brick.physmat", "cardboard.physmat", "carpet.physmat", "carpet_techpiercable.physmat", "ceramic.physmat",
        "character_armor.physmat", "character_cyberflesh.physmat", "character_flesh.physmat", "character_flesh_head.physmat", "character_metal.physmat", "character_vr.physmat",
        "concrete.physmat", "concrete_water_puddles.physmat", "cyberware_flesh.physmat", "cyberware_metal.physmat", "cyberware_metal_head.physmat", "dirt.physmat",
        "fabrics.physmat", "flesh.physmat", "food.physmat", "furniture_leather.physmat", "furniture_upholstery.physmat", "glass.physmat",
        "glass_bulletproof.physmat", "glass_car.physmat", "glass_dst.physmat", "glass_electronics.physmat", "glass_opaque.physmat", "glass_semitransparent.physmat",
        "grass.physmat", "leather.physmat", "leaves.physmat", "leaves_semitransparent.physmat", "leaves_stealth.physmat", "linoleum.physmat",
        "meat.physmat", "meatbag.physmat", "metal.physmat", "metal_car.physmat", "metal_car_electronics.physmat", "metal_car_pipe_steam.physmat",
        "metal_car_pipe_water.physmat", "metal_car_ricochet.physmat", "metal_catwalk.physmat", "metal_heavypiercable.physmat", "metal_hollow.physmat", "metal_painted.physmat",
        "metal_pipe_steam.physmat", "metal_pipe_water.physmat", "metal_ricochet.physmat", "metal_road.physmat", "metal_semitransparent.physmat", "metal_techpiercable.physmat",
        "metal_transparent.physmat", "mud.physmat", "neon.physmat", "oil_spill.physmat", "paper.physmat", "plaster.physmat",
        "plastic.physmat", "plastic_car.physmat", "plastic_car_electronics.physmat", "plastic_electronics.physmat", "plastic_road.physmat", "plexiglass.physmat",
        "rubber.physmat", "sand.physmat", "stone.physmat", "tarmac.physmat", "tiles.physmat", "tire_car.physmat",
        "trash.physmat", "trash_bag.physmat", "upholstery_car.physmat", "vehicle_chassis.physmat", "water.physmat", "wood.physmat",
        "wood_bamboo_poles.physmat", "wood_crown.physmat", "wood_hedge.physmat", "wood_player_npc_semitransparent.physmat", "wood_tree.physmat"
    ];
}
