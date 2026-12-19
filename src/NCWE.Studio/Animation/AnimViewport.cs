// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NCWE.Core;
using NCWE.Core.Animation;
using NCWE.Core.Puppets;
using NCWE.Formats;
using NCWE.Formats.Puppets;
using NCWE.Render;
using NCWE.Studio.Viewport;

namespace NCWE.Studio.Animation;

// The animation studio's scene: the game's character (man or woman, the bodies Open77 animates)
// playing the animation being edited, on a ground grid with a 1.8 m figure for scale, with its
// skeleton, and the source's skeleton beside it to compare (turned and scaled as the retargeter
// sees it). Left drag orbits, right or middle drag pans, the wheel zooms; a click on a joint
// selects it (its key poses then show on the time line).
internal sealed class AnimViewport : IDisposable
{
    private readonly SwapChainPanel _panel;
    private readonly D3DRenderer _renderer;
    private readonly GameArchiveIndex _index;
    private readonly SceneCamera _camera = new() { Pitch = .18f, Yaw = .6f, Distance = 3.6f };
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private static readonly Dictionary<AnimBody, Task<PuppetModel>> Models = [];
    private PuppetModel? _model;
    private PuppetPose? _pose;
    private RigPoseBinder? _binder;
    private RigAnimation? _rest;
    private AnimBody _body = AnimBody.Male;
    private bool _dragging, _panning, _moved;
    private Windows.Foundation.Point _last, _pressed;
    private double _lastTime, _fpsSince;
    private int _fpsFrames;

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
    public bool ShowGrid { get; set; } = true;
    public bool ShowSkeleton { get; set; } = true;
    public bool ShowCharacter { get; set; } = true;
    public bool ShowSource { get; set; }
    public bool Follow { get; set; } = true;
    public bool RootMotion { get; set; } = true;
    public Vector3 Background { get; set; } = new(.047f, .055f, .07f);
    public double Fps { get; private set; }
    // Hitches: the longest gap between two frames over the last two seconds, and garbage
    // collections (gen0, gen2) since the scene started.
    public double WorstFrameMs { get; private set; }
    public (int Gen0, int Gen2) Collections => (GC.CollectionCount(0) - _gen0, GC.CollectionCount(2) - _gen2);
    private readonly int _gen0 = GC.CollectionCount(0), _gen2 = GC.CollectionCount(2);
    private double _worst, _worstSince;
    public bool Failed { get; private set; }
    public string Failure { get; private set; } = "";
    public string ModelStatus { get; private set; } = "";
    public string? SelectedJoint { get; set; }
    public event Action? Frame;
    public event Action<string?>? JointClicked;

    // What plays: one animation at a time, or a mix (a locomotion preview), set each frame by the workspace.
    public RigAnimation? Animation { get; set; }
    public float Time { get; set; }
    public IReadOnlyList<(RigAnimation Animation, float Time, float Weight)>? Mix { get; set; }
    // The source skeleton beside the character: its rest worlds and the frame's worlds (already turned and scaled).
    public (Vector3[] First, Vector3[] Now, int[] Parents)? SourceSkeleton { get; set; }

    public AnimBody Body
    {
        get => _body;
        set { if (_body == value) return; _body = value; _model = null; _pose = null; _binder = null; _rest = null; LoadModel(); }
    }

    public AnimViewport(SwapChainPanel panel, GameArchiveIndex index)
    {
        _panel = panel; _index = index;
        _renderer = D3DRenderer.ForComposition(Math.Max(1, (int)panel.ActualWidth), Math.Max(1, (int)panel.ActualHeight), 4);
        SwapChainPanels.Set(_panel, _renderer.SwapChain.NativePointer);
        _camera.Target = new Vector3(0, 1, 0);
        _panel.PointerPressed += (_, e) =>
        {
            var point = e.GetCurrentPoint(_panel);
            _panning = point.Properties.IsRightButtonPressed || point.Properties.IsMiddleButtonPressed;
            _dragging = _panel.CapturePointer(e.Pointer); _last = _pressed = point.Position; _moved = false;
            _panel.Focus(Microsoft.UI.Xaml.FocusState.Pointer);
        };
        _panel.PointerMoved += (_, e) =>
        {
            if (!_dragging) return;
            var p = e.GetCurrentPoint(_panel).Position;
            float dx = (float)(p.X - _last.X), dy = (float)(p.Y - _last.Y); _last = p;
            if (Math.Abs(p.X - _pressed.X) + Math.Abs(p.Y - _pressed.Y) > 4) _moved = true;
            if (_panning) _camera.Pan(-dx * _camera.Distance * .0016f, dy * _camera.Distance * .0016f);
            else _camera.Orbit(-dx * .008f, dy * .008f);
        };
        _panel.PointerReleased += (_, e) =>
        {
            _dragging = false; _panel.ReleasePointerCapture(e.Pointer);
            if (!_moved && !_panning) JointClicked?.Invoke(PickJoint(e.GetCurrentPoint(_panel).Position));
        };
        _panel.PointerCaptureLost += (_, _) => _dragging = false;
        _panel.PointerWheelChanged += (_, e) => _camera.Zoom(e.GetCurrentPoint(_panel).Properties.MouseWheelDelta / 120f);
        LoadModel();
    }

