// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;

namespace NCWE.Core;

// The game's walls, floors and ceilings that rooms can be drawn with, by look: a style is one look in all
// the sizes it comes in. The sizes are measured on the meshes (Data/build-pieces.tsv), not read from the
// names, which are often wrong. Lengths in metres.
public static class BuildCatalog
{
    public enum Kind { Wall, Floor, Ceiling }

    // Width: how thick a wall is, how deep a tile. Height: from the foot of a wall to its top; 0 for tiles.
    public sealed record Piece(Kind Kind, string Path, float Length, float Width, float Height);

    public sealed record Style(Kind Kind, string Key, string Name, ImmutableArray<Piece> Pieces, bool Outside, bool Windows)
    {
        public IReadOnlyList<float> Lengths => [.. Pieces.Select(p => p.Length).Distinct().Order()];
        public IReadOnlyList<float> Heights => [.. Pieces.Select(p => MathF.Round(p.Height, 1)).Distinct().Order()];
        // The piece that shows the style: three metres long when there is one, of a room's height.
        public Piece Shown => Pieces.OrderBy(p => MathF.Abs(p.Length - 3) + MathF.Abs(p.Width - (Kind == Kind.Wall ? p.Width : 3)) + (Kind == Kind.Wall ? MathF.Abs(p.Height - 4) : 0)).First();
    }

    private const RegexOptions Loose = RegexOptions.IgnoreCase | RegexOptions.Compiled;
    public static readonly Regex WallName = new(@"^(?<kit>.*?)_?wall(?<rest>_.*)?$", Loose);
    public static readonly Regex HeightToken = new(@"_h(\d+)(?=_|$)", Loose);
    public static readonly Regex LengthToken = new(@"_l(\d+)(?=_|$)", Loose);
    private static readonly Regex WidthToken = new(@"_w(\d+)(?=_|$)", Loose);
    // Not a straight run of wall: turned pieces, corners, trims, what hangs on walls.
    public static readonly Regex NotRun = new(@"corner|_a\d+(_|$)|_c\d+(_|$)|floor|ceiling|light|pipe|cable|trim|skirting|ledge|lamp|decal|wallpaper|shelf|_dmg", Loose);
    // Walls and tiles, but not what a whole room is made of.
    private static readonly Regex Special = new(@"door|stairs|addon|protector|deco|duct|pillar|frame|hatch|beam|vent|fountain|slope|transition|ending|entrance|gate|_left|_right|_side|_end(_|$)|hole|destroyed|destructible|cubicle|_vert(_|$)|kiosk|shuttle|parallax|broken|stripe", Loose);
    private static readonly Regex NotTile = new(@"corner|wall|light|pipe|cable|trim|lamp|decal|stair|_a\d\d|_c\d", Loose);

    // Runs of wall whose file is not called a wall.
    private static readonly Regex OtherWall = new(@"(^|_)(facade|partition)(_|$)", Loose);

    // A mesh (its box in game axes) as a piece rooms can be drawn with, or null.
    public static Piece? Measure(string path, Vector3 min, Vector3 max)
    {
        string name = NameOnly(path); var size = max - min;
        if (Special.IsMatch(name)) return null;
        bool ceiling = name.Contains("ceiling", StringComparison.OrdinalIgnoreCase), tile = ceiling || name.Contains("floor", StringComparison.OrdinalIgnoreCase);
        // Kits give the length after an l; others after a w; the rest do not say it.
        var token = LengthToken.Match(name) is { Success: true } l ? l : WidthToken.Match(name);
        float said = token.Success ? int.Parse(token.Groups[1].Value, CultureInfo.InvariantCulture) / 100f : 0;
        if (!tile && (WallName.IsMatch(name) || OtherWall.IsMatch(name)) && !NotRun.IsMatch(name))
        {
            float length = said > 0 ? said : MathF.Round(size.X * 2) / 2;
            if (length < .5f || MathF.Abs(size.X - length) > (said > 0 ? .15f : .06f) || size.Y > .8f || size.X < size.Y || max.Z is < 1.8f or > 15 || MathF.Abs(min.Z) > .3f || !Starts(min.X, length)) return null;
            return new(Kind.Wall, path, length, size.Y, max.Z);
        }
        if (!tile || NotTile.IsMatch(name)) return null;
        // Whole metres, flat, and lying where a tile of the game lies: a floor under its origin, a ceiling over it.
        if (Whole(size) is not var (length2, width) || size.Z > .35f) return null;
        if (!Starts(min.X, length2) || !Starts(min.Y, width) || (ceiling ? min.Z is < -.1f or > .1f : max.Z is < -.05f or > .12f)) return null;
        return new(ceiling ? Kind.Ceiling : Kind.Floor, path, length2, width, 0);
    }

