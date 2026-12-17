// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using System.Runtime.CompilerServices;
using NCWE.Core;
using NCWE.Render;

namespace NCWE.Studio.Session;

// Gameplay zones (ElementKind.Zone, ZoneSettings): the places where the game changes what the
// player may do. The Zones layer draws the game's own (read from the sectors around the camera)
// and the project's, each by its outline and in its kind's colour; clicks pick them alone. A game
// zone is moved and deleted as a node; changing what it does turns it into a project zone that
// copies its node and replaces it (UpdateSelectedElement), as for the game's other elements.
internal sealed partial class StudioSession
{
    // Metres from the camera within which the Zones layer draws the zones.
    public float ZoneRange { get; set; } = 300;
    // The zones drawn outside their layer too (automation: view_settings).
    public bool ShowZones { get; set; }
    // Which of the game's zones the layer shows: those that restrict the player, the security
    // areas, and the rest (vehicles' and police's areas, interiors without rules, police-free areas).
    public bool ShowGameRuleZones { get; set; } = true;
    public bool ShowGameSecurityZones { get; set; } = true;
    public bool ShowGameOtherZones { get; set; }
    public static readonly Vector3 DefaultZoneSize = new(10, 10, 4);

    // A zone as the layer sees it: a project element or a game node, where it stands now.
    internal readonly record struct ZoneView(string Id, string Name, ZoneSettings Zone, PlacementTransform Transform, bool Game);

    public IEnumerable<AuthoredElement> ProjectZones { get { _ = ElementList; return _zoneList; } }
    private AuthoredElement[] _zoneList = [];

    // What a zone does to the player, beyond keeping time from being skipped (most of the game's interiors do only that).
    public static bool RestrictsPlayer(ZoneSettings z) => z.Kind == ZoneKind.Rules && (z.ForceWalk || z.Restrictions.Any(r => r != "GameplayRestriction.NoTimeSkip"));

    private bool GameZoneShown(ZoneSettings z) => z.Kind == ZoneKind.Security ? ShowGameSecurityZones : RestrictsPlayer(z) ? ShowGameRuleZones : ShowGameOtherZones;

    private bool ZonesShown => Layer == EditLayer.Zone || ShowZones;

    // Every zone the layer shows within reach of the camera: the project's, then the game's (not
    // deleted, not replaced), where their edits or the gizmo put them.
    internal List<ZoneView> ZonesInRange(bool filtered = true)
    {
        var list = new List<ZoneView>();
        var eye = Coordinates.ViewToGame(Camera.Eye); float range = ZoneRange;
        bool Near(ZoneSettings zone, PlacementTransform t)
        {
            // By its nearest point, roughly: the middle of the zone less half its span.
            var size = zone.Size(t.Scale);
            float reach = range + MathF.Max(size.X, size.Y) * .71f;
            return Vector3.DistanceSquared(Vector3.Transform(zone.Centre, t.GameMatrix), eye) <= reach * reach;
        }
        foreach (var element in ProjectZones)
        {
            if (element.Properties.Zone is not { } zone || !IsShown(element.Id)) continue;
            var t = _previews is not null && _previews.TryGetValue(element.Id, out var moved) ? moved : element.Transform;
            if (Near(zone, t)) list.Add(new(element.Id, element.Name, zone, t, false));
        }
        foreach (var entry in _sectorRender.Values)
            foreach (var m in entry.Markers)
            {
                if (m.Properties?.Zone is not { } zone || (filtered && !GameZoneShown(zone) && !_selectionSet.Contains(m.Id))) continue;
                if (_isolated is not null && !_isolated.Contains(m.Id)) continue;
                var t = _previews is not null && _previews.TryGetValue(m.Id, out var moved) ? moved
                    : new PlacementTransform(Coordinates.ViewToGame(m.Position), m.Rotation == default ? Quaternion.Identity : m.Rotation, m.Scale == default ? Vector3.One : m.Scale);
                // (A game zone's name is looked up where it is shown: ZoneName.)
                if (Near(zone, t)) list.Add(new(m.Id, "", zone, t, true));
            }
        return list;
    }

    // The name a zone is listed under.
    public string ZoneName(ZoneView view) => view.Game ? Document.TryGetObject(view.Id)?.Name ?? "" : view.Name;

