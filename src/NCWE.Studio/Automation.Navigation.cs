// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using System.Text.Json;
using NCWE.Core.Navigation;
using NCWE.Studio.Session;

namespace NCWE.Studio;

// api.nav.*: the navigation mesh and its zones for agents and tests (game space: X east, Y north,
// Z up; a zone is a box given by its centre, its full size and its turn about the vertical).
internal sealed partial class Automation
{
    private static NavAgent AgentOf(JsonElement c, NavAgent fallback) => Str(c, "agent")?.ToLowerInvariant() switch
    {
        null => fallback, "people" or "human" => NavAgent.Human, "vehicles" or "vehicle" => NavAgent.Vehicle,
        var other => throw new ArgumentException($"agent: people or vehicles, not {other}")
    };

    private static NavZoneKind ZoneKindOf(string kind) => kind.ToLowerInvariant() switch
    {
        "rebuild" => NavZoneKind.Rebuild, "block" => NavZoneKind.Block, "walkable" => NavZoneKind.Walkable, "area" or "kind" => NavZoneKind.Area,
        _ => throw new ArgumentException("kind: rebuild, block, walkable or area")
    };

    private static NavArea AreaOf(string area) => area.ToLowerInvariant() switch
    {
        "regular" => NavArea.Regular, "road" => NavArea.Road, "pavement" => NavArea.Pavement, "terrain" => NavArea.Terrain, "stairs" => NavArea.Stairs,
        "crouch" or "crouchable" => NavArea.Crouchable, "drones" => NavArea.Drones,
        _ => throw new ArgumentException("area: regular, road, pavement, terrain, stairs, crouch or drones")
    };

    private static NavAgents AgentsOf(string agents) => agents.ToLowerInvariant() switch
    {
        "both" or "all" => NavAgents.Both, "people" or "human" => NavAgents.Human, "vehicles" or "vehicle" => NavAgents.Vehicle,
        _ => throw new ArgumentException("agents: both, people or vehicles")
    };

    private static object ZoneJson(NavZone z) => new
    {
        id = z.Id, name = z.Name, kind = z.Kind.ToString().ToLowerInvariant(), position = A(z.Position), size = A(z.Size), yaw = R(z.Yaw),
        area = z.Kind is NavZoneKind.Walkable or NavZoneKind.Area ? z.Area.ToString().ToLowerInvariant() : null,
        agents = z.Agents == NavAgents.Both ? "both" : z.Agents == NavAgents.Vehicle ? "vehicles" : "people"
    };

    private static NavZone WithArguments(NavZone zone, JsonElement c)
    {
        if (Str(c, "kind") is { } kind) zone = zone with { Kind = ZoneKindOf(kind) };
        if (OptV3(c, "position") is { } position) zone = zone with { Position = position };
        if (OptV3(c, "size") is { } size) zone = zone with { Size = size };
        if (OptFloat(c, "yaw") is { } yaw) zone = zone with { Yaw = yaw };
        if (Str(c, "area") is { } area) zone = zone with { Area = AreaOf(area) };
        if (Str(c, "agents") is { } agents) zone = zone with { Agents = AgentsOf(agents) };
        if (Str(c, "name") is { Length: > 0 } name) zone = zone with { Name = name };
        return zone;
    }