    private static (float Length, float Width)? Whole(Vector3 size)
    {
        float length = MathF.Round(size.X), width = MathF.Round(size.Y);
        return length is >= 1 and <= 12 && width is >= 1 and <= 12 && MathF.Abs(size.X - length) <= .1f && MathF.Abs(size.Y - width) <= .1f ? (length, width) : null;
    }

    // A mesh the user says is a wall, a floor or a ceiling: null when rooms cannot be drawn with it (a
    // wall that does not run along its X from the ground up, a tile that is not whole metres).
    public static Piece? FromBox(Kind kind, string path, Vector3 min, Vector3 max)
    {
        var size = max - min;
        if (kind == Kind.Wall) return size.X < .25f || size.X < size.Y || size.Y > 1.2f || max.Z < .5f || MathF.Abs(min.Z) > .3f ? null : new(kind, path, size.X, size.Y, max.Z);
        return Whole(size) is var (length, width) && size.Z <= .6f ? new(kind, path, length, width, 0) : null;
    }

    private static bool Starts(float min, float length) => MathF.Min(MathF.Abs(min), MathF.Min(MathF.Abs(min + length), MathF.Abs(min + length / 2))) < .12f;

    // Pieces of one look, whatever their size, in one folder.
    public static IReadOnlyList<Style> Group(IEnumerable<Piece> pieces)
    {
        var styles = new List<Style>();
        foreach (var set in pieces.GroupBy(p => (p.Kind, Key: KeyOf(p.Path)), p => p))
        {
            // A room of any size needs a small tile (RoomPlan.Fill); walls of three metres and less.
            var all = set.OrderBy(p => p.Length).ThenBy(p => p.Width).ThenBy(p => p.Height).ThenBy(p => p.Path, StringComparer.Ordinal).ToImmutableArray();
            if (set.Key.Kind == Kind.Wall ? all[0].Length > 3 : all.Min(p => p.Length * p.Width) > RoomPlan.LargestCut) continue;
            string path = all[0].Path, name = NameOnly(path);
            bool inside = path.Contains(@"\int\", StringComparison.OrdinalIgnoreCase) || path.Contains("interior", StringComparison.OrdinalIgnoreCase) || Regex.IsMatch(name, @"(^|_)int_|drywall|room", RegexOptions.IgnoreCase);
            styles.Add(new(set.Key.Kind, set.Key.Key, Title(name), all, !inside, name.Contains("window", StringComparison.OrdinalIgnoreCase)));
        }
        // Two looks whose names read the same are told apart by a number.
        foreach (var same in styles.GroupBy(s => (s.Kind, s.Name.ToLowerInvariant())).Where(g => g.Count() > 1).ToArray())
            foreach (var (style, i) in same.OrderBy(s => s.Key, StringComparer.Ordinal).Select((s, i) => (s, i)).Skip(1)) styles[styles.IndexOf(style)] = style with { Name = $"{style.Name} {i + 1}" };
        // Those that come in most sizes first: they fit most rooms.
        return [.. styles.OrderBy(s => s.Kind).ThenByDescending(s => Math.Min(s.Lengths.Count, 4)).ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.Key, StringComparer.Ordinal)];
    }

    public static string KeyOf(string path) => WidthToken.Replace(HeightToken.Replace(LengthToken.Replace(path[..^Path.GetExtension(path).Length], "_l#"), "_h#"), "").ToLowerInvariant();

