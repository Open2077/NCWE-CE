// SPDX-License-Identifier: GPL-3.0-only
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace NCWE.Core.Animation.Locomotion;

// Open77's custom locomotion graph (schema open77.locomotion/1, graph.locomotion.json of a
// locomotion package): parameters the client fills each frame (speed, direction, grounded,
// crouched, sprinting, mounted), clips, states (native, one clip, a 1D or 2D blend) and the
// transitions between them. The rules below are Open77's (CyberM LocomotionBindings); the
// evaluator (LocomotionMachine) reproduces the client's to preview a style in the studio.
public sealed record LocomotionParameter(string Name, string Type = "float", double Default = 0);
public sealed record LocomotionClip(string Id, string Name, double Duration, string Animation = "", int Cycles = 1, double PhaseOffset = 0);
public sealed record MotionPoint(string Clip, double X = 0, double Y = 0, double Speed = 1);

public sealed record LocomotionMotion
{
    public string Type { get; init; } = "native";
    public string Clip { get; init; } = "";
    public string Parameter { get; init; } = "speed";
    public string ParameterY { get; init; } = "directionY";
    public MotionPoint[] Points { get; init; } = [];
}

public sealed record LocomotionState
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public double X { get; init; }
    public double Y { get; init; }
    public bool Loop { get; init; } = true;
    public double Speed { get; init; } = 1;
    public LocomotionMotion Motion { get; init; } = new();
}

public sealed record LocomotionCondition(string Parameter, string Operator, double Value);

public sealed record LocomotionTransition
{
    public string Id { get; init; } = "";
    public string From { get; init; } = "";
    public string To { get; init; } = "";
    public double Duration { get; init; } = .15;
    public double? ExitTime { get; init; }
    public bool SyncPhase { get; init; }
    public bool Interrupt { get; init; }
    public int Priority { get; init; }
    public LocomotionCondition[] Conditions { get; init; } = [];
}

public sealed partial record LocomotionGraph
{
    public const string SchemaId = "open77.locomotion/1";
    // The parameters Open77's client fills (version 1 has no Lua call for others).
    public static readonly string[] RuntimeParameters = ["speed", "directionX", "directionY", "grounded", "crouched", "sprinting", "mounted"];

    public string Schema { get; init; } = SchemaId;
    public string Id { get; init; } = "custom_walk";
    public string Name { get; init; } = "Custom walk style";
    public string Entry { get; init; } = "idle";
    public LocomotionParameter[] Parameters { get; init; } = [];
    public LocomotionClip[] Clips { get; init; } = [];
    public LocomotionState[] States { get; init; } = [];
    public LocomotionTransition[] Transitions { get; init; } = [];

