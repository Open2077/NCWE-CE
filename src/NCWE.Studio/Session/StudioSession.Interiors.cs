// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using NCWE.Core;
using NCWE.Formats;
using NCWE.Render;

namespace NCWE.Studio.Session;

// Interior zones (ElementKind.Interior): boxes that make the game take a place for an interior,
// its sound, its air, its flag (InteriorSettings). They are drawn in the Interiors layer, where
// clicks pick them alone, and whenever one is selected. Plant clearings (StudioSession.PlantClearings)
// are boxes of the same shape, drawn and picked with them.
internal sealed partial class StudioSession
{
    public static readonly Vector4 InteriorColor = new(.3f, .88f, .78f, 1);
    // Metres from the camera within which the Interiors layer draws the zones.
    public float InteriorRange { get; set; } = 400;
    // The zones drawn outside their layer too (automation: view_settings).
    public bool ShowInteriors { get; set; }
    public static readonly Vector3 DefaultInteriorSize = new(8, 8, 3.2f);

    private static readonly ShapeMesh InteriorBox = BoxMesh(new(.5f));
    // The unit cube centred on the origin, lifted so that its base is the zone's.
    private static Matrix4x4 InteriorModel(PlacementTransform zone) => Matrix4x4.CreateTranslation(0, 0, .5f) * zone.GameMatrix;

    public IEnumerable<AuthoredElement> InteriorZones { get { _ = ElementList; return _interiorList; } }

    // A new zone standing on a point of the ground (game space).
    public string? AddInteriorZoneAt(Vector3 point, InteriorSettings? settings = null, Vector3? size = null)
    {
        var element = new AuthoredElement(AuthoredElement.NewId(), UniqueName(Loc.T("Interior zone")),
            new ElementProperties(ElementKind.Interior) { Interior = settings ?? new InteriorSettings() }, PlacementTransform.Identity with { Position = point, Scale = size ?? DefaultInteriorSize });
        string? id = null;
        if (Apply(() => id = Document.AddElement(element))) { Select(id, recordHistory: false); ElementVersion++; Status = Loc.F("{0} added: size it to the room with the Scale tool (4), then choose how it sounds in the Inspector.", element.Name); }
        return id;
    }

