// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NCWE.Core;
using NCWE.Core.Fx;
using NCWE.Formats;
using NCWE.Render;
using NCWE.Studio.Viewport;

namespace NCWE.Studio.Vfx;

// The VFX workspace's 3D scene: the effect being edited played by itself on a grid, with its own
// device (like the library's effect viewer) and the same simulation and particle pass as the 3D
// view. Left drag or Alt + drag orbits, right or middle drag pans, the wheel zooms, F frames.
// The time line plays, pauses, scrubs (a seek simulates from the start in fixed steps: the same
// particles every time) and loops; the emitter can be moved along a path to see trails and
// local or world particles behave as they do on a moving object.
internal sealed class VfxViewport : IDisposable
{
    public enum MotionKind { Still, Circle, Line }

    private readonly SwapChainPanel _panel;
    private readonly D3DRenderer _renderer;
    private readonly GameArchiveIndex _index;
    private readonly SceneCamera _camera = new() { Pitch = .32f, Yaw = .75f, Distance = 6 };
    private readonly Dictionary<(FxEmitterInstance Emitter, int Mesh), ParticleBatch> _cache = [];
    private readonly List<ParticleBatch> _batches = [];
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private FxPlayback? _playback;
    private FxSystem? _system;
    private FxEffect? _effect;
    private VfxAsset? _asset;
    private bool _dragging, _panning;
    private Windows.Foundation.Point _last;
    private double _lastTime, _fpsSince;
    private int _fpsFrames;
    private float _motionTime;

    // The preview draws on the frame clock only while it is active.
    private bool _active;
    public bool Active
    {
        get => _active;
        set
        {
            if (_active != value)
            {
                if (value) CompositionTarget.Rendering += OnRendering;
                else CompositionTarget.Rendering -= OnRendering;
            }
            _active = value;
        }
    }
    public bool Playing { get; set; } = true;
    public float Speed { get; set; } = 1;
    // Whole effects start again after their length (one-shots too): the time line loops.
    public bool LoopPlayback { get; set; } = true;
    public bool ShowGrid { get; set; } = true;
    public bool ShowShapes { get; set; } = true;
    public bool ShowBounds { get; set; }
    public MotionKind Motion { get; set; }
    public float MotionSpeed { get; set; } = 2;
    public Vector3 Background { get; set; } = new(.047f, .055f, .07f);
    // The emitter whose spawn shapes are drawn (the selected one), -1: all.
    public int HighlightEmitter { get; set; } = -1;
    public float Time => _playback?.Time ?? 0;
    public int Particles { get; private set; }
    public double Fps { get; private set; }
    public (int Shown, int Total) Emitters { get; private set; }
    public bool Failed { get; private set; }
    public string Failure { get; private set; } = "";
    public float Exposure { get => _renderer.ParticleExposure; set => _renderer.ParticleExposure = Math.Clamp(value, .001f, 100); }
    public Action<string, Vector3>? Sound { get; set; }
    public event Action? Frame;

