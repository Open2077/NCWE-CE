// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json.Serialization;

namespace NCWE.Core;

// A gameplay zone: a place where the game changes what the player may do (weapons put away, no
// running, no jumping, no vehicle...). Read on 2.31 with Phantom Liberty, the game has three kinds:
// - Rules: an area node (worldInteriorAreaNode mostly) whose worldInteriorAreaNotifier gives the
//   player a list of restrictions while inside (TweakDB GameplayRestriction records), can force the
//   walking pace of scenes (SetTier2) and tells the game the place is inside (TreatAsInterior).
//   The same node may hold the vehicles' notifier (worldVehicleForbiddenAreaNotifier: speed limit,
//   getting off, summoning, no traffic) and the police's (worldQuestPreventionNotifier: they calm
//   down or forget the player). 695 of these in the game's world.
// - Security: a security area device (security_area_1.ent, SecurityAreaControllerPS): safe (weapons
//   put away), restricted (trespassing) or dangerous (attacked on sight), under a security system.
//   2,299 in the world, most of them the gangs' and corporations' grounds.
// - PoliceFree: a worldPreventionFreeAreaNode, where the police does not come.
// The element's transform is the node's. Outline holds the points of the zone's base in the node's
// own axes and Height how far it rises from them: a new zone is the unit box (base centred on the
// origin, one unit a side and high) sized by the transform's scale; a zone copied from the game
// keeps the game's outline, in metres under a scale of one.
public enum ZoneKind { Rules, Security, PoliceFree }
// ESecurityAreaType, in the game's order.
public enum SecurityAreaKind { Disabled, Safe, Restricted, Dangerous }
// What the police does when the player comes in (worldQuestPreventionNotifierType); None: no notifier.
public enum ZonePolice { None, Deescalate, Clear }
// worldQuestPreventionNotifierActivation, in the game's order.
public enum ZonePoliceWhen { OnFoot, InVehicle, Always }

// The vehicles' part of a rules zone (worldVehicleForbiddenAreaNotifier).
public sealed record ZoneVehicles
{
    // The speed vehicles are held to inside (the game's zones: 30 mostly, 5 to 20 in car parks and yards, 0 none).
    public float SpeedLimit { get; init; } = 30;
    // The player is taken off their vehicle on the way in.
    public bool Dismount { get; init; }
    // The player's vehicle can be called from inside.
    public bool Summoning { get; init; }
    // Traffic and parked crowd vehicles are kept out.
    public bool NoTraffic { get; init; } = true;
}

public sealed record ZoneSettings
{
    public ZoneKind Kind { get; init; } = ZoneKind.Rules;
    // Rules: the TweakDB records given to the player inside ("GameplayRestriction.NoCombat"...).
    public ImmutableArray<string> Restrictions { get; init; } = [];
    // Rules: the walking pace of scenes (no running, no jumping, weapons lowered).
    public bool ForceWalk { get; init; }
    // Rules: the game treats the place as inside.
    public bool Interior { get; init; }
    public ZoneVehicles? Vehicles { get; init; }
    public ZonePolice Police { get; init; }
    public ZonePoliceWhen PoliceWhen { get; init; } = ZonePoliceWhen.Always;
    // Security: what the area is, and the clearance it asks for (ESecurityAccessLevel: 0 none, 1 local, 2..6 levels 0 to 4).
    public SecurityAreaKind Security { get; init; } = SecurityAreaKind.Safe;
    public int AccessLevel { get; init; }
    // The base of the zone, in its own axes (three points at least, in order around it), and its height.
    public ImmutableArray<Vector3> Outline { get; init; } = Box;
    public float Height { get; init; } = 1;
    // False: the game keeps the node but its notifiers are switched off.
    public bool Enabled { get; init; } = true;

