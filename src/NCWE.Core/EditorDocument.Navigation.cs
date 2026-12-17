// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using NCWE.Core.Navigation;

namespace NCWE.Core;

// Navigation: the zones are the project's edits (each change one undo step); the tiles are what
// follows from them, worked out by the editor and set here without a step of their own. After an
// undo or a redo a tile may no longer follow its zones: its Source says so and the editor works
// it out again.
public sealed partial class EditorDocument
{
    public ImmutableDictionary<string, NavZone> NavZones => Project.Changes.NavZones ?? ImmutableDictionary<string, NavZone>.Empty;
    public ImmutableDictionary<string, NavTileData> NavTiles => Project.Changes.NavTiles ?? ImmutableDictionary<string, NavTileData>.Empty;

    public string AddNavZone(NavZone zone, string name = "Add navigation zone")
    {
        var validated = zone.Validated();
        if (NavZones.ContainsKey(validated.Id)) throw new InvalidOperationException("A navigation zone with this identity already exists.");
        Execute(name, Project.Changes with { NavZones = NavZones.Add(validated.Id, validated) }, placeNew: false);
        return validated.Id;
    }

    // Several zones as one undo step.
    public IReadOnlyList<string> AddNavZones(IEnumerable<NavZone> zones, string name = "Add navigation zones")
    {
        var next = NavZones; var ids = new List<string>();
        foreach (var zone in zones)
        {
            var validated = zone.Validated();
            if (next.ContainsKey(validated.Id)) throw new InvalidOperationException("A navigation zone with this identity already exists.");
            next = next.Add(validated.Id, validated); ids.Add(validated.Id);
        }
        if (ids.Count > 0) Execute(name, Project.Changes with { NavZones = next }, placeNew: false);
        return ids;
    }

    public void UpdateNavZone(NavZone zone, string name = "Edit navigation zone")
    {
        var validated = zone.Validated();
        if (!NavZones.TryGetValue(validated.Id, out var existing)) throw new InvalidOperationException("The navigation zone no longer exists.");
        if (existing == validated) return;
        Execute(name, Project.Changes with { NavZones = NavZones.SetItem(validated.Id, validated) }, placeNew: false);
    }

    public void RemoveNavZones(IEnumerable<string> ids, string name = "Delete navigation zone")
    {
        var zones = NavZones.RemoveRange(ids);
        if (zones == NavZones) return;
        Execute(name, Project.Changes with { NavZones = zones }, placeNew: false);
    }

    // Tiles worked out for the zones as they are (null: back to the game's tile).
    public void SetNavTiles(IReadOnlyDictionary<string, NavTileData?> tiles)
    {
        RefuseWhenReadOnly();
        var next = NavTiles;
        foreach (var (key, data) in tiles)
        {
            _ = NavTileKey.Parse(key);
            next = data is null ? next.Remove(key) : next.SetItem(key, data);
        }
        if (next == NavTiles) return;
        var previous = Project;
        Project = Project with { Changes = Project.Changes with { NavTiles = next } };
        Revision++;
        Edited?.Invoke(previous, Project, "Navigation");
    }

    private static void ValidateNavigation(ProjectData project)
    {
        foreach (var (id, zone) in project.Changes.NavZones ?? ImmutableDictionary<string, NavZone>.Empty)
        {
            if (zone is null || id != zone.Id) throw new InvalidDataException("A navigation zone has an invalid identity.");
            _ = zone.Validated();
        }
        foreach (var (key, tile) in project.Changes.NavTiles ?? ImmutableDictionary<string, NavTileData>.Empty)
        {
            if (tile?.Data is not { Length: > 0 } || tile.Source is null) throw new InvalidDataException("A navigation tile has no data.");
            NavTileKey place;
            NavTile read;
            try { place = NavTileKey.Parse(key); read = tile.Read(); }
            catch (Exception ex) when (ex is FormatException or InvalidDataException or EndOfStreamException) { throw new InvalidDataException("A navigation tile's data is unreadable: " + ex.Message, ex); }
            if (read.X != place.X || read.Y != place.Y || read.Agent != place.Agent) throw new InvalidDataException("A navigation tile's data belongs to another tile.");
        }
    }
}