    public VfxViewport(SwapChainPanel panel, GameArchiveIndex index, VfxLibrary library)
    {
        _panel = panel; _index = index;
        _renderer = D3DRenderer.ForComposition(Math.Max(1, (int)panel.ActualWidth), Math.Max(1, (int)panel.ActualHeight), 4);
        _renderer.MaterialSource = new LibraryTextures(new ArchiveMaterialSource(index), library);
        _renderer.ParticleMeshSource = async hash => index.Find(hash) is null ? null : await index.ReadMeshConcurrentAsync(hash, default, 64L << 20);
        SwapChainPanels.Set(_panel, _renderer.SwapChain.NativePointer);
        _panel.PointerPressed += (_, e) =>
        {
            var point = e.GetCurrentPoint(_panel);
            _panning = point.Properties.IsRightButtonPressed || point.Properties.IsMiddleButtonPressed;
            _dragging = _panel.CapturePointer(e.Pointer); _last = point.Position;
            _panel.Focus(Microsoft.UI.Xaml.FocusState.Pointer);
        };
        _panel.PointerMoved += (_, e) =>
        {
            if (!_dragging) return;
            var p = e.GetCurrentPoint(_panel).Position;
            float dx = (float)(p.X - _last.X), dy = (float)(p.Y - _last.Y); _last = p;
            if (_panning) _camera.Pan(-dx * _camera.Distance * .0016f, dy * _camera.Distance * .0016f);
            else _camera.Orbit(-dx * .008f, dy * .008f);
        };
        _panel.PointerReleased += (_, e) => { _dragging = false; _panel.ReleasePointerCapture(e.Pointer); };
        _panel.PointerCaptureLost += (_, _) => _dragging = false;
        _panel.PointerWheelChanged += (_, e) => _camera.Zoom(e.GetCurrentPoint(_panel).Properties.MouseWheelDelta / 120f);
    }

    // The effect as it now is (after every edit): played again from where the time line was.
    public void Show(VfxAsset asset, bool restart = false)
    {
        float at = restart ? 0 : Time;
        _asset = asset;
        _system = VfxCompiler.ToSystem(asset, editor: true);
        _effect = VfxCompiler.ToEffect(asset);
        Emitters = (_system.Emitters.Count(e => e.Drawable), _system.Emitters.Length);
        Seek(at);
    }

    public void Restart() => Seek(0);

    // Back to time t of the effect: played from its start in fixed steps (same draws, same particles).
    public void Seek(float t)
    {
        if (_system is null || _effect is null) return;
        var system = _system;
        _playback = new FxPlayback(_effect, p => p == system.Path ? system : _index.ReadParticleSystem(p), 7) { Replay = false };
        _cache.Clear();
        _motionTime = 0;
        t = Math.Clamp(t, 0, 600);
        const float step = 1f / 60;
        var eye = Coordinates.ViewToGame(_camera.Eye);
        for (float done = 0; done + step <= t; done += step) { _motionTime += step; _playback.Step(step, EmitterFrame(), eye); }
    }

    // The camera on what is seen of the effect: where its particles go over its first seconds,
    // weighed by how much each shows (area and opacity), so that a few sparks flying far do not
    // shrink the fire they come from. The grid's centre stays in view.
    public void FrameEffect()
    {
        if (_system is null || _effect is null) return;
        var system = _system;
        var trial = new FxPlayback(_effect, p => p == system.Path ? system : _index.ReadParticleSystem(p), 7) { Replay = false };
        var samples = new List<(Vector3 At, float Weight, float Size)>();
        var eye = new Vector3(0, -8, 2);
        for (int step = 0; step < 90; step++)
        {
            trial.Step(1f / 30, Matrix4x4.Identity, eye);
            if (step % 3 != 0) continue;
            foreach (var instance in trial.Systems)
                foreach (var emitter in instance.Emitters)
                {
                    if (!emitter.Emitter.Drawable) continue;
                    for (int i = 0; i < emitter.Count; i++)
                    {
                        ref var p = ref emitter.Particles[i];
                        var at = Coordinates.GameToView(emitter.WorldPosition(p, Matrix4x4.Identity));
                        float size = MathF.Min(MathF.Max(MathF.Abs(p.Size.X), MathF.Abs(p.Size.Y)), 40);
                        if (!float.IsFinite(at.X + at.Y + at.Z) || at.Length() > 500 || size <= 0) continue;
                        samples.Add((at, size * size * Math.Clamp(p.Alpha, .05f, 1), size));
                    }
                }
        }
        var centre = new Vector3(0, .5f, 0); float radius = 1;
        if (samples.Count > 0)
        {
            float total = samples.Sum(x => x.Weight), mean = 0; centre = Vector3.Zero;
            foreach (var (at, weight, size) in samples) { centre += at * (weight / total); mean += size * (weight / total); }
            float spread = 0;
            foreach (var (at, weight, _) in samples) spread += Vector3.DistanceSquared(at, centre) * (weight / total);
            radius = MathF.Max(MathF.Sqrt(spread) * 1.6f + mean, .3f);
        }
        _camera.Frame(new Bounds3(centre - new Vector3(radius), centre + new Vector3(radius)));
        _camera.Distance = Math.Clamp(radius * 3.4f, .8f, 300);
    }