    // A new zone standing on a point of the ground (game space): a box of the given size.
    public string? AddZoneAt(Vector3 point, ZoneSettings? settings = null, Vector3? size = null, string? name = null)
    {
        var zone = settings ?? new ZoneSettings { Restrictions = ["GameplayRestriction.NoCombat"] };
        string label = name ?? (zone.Kind == ZoneKind.Security ? Loc.T("Security area") : zone.Kind == ZoneKind.PoliceFree ? Loc.T("Police-free area") : Loc.T("Zone"));
        var element = new AuthoredElement(AuthoredElement.NewId(), UniqueName(label), new ElementProperties(ElementKind.Zone) { Zone = zone },
            PlacementTransform.Identity with { Position = point, Scale = zone.IsBox ? size ?? DefaultZoneSize : Vector3.One });
        string? id = null;
        if (Apply(() => id = Document.AddElement(element))) { Select(id, recordHistory: false); ElementVersion++; Status = Loc.F("{0} added: size it with the Scale tool (4), then choose what it does in the Inspector.", element.Name); }
        return id;
    }

    // A zone around what is selected: the box of the selected meshes, a little wider, upright.
    public string? AddZoneAroundSelection(ZoneSettings? settings = null)
    {
        var min = new Vector3(float.PositiveInfinity); var max = new Vector3(float.NegativeInfinity);
        foreach (var item in SelectedObjects())
        {
            if (item.Deleted || item.Mesh is null || !_assets.TryGetValue(MeshKeyFor(item.Id, item.Mesh), out var mesh)) continue;
            var model = item.Transform.ViewMatrix;
            for (int i = 0; i < 8; i++)
            {
                var corner = new Vector3((i & 1) == 0 ? mesh.Bounds.Min.X : mesh.Bounds.Max.X, (i & 2) == 0 ? mesh.Bounds.Min.Y : mesh.Bounds.Max.Y, (i & 4) == 0 ? mesh.Bounds.Min.Z : mesh.Bounds.Max.Z);
                var world = Coordinates.ViewToGame(Vector3.Transform(corner, model));
                min = Vector3.Min(min, world); max = Vector3.Max(max, world);
            }
        }
        if (!(max.X > min.X)) { Status = Loc.T("Select the walls or the floor of the place first: the zone takes their box."); return null; }
        const float margin = .3f;
        var size = Vector3.Max(max - min + new Vector3(margin * 2, margin * 2, margin), new Vector3(ZoneSettings.MinSize));
        return AddZoneAt(new((min.X + max.X) / 2, (min.Y + max.Y) / 2, min.Z - margin / 2), settings, size);
    }

    // The selected zone's outline replaced by the box that holds it (a project zone; a game zone becomes one).
    public bool MakeSelectedZoneBox()
    {
        if (Selected is not { ElementProperties.Zone: { } zone } selected || zone.IsBox) return false;
        var (boxed, transform) = zone.AsBox(selected.Transform);
        return SetSelectedZone(boxed, transform, Loc.T("Make the zone a box"));
    }

    // New settings (and a new placement) for the selected zone, in one undo step.
    public bool SetSelectedZone(ZoneSettings zone, PlacementTransform? transform, string undo)
    {
        if (Selected is not { ElementProperties: { Kind: ElementKind.Zone } properties } selected || !selected.CanEdit || selected.Deleted) return false;
        if (transform is null || selected.Element is null)
        {
            // (A game zone is first turned into a project zone, where it stands; its new placement follows.)
            if (!UpdateSelectedElement(properties with { Zone = zone }, undo)) return false;
            if (transform is null || Selected?.Element is not { } copy) return true;
            return Apply(() => Document.UpdateElement(copy with { Transform = transform.Value }, undo));
        }
        var element = selected.Element;
        ElementProperties validated;
        try { validated = (properties with { Zone = zone }).Validated(); }
        catch (InvalidDataException ex) { Error = ex.Message; return false; }
        if (!Apply(() => Document.UpdateElement(element with { Properties = validated, Transform = transform.Value }, undo))) return false;
        ElementVersion++; return true;
    }

    // What a zone says of itself (hover tag, outliner, lists).
    public static string DescribeZone(ZoneSettings z, Vector3 scale)
    {
        var size = z.Size(scale);
        var parts = new List<string> { Loc.F("{0:0.#} × {1:0.#} × {2:0.#} m", size.X, size.Y, size.Z) };
        switch (z.Kind)
        {
            case ZoneKind.Security:
                parts.Add(Loc.F("security area: {0}", Loc.T(SecurityName(z.Security))));
                if (z.AccessLevel > 0) parts.Add(Loc.F("access {0}", ZoneSettings.AccessLevels[z.AccessLevel].Replace("ESL_", "")));
                break;
            case ZoneKind.PoliceFree: parts.Add(Loc.T("no police")); break;
            default:
                if (z.Restrictions.Length > 0) parts.Add(string.Join(", ", z.Restrictions.Select(ShortRestriction)));
                if (z.ForceWalk) parts.Add(Loc.T("walking pace"));
                if (z.Interior) parts.Add(Loc.T("interior"));
                if (z.Vehicles is { } v) parts.Add(v.Dismount ? Loc.T("vehicles left outside") : Loc.F("vehicles at {0:0}", v.SpeedLimit));
                if (z.Police != ZonePolice.None) parts.Add(z.Police == ZonePolice.Clear ? Loc.T("police forgets") : Loc.T("police calms down"));
                if (parts.Count == 1) parts.Add(Loc.T("no rule"));
                break;
        }
        if (!z.Enabled) parts.Add(Loc.T("switched off"));
        return string.Join(" · ", parts);
    }