    // A zone around what is selected: the box of the selected meshes, a little wider, upright.
    public string? AddInteriorZoneAroundSelection(InteriorSettings? settings = null)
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
        if (!(max.X > min.X)) { Status = Loc.T("Select the walls or the floor of the room first: the zone takes their box."); return null; }
        const float margin = .3f;
        var size = Vector3.Max(max - min + new Vector3(margin * 2, margin * 2, margin), new Vector3(InteriorSettings.MinSize));
        return AddInteriorZoneAt(new((min.X + max.X) / 2, (min.Y + max.Y) / 2, min.Z - margin / 2), settings, size);
    }

    // What a zone says of itself (hover tag, outliner).
    public static string DescribeInterior(InteriorSettings s, Vector3 size)
    {
        var parts = new List<string>();
        if (s.Sound)
        {
            var (_, reverb) = InteriorNodes.Heard(s);
            parts.Add(Loc.F("sound ({0}, city shut out at {1:0} %)", reverb.Replace("revb_", ""), s.Isolation * 100));
        }
        if (s.Air) parts.Add(Loc.F("own air (fog {0:0.###})", s.FogDensity));
        if (s.Interior) parts.Add(Loc.T("interior"));
        return Loc.F("{0:0.#} × {1:0.#} × {2:0.#} m · {3}", MathF.Abs(size.X), MathF.Abs(size.Y), MathF.Abs(size.Z), string.Join(" · ", parts));
    }

    private bool InteriorsShown => Layer == EditLayer.Interior || ShowInteriors;

    // The zones' boxes: every one in range in the Interiors layer, the selected ones anywhere.
    private void BuildInteriorOverlay()
    {
        var eye = Coordinates.ViewToGame(Camera.Eye); float range2 = InteriorRange * InteriorRange;
        bool shown = InteriorsShown;
        bool fade = FadeUnselected && Layer == EditLayer.Interior && _selectionSet.Count > 0;
        foreach (var zone in InteriorBoxes)
        {
            bool selected = _selectionSet.Contains(zone.Id);
            if (!selected && (!shown || !IsShown(zone.Id))) continue;
            var transform = selected && _previews is not null && _previews.TryGetValue(zone.Id, out var moved) ? moved : zone.Transform;
            if (!selected && Vector3.DistanceSquared(transform.Position, eye) > range2) continue;
            bool hover = Layer == EditLayer.Interior && _hoverShape == zone.Id && !selected;
            var color = zone.Properties.Kind == ElementKind.PlantClearing ? PlantClearingColor : InteriorColor;
            var line = selected ? SelectedCollision : hover ? HoverOutline : Dimmed(color, fade ? .35f : .95f);
            float alpha = selected ? SelectedAlpha * .6f : hover ? HoverAlpha * .6f : fade ? FadedAlpha : FillAlpha * .6f;
            AddShape(_renderer.OverlayLines, _renderer.OverlayFills, InteriorBox, InteriorModel(transform), line, selected ? SelectedCollision : color, alpha, eye);
        }
    }

    // The zone under a pixel: the nearest one the view enters from outside; standing inside
    // zones, the smallest of them (a room within a hall).
    public string? PickInterior(Vector2 pixel, Vector2 viewport)
    {
        if (_renderer.RenderedWorldCamera is not { } frame) return null;
        var ray = ScenePicking.ViewRay(pixel, viewport, frame.View, frame.Projection);
        var origin = Coordinates.ViewToGame(ray.Origin + frame.Origin); var direction = Vector3.Normalize(Coordinates.ViewToGame(ray.Direction));
        float range2 = InteriorRange * InteriorRange;
        string? entered = null, around = null; float nearest = float.PositiveInfinity, smallest = float.PositiveInfinity;
        foreach (var zone in InteriorBoxes)
        {
            if (!IsShown(zone.Id) || Vector3.DistanceSquared(zone.Transform.Position, origin) > range2) continue;
            if (!Matrix4x4.Invert(InteriorModel(zone.Transform), out var inverse)) continue;
            var o = Vector3.Transform(origin, inverse); var d = Vector3.TransformNormal(direction, inverse);
            float enter = float.NegativeInfinity, exit = float.PositiveInfinity; bool miss = false;
            for (int axis = 0; axis < 3 && !miss; axis++)
            {
                float start = axis == 0 ? o.X : axis == 1 ? o.Y : o.Z, step = axis == 0 ? d.X : axis == 1 ? d.Y : d.Z;
                if (MathF.Abs(step) < 1e-9f) { miss = MathF.Abs(start) > .5f; continue; }
                float a = (-.5f - start) / step, b = (.5f - start) / step;
                enter = MathF.Max(enter, MathF.Min(a, b)); exit = MathF.Min(exit, MathF.Max(a, b));
            }
            if (miss || exit < MathF.Max(enter, 0)) continue;
            if (enter > 0) { if (enter < nearest) { nearest = enter; entered = zone.Id; } }
            else
            {
                var size = Vector3.Abs(zone.Transform.Scale); float volume = size.X * size.Y * size.Z;
                if (volume < smallest) { smallest = volume; around = zone.Id; }
            }
        }
        return entered ?? around;
    }

    private List<string> InteriorsInRectangle(Vector2 min, Vector2 max, CameraFrame frame, Vector2 viewport)
    {
        var eye = Coordinates.ViewToGame(Camera.Eye); float range2 = InteriorRange * InteriorRange;
        return InteriorBoxes.Where(z => IsShown(z.Id) && Vector3.DistanceSquared(z.Transform.Position, eye) <= range2
            && ProjectView(Coordinates.GameToView(Vector3.Transform(new Vector3(0, 0, .5f), z.Transform.GameMatrix)), frame, viewport) is { } s && s.X >= min.X && s.Y >= min.Y && s.X <= max.X && s.Y <= max.Y)
            .Select(z => z.Id).ToList();
    }
}
