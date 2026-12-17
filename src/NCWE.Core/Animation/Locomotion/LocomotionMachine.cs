// SPDX-License-Identifier: GPL-3.0-only
namespace NCWE.Core.Animation.Locomotion;

// What the graph plays at a moment: up to eight clip samples (clip, time, weight), and the part of
// the body the game's own movement keeps (NativeWeight).
public sealed record LocomotionSample(string Clip, double Time, double Weight, string State);

public sealed record LocomotionSnapshot(string State, double Phase, string? From, string? Transition, string? LastTransition, double Mix,
    double Weight, double NativeWeight, LocomotionSample[] Samples, IReadOnlyDictionary<string, double> Parameters, bool Suspended);

// Open77's locomotion evaluator (presentation only: no movement, no game calls), as the client
// runs it: transitions by priority then order, smoothstep crossfades, phase-synchronised fades
// that share the cadence, blend1d between the two points around the parameter, blend2d over the
// four nearest points weighted by inverse squared distance, at most eight samples during a fade.
public sealed class LocomotionMachine
{
    private sealed class Cursor { public string State = ""; public double Phase; public Cursor Copy() => new() { State = State, Phase = Phase }; }
    private sealed record Weighted(string Clip, double Weight, double Speed);
    private sealed record Layer(Cursor Cursor, Weighted[] Weights, double Weight);

    private readonly LocomotionGraph _graph;
    private readonly Dictionary<string, LocomotionState> _states;
    private readonly Dictionary<string, LocomotionClip> _clips;
    private readonly LocomotionTransition[] _transitions;
    private readonly Dictionary<string, double> _parameters;
    private Cursor _current;
    private Cursor? _previous;
    private List<Layer> _outgoing = [];
    private LocomotionTransition? _transition;
    private double _fade;
    private string? _lastTransition;

    public LocomotionMachine(LocomotionGraph graph)
    {
        graph.RequireValid();
        _graph = graph;
        _states = graph.States.ToDictionary(s => s.Id, StringComparer.Ordinal);
        _clips = graph.Clips.ToDictionary(c => c.Id, StringComparer.Ordinal);
        _parameters = graph.Parameters.ToDictionary(p => p.Name, p => p.Default, StringComparer.Ordinal);
        _transitions = [.. graph.Transitions.Select((t, i) => (t, i)).OrderByDescending(x => x.t.Priority).ThenBy(x => x.i).Select(x => x.t)];
        _current = new Cursor { State = graph.Entry };
    }

    public static double Ease(double t) { t = Math.Clamp(t, 0, 1); return t * t * (3 - 2 * t); }
    private static double EaseIntegral(double time, double duration)
    {
        if (time >= duration) return time - duration * .5;
        double t = Math.Max(0, time / duration);
        return duration * (t * t * t - .5 * t * t * t * t);
    }

    public void Set(string name, double value)
    {
        var p = _graph.Parameters.FirstOrDefault(p => p.Name == name) ?? throw new ArgumentException("Unknown parameter: " + name);
        if (!double.IsFinite(value) || (p.Type != "float" && value is not (0 or 1))) throw new ArgumentException($"Invalid {p.Type} parameter: {name}");
        _parameters[name] = value;
    }

    private Weighted[] Weights(LocomotionState state)
    {
        var m = state.Motion;
        if (m.Type == "native") return [];
        if (m.Type == "clip") return [new(m.Clip, 1, 1)];
        double x = _parameters[m.Parameter];
        if (m.Type == "blend1d")
        {
            var points = m.Points.OrderBy(p => p.X).ToArray();
            if (x <= points[0].X) return [new(points[0].Clip, 1, points[0].Speed)];
            if (x >= points[^1].X) return [new(points[^1].Clip, 1, points[^1].Speed)];
            int i = Array.FindIndex(points, p => p.X >= x);
            var a = points[i - 1]; var b = points[i];
            double scale = Math.Max(1, Math.Max(Math.Abs(x), Math.Max(Math.Abs(a.X), Math.Abs(b.X))));
            double w = (x / scale - a.X / scale) / (b.X / scale - a.X / scale);
            return [.. new[] { new Weighted(a.Clip, 1 - w, a.Speed), new Weighted(b.Clip, w, b.Speed) }.Where(p => p.Weight > 1e-9)];
        }
        double y = _parameters[m.ParameterY];
        var near = m.Points.Select((p, i) => (p, d: Math.Sqrt((p.X - x) * (p.X - x) + (p.Y - y) * (p.Y - y)), i)).OrderBy(t => t.d).ThenBy(t => t.i).Take(4).ToArray();
        if (near[0].d < 1e-6) return [new(near[0].p.Clip, 1, near[0].p.Speed)];
        if (!double.IsFinite(near[0].d))
        {
            double scale = Math.Max(1, Math.Max(Math.Abs(x), Math.Max(Math.Abs(y), m.Points.Max(p => Math.Max(Math.Abs(p.X), Math.Abs(p.Y))))));
            near = [.. m.Points.Select((p, i) => (p, d: Math.Sqrt(Math.Pow(p.X / scale - x / scale, 2) + Math.Pow(p.Y / scale - y / scale, 2)), i)).OrderBy(t => t.d).ThenBy(t => t.i).Take(4)];
        }
        double nearest = near[0].d, total = near.Sum(t => Math.Pow(nearest / t.d, 2));
        return [.. near.Select(t => new Weighted(t.p.Clip, Math.Pow(nearest / t.d, 2) / total, t.p.Speed))];
    }

