// SPDX-License-Identifier: GPL-3.0-only
using System.Text.Json;
using System.Text.Json.Serialization;
using NCWE.Core.Animation.Locomotion;

namespace NCWE.Core.Animation;

// Where an animation comes from: a file the user imported (copied into the library), one of the
// game's animations, or nothing (a new animation built from key poses on the rest pose).
[JsonConverter(typeof(JsonStringEnumConverter<AnimSourceKind>))]
public enum AnimSourceKind { File, Game, Empty }

// One animation of the user's library: its source, how its bones map onto the game rig, what is
// done to it and the key poses on top. The source file is never changed; everything is rebuilt
// from this record.
public sealed record AnimAsset
{
    public const int CurrentVersion = 1;
    public string Id { get; set; } = "";
    public string Name { get; init; } = "New animation";
    public int Version { get; init; } = CurrentVersion;
    public DateTimeOffset Created { get; set; }
    public DateTimeOffset Modified { get; set; }
    public AnimSourceKind Kind { get; init; } = AnimSourceKind.Empty;
    // File: the copy's name in the asset's folder, and which clip of it.
    public string SourceFile { get; init; } = "";
    public string SourceClip { get; init; } = "";
    // Game: the .anims and the animation's name in it.
    public string GameResource { get; init; } = "";
    public string GameAnimation { get; init; } = "";
    // Empty: its length.
    public float EmptyDuration { get; init; } = 2;
    // Game joint → source bone ("" = not driven). Null: the automatic mapping.
    public Dictionary<string, string>? Mapping { get; init; }
    public AnimSettings Settings { get; init; } = new();
    public AnimKey[] Keys { get; init; } = [];
    public string Notes { get; init; } = "";

    public static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, IncludeFields = true, Converters = { new JsonStringEnumConverter() } };
    public string ToJson() => JsonSerializer.Serialize(this, Json);
    public static AnimAsset FromJson(string json) => (JsonSerializer.Deserialize<AnimAsset>(json, Json) ?? throw new InvalidDataException("Empty animation.")).Validated();
    public AnimAsset Copy() => FromJson(ToJson()) with { Id = Id, Created = Created, Modified = Modified };

    public AnimAsset Validated()
    {
        if (Version > CurrentVersion) throw new InvalidDataException("This animation was made by a newer NCWE.");
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 120) throw new InvalidDataException("An animation's name must have 1 to 120 characters.");
        if (Kind == AnimSourceKind.File && (SourceFile.Length == 0 || Path.GetFileName(SourceFile) != SourceFile)) throw new InvalidDataException("The animation's source file is missing.");
        if (Kind == AnimSourceKind.Game && (GameResource.Length == 0 || GameAnimation.Length == 0)) throw new InvalidDataException("The animation's game source is missing.");
        if (Kind == AnimSourceKind.Empty && (!float.IsFinite(EmptyDuration) || EmptyDuration is < .05f or > 600)) throw new InvalidDataException("A new animation lasts 0.05 to 600 seconds.");
        Settings.Validated();
        if (Keys.Length > 20000 || Keys.Any(k => k is null || !float.IsFinite(k.Time + k.Rotation.X + k.Rotation.Y + k.Rotation.Z + k.Move.X + k.Move.Y + k.Move.Z) || k.Time < 0 || string.IsNullOrWhiteSpace(k.Bone)))
            throw new InvalidDataException("A key pose is not valid.");
        return this;
    }

    // The name a clip gets in the game and in Open77 (letters, digits, underscores).
    // Open77 identifiers start with a letter or an underscore.
    public string ClipId
    {
        get
        {
            string id = CustomMeshPaths.IsValidId(Id) ? Id : CustomMeshPaths.NewId(Name, "anim");
            return char.IsAsciiLetter(id[0]) || id[0] == '_' ? id : "a_" + id;
        }
    }
}

// Where a package goes in Open77 and how it was last exported: the folder it is written to (an
// Open77 server's resources folder, for instance), whether saving one of its animations exports
// it again, whether an example gameplay resource is written beside it, and what was exported
// (Stamp: the graph and its animations then; equal to the package's Stamp now = up to date).
public sealed record Open77Target
{
    public string ExportFolder { get; init; } = "";
    public bool AutoExport { get; init; }
    public bool WriteExample { get; init; } = true;
    public DateTimeOffset? LastExport { get; init; }
    public string LastStamp { get; init; } = "";
    public string LastResourceDirectory { get; init; } = "";
    public string LastRevision { get; init; } = "";
}

// A package of the library, as Open77 loads it: an Open77 locomotion graph whose clips are the
// library's animations (a clip's Animation is an animation's id). A clip package is a graph with
// one native state and no transition (the game keeps moving the body; scripts play the clips);
// a locomotion style has its own states.
public sealed record LocomotionStyle
{
    public string Id { get; set; } = "";
    public DateTimeOffset Modified { get; set; }
    public LocomotionGraph Graph { get; init; } = LocomotionGraph.Starter();
    public Open77Target Open77 { get; init; } = new();
    public string Name => Graph.Name;
    [JsonIgnore] public bool IsClipPackage => Graph.Transitions.Length == 0 && Graph.States.Length == 1 && Graph.States[0].Motion.Type == "native";
    // The resource Open77 knows it by.
    [JsonIgnore] public string ResourceName => "open77_locomotion_" + Graph.Id;

