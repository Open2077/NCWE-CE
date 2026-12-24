// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using System.Numerics;

namespace NCWE.Core;

// A line on the floor that parts two rooms where no wall stands (two corridors that meet). It is of the
// editor alone: nothing of it goes to the game. A and B: on the plan; Level: the height of the floor.
public sealed record RoomDivider(string Id, Vector2 A, Vector2 B, float Level)
{
    public static string NewId() => "d:" + Guid.NewGuid().ToString("N");

    public RoomDivider Validated()
    {
        if (!Id.StartsWith("d:", StringComparison.Ordinal) || Id.Length < 4) throw new InvalidDataException("A room divider needs a d: identity.");
        if (!float.IsFinite(A.X + A.Y + B.X + B.Y + Level)) throw new InvalidDataException("Room divider values must be finite.");
        if (Vector2.Distance(A, B) is < .1f or > 200) throw new InvalidDataException("A room divider is 0.1 to 200 m long.");
        return this;
    }

    // Not written when there is nothing in it.
    internal static ImmutableDictionary<string, T>? OrNone<T>(ImmutableDictionary<string, T> entries) => entries.IsEmpty ? null : entries;
}

public sealed partial class EditorDocument
{
    public ImmutableDictionary<string, RoomDivider> RoomDividers => Project.Changes.RoomDividers ?? ImmutableDictionary<string, RoomDivider>.Empty;

    public string AddRoomDivider(RoomDivider divider, string name = "Part a room")
    {
        var validated = divider.Validated();
        if (RoomDividers.ContainsKey(validated.Id)) throw new InvalidOperationException("A room divider with this identity already exists.");
        Execute(name, Project.Changes with { RoomDividers = RoomDividers.Add(validated.Id, validated) }, placeNew: false);
        return validated.Id;
    }

    public void RemoveRoomDividers(IEnumerable<string> ids, string name = "Join rooms")
    {
        var left = RoomDividers.RemoveRange(ids);
        if (left == RoomDividers) return;
        Execute(name, Project.Changes with { RoomDividers = RoomDivider.OrNone(left) }, placeNew: false);
    }

    private static void ValidateRoomDividers(ProjectData project)
    {
        foreach (var (id, divider) in project.Changes.RoomDividers ?? ImmutableDictionary<string, RoomDivider>.Empty)
        {
            if (divider is null || id != divider.Id) throw new InvalidDataException("A room divider has an invalid identity.");
            _ = divider.Validated();
        }
    }
}
