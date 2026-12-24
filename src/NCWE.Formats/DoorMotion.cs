// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Numerics;
using NCWE.Core;
using NCWE.Formats.Animation;
using WolvenKit.RED4.Types;
using Quaternion = System.Numerics.Quaternion;
using Vector3 = System.Numerics.Vector3;

namespace NCWE.Formats;

// A part of a door that moves when it opens: for each way it can open, where it stands from closed
// (first) to fully open (last), in the door's own space. A hinged door that opens away from whoever
// pushes it has two ways.
public sealed record DoorLeaf(MeshReference Mesh, ImmutableArray<ImmutableArray<PlacementTransform>> Ways);

// How doors open, read from the game's files as its door script plays them: a regular door plays an
// animation of its rig, named after the opening type, and its leaves hang from the bones; a
// "transform" door slides or turns its leaves with a transform animator.
public sealed partial class GameArchiveIndex
{
    private const int DoorSteps = 12;

    // A transform animator's movement: an offset, or turns about an axis.
    private readonly record struct DoorMove(Vector3 Offset, Vector3 Axis, float Turns);

    private readonly ConcurrentDictionary<(ulong, string, string), Lazy<ImmutableArray<DoorLeaf>>> _doorLeaves = new();
    private readonly ConcurrentDictionary<(string Bank, string Animation), Lazy<Dictionary<string, PlacementTransform[]>?>> _doorAnimations = new();

    // The animations of the door rigs for an opening type (single_door.animgraph).
    private static string[] DoorAnimationNames(string opening) => opening switch
    {
        "SLIDING_HORIZONTALLY" => ["open_slide_horizontal"],
        "SLIDING_VERTICALLY" => ["open_slide_vertical"],
        "HINGED" => ["open_swing_left", "open_swing_right"],
        "HINGED_SIDE_ONE" => ["open_swing_left"],
        "HINGED_SIDE_TWO" => ["open_swing_right"],
        "GATE" => ["open"],
        _ => []
    };

    // The transform animator's, for the types that have one (GetProperTransformAnimName, door.script).
    private static string[] DoorMoveNames(string opening, bool twoSides) => opening switch
    {
        "SLIDING_HORIZONTALLY" => ["doorSlideHorizontally"],
        "SLIDING_VERTICALLY" => ["doorSlideVertically"],
        "HINGED" => twoSides ? ["doorOpenHinged", "doorOpenHingedBack"] : ["doorOpenHinged"],
        _ => []
    };

    // The leaves of a door and their way open; empty when the files do not tell (shutters that roll
    // up, some quest doors). Thread-safe and cached; reads an animation the first time.
    public ImmutableArray<DoorLeaf> DoorLeaves(ulong template, string appearance, string opening)
        => template == 0 ? [] : _doorLeaves.GetOrAdd((template, appearance ?? "", opening), key => new(() =>
        {
            try { return ReadDoorLeaves(key.Item1, key.Item2, key.Item3); }
            catch (Exception ex) { EntityErrors.Enqueue($"{key.Item1:x16}/{key.Item2}: door motion: {ex.GetType().Name}: {ex.Message}"); return []; }
        })).Value;

    private ImmutableArray<DoorLeaf> ReadDoorLeaves(ulong templateHash, string appearance, string opening)
    {
        if (TemplateOf(templateHash) is not { Door.Decorative: false } template) return [];
        var components = ComponentsOf(template, appearance, out _);
        var byName = ByName(components);
        var leaves = ImmutableArray.CreateBuilder<DoorLeaf>();
        foreach (var part in components)
        {
            if (part.Mesh is null) continue;
            var ways = ImmutableArray.CreateBuilder<ImmutableArray<PlacementTransform>>();
            if (Mover(part, byName) is not { } mover) continue;
            if (mover.Bone is { } bone && template.DoorAnimation == EAnimationTypeRegular)
            {
                foreach (var name in DoorAnimationNames(opening))
                    if (BonePath(mover.By.AnimationSets, name, bone.Bone) is { } path)
                        ways.Add([.. path.Select(p => mover.Base.Apply(p).Apply(bone.At).Apply(mover.Below))]);
            }
            else if (mover.By.Moves is { } moves && template.DoorAnimation != EAnimationTypeRegular)
            {
                foreach (var name in DoorMoveNames(opening, template.DoorAnimation == EAnimationTypeTwoSides))
                    if (moves.TryGetValue(name, out var move))
                        ways.Add([.. Enumerable.Range(0, DoorSteps + 1).Select(i => mover.Base.Apply(At(move, (float)i / DoorSteps)).Apply(mover.Below))]);
            }
            if (ways.Count > 0) leaves.Add(new(part.Mesh, ways.ToImmutable()));
        }
        return leaves.ToImmutable();
    }

