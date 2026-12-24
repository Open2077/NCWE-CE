// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using NCWE.Core;
using NCWE.Studio.Session;

namespace NCWE.Studio;

// The user's own building catalog: pieces taken from the map (or from the game's catalog), each under a
// category: one of the catalog's, or one the user made. Kept on this computer, for every project.
internal sealed class BuildShelf
{
    // Box: the mesh's own, game axes (min x, y, z, max x, y, z); what tells whether rooms can be drawn with it.
    public sealed record Entry(string Path, string Look, string Category, string Name)
    {
        public float[]? Box { get; init; }
        [JsonIgnore] public bool IsEntity => Path.EndsWith(".ent", StringComparison.OrdinalIgnoreCase);
        [JsonIgnore] public BuildCatalog.Piece? Drawn => Box is { Length: 6 } b && Enum.TryParse<BuildCatalog.Kind>(Category, out var kind) ? BuildCatalog.FromBox(kind, Path, new(b[0], b[1], b[2]), new(b[3], b[4], b[5])) : null;
    }

    public List<Entry> Pieces { get; set; } = [];
    // The user's categories, in the order they were made.
    public List<string> Categories { get; set; } = [];

    // The catalog's own categories, by the key kept in the file.
    public static readonly string[] Known = ["Wall", "Floor", "Ceiling", .. Enum.GetNames<BuildCatalog.Part>()];
    public const int LongestName = 60;

    private static string FilePath => Path.Combine(StudioSettings.StateDirectory, "building-catalog.json");
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static BuildShelf Load()
    {
        BuildShelf shelf = new();
        try { if (File.Exists(FilePath)) shelf = JsonSerializer.Deserialize<BuildShelf>(File.ReadAllText(FilePath), Options) ?? shelf; }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // A file that cannot be read is kept aside, not written over.
            try { File.Copy(FilePath, FilePath + ".unreadable", true); } catch (Exception copy) when (copy is IOException or UnauthorizedAccessException) { }
        }
        shelf.Pieces.RemoveAll(p => p is null || string.IsNullOrEmpty(p.Path) || string.IsNullOrEmpty(p.Category) || p.Name is null || p.Look is null);
        foreach (var made in shelf.Pieces.Select(p => p.Category).Where(c => !Known.Contains(c) && !shelf.Categories.Contains(c)).Distinct().ToArray()) shelf.Categories.Add(made);
        shelf.Publish();
        return shelf;
    }

    // Rooms can be drawn with the walls and tiles in it.
    private void Publish() => BuildCatalog.SetOwn(Pieces.Select(p => (Piece: p.Drawn, p.Name)).Where(p => p.Piece is not null).Select(p => (p.Piece!, p.Name)));

    private void Save()
    {
        Publish();
        Directory.CreateDirectory(StudioSettings.StateDirectory);
        var temporary = FilePath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(this, Options));
        File.Move(temporary, FilePath, true);
    }

    private static bool Same(Entry a, Entry b) => a.Category == b.Category && a.Look == b.Look && string.Equals(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);

    // How many were not there yet.
    public int Add(IEnumerable<Entry> entries)
    {
        int added = 0;
        foreach (var entry in entries)
        {
            if (!Known.Contains(entry.Category) && !Categories.Contains(entry.Category)) Categories.Add(entry.Category);
            if (Pieces.Any(p => Same(p, entry))) continue;
            Pieces.Add(entry); added++;
        }
        Save();
        return added;
    }

    public void Remove(Entry entry) { Pieces.RemoveAll(p => Same(p, entry)); Save(); }
    public void Replace(Entry entry, Entry by)
    {
        int at = Pieces.FindIndex(p => Same(p, entry)); if (at < 0) return;
        Pieces[at] = by;
        // Moved to a category that already had it.
        for (int i = Pieces.Count - 1; i >= 0; i--) if (i != at && Same(Pieces[i], by)) Pieces.RemoveAt(i);
        if (!Known.Contains(by.Category) && !Categories.Contains(by.Category)) Categories.Add(by.Category);
        Save();
    }
    // Its pieces go with it.
    public void RemoveCategory(string name) { if (Categories.Remove(name)) { Pieces.RemoveAll(p => p.Category == name); Save(); } }

    // A category by the name typed: one of the catalog's, one of the user's whatever the capitals, or a new one.
    public string? CategoryNamed(string text)
    {
        text = text.Trim(); if (text.Length is 0 or > LongestName) return null;
        return Known.FirstOrDefault(k => k.Equals(text, StringComparison.OrdinalIgnoreCase)) ?? Categories.FirstOrDefault(c => c.Equals(text, StringComparison.OrdinalIgnoreCase)) ?? text;
    }
}
