// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using NCWE.Core;
using NCWE.Core.Puppets;
using NCWE.Formats;
using NCWE.Formats.Puppets;
using NCWE.Render;

namespace NCWE.Studio.Session;

internal sealed partial class StudioSession
{
    public bool PuppetEnabled { get; set; } = true;
    public PuppetBody PuppetBody { get; set; }
    public bool PuppetSkeletonVisible { get; set; }
    public bool PuppetXray { get; set; }
    public float PuppetOpacity { get; set; } = 1;
    public PuppetPlayback PuppetPlayback { get; } = new();
    public NifAnimationOption[] PuppetOptions { get; private set; } = [];
    public NifAnimationOption? PuppetOption { get; private set; }
    public string PuppetStatus { get; private set; } = "";
    public string[] PuppetDiagnostics { get; private set; } = [];
    public bool PuppetLoading => _puppetTask is { IsCompleted: false };
    public long PuppetVersion { get; private set; }
    public double PuppetDuration { get; private set; }
    public bool PuppetReady => _puppetPose is not null && _puppetClip is not null;
    private string? _puppetChoice;
    private PuppetPose? _puppetPose;
    private PuppetClip? _puppetClip;
    private PuppetModel? _puppetModel;
    private Matrix4x4 _puppetTransform;
    private double _puppetTime = double.NaN;
    private (GameArchiveIndex? Index, string? Id, string? Settings, PuppetBody Body, string? Choice) _puppetKey;
    private CancellationTokenSource? _puppetCancellation;
    private readonly SemaphoreSlim _puppetWorker = new(1, 1);
    private readonly List<Task<PuppetLoad>> _puppetTasks = [];
    private Task<PuppetLoad>? _puppetTask;
    private sealed record PuppetLoad(PuppetModel? Model, PuppetClip? Clip, NifAnimationOption? Option, NifAnimationOptions Options);
    // Accessed only under _puppetWorker; clips are bounded, models are shared.
    private GameArchiveIndex? _puppetCacheIndex;
    private NifAnimationResolver? _puppetResolver;
    private readonly Dictionary<string, PuppetModel> _puppetModels = [];
    private readonly Dictionary<string, PuppetClip> _puppetClips = [];

    public object PuppetState() => new
    {
        enabled = PuppetEnabled, target = _puppetKey.Id, body = PuppetBody.ToString(), ready = PuppetReady, loading = PuppetLoading,
        status = PuppetStatus, diagnostics = PuppetDiagnostics, time = PuppetPlayback.Time, duration = PuppetDuration,
        playing = PuppetPlayback.Playing, loop = PuppetPlayback.Loop, speed = PuppetPlayback.Speed,
        opacity = PuppetOpacity, skeleton = PuppetSkeletonVisible, xray = PuppetXray,
        animation = PuppetOption?.Id, source = _puppetClip?.Resource, rig = _puppetClip?.Rig,
        model = _puppetModel?.Name, modelRig = _puppetModel?.Rig, character = SelectedPopulationActivity()?.Record,
        options = PuppetOptions.Select(o => new { id = o.Id, name = o.Animation, phase = o.Phase, bank = o.Bank, workspot = o.Workspot }),
        gpuBytes = _renderer.PuppetGpuBytes, triangles = _puppetModel?.TriangleCount ?? 0,
        bones = _puppetPose is not { } pose ? new Dictionary<string, float[]>() : pose.Skeleton.ByName
            .Where(b => b.Key is "Root" or "Hips" or "Head" or "LeftHand" or "RightHand" or "LeftFoot" or "RightFoot")
            .ToDictionary(b => b.Key, b => { var p = Coordinates.ViewToGame(Vector3.Transform(pose.World[b.Value].Translation, _puppetTransform)); return new[] { p.X, p.Y, p.Z }; })
    };

    public void ChoosePuppetAnimation(string id)
    {
        if (!PuppetOptions.Any(o => o.Id == id)) throw new ArgumentException("Unknown NIF preview animation.");
        _puppetChoice = id;
    }
    public void SeekPuppet(double time)
    {
        PuppetPlayback.Playing = false; PuppetPlayback.Seek(time, PuppetDuration);
        SamplePuppetPose();
    }
    // Automation can change the target and inspect readiness in the same call,
    // before the next viewport tick. Refresh without advancing the clock.
    public void RefreshPuppet() => UpdatePuppet(double.IsFinite(_puppetTime) ? _puppetTime : 0);
    public void FramePuppet()
    {
        if (_puppetPose is not { } pose || _puppetModel is not { } model) return;
        Camera.Fit(PuppetDeformation.Bounds(model, pose, _puppetTransform), (float)_renderer.SceneWidth / Math.Max(1, _renderer.SceneHeight), margin: 1.2f);
    }