    // Two zones are the same when their values are: their lists by what they hold (a record
    // compares an array by its instance, and a zone read twice from a sector holds two).
    public bool Equals(ZoneSettings? other) => other is not null && Kind == other.Kind && ForceWalk == other.ForceWalk && Interior == other.Interior && Vehicles == other.Vehicles
        && Police == other.Police && PoliceWhen == other.PoliceWhen && Security == other.Security && AccessLevel == other.AccessLevel && Height == other.Height && Enabled == other.Enabled
        && Restrictions.AsSpan().SequenceEqual(other.Restrictions.AsSpan()) && Outline.AsSpan().SequenceEqual(other.Outline.AsSpan());
    public override int GetHashCode() => HashCode.Combine(Kind, Security, AccessLevel, Height, ForceWalk, Police, Restrictions.IsDefault ? 0 : Restrictions.Length, Outline.IsDefault ? 0 : Outline.Length);

    // The unit box: sized by the element's scale (width, depth, height in metres).
    public static readonly ImmutableArray<Vector3> Box = [new(-.5f, -.5f, 0), new(.5f, -.5f, 0), new(.5f, .5f, 0), new(-.5f, .5f, 0)];
    public const int MaxPoints = 64, MaxRestrictions = 32;
    public const float MinSize = .2f, MaxSize = 4000;
    public const string SecurityAreaTemplate = @"base\gameplay\devices\security_systems\security_area\security_area_1.ent";
    public const string SecuritySystemTemplate = @"base\gameplay\devices\security_systems\security_system.ent";
    public static readonly ImmutableArray<string> AccessLevels = ["ESL_NONE", "ESL_LOCAL", "ESL_0", "ESL_1", "ESL_2", "ESL_3", "ESL_4"];
    // The node types a zone is read from (and copied from when a game zone is edited).
    public static readonly System.Collections.Frozen.FrozenSet<string> NodeTypes = System.Collections.Frozen.FrozenSet.ToFrozenSet(
    [
        "worldInteriorAreaNode", "worldTriggerAreaNode", "worldVehicleForbiddenAreaNode", "worldLocationAreaNode", "worldSaveSanitizationForbiddenAreaNode",
        "worldPreventionFreeAreaNode", "worldDeviceNode", "worldEntityNode"
    ], StringComparer.Ordinal);

    // The colour a zone is drawn with, by what it is: rules violet, police-free blue, a security
    // area green (safe), amber (restricted), red (dangerous) or grey (disabled).
    [JsonIgnore] public Vector4 Color => Kind switch
    {
        ZoneKind.PoliceFree => new(.35f, .62f, 1f, 1),
        ZoneKind.Security => Security switch
        {
            SecurityAreaKind.Safe => new(.35f, .9f, .5f, 1), SecurityAreaKind.Restricted => new(1f, .68f, .2f, 1),
            SecurityAreaKind.Dangerous => new(1f, .32f, .3f, 1), _ => new(.6f, .62f, .68f, 1)
        },
        _ => new(.74f, .56f, 1f, 1)
    };

    [JsonIgnore] public bool IsBox => Outline.AsSpan().SequenceEqual(Box.AsSpan()) && Height == 1;

