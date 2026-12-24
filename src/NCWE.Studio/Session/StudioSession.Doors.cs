// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using System.Numerics;
using NCWE.Core;
using NCWE.Formats;
using NCWE.Render;

namespace NCWE.Studio.Session;

// How doors open, drawn over the scene as the game moves them (GameArchiveIndex.DoorLeaves): a leaf
// that slides, its outline inside the wall and an arrow; one that turns, the floor it sweeps, from
// its hinge; one that rises, an arrow up. Red: a sliding leaf that opens where there is no wall to
// take it. Of the selected doors, and with ShowDoorOpenings of all those in sight around the camera
// (not through walls and floors: a building has too many).
internal sealed partial class StudioSession
{
    private const float DoorOpeningRange = 60, DoorPocketDepth = .6f;
    // Rays look for the walls again this often (s) while the camera moves or the scene streams in.
    private const double DoorProbeEvery = .3, DoorWallsEvery = 4;
    private static readonly Vector4 DoorOpeningColor = new(.35f, .85f, 1f, 1), DoorExposedColor = new(1f, .25f, .2f, 1);

    public bool ShowDoorOpenings { get => Settings.ShowDoorOpenings; set => Settings.ShowDoorOpenings = value; }

    private readonly record struct DoorKey(PlacementTransform At, string Template, string Look, string Opening);
    // One leaf's drawing in view space; the colour's alpha counts, its hue is given when it is known
    // whether a wall takes the leaf.
    private sealed record DoorLeafSketch(DoorSweep? Sweep, DebugLine[] Lines, DebugTriangle[] Fills);
    // Leaves: null while the door's file or its meshes are on their way. Box: the whole door, in view space.
    private sealed record DoorSketch(DoorKey Key, DoorLeafSketch[]? Leaves, Bounds3 Box);
    private readonly Dictionary<string, DoorSketch> _doorSketches = [];
    // What the rays found, on the thread pool: whether a door is in sight, and which leaves have no wall.
    private sealed record DoorProbe(PlacementGrid Grid, ConstructionCut? Cut, Vector3 Eye, Dictionary<string, (DoorKey Key, bool Seen, bool[] Bare)> Doors);
    private DoorProbe? _doorProbe;
    private Task<DoorProbe>? _doorProbing;
    private bool _doorProbeWanted, _doorsDrawn;
    private double _nextDoorProbe;
    private readonly Dictionary<(string Template, string Look, string Opening), Task<ImmutableArray<DoorLeaf>>> _doorLeaves = [];
    private int _doorLeavesPending;
    // Counts what arrives from the thread pool: another pass is due although nothing else changed (PollingGates).
    private long _doorSketchVersion;

    // Null until read (thread pool).
    private ImmutableArray<DoorLeaf>? DoorLeavesOf(string template, string look, string opening)
    {
        if (Index is not { } index || template.Length == 0) return null;
        if (!_doorLeaves.TryGetValue((template, look, opening), out var task))
        {
            ulong hash = WolvenKit.Common.FNV1A.FNV1A64HashAlgorithm.HashString(template);
            _doorLeaves[(template, look, opening)] = task = Task.Run(() => index.DoorLeaves(hash, look, opening));
            _doorLeavesPending++;
        }
        return task.IsCompletedSuccessfully ? task.Result : task.IsCompleted ? [] : null;
    }

    // Called every frame.
    private void PollDoorSketches()
    {
        if (_doorLeavesPending > 0)
        {
            int pending = _doorLeaves.Values.Count(t => !t.IsCompleted);
            if (pending != _doorLeavesPending) { _doorLeavesPending = pending; _doorSketchVersion++; }
        }
        if (_doorProbing is { IsCompleted: true } done)
        {
            _doorProbing = null; _nextDoorProbe = _now + DoorProbeEvery;
            if (done.IsCompletedSuccessfully) _doorProbe = done.Result;
            _doorSketchVersion++;
        }
        else if (_doorProbing is null && _now >= _nextDoorProbe && (_doorProbeWanted || _doorsDrawn && _gridDirty && _now - _gridBuilt > DoorWallsEvery)) { _doorProbeWanted = false; _doorSketchVersion++; }
    }

    // The scene to look for walls in: building it is not free, so while it changes the last one serves a while.
    private PlacementGrid DoorWalls => _gridDirty && _grid.Count > 0 && _now - _gridBuilt <= DoorWallsEvery ? _grid : Grid;