    private double Rate(Cursor cursor, Weighted[] weights)
    {
        var state = _states[cursor.State];
        double cycle = weights.Sum(p => { var clip = _clips[p.Clip]; return p.Weight * clip.Duration / (state.Loop ? clip.Cycles : 1) / p.Speed; });
        return cycle > 0 ? state.Speed / cycle : state.Speed;
    }

    private void Advance(Cursor cursor, double amount)
    {
        cursor.Phase += amount;
        if (!_states[cursor.State].Loop) cursor.Phase = Math.Min(1, cursor.Phase);
    }

    private IEnumerable<LocomotionSample> Sample(Cursor? cursor, double weight, Weighted[]? weights = null)
    {
        if (cursor is null || weight <= 0) yield break;
        var state = _states[cursor.State];
        foreach (var p in weights ?? Weights(state))
        {
            var clip = _clips[p.Clip];
            double phase = state.Loop ? ((cursor.Phase + clip.PhaseOffset) / clip.Cycles) % 1 : Math.Min(1, cursor.Phase);
            yield return new LocomotionSample(p.Clip, phase * clip.Duration, weight * p.Weight, state.Id);
        }
    }

    private List<Layer> VisibleLayers()
    {
        double mix = _transition is not null ? Ease(_fade / _transition.Duration) : 1;
        var layers = _transition is not null ? _outgoing.Select(l => l with { Cursor = l.Cursor.Copy(), Weight = l.Weight * (1 - mix) }).Where(l => l.Weight > 1e-9).ToList() : [];
        var weights = Weights(_states[_current.State]);
        if (mix > 1e-9 && weights.Length > 0) layers.Add(new Layer(_current.Copy(), weights, mix));
        return layers;
    }

    public LocomotionSnapshot Step(double dt, IReadOnlyDictionary<string, double>? inputs = null, bool suspended = false)
    {
        if (!double.IsFinite(dt) || dt is < 0 or > 1) throw new ArgumentException("A step lasts 0 to 1 second.");
        if (inputs is not null) foreach (var (k, v) in inputs) Set(k, v);
        if (suspended)
        {
            _current = new Cursor { State = _graph.Entry }; _previous = null; _outgoing = []; _transition = null; _fade = 0;
            return Snapshot(true);
        }
        double targetRate = Rate(_current, Weights(_states[_current.State]));
        double sharedRate = targetRate;
        bool synchronized = _transition is { SyncPhase: true } && _states[_current.State].Loop && _outgoing.Count > 0 && _outgoing.All(l => _states[l.Cursor.State].Loop);
        if (synchronized)
        {
            double total = _outgoing.Sum(l => l.Weight), sourceRate = _outgoing.Sum(l => l.Weight * Rate(l.Cursor, l.Weights));
            double duration = _transition!.Duration;
            double mix = dt > 0 ? (EaseIntegral(_fade + dt, duration) - EaseIntegral(_fade, duration)) / dt : Ease(_fade / duration);
            if (total > 0) sharedRate = (1 - mix) * sourceRate / total + mix * targetRate;
        }
        Advance(_current, dt * sharedRate);
        foreach (var layer in _outgoing) Advance(layer.Cursor, dt * (synchronized ? sharedRate : Rate(layer.Cursor, layer.Weights)));
        if (_transition is not null)
        {
            _fade += dt;
            if (_fade >= _transition.Duration) { _previous = null; _outgoing = []; _transition = null; }
        }
        var next = _transitions.FirstOrDefault(t => (t.From == "*" || t.From == _current.State) && t.To != _current.State && (_transition is null || t.Interrupt)
            && (t.ExitTime is null || _current.Phase >= t.ExitTime) && t.Conditions.All(c => Compare(_parameters[c.Parameter], c.Operator, c.Value)));
        if (next is not null)
        {
            var layers = next.Duration > 0 ? VisibleLayers() : [];
            var motion = _states[next.To].Motion;
            int targetSamples = motion.Type == "native" ? 0 : motion.Type == "clip" ? 1 : motion.Type == "blend1d" ? 2 : Math.Min(4, motion.Points.Length);
            if (next.Duration == 0 || layers.Sum(l => l.Weights.Length) + targetSamples <= 8)
            {
                _outgoing = layers; _previous = _current.Copy();
                _current = new Cursor { State = next.To, Phase = next.SyncPhase ? _current.Phase % 1 : 0 };
                _transition = next.Duration > 0 ? next : null; _fade = 0; _lastTransition = next.Id;
                if (_transition is null) { _previous = null; _outgoing = []; }
                foreach (var c in next.Conditions)
                    if (_graph.Parameters.FirstOrDefault(p => p.Name == c.Parameter)?.Type == "trigger") _parameters[c.Parameter] = 0;
            }
        }
        return Snapshot();
    }

    private static bool Compare(double a, string op, double b) => op switch { "gt" => a > b, "gte" => a >= b, "lt" => a < b, "lte" => a <= b, "eq" => a == b, "ne" => a != b, _ => false };

    public LocomotionSnapshot Snapshot(bool suspended = false)
    {
        double mix = _transition is not null ? Ease(_fade / _transition.Duration) : 1;
        var samples = suspended ? [] : (_transition is not null ? _outgoing.SelectMany(l => Sample(l.Cursor, l.Weight * (1 - mix), l.Weights)) : [])
            .Concat(Sample(_current, mix)).Where(s => s.Weight > 1e-9).ToArray();
        double weight = samples.Sum(s => s.Weight);
        return new LocomotionSnapshot(_current.State, _current.Phase, _previous?.State, _transition?.Id, _lastTransition, mix, weight, 1 - weight, samples,
            new Dictionary<string, double>(_parameters), suspended);
    }
}