    private const string EAnimationTypeRegular = "REGULAR", EAnimationTypeTwoSides = "TRANSFORM_TWO_SIDES";

    // What moves a part: the nearest bone or transform animator up its bindings. Base: where that
    // stands; Below: the part relative to what moves.
    private static (ComponentInfo By, SlotBone? Bone, PlacementTransform Base, PlacementTransform Below)? Mover(ComponentInfo part, Dictionary<string, ComponentInfo> byName)
    {
        var below = part.Local;
        var c = part;
        for (int depth = 0; depth < 16; depth++)
        {
            if (c.Parent is not { Length: > 0 } parent || !byName.TryGetValue(parent, out var p) || ReferenceEquals(p, c)) return null;
            if (c.Slot is { } slot && p.Slots?.GetValueOrDefault(slot) is { } bone && p.Parent is { } rigged && byName.TryGetValue(rigged, out var animated) && animated.AnimationSets.Length > 0)
                return (animated, bone, StandsAt(animated, byName), below);
            if (p.Moves is { Count: > 0 }) return (p, null, StandsAt(p, byName), below);
            below = p.Local.Apply(below);
            c = p;
        }
        return null;
    }

    private static PlacementTransform StandsAt(ComponentInfo c, Dictionary<string, ComponentInfo> byName)
    {
        var at = c.Local;
        for (int depth = 0; depth < 16 && c.Parent is { Length: > 0 } parent && byName.TryGetValue(parent, out var p) && !ReferenceEquals(p, c); depth++) { at = p.Local.Apply(at); c = p; }
        return at;
    }

    private static PlacementTransform At(DoorMove move, float share) => new(move.Offset * share,
        move.Turns == 0 ? Quaternion.Identity : Quaternion.CreateFromAxisAngle(move.Axis, move.Turns * MathF.Tau * share), Vector3.One);

    // A bone through an animation of the first bank that has it, closed to open.
    private PlacementTransform[]? BonePath(string[] banks, string animation, string bone)
    {
        foreach (var bank in banks)
            if (_doorAnimations.GetOrAdd((bank, animation), key => new(() => ReadBonePaths(key.Bank, key.Animation))).Value is { } bones)
                return bones.GetValueOrDefault(bone);
        return null;
    }

    private Dictionary<string, PlacementTransform[]>? ReadBonePaths(string bank, string animation)
    {
        if (EntryOrNull(WolvenKit.Common.FNV1A.FNV1A64HashAlgorithm.HashString(bank)) is null) return null;
        if (!GameAnimations.Animations(this, bank).Any(e => e.Name == animation)) return null;
        var source = GameAnimations.Read(this, bank, animation);
        var clip = source.Clips[0];
        var frames = Enumerable.Range(0, DoorSteps + 1).Select(i => source.Skeleton.World(clip.Local(source.Skeleton, (int)MathF.Round((clip.Frames - 1) * (float)i / DoorSteps)))).ToArray();
        var bones = new Dictionary<string, PlacementTransform[]>(StringComparer.Ordinal);
        for (int b = 0; b < source.Skeleton.Bones.Length; b++)
        {
            int bone = b;
            bones.TryAdd(source.Skeleton.Bones[b].Name, [.. frames.Select(f => PlacementTransform.FromViewMatrix(f[bone]))]);
        }
        return bones;
    }

    // The movements of a transform animator, by name.
    private static Dictionary<string, DoorMove> DoorMoves(gameTransformAnimatorComponent animator)
    {
        var moves = new Dictionary<string, DoorMove>(StringComparer.Ordinal);
        foreach (var definition in animator.Animations ?? [])
            foreach (var item in definition?.Timeline?.Items ?? [])
            {
                DoorMove? move = item?.Impl?.Chunk switch
                {
                    gameTransformAnimation_Move { TargetPositionEvaluator.Chunk: gameTransformAnimation_Position_LocalPosition to } => new(new(to.Position.X, to.Position.Y, to.Position.Z), default, 0),
                    gameTransformAnimation_Move { TargetPositionEvaluator.Chunk: gameTransformAnimation_Position_InitialPosition to } => new(new(to.Offset.X, to.Offset.Y, to.Offset.Z), default, 0),
                    gameTransformAnimation_RotateOnAxis turn => new(default,
                        turn.Axis.ToString() switch { "X" => Vector3.UnitX, "Y" => Vector3.UnitY, _ => Vector3.UnitZ }, turn.ReverseDirection ? -turn.NumberOfFullRotations : turn.NumberOfFullRotations),
                    _ => null
                };
                if (move is { } found) { moves.TryAdd(definition!.Name.ToString() ?? "", found); break; }
            }
        return moves;
    }
}
