// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using System.Numerics;

namespace NCWE.Core;

public enum LetterTextAlignment { Left, Center, Right }
public sealed record LetterGlyph(MeshReference Mesh, Bounds3 Bounds);
public sealed record LetterTextOptions(string Text)
{
    public float Height { get; init; } = 1;
    public float Spacing { get; init; } = .1f; // in multiples of the cap height
    public float LineSpacing { get; init; } = 1.4f;
    public LetterTextAlignment Alignment { get; init; }
    public string Appearance { get; init; } = "default";
    public LetterTextOptions Validated()
    {
        if (string.IsNullOrWhiteSpace(Text) || Text.Length > 512) throw new InvalidDataException("Enter 1 to 512 characters for the 3D text.");
        if (!float.IsFinite(Height) || Height < .01f || Height > 100 || !float.IsFinite(Spacing) || Spacing < 0 || Spacing > 5
            || !float.IsFinite(LineSpacing) || LineSpacing < 1 || LineSpacing > 10 || !Enum.IsDefined(Alignment))
            throw new InvalidDataException("Invalid text height, spacing or alignment.");
        var text = Text.Replace("\r\n", "\n").Replace('\r', '\n').ToUpperInvariant();
        var missing = text.Where(c => !char.IsWhiteSpace(c) && AssetPath(c) is null).Distinct().ToArray();
        if (missing.Length > 0) throw new InvalidDataException("Unsupported letters: " + string.Join(" ", missing));
        return this with { Text = text };
    }
    public static string? AssetPath(char c)
    {
        c = char.ToUpperInvariant(c);
        string? suffix = c switch { >= 'A' and <= 'Z' => char.ToLowerInvariant(c).ToString(), >= '0' and <= '9' => c + "a", '-' => "dash", '_' => "underscore", '/' => "slash", _ => null };
        return suffix is null ? null : @"base\environment\decoration\advertising\signage\konpeki_plaza_facade_logo\konpeki_letters_" + suffix + ".mesh";
    }
}

public static class LetterText
{
    // Glyph bounds use the renderer's X-right/Y-up space. All letters retain one
    // common scale and baseline; narrow letters advance by their actual width.
    // Konpeki glyphs face +Y, with their readable horizontal axis along -X.
    // Turn each glyph around Z so the assembled line reads along +X, facing -Y.
    public static ImmutableArray<AuthoredPlacement> Layout(LetterTextOptions options, IReadOnlyDictionary<char, LetterGlyph> glyphs, PlacementTransform origin)
    {
        options = options.Validated(); origin = origin.Validated();
        if (!glyphs.TryGetValue('A', out var reference) || reference.Bounds.Size.Y <= 1e-6f) throw new InvalidDataException("The Konpeki alphabet is not available in the game archives.");
        float scale = options.Height / reference.Bounds.Size.Y;
        var result = ImmutableArray.CreateBuilder<AuthoredPlacement>();
        int lineNumber = 0;
        foreach (var line in options.Text.Split('\n'))
        {
            var letters = new List<(char Character, LetterGlyph Glyph, Vector3 Offset)>();
            float cursor = 0;
            foreach (char c in line)
            {
                if (char.IsWhiteSpace(c)) { cursor += options.Height * (c == '\t' ? 2 : .5f); continue; }
                if (!glyphs.TryGetValue(c, out var glyph)) throw new InvalidDataException("Missing game letter: " + c);
                var b = glyph.Bounds;
                if (!float.IsFinite(b.Size.X) || b.Size.X <= 0 || !float.IsFinite(b.Min.X)) throw new InvalidDataException("Invalid letter bounds: " + c);
                float lift = c == '-' ? options.Height * .45f : 0;
                letters.Add((c, glyph, new(cursor + b.Max.X * scale, -b.Center.Z * scale, -lineNumber * options.Height * options.LineSpacing + lift)));
                cursor += b.Size.X * scale + options.Spacing * options.Height;
            }
            float width = MathF.Max(0, cursor - (letters.Count > 0 && line.Length > 0 && !char.IsWhiteSpace(line[^1]) ? options.Spacing * options.Height : 0));
            float align = options.Alignment switch { LetterTextAlignment.Center => -width / 2, LetterTextAlignment.Right => -width, _ => 0 };
            foreach (var (c, glyph, at) in letters)
            {
                var offset = at + new Vector3(align, 0, 0);
                var transform = new PlacementTransform(origin.Position + Vector3.Transform(offset * origin.Scale, origin.Rotation), Quaternion.Normalize(origin.Rotation * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI)), origin.Scale * scale);
                result.Add(new AuthoredPlacement(EditorDocument.NewObjectId(), c.ToString(), glyph.Mesh with { Appearance = options.Appearance }, transform));
            }
            lineNumber++;
        }
        return result.ToImmutable();
    }
}