    // What an export depends on: the graph and when each of its animations last changed.
    public string Stamp(Func<string, AnimAsset?> animation)
    {
        var text = new System.Text.StringBuilder(Graph.ToJson());
        foreach (var c in Graph.Clips) text.Append('|').Append(c.Animation).Append('@').Append(animation(c.Animation)?.Modified.ToUnixTimeMilliseconds() ?? 0);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text.ToString())))[..16];
    }

    public string ToJson() => JsonSerializer.Serialize(this, AnimAsset.Json);
    public static LocomotionStyle FromJson(string json) => JsonSerializer.Deserialize<LocomotionStyle>(json, AnimAsset.Json) ?? throw new InvalidDataException("Empty locomotion style.");
    public LocomotionStyle Copy() => FromJson(ToJson()) with { Id = Id, Modified = Modified };
}

// The user's animations and locomotion styles, shared by every project, as the VFX library is:
// <dir>\<id>\anim.json (+ the source file, thumbnail.png), styles in <dir>\_styles\<id>.json.
public sealed class AnimLibrary
{
    private readonly object _gate = new();
    private Dictionary<string, AnimAsset>? _items;
    private Dictionary<string, LocomotionStyle>? _styles;

    public AnimLibrary(string directory) { Directory = directory; System.IO.Directory.CreateDirectory(directory); }

    public string Directory { get; }
    public long Revision { get; private set; }
    public event Action? Changed;

    public string Folder(string id) => Path.Combine(Directory, id);
    public string ThumbnailPath(string id) => Path.Combine(Folder(id), "thumbnail.png");
    private string FilePath(string id) => Path.Combine(Folder(id), "anim.json");
    private string StylesFolder => Path.Combine(Directory, "_styles");
    public string SourcePath(AnimAsset asset) => Path.Combine(Folder(asset.Id), asset.SourceFile);