    public void SetView(float yawDegrees, float pitchDegrees, float? distance = null)
    {
        _camera.Yaw = yawDegrees * MathF.PI / 180; _camera.Pitch = Math.Clamp(pitchDegrees * MathF.PI / 180, -1.5f, 1.5f);
        if (distance is { } d) _camera.Distance = Math.Clamp(d, .2f, 500);
    }
    public (float Yaw, float Pitch, float Distance) View => (_camera.Yaw * 180 / MathF.PI, _camera.Pitch * 180 / MathF.PI, _camera.Distance);

    // Where the emitter stands this moment (game space): moved along the chosen path.
    private Matrix4x4 EmitterFrame()
    {
        float t = _motionTime * MotionSpeed;
        switch (Motion)
        {
            case MotionKind.Circle:
            {
                float r = 2.5f, a = t / r;
                var at = new Vector3(MathF.Cos(a) * r, MathF.Sin(a) * r, 1);
                return Matrix4x4.CreateRotationZ(a + MathF.PI) * Matrix4x4.CreateTranslation(at);
            }
            case MotionKind.Line:
            {
                float span = 8, x = (t % (2 * span)); x = x < span ? x - span / 2 : span * 1.5f - x;
                return Matrix4x4.CreateTranslation(x, 0, 1);
            }
            default: return Matrix4x4.Identity;
        }
    }