    // The game's restrictions an editor offers by name: the record, its group, what it does.
    // (TweakDB 2.31 holds 85 GameplayRestriction status effects; the others are scene and quest
    // states. Any record can still be typed in.)
    public static readonly ImmutableArray<(string Id, string Group, string Label)> KnownRestrictions =
    [
        ("GameplayRestriction.NoCombat", "Weapons", "No combat: weapons put away, no attack, quickhack or grenade"),
        ("GameplayRestriction.NoWeapons", "Weapons", "No weapons"),
        ("GameplayRestriction.Firearms", "Weapons", "Firearms only"),
        ("GameplayRestriction.Melee", "Weapons", "Melee weapons only"),
        ("GameplayRestriction.FistFight", "Weapons", "Fists only"),
        ("GameplayRestriction.NoQuickMelee", "Weapons", "No quick melee attack"),
        ("GameplayRestriction.NoGrenadeOrGadget", "Weapons", "No grenades or gadgets"),
        ("GameplayRestriction.NoCyberware", "Weapons", "No combat cyberware (Sandevistan, Kerenzikov)"),
        ("GameplayRestriction.NoDangerousCyberware", "Weapons", "No arm cyberware (blades, launcher)"),
        ("GameplayRestriction.NoHealing", "Weapons", "No healing items"),
        ("GameplayRestriction.InfiniteAmmo", "Weapons", "Infinite ammunition"),
        ("GameplayRestriction.NoSprint", "Movement", "No sprinting"),
        ("GameplayRestriction.NoJump", "Movement", "No jumping"),
        ("GameplayRestriction.InDaClub", "Movement", "Club manners (no sprinting, no double jump)"),
        ("GameplayRestriction.Tier2Locomotion", "Movement", "Walking pace of scenes (no dodge, no ladder)"),
        ("GameplayRestriction.Tier2LocomotionSlow", "Movement", "Slow walking pace"),
        ("GameplayRestriction.Tier2LocomotionFast", "Movement", "Brisk walking pace"),
        ("GameplayRestriction.ForceCrouch", "Movement", "Always crouched"),
        ("GameplayRestriction.ForceStand", "Movement", "No crouching"),
        ("GameplayRestriction.NoMovement", "Movement", "No movement at all"),
        ("GameplayRestriction.VehicleNoSummoning", "Vehicles", "No calling of the player's vehicle"),
        ("GameplayRestriction.NoDriving", "Vehicles", "No driving"),
        ("GameplayRestriction.NoPhone", "Interface", "No phone"),
        ("GameplayRestriction.NoPhotoMode", "Interface", "No photo mode"),
        ("GameplayRestriction.BlockFastTravel", "Interface", "No fast travel"),
        ("GameplayRestriction.NoTimeSkip", "Interface", "No skipping of time"),
        ("GameplayRestriction.NoRadialMenus", "Interface", "No weapon wheel or quick menus"),
        ("GameplayRestriction.BlockAllHubMenu", "Interface", "No inventory, map or journal"),
        ("GameplayRestriction.NoWorldInteractions", "Interface", "No use of objects"),
        ("GameplayRestriction.NoCrafting", "Interface", "No crafting"),
        ("GameplayRestriction.NoEncumbrance", "Interface", "No weight limit"),
        ("GameplayRestriction.BodyCarryingForceDrop", "Interface", "A carried body is dropped")
    ];