    private void UpdatePuppet(double now)
    {
        var selected = Selected;
        var actor = PuppetEnabled ? SelectedPopulationActivity() : null;
        var character = actor is null ? null : PopulationCharacter(actor.Record);
        var nif = PuppetEnabled ? selected?.ElementProperties?.Interaction : null;
        string? workspot = actor?.Spot.ElementProperties?.Resource ?? (PuppetEnabled && selected?.ElementProperties?.Kind == ElementKind.Workspot ? selected.ElementProperties.Resource : null);
        bool active = nif is not null || workspot is not null;
        var key = (Index: Index, Id: active ? selected!.Id : null, Settings: actor is not null ? workspot + "|" + actor.Spot.Id + "|" + actor.Record + "|" + actor.Appearance + "|" + character?.Template
            : workspot ?? (nif is null ? null : nif.Type + "|" + nif.SettingsJson), Body: PuppetBody, Choice: _puppetChoice);
        if (_puppetKey.Id != key.Id) { _puppetChoice = null; key.Choice = null; }
        if (key != _puppetKey)
        {
            _puppetKey = key;
            _puppetCancellation?.Cancel(); _puppetCancellation?.Dispose(); _puppetCancellation = null;
            _puppetTask = null; _puppetPose = null; _puppetClip = null; _puppetModel = null; PuppetOption = null; PuppetOptions = [];
            PuppetDuration = 0; PuppetPlayback.Seek(0, 0); PuppetDiagnostics = []; PuppetVersion++;
            if (!active) PuppetStatus = "";
            else if (nif is not null && !NifCatalog.Get(nif.Type).Workspot) PuppetStatus = Loc.T("This interaction has no character animation.");
            else if (Index is not { } index) PuppetStatus = Loc.T("Choose a game installation to preview animations.");
            else
            {
                PuppetStatus = Loc.T("Loading character and animation…");
                _puppetCancellation = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
                var cancellation = _puppetCancellation.Token; var body = PuppetBody; var choice = _puppetChoice;
                _puppetTask = Task.Run(async () =>
                {
                    await _puppetWorker.WaitAsync(cancellation).ConfigureAwait(false);
                    try
                    {
                        if (!ReferenceEquals(_puppetCacheIndex, index))
                        {
                            _puppetCacheIndex = index; _puppetModels.Clear(); _puppetClips.Clear(); _puppetResolver = new(index);
                        }
                        var actorSource = character is null ? null : index.CharacterPuppet(character.Template, actor!.Appearance);
                        if (actorSource?.Rigs.Any(r => r.Contains(@"\woman_base\", StringComparison.Ordinal)) == true) body = PuppetBody.Female;
                        var options = workspot is not null ? _puppetResolver!.ResolveWorkspot(workspot, body, cancellation) : _puppetResolver!.Resolve(nif!, body, cancellation: cancellation);
                        if (actor is not null && actorSource is null) options = options with { Diagnostics = [.. options.Diagnostics, "The selected character has no available skin model; showing the standard preview body."] };
                        var option = options.Options.FirstOrDefault(o => o.Id == choice) ?? options.Options.FirstOrDefault();
                        if (option is null) return new PuppetLoad(null, null, null, options);
                        var reader = new PuppetReader(index);
                        string modelKey = actorSource is null ? body.ToString() : character!.Template + "|" + actor!.Appearance;
                        if (!_puppetModels.TryGetValue(modelKey, out var model))
                        {
                            model = reader.ReadModel(actorSource ?? PuppetProfiles.Cyberpunk(body), cancellation);
                            if (_puppetModels.Count >= 8) _puppetModels.Remove(_puppetModels.Keys.First());
                            _puppetModels[modelKey] = model;
                        }
                        string clipKey = option.Bank + "|" + option.Animation;
                        if (!_puppetClips.TryGetValue(clipKey, out var clip))
                        {
                            clip = reader.ReadClip(option.Bank, option.Animation, cancellation: cancellation);
                            if (_puppetClips.Count >= 8) _puppetClips.Remove(_puppetClips.Keys.First());
                            _puppetClips[clipKey] = clip;
                        }
                        cancellation.ThrowIfCancellationRequested();
                        return new PuppetLoad(model, clip, option, options);
                    }
                    finally { _puppetWorker.Release(); }
                }, cancellation);
                _puppetTasks.Add(_puppetTask);
            }
        }
        if (_puppetTask is { IsCompleted: true } completed)
        {
            _puppetTask = null;
            try
            {
                var loaded = completed.GetAwaiter().GetResult();
                _puppetModel = loaded.Model; _puppetClip = loaded.Clip; PuppetOption = loaded.Option;
                PuppetOptions = loaded.Options.Options; PuppetDiagnostics = loaded.Options.Diagnostics.Concat(loaded.Clip?.Diagnostics ?? []).ToArray();
                _puppetPose = loaded.Model is { } model ? new(model.Skeleton) : null;
                if (loaded.Clip is { } clip && loaded.Option is { } option)
                {
                    double available = Math.Max(0, clip.Duration - option.ClipFront - option.ClipEnd) * Math.Max(.001f, option.Stretch);
                    PuppetDuration = option.Duration > 0 ? Math.Min(option.Duration, available) : available;
                    PuppetStatus = Loc.F("{0} · {1:0.00} s", Loc.T(option.Phase), PuppetDuration);
                }
                else PuppetStatus = Loc.T("No playable animation was found for this interaction.");
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { PuppetStatus = ex.Message; _puppetPose = null; }
            PuppetVersion++;
        }
        foreach (var finished in _puppetTasks.Where(t => t.IsCompleted && !ReferenceEquals(t, _puppetTask)).ToArray())
        { _ = finished.Exception; _puppetTasks.Remove(finished); }
        double elapsed = double.IsFinite(_puppetTime) ? Math.Clamp(now - _puppetTime, 0, .1) : 0; _puppetTime = now;
        if (!active || _puppetPose is not { } pose || _puppetClip is not { } animation || _puppetModel is not { } puppet || PuppetOption is not { } source)
        { _renderer.Puppets = []; return; }
        PuppetPlayback.Advance(elapsed, PuppetDuration);
        SamplePuppetPose();
        string targetId = actor?.Spot.Id ?? selected!.Id;
        var at = _previews is not null && _previews.TryGetValue(targetId, out var preview) ? preview : actor?.Spot.Transform ?? selected!.Transform;
        // NIF rotates offset positions, but adds Euler angles for offset orientation.
        // Reproduce that rule instead of silently using a different composition.
        var a = EulerAngles.FromQuaternion(at.Rotation); var b = EulerAngles.FromQuaternion(source.Offset.Rotation);
        var placement = new PlacementTransform(at.Position + Vector3.Transform(source.Offset.Position, at.Rotation),
            new EulerAngles(a.Yaw + b.Yaw, a.Pitch + b.Pitch, a.Roll + b.Roll).ToQuaternion(), Vector3.One);
        _puppetTransform = placement.ViewMatrix;
        _renderer.Puppets = [new(puppet, pose, _puppetTransform) { Opacity = PuppetOpacity, Xray = PuppetXray }];
    }

    private void SamplePuppetPose()
    {
        if (_puppetPose is { } pose && _puppetClip is { } clip && PuppetOption is { } source)
            pose.Sample(clip, source.ClipFront + (float)PuppetPlayback.Time / Math.Max(.001f, source.Stretch), source.RootMotion);
    }

    private void BuildPuppetOverlay()
    {
        if (!PuppetSkeletonVisible || _puppetPose is not { } pose || _renderer.Puppets.Count == 0) return;
        for (int i = 0; i < pose.World.Length; i++)
        {
            var bone = pose.Skeleton.Bones[i];
            if (bone.Parent < 0 || bone.Name.Contains('_') || bone.Name.StartsWith("Face", StringComparison.Ordinal)) continue;
            _renderer.OverlayLines.Add(new(Vector3.Transform(pose.World[bone.Parent].Translation, _puppetTransform),
                Vector3.Transform(pose.World[i].Translation, _puppetTransform), new(1, .8f, .25f, .8f)));
        }
    }

    private void StopPuppets()
    {
        _puppetCancellation?.Cancel();
        try { Task.WaitAll(_puppetTasks.ToArray()); } catch (AggregateException) { }
        _puppetCancellation?.Dispose(); _puppetCancellation = null;
        _puppetTasks.Clear(); _puppetTask = null; _puppetKey = default;
        _puppetPose = null; _puppetModel = null; _puppetClip = null; _renderer.Puppets = [];
        _puppetModels.Clear(); _puppetClips.Clear(); _puppetCacheIndex = null; _puppetResolver = null;
    }
}
