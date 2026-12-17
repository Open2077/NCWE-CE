// SPDX-License-Identifier: GPL-3.0-only
namespace NCWE.Core.Fx;

// The user's effects made in the VFX workspace: one folder per effect (vfx.json, thumbnail.png),
// shared by every project of this user, like the decal bank.
public sealed class VfxLibrary
{
    private readonly object _gate = new();
    private Dictionary<string, VfxAsset>? _items;

    public VfxLibrary(string directory) { Directory = directory; System.IO.Directory.CreateDirectory(directory); }

    public string Directory { get; }
    public long Revision { get; private set; }
    public event Action? Changed;

    public string Folder(string id) => Path.Combine(Directory, id);
    public string ThumbnailPath(string id) => Path.Combine(Folder(id), "thumbnail.png");
    private string FilePath(string id) => Path.Combine(Folder(id), "vfx.json");

    private Dictionary<string, VfxAsset> Items()
    {
        lock (_gate)
        {
            if (_items is not null) return _items;
            var items = new Dictionary<string, VfxAsset>(StringComparer.OrdinalIgnoreCase);
            foreach (var folder in System.IO.Directory.EnumerateDirectories(Directory))
            {
                string id = Path.GetFileName(folder);
                if (!CustomMeshPaths.IsValidId(id) || !File.Exists(FilePath(id))) continue;
                try
                {
                    var asset = VfxAsset.FromJson(File.ReadAllText(FilePath(id)));
                    asset.Id = id;
                    items[id] = asset;
                }
                catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or UnauthorizedAccessException or InvalidDataException) { }
            }
            return _items = items;
        }
    }

    // Copies: what the caller edits is never the library's own until saved.
    public IReadOnlyList<VfxAsset> List() { lock (_gate) return Items().Values.OrderByDescending(a => a.Modified).Select(a => a.Clone()).ToList(); }
    public VfxAsset? Get(string id) { lock (_gate) return Items().TryGetValue(id, out var a) ? a.Clone() : null; }
    public bool Contains(string id) { lock (_gate) return Items().ContainsKey(id); }
    // By id, or by name when no id matches (MCP calls name effects as users see them).
    public VfxAsset? Find(string idOrName)
    {
        lock (_gate)
        {
            var items = Items();
            if (items.TryGetValue(idOrName, out var a)) return a.Clone();
            return items.Values.FirstOrDefault(x => x.Name.Equals(idOrName.Trim(), StringComparison.OrdinalIgnoreCase))?.Clone();
        }
    }

    // Saves the effect (a new one gets an id from its name); returns the saved copy.
    public VfxAsset Save(VfxAsset asset, byte[]? thumbnailPng = null)
    {
        var saved = asset.Clone();
        lock (_gate)
        {
            var items = Items();
            if (saved.Id.Length == 0 || !CustomMeshPaths.IsValidId(saved.Id))
            {
                string id = CustomMeshPaths.NewId(saved.Name, "vfx");
                for (int n = 2; items.ContainsKey(id) || System.IO.Directory.Exists(Folder(id)); n++) id = CustomMeshPaths.NewId(saved.Name + " " + n, "vfx");
                saved.Id = id; saved.Created = DateTimeOffset.UtcNow;
            }
            saved.Modified = DateTimeOffset.UtcNow;
            saved.Validated();
            System.IO.Directory.CreateDirectory(Folder(saved.Id));
            string path = FilePath(saved.Id);
            File.WriteAllText(path + ".tmp", saved.ToJson());
            File.Move(path + ".tmp", path, true);
            if (thumbnailPng is { Length: > 0 }) File.WriteAllBytes(ThumbnailPath(saved.Id), thumbnailPng);
            items[saved.Id] = saved.Clone();
        }
        Touched();
        return saved;
    }

    public void SaveThumbnail(string id, byte[] png)
    {
        if (!Contains(id) || png.Length == 0) return;
        File.WriteAllBytes(ThumbnailPath(id), png);
        Touched();
    }

    public VfxAsset Rename(string id, string name)
    {
        var asset = Get(id) ?? throw new InvalidOperationException("This effect is no longer in your library.");
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("An effect needs a name.");
        asset.Name = name.Trim();
        return Save(asset);
    }

    public VfxAsset Duplicate(string id)
    {
        var asset = Get(id) ?? throw new InvalidOperationException("This effect is no longer in your library.");
        asset.Id = ""; asset.Name += " copy";
        var copy = Save(asset);
        if (File.Exists(ThumbnailPath(id))) File.Copy(ThumbnailPath(id), ThumbnailPath(copy.Id), true);
        return copy;
    }

    public void Delete(string id)
    {
        lock (_gate)
        {
            if (!Items().Remove(id)) throw new InvalidOperationException("This effect is no longer in your library.");
            try { System.IO.Directory.Delete(Folder(id), true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        Touched();
    }

    private void Touched() { Revision++; Changed?.Invoke(); }

    // --- Pictures --------------------------------------------------------------------------------------

    // Images the effects use (PNG), shared by every effect: _textures\<name>.png, named in a
    // renderer as VfxPaths.Texture(name).
    public string TexturesFolder => Path.Combine(Directory, "_textures");
    public string TextureFile(string name) => Path.Combine(TexturesFolder, name + ".png");

    // The PNG of a picture an effect names (by its depot path's hash), or null.
    public string? TextureFileByHash(ulong hash)
    {
        lock (_gate)
        {
            if (_textureHashes is null)
            {
                _textureHashes = [];
                if (System.IO.Directory.Exists(TexturesFolder))
                    foreach (var file in System.IO.Directory.EnumerateFiles(TexturesFolder, "*.png"))
                        _textureHashes[CustomMeshInfo.Fnv1a64(VfxPaths.Texture(Path.GetFileNameWithoutExtension(file).ToLowerInvariant()))] = file;
            }
            return _textureHashes.GetValueOrDefault(hash);
        }
    }
    private Dictionary<ulong, string>? _textureHashes;

    public IReadOnlyList<string> Textures() =>
        System.IO.Directory.Exists(TexturesFolder) ? System.IO.Directory.EnumerateFiles(TexturesFolder, "*.png").Select(f => Path.GetFileNameWithoutExtension(f).ToLowerInvariant()).Order().ToList() : [];

    // Stores a PNG under a name (made a valid id); returns the depot path effects name it by.
    public string SaveTexture(string name, byte[] png)
    {
        string id = TextureId(name);
        System.IO.Directory.CreateDirectory(TexturesFolder);
        File.WriteAllBytes(TextureFile(id), png);
        lock (_gate) _textureHashes = null;
        Touched();
        return VfxPaths.Texture(id);
    }

    public static string TextureId(string name)
    {
        var id = new System.Text.StringBuilder();
        foreach (char c in name.ToLowerInvariant()) { if (c is >= 'a' and <= 'z' or >= '0' and <= '9') id.Append(c); else if (id.Length > 0 && id[^1] != '_') id.Append('_'); if (id.Length >= 64) break; }
        string s = id.ToString().Trim('_');
        return s.Length == 0 ? "texture" : s;
    }

    // --- Packages ---------------------------------------------------------------------------------------

    // A folder of effects made elsewhere (an importer of another engine's effects): <name>.vfx.json
    // files (VfxAsset) whose renderers name pictures of the folder ("textures/fire.png"), and those
    // PNGs. The pictures are stored (prefixed by the package's name), the effects saved; returns them.
    public IReadOnlyList<VfxAsset> ImportPackage(string path, string? prefix = null)
    {
        string folder = File.Exists(path) ? Path.GetDirectoryName(Path.GetFullPath(path))! : Path.GetFullPath(path);
        var files = File.Exists(path) ? [Path.GetFullPath(path)] : System.IO.Directory.EnumerateFiles(folder, "*.vfx.json", SearchOption.AllDirectories).Order().ToArray();
        if (files.Length == 0) throw new FileNotFoundException("No .vfx.json effect in " + path);
        prefix = TextureId(prefix ?? Path.GetFileName(folder.TrimEnd('\\', '/')));
        var stored = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var saved = new List<VfxAsset>();
        foreach (var file in files)
        {
            var asset = VfxAsset.FromJson(File.ReadAllText(file));
            asset.Id = "";
            foreach (var e in asset.Emitters)
                foreach (var (slot, value) in e.Renderer.Textures.ToList())
                {
                    if (!value.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) continue;
                    string source = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, value.Replace('\\', '/')));
                    if (!stored.TryGetValue(source, out var depot))
                    {
                        if (!File.Exists(source)) { e.Renderer.Textures.Remove(slot); continue; }
                        depot = stored[source] = SaveTexture(prefix + "_" + Path.GetFileNameWithoutExtension(source), File.ReadAllBytes(source));
                    }
                    e.Renderer.Textures[slot] = depot;
                }
            saved.Add(Save(asset));
        }
        return saved;
    }
}