    private void LoadModel()
    {
        var body = _body;
        Task<PuppetModel> task;
        lock (Models)
        {
            if (!Models.TryGetValue(body, out task!))
                Models[body] = task = Task.Run(() => new PuppetReader(_index).ReadModel(PuppetProfiles.Cyberpunk(body == AnimBody.Female ? PuppetBody.Female : PuppetBody.Male)));
        }
        ModelStatus = Loc.T("Loading the character…");
        task.ContinueWith(t =>
        {
            _panel.DispatcherQueue.TryEnqueue(() =>
            {
                if (_body != body) return;
                if (t.IsCompletedSuccessfully)
                {
                    _model = t.Result; _pose = new PuppetPose(_model.Skeleton); _binder = new RigPoseBinder(_model.Skeleton, CyberpunkRig.Load(body));
                    ModelStatus = "";
                }
                else
                {
                    ModelStatus = Loc.F("The character could not be read: {0}", t.Exception?.GetBaseException().Message ?? "");
                    lock (Models) Models.Remove(body);
                }
            });
        }, TaskScheduler.Default);
    }

    public void Frame3D()
    {
        _camera.Target = new Vector3(HipsWorld().X, 1, HipsWorld().Z);
        _camera.Distance = 3.6f;
    }

    public void SetView(float yaw, float pitch, float distance) { _camera.Yaw = yaw; _camera.Pitch = pitch; _camera.Distance = Math.Clamp(distance, .5f, 40); }
    public (float Yaw, float Pitch, float Distance) View => (_camera.Yaw, _camera.Pitch, _camera.Distance);

    private Vector3 HipsWorld()
    {
        if (_pose is null || _binder is null) return Vector3.Zero;
        return _binder.JointPosition(_pose, _binder.Rig.Hips) ?? Vector3.Zero;
    }

    private void OnRendering(object? sender, object e)
    {
        try { Render(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Fail(ex); }
    }

    private void Render()
    {
        if (Failed) return;
        double now = _clock.Elapsed.TotalSeconds;
        if (Active && _lastTime > 0) _worst = Math.Max(_worst, (now - _lastTime) * 1000);
        if (now - _worstSince >= 2) { WorstFrameMs = _worst; _worst = 0; _worstSince = now; }
        _lastTime = now;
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
            var lines = _renderer.SceneLines; lines.Clear();
            var overlay = _renderer.OverlayLines; overlay.Clear();
            if (_model is not null && _pose is not null && _binder is not null)
            {
                if (Mix is { } mix) _binder.Apply(_pose, mix, RootMotion);
                else if (Animation is { } a && ReferenceEquals(a.Rig, _binder.Rig)) _binder.Apply(_pose, a, Time, RootMotion);
                else _binder.Apply(_pose, _rest ??= RigAnimation.Rest(_binder.Rig, 30, 1), 0, false);
                _renderer.Puppets = ShowCharacter ? [new PuppetRenderInstance(_model, _pose, Matrix4x4.Identity) { Opacity = ShowSkeleton ? .82f : 1 }] : [];
                if (Follow)
                {
                    var hips = HipsWorld();
                    var target = new Vector3(hips.X, Math.Clamp(hips.Y, .6f, 1.4f), hips.Z);
                    _camera.Target = Vector3.Lerp(_camera.Target, target, .15f);
                }
                if (ShowSkeleton) DrawSkeleton(overlay);
            }
            else _renderer.Puppets = [];
            DrawGuides(lines);
            if (ShowSource && SourceSkeleton is { } source) DrawSource(overlay, source);
            _renderer.ResizeScene(w, h);
            _renderer.RenderAnimationScene(_camera, Background);
            _renderer.PresentSceneAsBackground();
            _renderer.Present();
            _fpsFrames++;
            if (now - _fpsSince >= .5) { Fps = _fpsFrames / (now - _fpsSince); _fpsFrames = 0; _fpsSince = now; }
            Frame?.Invoke();
        }
        catch (SharpGen.Runtime.SharpGenException ex) when (_renderer.RemovedReason() is null) { _ = ex; }
    }