    public ZoneSettings Validated()
    {
        if (!Enum.IsDefined(Kind) || !Enum.IsDefined(Security) || !Enum.IsDefined(Police) || !Enum.IsDefined(PoliceWhen)) throw new InvalidDataException("Unknown kind of zone.");
        if (Outline.IsDefault || Outline.Length < 3 || Outline.Length > MaxPoints) throw new InvalidDataException($"A zone's outline has 3 to {MaxPoints} points.");
        foreach (var p in Outline)
            if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z) || MathF.Abs(p.X) > MaxSize || MathF.Abs(p.Y) > MaxSize || MathF.Abs(p.Z) > MaxSize) throw new InvalidDataException("A zone's outline lies within 4,000 m of its origin.");
        if (MathF.Abs(Area(Outline)) < 1e-6f) throw new InvalidDataException("A zone's outline must enclose a surface.");
        if (!float.IsFinite(Height) || Height <= 0 || Height > MaxSize) throw new InvalidDataException("A zone's height is positive, 4,000 m at most.");
        if (AccessLevel < 0 || AccessLevel >= AccessLevels.Length) throw new InvalidDataException("A security area's access level goes from 0 (none) to 6.");
        var restrictions = (Restrictions.IsDefault ? [] : Restrictions).Select(r => (r ?? "").Trim()).Where(r => r.Length > 0).Distinct(StringComparer.Ordinal).ToImmutableArray();
        if (restrictions.Length > MaxRestrictions) throw new InvalidDataException($"A zone holds {MaxRestrictions} restrictions at most.");
        foreach (var r in restrictions) if (!IsRecord(r)) throw new InvalidDataException($"\"{r}\" is not a TweakDB record name (as GameplayRestriction.NoCombat).");
        var vehicles = Vehicles;
        if (vehicles is not null && (!float.IsFinite(vehicles.SpeedLimit) || vehicles.SpeedLimit < 0 || vehicles.SpeedLimit > 500)) throw new InvalidDataException("A zone's speed limit goes from 0 to 500.");
        // Only a rules zone has rules; the others keep none (a kind is not changed into another by leftovers).
        return Kind == ZoneKind.Rules ? this with { Restrictions = restrictions }
            : this with { Restrictions = [], ForceWalk = false, Interior = false, Vehicles = null, Police = ZonePolice.None };
    }

    // "Group.Name": letters, digits and underscores on both sides of one dot.
    public static bool IsRecord(string name)
    {
        int dot = name.IndexOf('.');
        if (dot <= 0 || dot == name.Length - 1 || name.Length > 96 || name.IndexOf('.', dot + 1) >= 0) return false;
        foreach (char c in name) if (!(c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '.')) return false;
        return true;
    }

    // A short name completed: "NoCombat" is the game's "GameplayRestriction.NoCombat".
    public static string RestrictionId(string text)
    {
        string t = text.Trim();
        if (t.Contains('.')) return t;
        foreach (var known in KnownRestrictions) if (known.Id.EndsWith("." + t, StringComparison.OrdinalIgnoreCase)) return known.Id;
        return "GameplayRestriction." + t;
    }

    // Twice the signed surface of an outline seen from above (positive: counter-clockwise).
    public static float Area(ImmutableArray<Vector3> outline)
    {
        float sum = 0;
        for (int i = 0; i < outline.Length; i++) { var a = outline[i]; var b = outline[(i + 1) % outline.Length]; sum += a.X * b.Y - b.X * a.Y; }
        return sum;
    }

    // The base of the zone: the lowest of its points (the game's outlines are flat).
    [JsonIgnore] public float BaseZ { get { float z = float.PositiveInfinity; foreach (var p in Outline) z = MathF.Min(z, p.Z); return z; } }

    // Whether a point given in the zone's own axes is inside it.
    public bool Contains(Vector3 local)
    {
        float low = BaseZ;
        if (local.Z < low || local.Z > low + Height) return false;
        bool inside = false;
        for (int i = 0, j = Outline.Length - 1; i < Outline.Length; j = i++)
        {
            var a = Outline[i]; var b = Outline[j];
            if ((a.Y > local.Y) != (b.Y > local.Y) && local.X < (b.X - a.X) * (local.Y - a.Y) / (b.Y - a.Y) + a.X) inside = !inside;
        }
        return inside;
    }

    // The zone's eight-or-more corners in game space under a transform: its base, then its top.
    public IEnumerable<Vector3> Corners(PlacementTransform transform)
    {
        var matrix = transform.GameMatrix; float low = BaseZ;
        foreach (var p in Outline) yield return Vector3.Transform(new Vector3(p.X, p.Y, low), matrix);
        foreach (var p in Outline) yield return Vector3.Transform(new Vector3(p.X, p.Y, low + Height), matrix);
    }

    // Its size in metres under a scale: the box of its outline, and its height.
    public Vector3 Size(Vector3 scale)
    {
        Vector2 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
        foreach (var p in Outline) { min = Vector2.Min(min, new(p.X, p.Y)); max = Vector2.Max(max, new(p.X, p.Y)); }
        return Vector3.Abs(new Vector3((max.X - min.X) * scale.X, (max.Y - min.Y) * scale.Y, Height * scale.Z));
    }

    // The middle of the zone in its own axes (where its icon and its label go).
    [JsonIgnore] public Vector3 Centre
    {
        get
        {
            Vector2 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
            foreach (var p in Outline) { min = Vector2.Min(min, new(p.X, p.Y)); max = Vector2.Max(max, new(p.X, p.Y)); }
            return new((min.X + max.X) / 2, (min.Y + max.Y) / 2, BaseZ + Height / 2);
        }
    }

    // The same zone as a box of its own extent: the outline replaced by the unit box, the transform
    // moved and scaled so that it covers what the outline did.
    public (ZoneSettings Settings, PlacementTransform Transform) AsBox(PlacementTransform transform)
    {
        Vector2 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
        foreach (var p in Outline) { min = Vector2.Min(min, new(p.X, p.Y)); max = Vector2.Max(max, new(p.X, p.Y)); }
        var centre = Vector3.Transform(new Vector3((min.X + max.X) / 2, (min.Y + max.Y) / 2, BaseZ), transform.GameMatrix);
        var size = Vector3.Max(Size(transform.Scale), new Vector3(MinSize));
        return (this with { Outline = Box, Height = 1 }, transform with { Position = centre, Scale = size });
    }
}