    private static readonly Dictionary<string, string> Fashions = new(StringComparer.OrdinalIgnoreCase) { ["ent"] = "Entropism", ["kts"] = "Kitsch", ["nkt"] = "Neokitsch", ["mlt"] = "Neomilitarism" };
    // The game's shorthand.
    private static readonly Dictionary<string, string> Words = new(StringComparer.OrdinalIgnoreCase)
    {
        ["jp"] = "Japanese", ["jpn"] = "Japantown", ["kab"] = "Kabuki", ["lch"] = "Little China", ["nhr"] = "Northside", ["cha"] = "Charter Hill", ["arr"] = "Arroyo", ["rcr"] = "Rancho Coronado",
        ["gf"] = "ground", ["mf"] = "middle", ["tf"] = "top", ["uf"] = "upper", ["int"] = "", ["ext"] = "", ["wall"] = "", ["floor"] = "", ["ceiling"] = "", ["dst"] = "", ["base"] = "",
        ["bls"] = "Badlands", ["wat"] = "Watson", ["wbr"] = "Westbrook", ["std"] = "Santo Domingo", ["pac"] = "Pacifica", ["hey"] = "Heywood", ["cct"] = "City Center", ["mb"] = "megabuilding", ["ind"] = "industrial"
    };

    // `int_ent_industrial_a_wall_gf_h400_l300_a` reads "Industrial A ground A (Entropism)".
    public static string Title(string name)
    {
        name = WidthToken.Replace(HeightToken.Replace(LengthToken.Replace(name, ""), ""), "");
        var parts = name.Split('_', StringSplitOptions.RemoveEmptyEntries); string? fashion = parts.Select(Fashions.GetValueOrDefault).FirstOrDefault(f => f is not null);
        var words = parts.Where(w => !Fashions.ContainsKey(w)).Select(w => Words.TryGetValue(w, out var known) ? known : w.Length <= 2 ? w.ToUpperInvariant() : w).Where(w => w.Length > 0);
        string title = string.Join(' ', words);
        return title.Length == 0 ? name : char.ToUpperInvariant(title[0]) + title[1..] + (fashion is null ? "" : $" ({fashion})");
    }

    private static string NameOnly(string path)
    {
        int slash = path.LastIndexOf('\\'), dot = path.LastIndexOf('.');
        return dot > slash ? path[(slash + 1)..dot] : path[(slash + 1)..];
    }

    // --- The game's -----------------------------------------------------------------------------------

    private static readonly Lazy<(IReadOnlyList<Style> Styles, Dictionary<string, (Style Style, Piece Piece)> ByPath)> s_game = new(() =>
    {
        using var stream = typeof(BuildCatalog).Assembly.GetManifestResourceStream("NCWE.Core.Data.build-pieces.tsv") ?? throw new InvalidOperationException("The table of building pieces is missing.");
        using var reader = new StreamReader(stream);
        var pieces = new List<Piece>();
        while (reader.ReadLine() is { } line) if (Read(line) is { } piece) pieces.Add(piece);
        var styles = Group(pieces); var byPath = new Dictionary<string, (Style, Piece)>(StringComparer.OrdinalIgnoreCase);
        foreach (var style in styles) foreach (var piece in style.Pieces) byPath[piece.Path] = (style, piece);
        return (styles, byPath);
    });

    public static IReadOnlyList<Style> Styles => s_game.Value.Styles;
    // The game's look a mesh belongs to, or the user's own piece.
    public static (Style Style, Piece Piece)? Of(string path) => s_game.Value.ByPath.TryGetValue(path, out var found) ? found : s_own.TryGetValue(path, out var own) ? (own, own.Pieces[0]) : null;

    // --- The user's own ------------------------------------------------------------------------------

    private static Dictionary<string, Style> s_own = new(StringComparer.OrdinalIgnoreCase);
    // Pieces the user keeps that rooms can be drawn with, each a look of one size.
    public static void SetOwn(IEnumerable<(Piece Piece, string Name)> pieces)
    {
        var own = new Dictionary<string, Style>(StringComparer.OrdinalIgnoreCase);
        foreach (var (piece, name) in pieces) own.TryAdd(piece.Path, new(piece.Kind, piece.Path.ToLowerInvariant(), name, [piece], false, false));
        s_own = own;
    }

    // How long a straight run of wall is, in centimetres: as its name says, or from the catalog; null: not one.
    public static int? RunLength(string path)
    {
        string name = NameOnly(path);
        if (WallName.IsMatch(name) && !NotRun.IsMatch(name) && LengthToken.Match(name) is { Success: true } token) return int.Parse(token.Groups[1].Value, CultureInfo.InvariantCulture);
        return Of(path) is { Piece: { Kind: Kind.Wall } wall } ? (int)MathF.Round(wall.Length * 100) : null;
    }

    // Called a wall of some kind, whether it is a straight run or not.
    public static bool NamedWall(string path) => NameOnly(path) is var name && (WallName.IsMatch(name) || OtherWall.IsMatch(name));

