// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NCWE.Core.MeshEditing;

// The UV editor's operations. Its tools (unwrap, projections, packing, moves, welds...) compute
// new UVs from the mesh as it stands and store the result, not the tool: replaying the same list
// gives the same UVs whatever later versions of the tools would compute.

// New UVs of faces' corners: three per face, in the order of Faces. Written on one line each
// (faces as numbers, UVs as u, v pairs): an 80,000-face edit indented one value per line made
// projects of a hundred megabytes. Projects written before read as they were.
public readonly record struct UvFaceCorners(int Part,
    [property: JsonConverter(typeof(CompactInts))] ImmutableArray<int> Faces,
    [property: JsonConverter(typeof(CompactUvs))] ImmutableArray<Vector2> Uvs);

// Gives faces' corners their UVs. A vertex whose corners end up with different UVs (a new seam in
// UV space, or faces of the vertex left out of the operation) is split: each UV gets its own copy
// of the vertex (every other attribute kept), so faces keep their indices.
public sealed record UvCornersOp(ImmutableArray<UvFaceCorners> Parts, int Channel = 0, string Label = "") : MeshEditOp
{
    public override string Describe() => Label.Length > 0 ? Label : $"Edit the UVs of {Parts.Sum(p => p.Faces.IsDefault ? 0 : p.Faces.Length)} faces";

    // Two edits of the same channel in a row as one: every corner either gives, the later winning
    // (the UVs replayed are the same; a mesh moved ten times keeps one edit, not ten).
    public static UvCornersOp Merge(UvCornersOp first, UvCornersOp then)
    {
        var byPart = new SortedDictionary<int, SortedDictionary<int, (Vector2, Vector2, Vector2)>>();
        foreach (var op in new[] { first, then })
            foreach (var part in op.Parts.IsDefault ? [] : op.Parts)
            {
                if (part.Faces.IsDefault || part.Uvs.IsDefault || part.Uvs.Length < part.Faces.Length * 3) continue;
                if (!byPart.TryGetValue(part.Part, out var faces)) byPart[part.Part] = faces = [];
                for (int i = 0; i < part.Faces.Length; i++) faces[part.Faces[i]] = (part.Uvs[i * 3], part.Uvs[i * 3 + 1], part.Uvs[i * 3 + 2]);
            }
        return new UvCornersOp([.. byPart.Select(p => new UvFaceCorners(p.Key, [.. p.Value.Keys], [.. p.Value.Values.SelectMany(t => new[] { t.Item1, t.Item2, t.Item3 })]))],
            then.Channel, then.Label);
    }
}

// [1, 2, 3] on one line.
internal sealed class CompactInts : JsonConverter<ImmutableArray<int>>
{
    public override ImmutableArray<int> Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return default;
        if (reader.TokenType != JsonTokenType.StartArray) throw new JsonException("A list of numbers was expected.");
        var items = ImmutableArray.CreateBuilder<int>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray) items.Add(reader.GetInt32());
        return items.ToImmutable();
    }

    public override void Write(Utf8JsonWriter writer, ImmutableArray<int> value, JsonSerializerOptions options)
    {
        if (value.IsDefault) { writer.WriteNullValue(); return; }
        var text = new StringBuilder(value.Length * 6 + 2).Append('[');
        for (int i = 0; i < value.Length; i++) { if (i > 0) text.Append(','); text.Append(value[i].ToString(CultureInfo.InvariantCulture)); }
        writer.WriteRawValue(text.Append(']').ToString(), skipInputValidation: true);
    }
}

// [u0, v0, u1, v1, ...] on one line; reads that or the objects ({"X": u, "Y": v}) older projects hold.
internal sealed class CompactUvs : JsonConverter<ImmutableArray<Vector2>>
{
    public override ImmutableArray<Vector2> Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return default;
        if (reader.TokenType != JsonTokenType.StartArray) throw new JsonException("A list of UVs was expected.");
        var items = ImmutableArray.CreateBuilder<Vector2>();
        float? pending = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType == JsonTokenType.Number)
            {
                float value = reader.GetSingle();
                if (pending is { } u) { items.Add(new(u, value)); pending = null; } else pending = value;
                continue;
            }
            if (reader.TokenType != JsonTokenType.StartObject) throw new JsonException("A UV was expected.");
            float x = 0, y = 0;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                string? name = reader.GetString(); reader.Read();
                if (string.Equals(name, "X", StringComparison.OrdinalIgnoreCase)) x = reader.GetSingle();
                else if (string.Equals(name, "Y", StringComparison.OrdinalIgnoreCase)) y = reader.GetSingle();
                else reader.Skip();
            }
            items.Add(new(x, y));
        }
        if (pending is not null) throw new JsonException("UVs come in u, v pairs.");
        return items.ToImmutable();
    }

    public override void Write(Utf8JsonWriter writer, ImmutableArray<Vector2> value, JsonSerializerOptions options)
    {
        if (value.IsDefault) { writer.WriteNullValue(); return; }
        var text = new StringBuilder(value.Length * 20 + 2).Append('[');
        for (int i = 0; i < value.Length; i++)
        {
            if (i > 0) text.Append(',');
            text.Append(value[i].X.ToString("R", CultureInfo.InvariantCulture)).Append(',').Append(value[i].Y.ToString("R", CultureInfo.InvariantCulture));
        }
        writer.WriteRawValue(text.Append(']').ToString(), skipInputValidation: true);
    }
}

// An edge, by the mesh-space positions of its two ends.
public readonly record struct UvSeam(Vector3 A, Vector3 B);

// Marks edges as seams (Unwrap cuts the surface there), or clears them.
public sealed record UvSeamsOp(ImmutableArray<UvSeam> Edges, bool Clear = false) : MeshEditOp
{
    public override string Describe() => Clear ? $"Clear {Edges.Length} seams" : $"Mark {Edges.Length} seams";
}

// Pins UV vertices, by the mesh-space position of their vertex (Unwrap keeps the UVs of pinned
// corners where they are), or unpins them.
public sealed record UvPinsOp(ImmutableArray<Vector3> Positions, bool Clear = false) : MeshEditOp
{
    public override string Describe() => Clear ? $"Unpin {Positions.Length} UVs" : $"Pin {Positions.Length} UVs";
}