    public static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.Never };
    public string ToJson() => JsonSerializer.Serialize(this, Json);
    public static LocomotionGraph FromJson(string json) => JsonSerializer.Deserialize<LocomotionGraph>(json, Json) ?? throw new InvalidDataException("Empty locomotion graph.");

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_-]{0,63}$", RegexOptions.CultureInvariant)] private static partial Regex Identifier();
    public static bool IsIdentifier(string? id) => id is not null && Identifier().IsMatch(id);

    // A style to start from (the studio's New style): idle, walk / run, crouch and the game's own
    // movement for what the style does not cover (in the air, in a vehicle).
    public static LocomotionGraph Starter(string id = "custom_walk", string name = "Custom walk style")
    {
        static LocomotionState State(string id, string name, double x, double y) => new() { Id = id, Name = name, X = x, Y = y };
        static LocomotionCondition C(string p, string op, double v) => new(p, op, v);
        return new LocomotionGraph
        {
            Id = id, Name = name, Entry = "idle",
            Parameters =
            [
                new("speed", "float", 0), new("directionX", "float", 0), new("directionY", "float", 1), new("grounded", "bool", 1),
                new("crouched", "bool", 0), new("sprinting", "bool", 0), new("mounted", "bool", 0)
            ],
            States = [State("idle", "Idle", 40, 100), State("move", "Walk / Run", 300, 100), State("crouch", "Crouch", 300, 200), State("native", "Native fallback", 560, 20)],
            Transitions =
            [
                new() { Id = "air", From = "*", To = "native", Conditions = [C("grounded", "eq", 0)], Duration = 0, Interrupt = true, Priority = 100 },
                new() { Id = "vehicle", From = "*", To = "native", Conditions = [C("mounted", "eq", 1)], Duration = 0, Interrupt = true, Priority = 100 },
                new() { Id = "resume", From = "native", To = "idle", Conditions = [C("grounded", "eq", 1), C("mounted", "eq", 0)] },
                new() { Id = "start", From = "idle", To = "move", Conditions = [C("speed", "gt", .15), C("crouched", "eq", 0)] },
                new() { Id = "stop", From = "move", To = "idle", Conditions = [C("speed", "lt", .08)] },
                new() { Id = "crouch_idle", From = "idle", To = "crouch", Conditions = [C("crouched", "eq", 1)] },
                new() { Id = "crouch_move", From = "move", To = "crouch", Conditions = [C("crouched", "eq", 1)], SyncPhase = true },
                new() { Id = "stand", From = "crouch", To = "idle", Conditions = [C("crouched", "eq", 0)] }
            ]
        };
    }

    // A package of clips with no locomotion of its own: the game keeps moving the body, the clips
    // play when a server script asks (Open77.locomotion.playClip).
    public static LocomotionGraph ClipsOnly(string id, string name, IEnumerable<LocomotionClip> clips) => new()
    {
        Id = id, Name = name, Entry = "native",
        Parameters = [new("speed", "float", 0)],
        Clips = [.. clips],
        States = [new() { Id = "native", Name = "Native", X = 80, Y = 80 }],
        Transitions = []
    };

    public string[] Validate()
    {
        var errors = new List<string>();
        static bool Finite(double n) => double.IsFinite(n);
        HashSet<string> Ids(IEnumerable<string> ids, string label)
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in ids) if (!IsIdentifier(id) || !set.Add(id)) errors.Add($"Invalid or duplicate {label} identifier: {id}");
            return set;
        }
        if (Schema != SchemaId) errors.Add("Unsupported locomotion schema.");
        if (!IsIdentifier(Id)) errors.Add("A style's id must start with a letter or an underscore and hold at most 64 letters, digits, underscores or hyphens.");
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 120) errors.Add("A style's name must have 1 to 120 characters.");
        if (Parameters is null || Clips is null || States is null || Transitions is null) return [.. errors, "The graph's lists cannot be empty values."];
        if (Parameters.Length > 64 || Clips.Length > 128 || States.Length is < 1 or > 128 || Transitions.Length > 512) errors.Add("The graph is over Open77's limits (64 parameters, 128 clips and states, 512 transitions).");
        if (Parameters.Any(p => p is null) || Clips.Any(c => c is null) || States.Any(s => s is null) || Transitions.Any(t => t is null)) return [.. errors, "The graph holds an empty entry."];
        var parameters = Ids(Parameters.Select(p => p.Name), "parameter");
        var clips = Ids(Clips.Select(c => c.Id), "clip");
        var states = Ids(States.Select(s => s.Id), "state");
        _ = Ids(Transitions.Select(t => t.Id), "transition");
        if (!states.Contains(Entry)) errors.Add("The entry state does not exist.");
        foreach (var p in Parameters)
            if (p.Type is not ("float" or "bool" or "trigger") || !Finite(p.Default) || (p.Type != "float" && p.Default is not (0 or 1))) errors.Add($"Invalid parameter: {p.Name}");
        foreach (var c in Clips)
            if (!Finite(c.Duration) || c.Duration <= 0 || c.Duration > 3600 || string.IsNullOrWhiteSpace(c.Name) || c.Cycles is < 1 or > 64 || !Finite(c.PhaseOffset) || c.PhaseOffset is < 0 or >= 1) errors.Add($"Invalid clip: {c.Id}");
        foreach (var state in States)
        {
            if (string.IsNullOrWhiteSpace(state.Name) || state.Name.Length > 120 || !Finite(state.X) || !Finite(state.Y) || !Finite(state.Speed) || state.Speed is <= 0 or > 10) errors.Add($"Invalid state: {state.Id}");
            var m = state.Motion;
            if (m is null) { errors.Add($"The state {state.Id} has no motion."); continue; }
            if (m.Type == "native") continue;
            if (m.Type == "clip") { if (!clips.Contains(m.Clip)) errors.Add($"The state {state.Id} plays a missing clip: {m.Clip}"); continue; }
            if (m.Type is not ("blend1d" or "blend2d")) { errors.Add($"Unknown motion: {m.Type}"); continue; }
            if (!parameters.Contains(m.Parameter) || (m.Type == "blend2d" && !parameters.Contains(m.ParameterY))) errors.Add($"The state {state.Id} blends on a missing parameter.");
            if (m.Points is null || m.Points.Length is < 2 or > 32 || m.Points.Any(p => p is null)) { errors.Add($"The state {state.Id} needs 2 to 32 blend points."); continue; }
            var positions = new HashSet<(double, double)>();
            foreach (var p in m.Points)
            {
                if (!clips.Contains(p.Clip) || !Finite(p.X) || !Finite(p.Y) || !Finite(p.Speed) || p.Speed is <= 0 or > 10) errors.Add($"Invalid blend point in {state.Id}.");
                if (!positions.Add((p.X, m.Type == "blend2d" ? p.Y : 0))) errors.Add($"Two blend points of {state.Id} are at the same place.");
            }
        }
        foreach (var t in Transitions)
        {
            if ((t.From != "*" && !states.Contains(t.From)) || !states.Contains(t.To) || t.From == t.To) errors.Add($"Invalid states for the transition {t.Id}.");
            if (!Finite(t.Duration) || t.Duration is < 0 or > 10 || (t.ExitTime is { } exit && (!Finite(exit) || exit is < 0 or > 1))) errors.Add($"Invalid timing for the transition {t.Id}.");
            if (t.From == "*" && t.ExitTime is not null) errors.Add($"The any-state transition {t.Id} cannot have an exit time.");
            if (t.Conditions is null || t.Conditions.Length > 16 || t.Conditions.Any(c => c is null)) { errors.Add($"Invalid conditions for the transition {t.Id}."); continue; }
            foreach (var c in t.Conditions)
                if (!parameters.Contains(c.Parameter) || c.Operator is not ("gt" or "gte" or "lt" or "lte" or "eq" or "ne") || !Finite(c.Value)) errors.Add($"Invalid condition in {t.Id}.");
        }
        return [.. errors];
    }

    public void RequireValid()
    {
        var errors = Validate();
        if (errors.Length > 0) throw new InvalidDataException(string.Join("\n", errors));
    }
}