    public static string SecurityName(SecurityAreaKind kind) => kind switch
    {
        SecurityAreaKind.Safe => "safe", SecurityAreaKind.Restricted => "restricted", SecurityAreaKind.Dangerous => "dangerous", _ => "disabled"
    };

    // "GameplayRestriction.NoCombat" -> "NoCombat".
    public static string ShortRestriction(string id) => id.StartsWith("GameplayRestriction.", StringComparison.Ordinal) ? id["GameplayRestriction.".Length..] : id;

    // --- Drawing -----------------------------------------------------------------------------------

    private static readonly ConditionalWeakTable<ZoneSettings, ShapeMesh> ZoneShapes = new();

    // The zone's prism in its own axes: its base, its top, its sides.
    private static ShapeMesh ZoneShape(ZoneSettings zone) => ZoneShapes.GetValue(zone, z =>
    {
        int n = z.Outline.Length; float low = z.BaseZ, high = low + z.Height;
        var v = new Vector3[n * 2];
        for (int i = 0; i < n; i++) { v[i] = new(z.Outline[i].X, z.Outline[i].Y, low); v[n + i] = new(z.Outline[i].X, z.Outline[i].Y, high); }
        var e = new List<int>(n * 6); var t = new List<int>(n * 12);
        for (int i = 0; i < n; i++)
        {
            int j = (i + 1) % n;
            e.AddRange([i, j, n + i, n + j, i, n + i]);
            t.AddRange([i, j, n + j, i, n + j, n + i]);
        }
        foreach (var (a, b, c) in Triangulate(z.Outline)) { t.AddRange([a, b, c]); t.AddRange([n + a, n + b, n + c]); }
        return new(v, [.. t], [.. e]);
    });

    // An outline cut into triangles (ear clipping; a degenerate one falls back to a fan).
    private static List<(int, int, int)> Triangulate(System.Collections.Immutable.ImmutableArray<Vector3> outline)
    {
        var triangles = new List<(int, int, int)>();
        var index = Enumerable.Range(0, outline.Length).ToList();
        bool ccw = ZoneSettings.Area(outline) > 0;
        float Cross(int a, int b, int c) => (outline[b].X - outline[a].X) * (outline[c].Y - outline[a].Y) - (outline[b].Y - outline[a].Y) * (outline[c].X - outline[a].X);
        int guard = outline.Length * outline.Length;
        while (index.Count > 3 && guard-- > 0)
        {
            bool cut = false;
            for (int i = 0; i < index.Count; i++)
            {
                int a = index[(i + index.Count - 1) % index.Count], b = index[i], c = index[(i + 1) % index.Count];
                float turn = Cross(a, b, c);
                if (ccw ? turn <= 0 : turn >= 0) continue;
                bool holds = false;
                foreach (int p in index)
                {
                    if (p == a || p == b || p == c) continue;
                    float d1 = Cross(a, b, p), d2 = Cross(b, c, p), d3 = Cross(c, a, p);
                    if (ccw ? d1 >= 0 && d2 >= 0 && d3 >= 0 : d1 <= 0 && d2 <= 0 && d3 <= 0) { holds = true; break; }
                }
                if (holds) continue;
                triangles.Add((a, b, c)); index.RemoveAt(i); cut = true; break;
            }
            if (!cut) break;
        }
        for (int i = 1; i + 1 < index.Count; i++) triangles.Add((index[0], index[i], index[i + 1]));
        return triangles;
    }

    // The zones' prisms: every one in range in the Zones layer, the selected ones anywhere.
    private void BuildZoneOverlay()
    {
        var eye = Coordinates.ViewToGame(Camera.Eye);
        if (!ZonesShown)
        {
            // Outside the layer: what is selected only.
            if (_selection.Count is 0 or > 64) return;
            foreach (var item in CachedSelection())
            {
                if (item.Deleted || item.ElementProperties?.Zone is not { } zone) continue;
                var t = _previews is not null && _previews.TryGetValue(item.Id, out var moved) ? moved : item.Transform;
                AddShape(_renderer.OverlayLines, _renderer.OverlayFills, ZoneShape(zone), t.GameMatrix, SelectedCollision, SelectedCollision, SelectedAlpha * .6f, eye);
            }
            return;
        }
        bool fade = FadeUnselected && Layer == EditLayer.Zone && _selectionSet.Count > 0;
        foreach (var view in ZonesInRange())
        {
            bool selected = _selectionSet.Contains(view.Id);
            bool hover = Layer == EditLayer.Zone && _hoverShape == view.Id && !selected;
            var color = view.Zone.Color;
            // The game's own zones are drawn fainter than the project's.
            float strength = view.Game ? .7f : 1;
            var line = selected ? SelectedCollision : hover ? HoverOutline : Dimmed(color, (fade ? .35f : .95f) * strength);
            float alpha = selected ? SelectedAlpha * .7f : hover ? HoverAlpha * .7f : fade ? FadedAlpha : FillAlpha * strength;
            AddShape(_renderer.OverlayLines, _renderer.OverlayFills, ZoneShape(view.Zone), view.Transform.GameMatrix, line, selected ? SelectedCollision : color, view.Zone.Enabled ? alpha : 0, eye);
        }
    }