    private static readonly Vector4 GridMinor = new(1, 1, 1, .05f), GridMajor = new(1, 1, 1, .13f), Bone = new(.35f, .85f, 1, .9f), Selected = new(1, .62f, .2f, 1), SourceBone = new(.95f, .45f, .85f, .85f);

    private void DrawGuides(List<DebugLine> lines)
    {
        if (!ShowGrid) return;
        const int half = 10;
        for (int i = -half; i <= half; i++)
        {
            var color = i == 0 ? GridMajor : i % 5 == 0 ? GridMajor * new Vector4(1, 1, 1, .7f) : GridMinor;
            lines.Add(new(new(i, 0, -half), new(i, 0, half), color));
            lines.Add(new(new(-half, 0, i), new(half, 0, i), color));
        }
        // A person for scale: 1.8 m, beside the character.
        var foot = new Vector3(-1.2f, 0, 0);
        lines.Add(new(foot, foot + new Vector3(0, 1.8f, 0), new(1, 1, 1, .18f)));
    }

    private void DrawSkeleton(List<DebugLine> overlay)
    {
        if (_pose is null || _binder is null) return;
        var rig = _binder.Rig;
        foreach (int j in rig.Joints)
        {
            int parent = rig.Bones[j].Parent;
            if (parent < 0 || !rig.IsJoint(parent) || rig.Bones[parent].Name is "Root" or "Trajectory") continue;
            if (_binder.JointPosition(_pose, j) is not { } a || _binder.JointPosition(_pose, parent) is not { } b) continue;
            bool selected = rig.Bones[j].Name == SelectedJoint;
            overlay.Add(new(b, a, selected ? Selected : Bone));
        }
        if (SelectedJoint is { } name && rig.Names.TryGetValue(name, out int s) && _binder.JointPosition(_pose, s) is { } at)
            Cross(overlay, at, .045f, Selected);
    }

    private static void DrawSource(List<DebugLine> overlay, (Vector3[] First, Vector3[] Now, int[] Parents) source)
    {
        for (int i = 0; i < source.Now.Length; i++)
            if (source.Parents[i] >= 0) overlay.Add(new(source.Now[source.Parents[i]], source.Now[i], SourceBone));
    }

    private static void Cross(List<DebugLine> lines, Vector3 p, float s, Vector4 color)
    {
        lines.Add(new(p - Vector3.UnitX * s, p + Vector3.UnitX * s, color));
        lines.Add(new(p - Vector3.UnitY * s, p + Vector3.UnitY * s, color));
        lines.Add(new(p - Vector3.UnitZ * s, p + Vector3.UnitZ * s, color));
    }

    // The joint nearest the pointer on screen (within 14 pixels).
    private string? PickJoint(Windows.Foundation.Point point)
    {
        if (_pose is null || _binder is null || _panel.ActualWidth < 2) return null;
        var frame = _camera.GetFrame((float)(_panel.ActualWidth / _panel.ActualHeight), false);
        string? best = null; double nearest = 14;
        foreach (int j in _binder.Rig.Joints)
        {
            if (_binder.JointPosition(_pose, j) is not { } p) continue;
            var clip = Vector4.Transform(new Vector4(p, 1), frame.ViewProjection);
            if (clip.W <= 1e-4f) continue;
            double x = (clip.X / clip.W * .5 + .5) * _panel.ActualWidth, y = (1 - (clip.Y / clip.W * .5 + .5)) * _panel.ActualHeight;
            double d = Math.Sqrt((x - point.X) * (x - point.X) + (y - point.Y) * (y - point.Y));
            string name = _binder.Rig.Bones[j].Name;
            if (d < nearest && name is not ("Root" or "Trajectory" or "reference_joint")) { nearest = d; best = name; }
        }
        return best;
    }

    private void Fail(Exception ex)
    {
        if (Failed) return;
        Failed = true; Active = false;
        CompositionTarget.Rendering -= OnRendering;
        SwapChainPanels.Detach(_panel);
        Failure = _renderer.RemovedReason() ?? ex.GetType().Name + ": " + ex.Message;
        App.TraceLine($"Animation viewport stopped: {Failure}");
        App.WriteCrash(ex);
    }

    public (byte[] Pixels, int Width, int Height)? Capture() { try { return _renderer.Capture(sceneOnly: true); } catch (Exception) { return null; } }

    public void Dispose()
    {
        CompositionTarget.Rendering -= OnRendering;
        SwapChainPanels.Detach(_panel);
        _renderer.Dispose();
    }
}