    private Dictionary<string, AnimAsset> Items()
    {
        lock (_gate)
        {
            if (_items is not null) return _items;
            var items = new Dictionary<string, AnimAsset>(StringComparer.OrdinalIgnoreCase);
            foreach (var folder in System.IO.Directory.EnumerateDirectories(Directory))
            {
                string id = Path.GetFileName(folder);
                if (!CustomMeshPaths.IsValidId(id) || !File.Exists(FilePath(id))) continue;
                try { var a = AnimAsset.FromJson(File.ReadAllText(FilePath(id))); a.Id = id; items[id] = a; }
                catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or InvalidDataException) { }
            }
            return _items = items;
        }
    }

    public IReadOnlyList<AnimAsset> List() { lock (_gate) return [.. Items().Values.OrderByDescending(a => a.Modified).Select(a => a.Copy())]; }
    public AnimAsset? Get(string id) { lock (_gate) return Items().TryGetValue(id, out var a) ? a.Copy() : null; }
    public bool Contains(string id) { lock (_gate) return Items().ContainsKey(id); }
    public AnimAsset? Find(string idOrName)
    {
        lock (_gate)
        {
            var items = Items();
            if (items.TryGetValue(idOrName, out var a)) return a.Copy();
            return items.Values.FirstOrDefault(x => x.Name.Equals(idOrName.Trim(), StringComparison.OrdinalIgnoreCase))?.Copy();
        }
    }

    // Brings a file into the library: a new animation (one per clip asked) whose source is a
    // copy of the file (and, for a .gltf, its buffers beside it).
    public AnimAsset Import(string file, string clip, string? name = null)
    {
        if (!File.Exists(file)) throw new FileNotFoundException("The animation file is missing.", file);
        var asset = Save(new AnimAsset { Name = name ?? Path.GetFileNameWithoutExtension(file) + (clip.Length > 0 ? " " + clip : ""), Kind = AnimSourceKind.File, SourceFile = "source" + Path.GetExtension(file).ToLowerInvariant(), SourceClip = clip }, copyFrom: file);
        return asset;
    }

    // Saves the animation (a new one gets an id from its name); returns the saved copy.
    public AnimAsset Save(AnimAsset asset, byte[]? thumbnailPng = null, string? copyFrom = null)
    {
        var saved = asset.Copy();
        lock (_gate)
        {
            var items = Items();
            if (saved.Id.Length == 0 || !CustomMeshPaths.IsValidId(saved.Id))
            {
                string id = CustomMeshPaths.NewId(saved.Name, "anim");
                for (int n = 2; items.ContainsKey(id) || System.IO.Directory.Exists(Folder(id)); n++) id = CustomMeshPaths.NewId(saved.Name + " " + n, "anim");
                saved.Id = id; saved.Created = DateTimeOffset.UtcNow;
            }
            saved.Modified = DateTimeOffset.UtcNow;
            saved.Validated();
            System.IO.Directory.CreateDirectory(Folder(saved.Id));
            if (copyFrom is not null)
            {
                File.Copy(copyFrom, SourcePath(saved), true);
                // A .gltf names its buffers and pictures: they come along (same folder, relative uris).
                if (copyFrom.EndsWith(".gltf", StringComparison.OrdinalIgnoreCase)) CopyGltfFiles(copyFrom, Folder(saved.Id));
            }
            string path = FilePath(saved.Id);
            File.WriteAllText(path + ".tmp", saved.ToJson());
            File.Move(path + ".tmp", path, true);
            if (thumbnailPng is { Length: > 0 }) File.WriteAllBytes(ThumbnailPath(saved.Id), thumbnailPng);
            items[saved.Id] = saved.Copy();
        }
        Touched();
        return saved;
    }

    private static void CopyGltfFiles(string gltf, string folder)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(gltf));
            var dir = Path.GetDirectoryName(Path.GetFullPath(gltf))!;
            foreach (var list in new[] { "buffers", "images" })
                if (doc.RootElement.TryGetProperty(list, out var items))
                    foreach (var item in items.EnumerateArray())
                        if (item.TryGetProperty("uri", out var uri) && uri.GetString() is { } u && !u.StartsWith("data:", StringComparison.Ordinal))
                        {
                            var rel = Uri.UnescapeDataString(u);
                            var from = Path.GetFullPath(Path.Combine(dir, rel));
                            var to = Path.GetFullPath(Path.Combine(folder, rel));
                            if (!from.StartsWith(dir, StringComparison.OrdinalIgnoreCase) || !to.StartsWith(Path.GetFullPath(folder), StringComparison.OrdinalIgnoreCase) || !File.Exists(from)) continue;
                            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                            File.Copy(from, to, true);
                        }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or UriFormatException) { }
    }

    public AnimAsset? Rename(string id, string name)
    {
        var a = Get(id);
        return a is null ? null : Save(a with { Name = name });
    }

    public AnimAsset? Duplicate(string id)
    {
        lock (_gate)
        {
            var a = Get(id); if (a is null) return null;
            var copy = a with { Name = a.Name + " copy" }; copy.Id = "";
            var saved = Save(copy, File.Exists(ThumbnailPath(id)) ? File.ReadAllBytes(ThumbnailPath(id)) : null, a.Kind == AnimSourceKind.File && File.Exists(SourcePath(a)) ? SourcePath(a) : null);
            return saved;
        }
    }

    public bool Delete(string id)
    {
        lock (_gate)
        {
            if (!Items().Remove(id)) return false;
            try { System.IO.Directory.Delete(Folder(id), true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        Touched();
        return true;
    }

    // --- Locomotion styles -------------------------------------------------------------------------

    private Dictionary<string, LocomotionStyle> Styles()
    {
        lock (_gate)
        {
            if (_styles is not null) return _styles;
            var styles = new Dictionary<string, LocomotionStyle>(StringComparer.OrdinalIgnoreCase);
            if (System.IO.Directory.Exists(StylesFolder))
                foreach (var file in System.IO.Directory.EnumerateFiles(StylesFolder, "*.json"))
                {
                    string id = Path.GetFileNameWithoutExtension(file);
                    if (!CustomMeshPaths.IsValidId(id)) continue;
                    try { var s = LocomotionStyle.FromJson(File.ReadAllText(file)); s.Id = id; styles[id] = s; }
                    catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or InvalidDataException) { }
                }
            return _styles = styles;
        }
    }

    public IReadOnlyList<LocomotionStyle> ListStyles() { lock (_gate) return [.. Styles().Values.OrderByDescending(s => s.Modified).Select(s => s.Copy())]; }
    public LocomotionStyle? GetStyle(string id) { lock (_gate) return Styles().TryGetValue(id, out var s) ? s.Copy() : Styles().Values.FirstOrDefault(x => x.Name.Equals(id, StringComparison.OrdinalIgnoreCase))?.Copy(); }

    public LocomotionStyle SaveStyle(LocomotionStyle style)
    {
        var saved = style.Copy();
        lock (_gate)
        {
            var styles = Styles();
            if (saved.Id.Length == 0 || !CustomMeshPaths.IsValidId(saved.Id))
            {
                string id = CustomMeshPaths.NewId(saved.Graph.Name, "style");
                for (int n = 2; styles.ContainsKey(id); n++) id = CustomMeshPaths.NewId(saved.Graph.Name + " " + n, "style");
                saved.Id = id;
            }
            saved.Modified = DateTimeOffset.UtcNow;
            System.IO.Directory.CreateDirectory(StylesFolder);
            string path = Path.Combine(StylesFolder, saved.Id + ".json");
            File.WriteAllText(path + ".tmp", saved.ToJson());
            File.Move(path + ".tmp", path, true);
            styles[saved.Id] = saved.Copy();
        }
        Touched();
        return saved;
    }

    public bool DeleteStyle(string id)
    {
        lock (_gate)
        {
            if (!Styles().Remove(id)) return false;
            try { File.Delete(Path.Combine(StylesFolder, id + ".json")); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        Touched();
        return true;
    }

    private void Touched() { lock (_gate) Revision++; Changed?.Invoke(); }
}