    private IEnumerable<ScenePlacement> DoorsAround()
    {
        var eye = Camera.Eye;
        foreach (var entry in _sectorRender.Values)
            foreach (var m in entry.Markers)
                if (m.Marker.Kind == "Door" && Vector3.DistanceSquared(m.Position, eye) < DoorOpeningRange * DoorOpeningRange && Document.TryGetObject(m.Id) is { } door) yield return door;
        foreach (var element in Elements.Values)
            if (element.Properties.Kind == ElementKind.Door && Vector3.DistanceSquared(Coordinates.GameToView(element.Transform.Position), eye) < DoorOpeningRange * DoorOpeningRange
                && Document.TryGetObject(element.Id) is { } door) yield return door;
    }

    private void BuildDoorOverlay()
    {
        _doorsDrawn = false;
        var doors = new Dictionary<string, ScenePlacement>();
        if (_selection.Count is > 0 and <= 32) foreach (var item in CachedSelection()) doors.TryAdd(item.Id, item);
        if (ShowDoorOpenings) foreach (var item in DoorsAround()) if (_isolated is null || _isolated.Contains(item.Id)) doors.TryAdd(item.Id, item);
        var drawn = new List<(string Id, DoorSketch Sketch)>();
        foreach (var item in doors.Values)
        {
            if (item.Deleted || item.ElementProperties is not { Kind: ElementKind.Door, Door: not null }) continue;
            var sketch = SketchOf(item);
            if (sketch.Leaves is { Length: > 0 }) drawn.Add((item.Id, sketch));
        }
        if (_doorSketches.Count > 400) foreach (var gone in _doorSketches.Keys.Where(id => !doors.ContainsKey(id)).ToArray()) _doorSketches.Remove(gone);
        if (drawn.Count == 0) return;
        _doorsDrawn = true;
        foreach (var (id, sketch) in drawn)
        {
            bool selected = IsSelected(id), known = _doorProbe is not null && _doorProbe.Doors.TryGetValue(id, out _);
            var found = known ? _doorProbe!.Doors[id] : default;
            if (!selected && !found.Seen) continue;
            for (int i = 0; i < sketch.Leaves!.Length; i++)
            {
                var leaf = sketch.Leaves[i];
                var color = leaf.Sweep is null ? new Vector4(.62f, .64f, .7f, 1) : known && i < found.Bare.Length && found.Bare[i] ? DoorExposedColor : DoorOpeningColor;
                foreach (var line in leaf.Lines) _renderer.OverlayLines.Add(line with { Color = color with { W = line.Color.W * (selected ? 1 : .8f) } });
                foreach (var fill in leaf.Fills) _renderer.OverlayFills.Add(fill with { Color = color with { W = fill.Color.W } });
            }
        }
        ProbeDoors(drawn);
    }

    // Looks for the walls and for what hides the doors when the doors, the camera or the scene changed.
    private void ProbeDoors(List<(string Id, DoorSketch Sketch)> doors)
    {
        var grid = DoorWalls; var cut = _cut; var eye = Camera.Eye;
        if (_doorProbe is { } last && ReferenceEquals(last.Grid, grid) && Equals(last.Cut, cut) && Vector3.DistanceSquared(last.Eye, eye) < .25f
            && doors.All(d => last.Doors.TryGetValue(d.Id, out var found) && found.Key == d.Sketch.Key)) { _doorProbeWanted = false; return; }
        if (_doorProbing is not null || _now < _nextDoorProbe) { _doorProbeWanted = true; return; }
        _doorProbeWanted = false;
        var known = _doorProbe is { } before && ReferenceEquals(before.Grid, grid) ? before.Doors : null;
        _doorProbing = Task.Run(() =>
        {
            var found = new Dictionary<string, (DoorKey, bool, bool[])>();
            // Half the processors at most: the scene is streaming in at the same time.
            Parallel.ForEach(doors, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, door =>
            {
                var (id, sketch) = door;
                // The walls around a door that stayed are as they were.
                var bare = known is not null && known.TryGetValue(id, out var same) && same.Key == sketch.Key ? same.Bare
                    : [.. sketch.Leaves!.Select(l => l.Sweep is { } sweep && !InWall(id, sweep, sketch.Key.At.GameMatrix, grid))];
                bool seen = InSight(id, sketch.Box, eye, grid, cut);
                lock (found) found[id] = (sketch.Key, seen, bare);
            });
            return new DoorProbe(grid, cut, eye, found);
        });
    }