    private static object TileJson(NavTileKey key, NavTile tile, bool changed)
    {
        float area = 0; int open = 0;
        var areas = new SortedDictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < tile.GroundCount; i++)
        {
            var p = tile.Polys[i];
            Vector3 a = tile.Vertices[p.A], b = tile.Vertices[p.B], c = tile.Vertices[p.C];
            area += MathF.Abs((b.X - a.X) * (c.Y - a.Y) - (c.X - a.X) * (b.Y - a.Y)) / 2;
            string name = p.Area.ToString().ToLowerInvariant();
            areas[name] = areas.GetValueOrDefault(name) + 1;
            for (int corner = 0; corner < 3; corner++) if (p.Neighbour(corner) == 0) open++;
        }
        var bytes = tile.Write();
        return new
        {
            key = key.ToString(), tile = new[] { key.X, key.Y }, slot = key.Slot, changed, triangles = tile.GroundCount, vertices = tile.Vertices.Length, links = tile.Links.Length,
            walkable_area = R(area), outline_edges = open, areas, bytes = bytes.Length, hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))[..16],
            lowest = tile.Vertices.Length > 0 ? R(tile.Vertices.Min(v => v.Z)) : (float?)null, highest = tile.Vertices.Length > 0 ? R(tile.Vertices.Max(v => v.Z)) : (float?)null
        };
    }

    private async Task<object> NavigationOp(StudioSession s, string op, JsonElement c)
    {
        if (s.Index is null) throw new InvalidOperationException("Open the game first.");
        switch (op)
        {
            case "api.nav.status":
            {
                var (tiles, triangles, changed) = s.NavigationStats;
                return new
                {
                    ok = true, layer = s.Layer.ToString(), shown = s.ShowNavigation || s.Layer == StudioSession.EditLayer.Navigation, agent = s.NavigationAgent == NavAgent.Vehicle ? "vehicles" : "people",
                    range = R(s.NavigationRange), triangle_edges = s.ShowNavigationTriangles, drawn = new { tiles, triangles, changed, lines = s.NavigationLinesDrawn }, reading = s.NavigationLoading, busy = s.NavigationBusy,
                    waiting = s.NavigationWaiting, settled = s.NavigationSettled, error = s.NavigationError, zones = s.Document.NavZones.Count, changed_tiles = s.Document.NavTiles.Keys.Order(StringComparer.Ordinal).ToArray(),
                    selected = s.SelectedNavZoneId
                };
            }
            case "api.nav.view":
                if (c.TryGetProperty("on", out var on)) _window.SetNavigationOverlay(on.GetBoolean());
                if (Str(c, "agent") is not null) s.NavigationAgent = AgentOf(c, s.NavigationAgent);
                if (OptFloat(c, "range") is { } range) s.NavigationRange = Math.Clamp(range, 20, 250);
                if (c.TryGetProperty("triangles", out var edges)) s.ShowNavigationTriangles = edges.GetBoolean();
                if (c.TryGetProperty("xray", out var xray)) s.NavigationXray = xray.GetBoolean();
                s.NavigationDisplayVersion++;
                return new { ok = true, shown = s.ShowNavigation || s.Layer == StudioSession.EditLayer.Navigation, agent = s.NavigationAgent == NavAgent.Vehicle ? "vehicles" : "people", range = R(s.NavigationRange) };
            case "api.nav.zones":
                return new { ok = true, zones = s.Document.NavZones.Values.OrderBy(z => z.Name, StringComparer.Ordinal).Select(ZoneJson).ToArray() };
            case "api.nav.add":
            {
                var kind = ZoneKindOf(Str(c, "kind") ?? throw new ArgumentException("kind: rebuild, block, walkable or area"));
                // "at": a point of the surface the zone is put on (its box reaches under it); else position and size.
                string? id;
                if (OptV3(c, "at") is { } at)
                {
                    // The box keeps its foot where the kind puts it (under the surface point) whatever height is given.
                    var made = s.NewNavZoneAt(kind, at);
                    float bottom = made.Bottom;
                    var changed = WithArguments(made, c) with { Position = made.Position };
                    id = s.AddNavZone(changed with { Position = changed.Position with { Z = bottom + MathF.Abs(changed.Size.Z) / 2 } });
                }
                else
                {
                    var zone = WithArguments(new NavZone(NavZone.NewId(), kind.ToString(), kind, OptV3(c, "position") ?? throw new ArgumentException("position or at: [x, y, z]"), OptV3(c, "size") ?? new(4, 4, 3), 0), c);
                    id = s.AddNavZone(zone);
                }
                if (id is null) throw new InvalidOperationException(s.Error);
                return new { ok = true, zone = ZoneJson(s.Document.NavZones[id]) };
            }
            case "api.nav.edit":
            {
                string id = Str(c, "id") ?? throw new ArgumentException("id");
                if (!s.Document.NavZones.TryGetValue(id, out var zone)) throw new ArgumentException($"Unknown navigation zone: {id}");
                if (!s.UpdateNavZone(WithArguments(zone, c))) throw new InvalidOperationException(s.Error);
                return new { ok = true, zone = ZoneJson(s.Document.NavZones[id]) };
            }
            case "api.nav.select":
                s.SelectNavZone(Str(c, "id"));
                return new { ok = true, selected = s.SelectedNavZoneId };
            case "api.nav.delete":
            {
                var ids = Ids(c, "ids").ToArray();
                return new { ok = true, deleted = s.DeleteNavZones(ids) ? ids.Length : 0 };
            }
            case "api.nav.rebuild":
                return new { ok = true, tiles = s.RebuildNavigation(Str(c, "id")) };
            case "api.nav.auto":
                return new { ok = true, added = s.AddNavZonesForChanges(), zones = s.Document.NavZones.Count };
            case "api.nav.wait":
            {
                // Until the tiles follow the zones (the game's blocks read, nothing left to work out).
                var limit = DateTime.UtcNow.AddSeconds(Math.Clamp(Float(c, "seconds", 120), 1, 900));
                int calm = 0;
                while (DateTime.UtcNow < limit && calm < 3) { calm = s.NavigationSettled ? calm + 1 : 0; await Task.Delay(120); }
                return new { ok = true, settled = s.NavigationSettled, error = s.NavigationError, changed_tiles = s.Document.NavTiles.Count };
            }
            case "api.nav.tiles":
            {
                // The tiles at a place (every one the game keeps there), as the project leaves them and as the game has them.
                var position = OptV3(c, "position") ?? throw new ArgumentException("position: [x, y, z]");
                var agent = AgentOf(c, s.NavigationAgent);
                var (x, y) = NavTile.At(position.X, position.Y);
                var tiles = await s.NavigationTilesAsync(agent, x, y);
                return new { ok = true, tile = new[] { x, y }, tiles = tiles.Select(t => new { now = TileJson(t.Key, t.Now, t.Changed), game = t.Game is null ? null : TileJson(t.Key, t.Game, false) }).ToArray() };
            }
            case "api.nav.outline":
            {
                // The edges nobody is across of (where the walkable ground ends) within a radius of a point.
                var position = OptV3(c, "position") ?? throw new ArgumentException("position: [x, y, z]");
                float radius = Float(c, "radius", 10);
                var agent = AgentOf(c, s.NavigationAgent);
                var (x0, y0) = NavTile.At(position.X - radius, position.Y - radius); var (x1, y1) = NavTile.At(position.X + radius, position.Y + radius);
                var open = new List<object>();
                for (int y = y0; y <= y1; y++)
                    for (int x = x0; x <= x1; x++)
                        foreach (var (_, tile, _, _) in await s.NavigationTilesAsync(agent, x, y))
                            for (int i = 0; i < tile.GroundCount; i++)
                                for (int corner = 0; corner < 3; corner++)
                                {
                                    if (tile.Polys[i].Neighbour(corner) != 0) continue;
                                    Vector3 a = tile.Vertices[tile.Polys[i].Vertex(corner)], b = tile.Vertices[tile.Polys[i].Vertex((corner + 1) % 3)];
                                    if (Vector2.Distance(new((a.X + b.X) / 2, (a.Y + b.Y) / 2), new(position.X, position.Y)) <= radius) open.Add(new { from = A(a), to = A(b) });
                                }
                return new { ok = true, edges = open };
            }
            case "api.nav.at":
            {
                // What is walkable under a point (a ray straight down from it, among the tiles drawn).
                var position = OptV3(c, "position") ?? throw new ArgumentException("position: [x, y, z]");
                if (s.NavigationHit(position, -Vector3.UnitZ) is not { } hit) return new { ok = true, walkable = false };
                return new { ok = true, walkable = true, point = A(hit.Point), area = hit.Area.ToString().ToLowerInvariant(), tile = new[] { hit.Key.X, hit.Key.Y }, changed = hit.Changed };
            }
            default: throw new ArgumentException("Unknown navigation operation: " + op);
        }
    }
}
