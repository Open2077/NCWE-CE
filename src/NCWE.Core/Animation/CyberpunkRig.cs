// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NCWE.Core.Animation;

// The animation studio works on the game's two player rigs: man_base and woman_base, 71 animated
// joints each. They are kept as WolvenKit exports them (glTF nodes, Y up, metres, local
// translation and rotation per node), which is also the space of the Studio's character preview
// (PuppetReader reads the same rigs through the same exporter), so a converted animation plays on
// the preview as it will in the game.
public enum AnimBody { Male, Female }

public sealed record RigBone(string Name, int Index, int Parent, Vector3 Translation, Quaternion Rotation);

// A position and a rotation: a bone's place in its parent or in the world.
public readonly record struct Pose(Vector3 Position, Quaternion Rotation)
{
    public static Pose Identity => new(Vector3.Zero, Quaternion.Identity);
    public Pose Compose(Pose local) => new(Position + Vector3.Transform(local.Position, Rotation), Quaternion.Normalize(Rotation * local.Rotation));
    public Vector3 InversePoint(Vector3 point) => Vector3.Transform(point - Position, Quaternion.Inverse(Rotation));
}

public sealed class CyberpunkRig
{
    public const int JointCount = 71;
    public AnimBody Body { get; }
    public string Id => Body == AnimBody.Female ? "woman_base" : "man_base";
    public string DepotPath => $@"base\characters\base_entities\{Id}\{Id}.rig";
    // The rig as glTF (nodes, scene, skin): the template the cooker writes animations into.
    public JsonObject Document { get; }
    public RigBone[] Bones { get; }
    // The animated joints (the skin's joint list), in the game's order.
    public int[] Joints { get; }
    public IReadOnlyDictionary<string, int> Names { get; }
    public int Hips => Names["Hips"];
    public int RootBone => Names["Root"];

    private static readonly CyberpunkRig?[] Cache = new CyberpunkRig?[2];

    public static CyberpunkRig Load(AnimBody body)
    {
        int slot = body == AnimBody.Female ? 1 : 0;
        if (Cache[slot] is { } known) return known;
        string id = body == AnimBody.Female ? "woman_base" : "man_base";
        using var stream = typeof(CyberpunkRig).Assembly.GetManifestResourceStream($"NCWE.Core.Animation.Rigs.{id}.rig.json")
            ?? throw new InvalidDataException("The game rig " + id + " is missing from NCWE.Core.");
        return Cache[slot] = new CyberpunkRig((JsonObject)JsonNode.Parse(stream)!, body);
    }

    public CyberpunkRig(JsonObject document, AnimBody body)
    {
        Body = body;
        Document = document;
        var nodes = document["nodes"]!.AsArray();
        var parents = Enumerable.Repeat(-1, nodes.Count).ToArray();
        for (int i = 0; i < nodes.Count; i++)
            foreach (var child in nodes[i]?["children"]?.AsArray() ?? []) parents[child!.GetValue<int>()] = i;
        static Vector3 V(JsonNode? n, Vector3 fallback) => n?.Deserialize<float[]>() is { Length: 3 } a ? new(a[0], a[1], a[2]) : fallback;
        static Quaternion Q(JsonNode? n) => n?.Deserialize<float[]>() is { Length: 4 } a ? Quaternion.Normalize(new(a[0], a[1], a[2], a[3])) : Quaternion.Identity;
        Bones = [.. nodes.Select((n, i) => new RigBone(n!["name"]?.GetValue<string>() ?? $"node{i}", i, parents[i], V(n["translation"], Vector3.Zero), Q(n["rotation"])))];
        for (int i = 0; i < Bones.Length; i++)
            if (Bones[i].Parent >= i) throw new InvalidDataException("The rig is not in parent-first order.");
        Joints = document["skins"]![0]!["joints"]!.Deserialize<int[]>()!;
        Names = Bones.ToDictionary(b => b.Name, b => b.Index, StringComparer.Ordinal);
        if (Joints.Length != JointCount) throw new InvalidDataException($"Expected the game's {JointCount}-joint {Id} rig.");
    }

    // Every bone's rest pose in the world, below a basis.
    public Pose[] Rest(Pose basis)
    {
        var result = new Pose[Bones.Length];
        foreach (var b in Bones) result[b.Index] = (b.Parent >= 0 ? result[b.Parent] : basis).Compose(new(b.Translation, b.Rotation));
        return result;
    }

    public bool IsJoint(int bone) => Array.IndexOf(Joints, bone) >= 0;
}