    // Any of the doorway's middle or corners can be seen from the camera; what the construction view leaves
    // out is not in the way.
    private static bool InSight(string id, Bounds3 box, Vector3 eye, PlacementGrid grid, ConstructionCut? cut)
    {
        var half = box.Size * .3f;
        foreach (var (x, y) in new[] { (0, 0), (1, 1), (-1, 1), (1, -1), (-1, -1) })
        {
            var to = box.Center + new Vector3(half.X * x, half.Y * y, half.Z * x) - eye; float distance = to.Length();
            if (distance < 1 || !grid.Blocked(new Ray3(eye, to / distance), distance - .35f, id, cut)) return true;
        }
        return false;
    }

    private DoorSketch SketchOf(ScenePlacement item)
    {
        var p = item.ElementProperties!; var door = p.Door!;
        string template = item.Original?.Entity?.Template ?? p.Resource, look = item.Element is not null ? p.Appearance : item.Original?.Entity?.Appearance ?? p.Appearance;
        var at = _previews is not null && _previews.TryGetValue(item.Id, out var moved) ? moved : item.Transform;
        var key = new DoorKey(at, template, look, door.Decorative ? "" : door.Opening);
        var kept = _doorSketches.GetValueOrDefault(item.Id);
        if (kept?.Leaves is not null && kept.Key == key) return kept;
        return _doorSketches[item.Id] = DrawDoor(item, key, door);
    }

    private DoorSketch DrawDoor(ScenePlacement item, DoorKey key, DoorSettings door)
    {
        var waiting = new DoorSketch(key, null, default);
        var parts = item.Original?.EntityParts ?? (item.Element is { } e ? ElementParts(e) : default);
        if (parts.IsDefaultOrEmpty) return waiting;
        var world = key.At.GameMatrix; var boxes = new Dictionary<ulong, Bounds3>();
        Vector3 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
        foreach (var part in parts)
        {
            // Near the camera the textured mesh stands in for the plain one.
            if (!_assets.TryGetValue(part.Mesh.Hash, out var asset) && !_assets.TryGetValue(SurfacedKey(part.Mesh.Hash, part.Mesh.Appearance), out asset)) continue;
            Vector3 a = Coordinates.ViewToGame(asset.Bounds.Min), b = Coordinates.ViewToGame(asset.Bounds.Max);
            var box = boxes[part.Mesh.Hash] = new(Vector3.Min(a, b), Vector3.Max(a, b));
            for (int i = 0; i < 8; i++)
            {
                var c = Vector3.Transform(new((i & 1) == 0 ? box.Min.X : box.Max.X, (i & 2) == 0 ? box.Min.Y : box.Max.Y, (i & 4) == 0 ? box.Min.Z : box.Max.Z), part.Local.GameMatrix);
                min = Vector3.Min(min, c); max = Vector3.Max(max, c);
            }
        }
        if (boxes.Count == 0) return waiting;
        // All of the door, in its own space, and that box in the view.
        var whole = new Bounds3(min, max); Vector3 low = new(float.PositiveInfinity), high = new(float.NegativeInfinity);
        for (int i = 0; i < 8; i++)
        {
            var c = World(new((i & 1) == 0 ? min.X : max.X, (i & 2) == 0 ? min.Y : max.Y, (i & 4) == 0 ? min.Z : max.Z));
            low = Vector3.Min(low, c); high = Vector3.Max(high, c);
        }
        var around = new Bounds3(low, high);
        Vector3 World(Vector3 local) => Coordinates.GameToView(Vector3.Transform(local, world));
        void Path(List<DebugLine> lines, IReadOnlyList<Vector3> points, bool closed, float alpha = 1)
        {
            for (int i = closed ? 0 : 1; i < points.Count; i++) lines.Add(new(World(points[i == 0 ? points.Count - 1 : i - 1]), World(points[i]), new(1, 1, 1, alpha)));
        }
        if (door.Decorative)
        {
            // Never opens: a cross.
            var cross = new List<DebugLine>();
            Path(cross, [new(min.X, 0, min.Z), new(max.X, 0, max.Z)], false); Path(cross, [new(max.X, 0, min.Z), new(min.X, 0, max.Z)], false);
            return new(key, [new(null, [.. cross], [])], around);
        }
        if (DoorLeavesOf(key.Template, key.Look, key.Opening) is not { } leaves) return waiting;
        var shown = parts.Select(x => x.Mesh.Hash).ToHashSet(); var moving = new List<(Bounds3, ImmutableArray<ImmutableArray<PlacementTransform>>)>();
        foreach (var leaf in leaves)
        {
            if (!shown.Contains(leaf.Mesh.Hash)) continue;
            if (!boxes.TryGetValue(leaf.Mesh.Hash, out var box)) return waiting;
            moving.Add((box, leaf.Ways));
        }
        var sketches = new List<DoorLeafSketch>();
        foreach (var sweep in SweepsOf(moving, key.Opening, whole))
        {
            var lines = new List<DebugLine>(); var fills = new List<DebugTriangle>(); var open = sweep.Open(); bool slides = sweep.Kind == DoorSweepKind.Slides;
            void Fill(Vector3 a, Vector3 b, Vector3 c) => fills.Add(new(World(a), World(b), World(c), new(1, 1, 1, .22f)));
            Path(lines, open, true, slides ? 1 : .55f);
            if (sweep.Kind == DoorSweepKind.Turns)
            {
                var (hinge, edge) = sweep.Floor();
                Path(lines, [hinge, .. edge], true);
                for (int i = 1; i < edge.Length; i++) Fill(hinge, edge[i - 1], edge[i]);
            }
            else
            {
                // Twice, a little apart: an arrow to be seen across a room.
                var arrow = sweep.Arrow(); var middle = arrow.Aggregate(Vector3.Zero, (sum, x) => sum + x) / arrow.Length;
                Path(lines, arrow, true); Path(lines, [.. arrow.Select(x => middle + (x - middle) * .97f)], true, .8f);
                Fill(arrow[2], arrow[3], arrow[4]); Fill(open[0], open[1], open[2]); Fill(open[0], open[2], open[3]);
            }
            sketches.Add(new(sweep, [.. lines], [.. fills]));
        }
        return new(key, [.. sketches], around);
    }