    // --- Other parts of a building -------------------------------------------------------------------

    // What is placed piece by piece, by what its file is called.
    public enum Part { Door, Window, Stairs, Column, Railing, Roof, Trim }

    // The first that fits: a railing of a stair is a railing, a window in a roof a window.
    private static readonly (Part Part, Regex Name)[] Parts =
    [
        (Part.Railing, new(@"railing|handrail|banister|balustrade|(^|_)fences?(_|$)|barrier|parapet", Loose)),
        (Part.Stairs, new(@"stair|(^|_)steps?(_|$)|ladder|(^|_)ramp(_|$)", Loose)),
        (Part.Window, new(@"window|skylight", Loose)),
        (Part.Door, new(@"door|(^|_)gate(_|$)|hatch", Loose)),
        (Part.Column, new(@"pillar|column", Loose)),
        (Part.Trim, new(@"(^|_)trims?(_|$)|skirting|(^|_)ledge|cornice|(^|_)beam|moulding|molding", Loose)),
        (Part.Roof, new(@"roof|awning|canopy", Loose))
    ];
    // Stand-ins drawn from afar, and pieces baked for one place.
    private static readonly Regex NotPart = new(@"proxy|shadow|occlu|collision|_lod|\d{7,}", Loose);

    // Pieces of a piece: corners, ends, halves, what is left after it breaks.
    private static readonly Regex Fragment = new(@"corner|_end(_|$)|ending|_left|_right|_middle|_mid(_|$)|_side|_top|_bottom|addon|filler|_dst|destr|broken|_c\d|_a\d\d|_[lr](_|$)|module|_det(_|$)|bracket|support", Loose);
    public static bool IsFragment(string path) => Fragment.IsMatch(NameOnly(path));

    public static Part? PartOf(string path)
    {
        if (!path.Contains(@"\architecture\", StringComparison.OrdinalIgnoreCase) && !path.Contains(@"\fences\", StringComparison.OrdinalIgnoreCase)) return null;
        string name = NameOnly(path);
        if (NotPart.IsMatch(name) || path.Contains(@"\_temp\", StringComparison.OrdinalIgnoreCase)) return null;
        foreach (var (part, words) in Parts) if (words.IsMatch(name)) return part;
        return path.Contains(@"\fences\", StringComparison.OrdinalIgnoreCase) ? Part.Railing : null;
    }

    // The flights of stairs that go up, by how much (metres), measured on the meshes (StairFit): the other
    // pieces named after stairs are landings, edges and sides.
    private static readonly Lazy<Dictionary<string, float>> Rises = new(() =>
    {
        using var stream = typeof(BuildCatalog).Assembly.GetManifestResourceStream("NCWE.Core.Data.stairs.tsv") ?? throw new InvalidOperationException("The table of stairs is missing.");
        using var reader = new StreamReader(stream); var rises = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        while (reader.ReadLine() is { } line) if (line.Split('\t') is [var path, var rise]) rises[path] = float.Parse(rise, CultureInfo.InvariantCulture);
        return rises;
    });
    public static float? RiseOf(string path) => Rises.Value.TryGetValue(path, out float rise) ? rise : null;

    // Its title with the size its name gives: "Kabuki building D window (3 × 4 m)".
    public static string TitleOf(string path)
    {
        string name = NameOnly(path); static float Metres(Match m) => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) / 100f;
        var across = LengthToken.Match(name) is { Success: true } l ? l : WidthToken.Match(name); var up = HeightToken.Match(name);
        string size = string.Join(" × ", new[] { across, up }.Where(m => m.Success).Select(m => Metres(m).ToString("0.##", CultureInfo.CurrentCulture)));
        return Title(name) + (size.Length == 0 ? "" : $" · {size} m");
    }

    public static string Write(Piece p) => string.Create(CultureInfo.InvariantCulture, $"{p.Kind}\t{p.Path}\t{p.Length:0.##}\t{p.Width:0.##}\t{p.Height:0.##}");
    public static Piece? Read(string line)
    {
        var cells = line.Split('\t');
        return cells.Length != 5 || !Enum.TryParse<Kind>(cells[0], out var kind) ? null
            : new(kind, cells[1], float.Parse(cells[2], CultureInfo.InvariantCulture), float.Parse(cells[3], CultureInfo.InvariantCulture), float.Parse(cells[4], CultureInfo.InvariantCulture));
    }
}