    // --- Picking -----------------------------------------------------------------------------------

    // Where a ray (in the zone's own axes) enters the zone: 0 when it starts inside, null when it misses.
    private static float? Enter(ZoneSettings zone, Vector3 origin, Vector3 direction)
    {
        if (zone.Contains(origin)) return 0;
        float low = zone.BaseZ, high = low + zone.Height, best = float.PositiveInfinity;
        // Its base and its top.
        if (MathF.Abs(direction.Z) > 1e-9f)
            foreach (float plane in new[] { low, high })
            {
                float t = (plane - origin.Z) / direction.Z;
                if (t <= 0 || t >= best) continue;
                var p = origin + direction * t;
                if (zone.Contains(new(p.X, p.Y, low + zone.Height / 2))) best = t;
            }
        // Its sides.
        for (int i = 0; i < zone.Outline.Length; i++)
        {
            var a = zone.Outline[i]; var b = zone.Outline[(i + 1) % zone.Outline.Length];
            float ex = b.X - a.X, ey = b.Y - a.Y, denominator = direction.X * ey - direction.Y * ex;
            if (MathF.Abs(denominator) < 1e-9f) continue;
            float t = ((a.X - origin.X) * ey - (a.Y - origin.Y) * ex) / denominator;
            if (t <= 0 || t >= best) continue;
            float u = ((a.X - origin.X) * direction.Y - (a.Y - origin.Y) * direction.X) / denominator;
            if (u < 0 || u > 1) continue;
            float z = origin.Z + direction.Z * t;
            if (z >= low && z <= high) best = t;
        }
        return float.IsFinite(best) ? best : null;
    }

    // The zone under a pixel: the nearest one the view enters from outside; standing inside
    // zones, the smallest of them (a room within a district).
    public string? PickZone(Vector2 pixel, Vector2 viewport)
    {
        if (_renderer.RenderedWorldCamera is not { } frame) return null;
        var ray = ScenePicking.ViewRay(pixel, viewport, frame.View, frame.Projection);
        var origin = Coordinates.ViewToGame(ray.Origin + frame.Origin); var direction = Vector3.Normalize(Coordinates.ViewToGame(ray.Direction));
        string? entered = null, around = null; float nearest = float.PositiveInfinity, smallest = float.PositiveInfinity;
        foreach (var view in ZonesInRange())
        {
            if (IsLocked(view.Id) || !Matrix4x4.Invert(view.Transform.GameMatrix, out var inverse)) continue;
            var o = Vector3.Transform(origin, inverse); var d = Vector3.TransformNormal(direction, inverse);
            if (Enter(view.Zone, o, d) is not { } t) continue;
            if (t > 0)
            {
                // Distances compare in metres: along the ray in game space.
                float distance = Vector3.Distance(Vector3.Transform(o + d * t, view.Transform.GameMatrix), origin);
                if (distance < nearest) { nearest = distance; entered = view.Id; }
            }
            else
            {
                var size = view.Zone.Size(view.Transform.Scale); float volume = size.X * size.Y * size.Z;
                if (volume < smallest) { smallest = volume; around = view.Id; }
            }
        }
        return entered ?? around;
    }

    private List<string> ZonesInRectangle(Vector2 min, Vector2 max, CameraFrame frame, Vector2 viewport)
        => ZonesInRange().Where(z => !IsLocked(z.Id) && ProjectView(Coordinates.GameToView(Vector3.Transform(z.Zone.Centre, z.Transform.GameMatrix)), frame, viewport) is { } s
            && s.X >= min.X && s.Y >= min.Y && s.X <= max.X && s.Y <= max.Y).Select(z => z.Id).ToList();

    // The hover tag of a zone: its name and what it does.
    private string? ZoneLabel(string id)
    {
        if (Document.TryGetObject(id) is not { ElementProperties.Zone: { } zone } item) return null;
        return item.Name + (item.Element is null ? " · " + Loc.T("game") : "") + "\n" + DescribeZone(zone, item.Transform.Scale);
    }
}