    private void OnRendering(object? sender, object e)
    {
        try { Render(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Fail(ex); }
    }

    private void Render()
    {
        if (Failed) return;
        double now = _clock.Elapsed.TotalSeconds; float dt = (float)Math.Min(.1, now - _lastTime); _lastTime = now;
        if (!Active || _panel.ActualWidth < 2 || _panel.ActualHeight < 2) return;
        float sx = _panel.CompositionScaleX, sy = _panel.CompositionScaleY;
        int w = (int)Math.Ceiling(_panel.ActualWidth * sx), h = (int)Math.Ceiling(_panel.ActualHeight * sy);
        try
        {
            if (w != _renderer.Width || h != _renderer.Height)
            {
                _renderer.Resize(w, h);
                using var swap2 = _renderer.SwapChain.QueryInterfaceOrNull<Vortice.DXGI.IDXGISwapChain2>();
                if (swap2 is not null) swap2.MatrixTransform = new Matrix3x2(1 / sx, 0, 0, 1 / sy, 0, 0);
            }
            _batches.Clear(); int particles = 0;
            var toWorld = EmitterFrame();
            if (_playback is { } playback)
            {
                if (Playing)
                {
                    float step = dt * Speed;
                    _motionTime += step;
                    toWorld = EmitterFrame();
                    playback.Step(step, toWorld, Coordinates.ViewToGame(_camera.Eye), Sound is { } sound ? name => sound(name, toWorld.Translation) : null);
                    // The time line loops: a one-shot starts again once its length (and its particles) are over.
                    if (LoopPlayback && _asset is { Loop: false } a && playback.Time >= a.Length && playback.ParticleCount == 0) Seek(0);
                }
                FxBatches.Collect(playback, _cache, toWorld, _batches, ref particles, 60000);
            }
            Particles = particles;
            _renderer.Particles = _batches;
            DrawGuides(toWorld);
            _renderer.ResizeScene(w, h);
            _renderer.RenderEffectScene(_camera, Background);
            _renderer.PresentSceneAsBackground();
            _renderer.Present();
            _fpsFrames++;
            if (now - _fpsSince >= .5) { Fps = _fpsFrames / (now - _fpsSince); _fpsFrames = 0; _fpsSince = now; }
            Frame?.Invoke();
        }
        catch (SharpGen.Runtime.SharpGenException ex) when (_renderer.RemovedReason() is null) { _ = ex; }
    }

    // --- Grid and gizmos (view space, Y up) --------------------------------------------------------

    private static readonly Vector4 GridMinor = new(1, 1, 1, .05f), GridMajor = new(1, 1, 1, .13f), Shape = new(.35f, .85f, 1, .55f), ShapeDim = new(.35f, .85f, 1, .2f);

    private void DrawGuides(Matrix4x4 toWorld)
    {
        var lines = _renderer.SceneLines; lines.Clear();
        var overlay = _renderer.OverlayLines; overlay.Clear();
        if (ShowGrid)
        {
            const int half = 10;
            for (int i = -half; i <= half; i++)
            {
                var color = i == 0 ? GridMajor : i % 5 == 0 ? GridMajor * new Vector4(1, 1, 1, .7f) : GridMinor;
                lines.Add(new(new(i, 0, -half), new(i, 0, half), i == 0 ? new(.30f, .50f, .95f, .45f) : color));    // along game Y (blue)
                lines.Add(new(new(-half, 0, i), new(half, 0, i), i == 0 ? new(.90f, .32f, .30f, .45f) : color));    // along game X (red)
            }
            // A person for scale: 1.8 m, beside the effect.
            var foot = new Vector3(1.6f, 0, 0);
            lines.Add(new(foot, foot + new Vector3(0, 1.8f, 0), new(1, 1, 1, .18f)));
            Circle(lines, foot + new Vector3(0, 1.62f, 0), Vector3.UnitX, Vector3.UnitY, .11f, new(1, 1, 1, .18f), 16);
        }
        if (_asset is null) return;
        if (ShowShapes)
        {
            // The emitter's frame: a small axis triad at its origin.
            var o = Coordinates.GameToView(toWorld.Translation);
            overlay.Add(new(o, o + Coordinates.GameToView(Vector3.TransformNormal(Vector3.UnitX * .25f, toWorld)), new(.9f, .3f, .3f, .9f)));
            overlay.Add(new(o, o + Coordinates.GameToView(Vector3.TransformNormal(Vector3.UnitY * .25f, toWorld)), new(.4f, .8f, .35f, .9f)));
            overlay.Add(new(o, o + Coordinates.GameToView(Vector3.TransformNormal(Vector3.UnitZ * .25f, toWorld)), new(.3f, .55f, 1, .9f)));
            for (int i = 0; i < _asset.Emitters.Count; i++)
            {
                var e = _asset.Emitters[i];
                if (!e.Enabled) continue;
                bool bright = HighlightEmitter < 0 || HighlightEmitter == i;
                foreach (var m in e.Modules.Where(m => m.Enabled)) DrawShape(bright ? overlay : lines, m, toWorld, bright ? Shape : ShapeDim);
            }
            foreach (var light in _asset.Lights.Where(l => l.Enabled))
            {
                var at = Coordinates.GameToView(Vector3.Transform(new Vector3(light.Offset[0], light.Offset[1], light.Offset[2]), toWorld));
                var c = new Vector4(light.Color[0], light.Color[1], light.Color[2], .5f);
                float r = light.Radius.Magnitude(1);
                Circle(lines, at, Vector3.UnitX, Vector3.UnitZ, r, c with { W = .18f }, 48);
                for (int k = 0; k < 3; k++) { var axis = k == 0 ? Vector3.UnitX : k == 1 ? Vector3.UnitY : Vector3.UnitZ; overlay.Add(new(at - axis * .08f, at + axis * .08f, c)); }
            }
        }
        if (ShowBounds)
        {
            var b = VfxCompiler.Bounds(_asset);
            Box(lines, Coordinates.GameToView(toWorld.Translation), new(b.Max.X, b.Max.Z, b.Max.Y), new(1, .8f, .3f, .25f));
        }
    }

    private static void DrawShape(List<DebugLine> lines, VfxModule m, Matrix4x4 toWorld, Vector4 color)
    {
        bool world = m.Flag("world_space");
        var frame = world ? Matrix4x4.CreateTranslation(toWorld.Translation) : toWorld;
        Vector3 P(Vector3 game) => Coordinates.GameToView(Vector3.Transform(game, frame));
        Vector3 D(Vector3 game) => Coordinates.GameToView(Vector3.TransformNormal(game, frame));
        var centre = P(Vector3.Zero);
        switch (m.Kind)
        {
            case FxModuleKind.SpawnSphere:
            {
                float outer = m.Value("outer_radius").Magnitude(1), inner = m.Value("inner_radius").Magnitude(1);
                foreach (float r in inner > .001f ? new[] { outer, inner } : [outer])
                {
                    Circle(lines, centre, D(Vector3.UnitX), D(Vector3.UnitY), r, color, 40);
                    Circle(lines, centre, D(Vector3.UnitX), D(Vector3.UnitZ), r, color, 40);
                    Circle(lines, centre, D(Vector3.UnitY), D(Vector3.UnitZ), r, color, 40);
                }
                break;
            }
            case FxModuleKind.SpawnCircle:
            {
                var n = new Vector3(m.Number("normal", 0), m.Number("normal", 1), m.Number("normal", 2));
                var f = VfxCatalog.CircleFrame(n);
                var u = D(new(f.M11, f.M12, f.M13)); var v = D(new(f.M21, f.M22, f.M23));
                Circle(lines, centre, u, v, m.Value("outer_radius").Magnitude(1), color, 48);
                float inner = m.Value("inner_radius").Magnitude(1);
                if (inner > .001f) Circle(lines, centre, u, v, inner, color, 48);
                break;
            }
            case FxModuleKind.SpawnBox:
            {
                var x = m.Value("extents"); var size = new Vector3(MathF.Abs(x.A[0]), MathF.Abs(x.A[1]), MathF.Abs(x.A[2]));
                if (x.Mode != FxValue.Mode.Constant) size = Vector3.Max(size, new(MathF.Abs(x.B[0]), MathF.Abs(x.B[1]), MathF.Abs(x.B[2])));
                var corners = new Vector3[8];
                for (int i = 0; i < 8; i++) corners[i] = P(new((i & 1) == 0 ? -size.X : size.X, (i & 2) == 0 ? -size.Y : size.Y, (i & 4) == 0 ? -size.Z : size.Z));
                foreach (var (a, b) in new[] { (0, 1), (2, 3), (4, 5), (6, 7), (0, 2), (1, 3), (4, 6), (5, 7), (0, 4), (1, 5), (2, 6), (3, 7) }) lines.Add(new(corners[a], corners[b], color));
                break;
            }
            case FxModuleKind.Position:
            {
                var off = m.Value("offset");
                var at = P(new(off.A[0], off.A[1], off.A[2]));
                lines.Add(new(centre, at, color with { W = color.W * .6f }));
                break;
            }
            case FxModuleKind.Velocity:
            {
                // The direction particles leave in (the middle of the range), as an arrow.
                var v = m.Value("velocity"); var mid = (new Vector3(v.A[0], v.A[1], v.A[2]) + (v.Mode == FxValue.Mode.Random ? new Vector3(v.B[0], v.B[1], v.B[2]) : new Vector3(v.A[0], v.A[1], v.A[2]))) * .5f * m.Number("scale");
                if (mid.LengthSquared() < 1e-6f) break;
                var dir = D(Vector3.Normalize(mid)) * MathF.Min(.6f, .15f + mid.Length() * .1f);
                var arrow = new Vector4(1, .75f, .3f, color.W);
                lines.Add(new(centre, centre + dir, arrow));
                var side = Vector3.Normalize(Vector3.Cross(dir, MathF.Abs(dir.Y) < .9f ? Vector3.UnitY : Vector3.UnitX)) * dir.Length() * .15f;
                lines.Add(new(centre + dir, centre + dir * .8f + side, arrow)); lines.Add(new(centre + dir, centre + dir * .8f - side, arrow));
                break;
            }
        }
    }

    private static void Circle(List<DebugLine> lines, Vector3 centre, Vector3 u, Vector3 v, float r, Vector4 color, int segments)
    {
        if (r <= 1e-4f) return;
        var prev = centre + u * r;
        for (int i = 1; i <= segments; i++)
        {
            float a = i * MathF.Tau / segments;
            var next = centre + (u * MathF.Cos(a) + v * MathF.Sin(a)) * r;
            lines.Add(new(prev, next, color)); prev = next;
        }
    }

    private static void Box(List<DebugLine> lines, Vector3 c, Vector3 half, Vector4 color)
    {
        var p = new Vector3[8];
        for (int i = 0; i < 8; i++) p[i] = c + new Vector3((i & 1) == 0 ? -half.X : half.X, (i & 2) == 0 ? -half.Y : half.Y, (i & 4) == 0 ? -half.Z : half.Z);
        foreach (var (a, b) in new[] { (0, 1), (2, 3), (4, 5), (6, 7), (0, 2), (1, 3), (4, 6), (5, 7), (0, 4), (1, 5), (2, 6), (3, 7) }) lines.Add(new(p[a], p[b], color));
    }

    private void Fail(Exception ex)
    {
        if (Failed) return;
        Failed = true; Active = false;
        CompositionTarget.Rendering -= OnRendering;
        SwapChainPanels.Detach(_panel);
        Failure = _renderer.RemovedReason() ?? ex.GetType().Name + ": " + ex.Message;
        App.TraceLine($"VFX viewport stopped: {Failure}");
        App.WriteCrash(ex);
    }

    // The frame as pixels (BGRA, rows top to bottom): MCP screenshots, library thumbnails.
    public (byte[] Pixels, int Width, int Height)? Capture() { try { return _renderer.Capture(sceneOnly: true); } catch (Exception) { return null; } }
    public object Diagnostic() => new { particles = Particles, time = Time, fps = Math.Round(Fps, 1), failed = Failed, failure = Failure, renderer = _renderer.ParticleDiagnostic() };

    // The game's pictures, and those of the user's effects (PNG files of the library).
    private sealed class LibraryTextures(IMaterialSource game, VfxLibrary library) : IMaterialSource
    {
        public Task<MeshSurface?> ReadSurfaceAsync(ulong mesh, CancellationToken cancellation) => game.ReadSurfaceAsync(mesh, cancellation);
        public Task<MaskData?> ReadMaskAsync(ulong mask, int maximumSize, CancellationToken cancellation) => game.ReadMaskAsync(mask, maximumSize, cancellation);
        public Task<DecalMaterial?> ReadDecalAsync(ulong material, CancellationToken cancellation) => game.ReadDecalAsync(material, cancellation);
        public Task<TextureData?> ReadTextureAsync(ulong texture, int maximumSize, CancellationToken cancellation)
        {
            if (library.TextureFileByHash(texture) is not { } file) return game.ReadTextureAsync(texture, maximumSize, cancellation);
            return Task.Run<TextureData?>(() =>
            {
                try { return NCWE.Formats.Fx.VfxTextureFiles.Load(file, maximumSize); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
            }, cancellation);
        }
    }

    public void Dispose()
    {
        CompositionTarget.Rendering -= OnRendering;
        SwapChainPanels.Detach(_panel);
        _renderer.Dispose();
    }
}