    // A shutter that rolls up has no leaf to follow, but there is one way for it to go.
    private static List<DoorSweep> SweepsOf(List<(Bounds3, ImmutableArray<ImmutableArray<PlacementTransform>>)> moving, string opening, Bounds3 whole)
    {
        var sweeps = DoorSweep.Of(moving);
        return sweeps.Count == 0 && opening == "SLIDING_VERTICALLY" && whole.Size.Z > .3f
            ? DoorSweep.Of([(whole, [[PlacementTransform.Identity, PlacementTransform.Identity with { Position = new(0, 0, whole.Size.Z * .9f) }]])]) : sweeps;
    }

    // The open leaf is out of sight: on each side a wall, or nothing to stand on (the hollow behind a
    // corner). A joint or a niche does not count, nor the last of the leaf going past a corner, as many of
    // the game's own doors have it: a fifth of the leaf has to show.
    private static bool InWall(string id, DoorSweep sweep, Matrix4x4 world, PlacementGrid grid)
    {
        var (points, across) = sweep.Pocket();
        if (points.Length == 0) return true;
        var side = Vector3.Normalize(Coordinates.GameToView(Vector3.TransformNormal(across, world))); int shows = 0, bare = 0;
        bool Open(Vector3 from, Vector3 to, float height) => !grid.Blocked(new Ray3(from, to), DoorPocketDepth, id)
            && grid.Blocked(new Ray3(from + to * (DoorPocketDepth - .1f), -Vector3.UnitY), height + .3f, id);
        for (int i = 0; i < points.Length; i++)
        {
            var point = points[i]; if (i % DoorSweep.PocketColumn == 0) bare = 0;
            var from = Coordinates.GameToView(Vector3.Transform(point, world)); float height = point.Z - sweep.Closed.Min.Z;
            if ((Open(from, side, height) || Open(from, -side, height)) && ++bare == 2) shows++;
        }
        return shows < 2;
    }

    // For the MCP: how a door opens, as far as it is known now (null: not a door, or not read yet).
    internal (string Motion, float Travel, float Angle, bool? InWall)[]? DoorOpening(ScenePlacement item)
    {
        if (item.Deleted || item.ElementProperties is not { Kind: ElementKind.Door, Door: { Decorative: false } } || SketchOf(item).Leaves is not { } leaves) return null;
        var world = item.Transform.GameMatrix; var grid = DoorWalls;
        return [.. leaves.Where(l => l.Sweep is not null).Select(l =>
        {
            var s = l.Sweep!; string motion;
            if (s.Kind == DoorSweepKind.Turns) motion = "turns"; else if (s.Kind == DoorSweepKind.Rises) motion = s.Travel.Z > 0 ? "up" : "down";
            else { var d = Vector3.Normalize(Vector3.TransformNormal(s.Travel, world)); motion = FormattableString.Invariant($"slides toward ({d.X:0.##}, {d.Y:0.##})"); }
            return (motion, s.Travel.Length(), s.Angle, s.Kind == DoorSweepKind.Slides ? InWall(item.Id, s, world, grid) : (bool?)null);
        })];
    }
}
