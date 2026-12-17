// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NCWE.Core.Fx;

// A visual effect made in the editor's VFX workspace: what the user authors, kept as it is edited
// (mutable, saved as JSON), and turned into the game's own description of an effect (FxSystem and
// FxEffect: what the 3D view simulates and what an export writes as .particle and .effect).
// The modules are the game's particle modules (REDengine's CParticleInitializer* and
// CParticleModificator*), grouped as the Unreal and Unity editors show theirs: what happens when a
// particle is born (spawn) and what changes it over its life (update), then how it is drawn.
public sealed class VfxAsset
{
    public const int CurrentVersion = 1;
    public const int MaxEmitters = 32, MaxModules = 48, MaxBursts = 16, MaxKeys = 64, MaxLights = 8, MaxSounds = 16;

    public int Version { get; set; } = CurrentVersion;
    public string Id { get; set; } = "";
    public string Name { get; set; } = "New effect";
    // Seconds of the effect's time line; with Loop, it plays again and again while kept alive.
    public float Length { get; set; } = 2;
    public bool Loop { get; set; } = true;
    // The part repeated (seconds); LoopEnd 0: the whole length.
    public float LoopStart { get; set; }
    public float LoopEnd { get; set; }
    // Seconds simulated before the first frame (a fire that is already burning).
    public float Prewarm { get; set; }
    // Metres beyond which the game hides it.
    public float AutoHideDistance { get; set; } = 50;
    public List<VfxEmitter> Emitters { get; set; } = [];
    public List<VfxLight> Lights { get; set; } = [];
    public List<VfxSound> Sounds { get; set; } = [];
    // Where it came from: "" (made here), "game:<depot path>", "unreal:<asset path>".
    public string Source { get; set; } = "";
    public string Notes { get; set; } = "";
    public DateTimeOffset Created { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset Modified { get; set; } = DateTimeOffset.UtcNow;

    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) }, DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };
    public static readonly JsonSerializerOptions CompactJson = new(Json) { WriteIndented = false };

    public string ToJson(bool indented = true) => JsonSerializer.Serialize(this, indented ? Json : CompactJson);
    public static VfxAsset FromJson(string json) => (JsonSerializer.Deserialize<VfxAsset>(json, Json) ?? throw new InvalidDataException("Not an effect.")).Validated();
    public VfxAsset Clone() => FromJson(ToJson(false));

    // Values brought back into the ranges the game and the editor can play (a hand-written or an
    // imported file can hold anything); lists capped, missing parts filled in.
    public VfxAsset Validated()
    {
        Name = string.IsNullOrWhiteSpace(Name) ? "Effect" : Name.Trim();
        if (Name.Length > 120) Name = Name[..120];
        Length = Clamp(Length, .05f, 120, 2);
        LoopStart = Clamp(LoopStart, 0, Length, 0);
        LoopEnd = LoopEnd <= LoopStart ? 0 : Clamp(LoopEnd, LoopStart, Length, 0);
        Prewarm = Clamp(Prewarm, 0, 30, 0);
        AutoHideDistance = Clamp(AutoHideDistance, 1, 2000, 50);
        Emitters ??= []; Lights ??= []; Sounds ??= [];
        if (Emitters.Count > MaxEmitters) Emitters.RemoveRange(MaxEmitters, Emitters.Count - MaxEmitters);
        if (Lights.Count > MaxLights) Lights.RemoveRange(MaxLights, Lights.Count - MaxLights);
        if (Sounds.Count > MaxSounds) Sounds.RemoveRange(MaxSounds, Sounds.Count - MaxSounds);
        Emitters.RemoveAll(e => e is null); Lights.RemoveAll(l => l is null); Sounds.RemoveAll(s => s is null);
        foreach (var e in Emitters) e.Validate();
        foreach (var l in Lights) l.Validate(Length);
        foreach (var s in Sounds) { s.Event = (s.Event ?? "").Trim(); s.Begin = Clamp(s.Begin, 0, Length, 0); }
        Source ??= ""; Notes ??= "";
        Version = CurrentVersion;
        return this;
    }

    internal static float Clamp(float v, float min, float max, float fallback) => float.IsFinite(v) ? Math.Clamp(v, min, max) : fallback;

    // A name not yet used by another emitter of this effect ("Sparks", "Sparks 2"...).
    public string UniqueEmitterName(string wanted, VfxEmitter? except = null)
    {
        string name = string.IsNullOrWhiteSpace(wanted) ? "Emitter" : wanted.Trim();
        if (!Emitters.Any(e => e != except && e.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) return name;
        for (int n = 2; ; n++)
            if (!Emitters.Any(e => e != except && e.Name.Equals($"{name} {n}", StringComparison.OrdinalIgnoreCase))) return $"{name} {n}";
    }
}

// A module's value as the game's evaluators give it: a constant, a random draw between two values,
// a ramp from a start to an end over the particle's life (or the emitter's), or a keyed curve.
// Up to four channels (a float uses the first; vectors X Y Z; colors red, green, blue, 0..1).
public sealed class VfxValue
{
    public FxValue.Mode Mode { get; set; }
    public float[] A { get; set; } = [0, 0, 0, 0];
    public float[] B { get; set; } = [0, 0, 0, 0];
    // Curve keys in time order, time 0..1 along the parameter.
    public List<VfxKey> Keys { get; set; } = [];
    // One number for every axis (a uniform size): the game's FVA_One spill.
    public bool Uniform { get; set; }
    // Colors drawn at random: one draw for the whole color (false) or one per channel.
    public bool PerChannel { get; set; } = true;

    public static VfxValue Of(float value) => new() { A = [value, value, value, value], B = [value, value, value, value] };
    public static VfxValue Of(float x, float y, float z, float w = 0) => new() { A = [x, y, z, w], B = [x, y, z, w] };
    public static VfxValue Random(float min, float max) => new() { Mode = FxValue.Mode.Random, A = [min, min, min, min], B = [max, max, max, max] };
    public static VfxValue Random(Vector3 min, Vector3 max) => new() { Mode = FxValue.Mode.Random, A = [min.X, min.Y, min.Z, 0], B = [max.X, max.Y, max.Z, 0] };
    public static VfxValue Ramp(float start, float end) => new() { Mode = FxValue.Mode.StartEnd, A = [start, start, start, start], B = [end, end, end, end] };
    public static VfxValue Ramp(Vector3 start, Vector3 end) => new() { Mode = FxValue.Mode.StartEnd, A = [start.X, start.Y, start.Z, 0], B = [end.X, end.Y, end.Z, 0] };
    public static VfxValue Curve(params (float Time, float Value)[] keys) => new() { Mode = FxValue.Mode.Curve, Keys = keys.Select(k => new VfxKey(k.Time, k.Value, k.Value, k.Value, k.Value)).ToList() };
    public static VfxValue Curve(params (float Time, Vector3 Value)[] keys) => new() { Mode = FxValue.Mode.Curve, Keys = keys.Select(k => new VfxKey(k.Time, k.Value.X, k.Value.Y, k.Value.Z, 0)).ToList() };
    public VfxValue AsUniform() { Uniform = true; return this; }
    public VfxValue Clone() => new() { Mode = Mode, A = (float[])A.Clone(), B = (float[])B.Clone(), Keys = Keys.Select(k => k.Clone()).ToList(), Uniform = Uniform, PerChannel = PerChannel };

    public Vector4 VA => V(A);
    public Vector4 VB => V(B);
    private static Vector4 V(float[] a) => new(a.Length > 0 ? a[0] : 0, a.Length > 1 ? a[1] : 0, a.Length > 2 ? a[2] : 0, a.Length > 3 ? a[3] : 0);

    public void Validate()
    {
        A = Four(A); B = Four(B);
        Keys ??= [];
        Keys.RemoveAll(k => k is null);
        foreach (var k in Keys) { k.Time = VfxAsset.Clamp(k.Time, 0, 1, 0); k.Value = Four(k.Value); }
        Keys.Sort((a, b) => a.Time.CompareTo(b.Time));
        if (Keys.Count > VfxAsset.MaxKeys) Keys.RemoveRange(VfxAsset.MaxKeys, Keys.Count - VfxAsset.MaxKeys);
        if (Mode == FxValue.Mode.Curve && Keys.Count == 0) Keys = [new(0, A[0], A[1], A[2], A[3]), new(1, B[0], B[1], B[2], B[3])];
    }

    private static float[] Four(float[]? v)
    {
        var o = new float[4];
        if (v is not null) for (int i = 0; i < 4; i++) o[i] = i < v.Length && float.IsFinite(v[i]) ? Math.Clamp(v[i], -1e6f, 1e6f) : (i > 0 && v.Length > 0 && i >= v.Length ? o[i - 1] : 0);
        return o;
    }

    // As the simulation evaluates it; channels: how many the module reads (1 float, 3 vector, 4 color).
    public FxValue ToFx(int channels)
    {
        int axes = Uniform ? 1 : Math.Clamp(channels, 1, 4);
        switch (Mode)
        {
            case FxValue.Mode.Random:
                return new() { Kind = FxValue.Mode.Random, A = VA, B = VB, FreeAxes = axes, PerChannel = PerChannel, LockX = Uniform, LockY = Uniform, LockZ = Uniform, LockW = Uniform };
            case FxValue.Mode.StartEnd: return new() { Kind = FxValue.Mode.StartEnd, A = VA, B = VB, FreeAxes = axes };
            case FxValue.Mode.Curve:
            {
                if (Keys.Count == 0) return new() { Kind = FxValue.Mode.Constant, A = VA, FreeAxes = axes };
                var times = Keys.Select(k => k.Time).ToArray();
                var values = new float[4][];
                for (int c = 0; c < 4; c++) values[c] = Keys.Select(k => k.Value[c]).ToArray();
                return new() { Kind = FxValue.Mode.Curve, Times = [times, times, times, times], Values = values, FreeAxes = axes };
            }
            default: return new() { Kind = FxValue.Mode.Constant, A = VA, FreeAxes = axes };
        }
    }

    // From what the game's files hold (a duplicated game effect). Channels keyed on their own are
    // brought onto one set of keys (every time any channel has a key).
    public static VfxValue FromFx(FxValue v, int channels)
    {
        var a = v.A; var b = v.B;
        var o = new VfxValue
        {
            Mode = v.Kind, A = [a.X, a.Y, a.Z, a.W], B = [b.X, b.Y, b.Z, b.W], PerChannel = v.PerChannel,
            Uniform = channels > 1 && v.FreeAxes <= 1 && v.Spill
        };
        if (v.Kind == FxValue.Mode.Curve)
        {
            var times = v.Times.SelectMany(t => t).Where(float.IsFinite).Select(t => MathF.Round(t, 5)).Distinct().Order().Take(VfxAsset.MaxKeys).ToList();
            if (times.Count == 0) times.Add(0);
            foreach (float t in times)
            {
                var e = v.Evaluate(t, new(.5f));
                o.Keys.Add(new(t, e.X, e.Y, e.Z, e.W));
            }
        }
        if (o.Uniform)
        {
            o.A = [a.X, a.X, a.X, a.X]; o.B = [b.X, b.X, b.X, b.X];
            foreach (var k in o.Keys) k.Value = [k.Value[0], k.Value[0], k.Value[0], k.Value[0]];
        }
        o.Validate();
        return o;
    }

    // The largest it can be on any of the first channels (bounds, the curve editor's range).
    public float Magnitude(int channels)
    {
        float m = 0; int n = Math.Clamp(channels, 1, 4);
        for (int c = 0; c < n; c++)
        {
            m = MathF.Max(m, MathF.Abs(A[c]));
            if (Mode != FxValue.Mode.Constant) m = MathF.Max(m, MathF.Abs(B[c]));
            if (Mode == FxValue.Mode.Curve) foreach (var k in Keys) m = MathF.Max(m, MathF.Abs(k.Value[c]));
        }
        return m;
    }
}

public sealed class VfxKey
{
    public float Time { get; set; }
    public float[] Value { get; set; } = [0, 0, 0, 0];
    public VfxKey() { }
    public VfxKey(float time, float x, float y, float z, float w) { Time = time; Value = [x, y, z, w]; }
    public VfxKey Clone() => new() { Time = Time, Value = (float[])Value.Clone() };
}

// One module of an emitter: its kind (VfxCatalog says what it does and what it takes) and the
// values of its parameters by the catalog's keys. A parameter left out takes the catalog's default.
public sealed class VfxModule
{
    public FxModuleKind Kind { get; set; }
    public bool Enabled { get; set; } = true;
    public Dictionary<string, VfxValue> Values { get; set; } = [];
    public Dictionary<string, float[]> Numbers { get; set; } = [];
    public Dictionary<string, bool> Flags { get; set; } = [];

    public VfxModule() { }
    public VfxModule(FxModuleKind kind) { Kind = kind; }

    public VfxModuleDef Def => VfxCatalog.Module(Kind);

    public VfxValue Value(string key) => Values.TryGetValue(key, out var v) ? v : (Def.Param(key)?.DefaultValue ?? VfxValue.Of(0)).Clone();
    public float Number(string key, int index = 0)
    {
        if (Numbers.TryGetValue(key, out var n) && index < n.Length) return n[index];
        var d = Def.Param(key)?.Default;
        return d is not null && index < d.Length ? d[index] : 0;
    }
    public bool Flag(string key) => Flags.TryGetValue(key, out bool b) ? b : Def.Param(key)?.Default is [> .5f, ..];

    public VfxModule Set(string key, VfxValue value) { Values[key] = value; return this; }
    public VfxModule Set(string key, params float[] numbers) { Numbers[key] = numbers; return this; }
    public VfxModule Set(string key, bool flag) { Flags[key] = flag; return this; }

    public VfxModule Clone() => new()
    {
        Kind = Kind, Enabled = Enabled, Values = Values.ToDictionary(p => p.Key, p => p.Value.Clone()),
        Numbers = Numbers.ToDictionary(p => p.Key, p => (float[])p.Value.Clone()), Flags = new(Flags)
    };

    internal void Validate()
    {
        Values ??= []; Numbers ??= []; Flags ??= [];
        var def = Def;
        // Unknown keys are dropped: a typo must not look like a setting that does nothing.
        foreach (var key in Values.Keys.Where(k => def.Param(k) is not { Type: VfxParamType.Value }).ToList()) Values.Remove(key);
        foreach (var key in Numbers.Keys.Where(k => def.Param(k) is not { Type: VfxParamType.Number or VfxParamType.Integer or VfxParamType.Vector }).ToList()) Numbers.Remove(key);
        foreach (var key in Flags.Keys.Where(k => def.Param(k) is not { Type: VfxParamType.Toggle }).ToList()) Flags.Remove(key);
        foreach (var (key, value) in Values) { if (value is null) Values[key] = def.Param(key)!.DefaultValue!.Clone(); else value.Validate(); }
        foreach (var (key, value) in Numbers.ToList())
        {
            var p = def.Param(key)!;
            int n = p.Type == VfxParamType.Vector ? 3 : 1;
            var o = new float[n];
            for (int i = 0; i < n; i++) o[i] = VfxAsset.Clamp(value is not null && i < value.Length ? value[i] : p.Default![Math.Min(i, p.Default!.Length - 1)], p.Min, p.Max, p.Default![Math.Min(i, p.Default!.Length - 1)]);
            if (p.Type == VfxParamType.Integer) o[0] = MathF.Round(o[0]);
            Numbers[key] = o;
        }
    }
}

public readonly record struct VfxBurstValue(float Time, int Count, float TimeRange, float Repeat);
public sealed class VfxBurst
{
    // Seconds into the emitter's cycle; Count particles at once, spread over TimeRange seconds, again every Repeat seconds (0: once).
    public float Time { get; set; }
    public int Count { get; set; } = 10;
    public float TimeRange { get; set; }
    public float Repeat { get; set; }
    public VfxBurst Clone() => (VfxBurst)MemberwiseClone();
}

// How an emitter's particles are drawn: the drawer (camera-facing quads, stretched along their
// motion, lying in the emitter's plane, meshes) and the material: one of the game's particle
// templates the editor draws (blackbody: fire and smoke; generic: a tinted picture) with its
// parameters by the template's own names.
public sealed class VfxRenderer
{
    public FxDrawer Drawer { get; set; } = FxDrawer.Billboard;
    public FxShader Shader { get; set; } = FxShader.Generic;
    // The material template (depot path of a .mt or .remt); empty: the shader's own.
    public string Template { get; set; } = "";
    public Dictionary<string, float> Scalars { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, float[]> Vectors { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> Textures { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    // Quads: how far the quad's centre sits from the particle along its heading; motion blur: stretch per metre per second.
    public float PivotOffset { get; set; }
    public float StretchPerVelocity { get; set; } = .1f;
    // Emitter-oriented quads: the plane they lie in (pitch, yaw, roll, degrees; 0, 0, 0: flat on the ground).
    public float[] Orientation { get; set; } = [0, 0, 0];
    public List<string> Meshes { get; set; } = [];
    public FxMeshOrientation MeshOrientation { get; set; }
    public float TexturesPerUnit { get; set; } = 1;

    public VfxRenderer Clone() => new()
    {
        Drawer = Drawer, Shader = Shader, Template = Template, Scalars = new(Scalars, StringComparer.OrdinalIgnoreCase),
        Vectors = Vectors.ToDictionary(p => p.Key, p => (float[])p.Value.Clone(), StringComparer.OrdinalIgnoreCase), Textures = new(Textures, StringComparer.OrdinalIgnoreCase),
        PivotOffset = PivotOffset, StretchPerVelocity = StretchPerVelocity, Orientation = (float[])Orientation.Clone(), Meshes = [.. Meshes], MeshOrientation = MeshOrientation, TexturesPerUnit = TexturesPerUnit
    };

    public string TemplatePath => Template.Length > 0 ? Template : VfxCatalog.DefaultTemplate(Shader, Drawer);

    internal void Validate()
    {
        Scalars = new(Scalars ?? [], StringComparer.OrdinalIgnoreCase); Textures = new(Textures ?? [], StringComparer.OrdinalIgnoreCase);
        Vectors = new((Vectors ?? []).Where(p => p.Value is not null).ToDictionary(p => p.Key, p => Pad(p.Value)), StringComparer.OrdinalIgnoreCase);
        foreach (var key in Scalars.Keys.ToList()) Scalars[key] = VfxAsset.Clamp(Scalars[key], -1e5f, 1e5f, 0);
        foreach (var key in Textures.Keys.ToList()) { Textures[key] = (Textures[key] ?? "").Trim().Replace('/', '\\'); if (Textures[key].Length == 0) Textures.Remove(key); }
        Template = (Template ?? "").Trim().Replace('/', '\\');
        if (Drawer == FxDrawer.Mesh) Shader = FxShader.Mesh; else if (Shader == FxShader.Mesh) Shader = FxShader.Generic;
        PivotOffset = VfxAsset.Clamp(PivotOffset, -10, 10, 0);
        StretchPerVelocity = VfxAsset.Clamp(StretchPerVelocity, 0, 10, .1f);
        Orientation = Orientation is { Length: 3 } o ? o.Select(v => VfxAsset.Clamp(v, -360, 360, 0)).ToArray() : [0, 0, 0];
        Meshes = (Meshes ?? []).Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => m.Trim().Replace('/', '\\')).Take(8).ToList();
        TexturesPerUnit = VfxAsset.Clamp(TexturesPerUnit, .0001f, 100, 1);
    }

    private static float[] Pad(float[] v) => [.. Enumerable.Range(0, 4).Select(i => i < v.Length && float.IsFinite(v[i]) ? v[i] : i == 3 ? 1 : 0)];
}

public sealed class VfxEmitter
{
    public string Name { get; set; } = "Emitter";
    public bool Enabled { get; set; } = true;
    // The editor's own: solo plays it alone in the workspace (never exported).
    public bool Solo { get; set; }
    public int MaxParticles { get; set; } = 100;
    // Cycles before it stops (0: forever), each Duration seconds (a random duration from DurationLow when DurationLow >= 0).
    public int Loops { get; set; }
    public float Duration { get; set; } = 1;
    public float DurationLow { get; set; } = -1;
    public float Delay { get; set; }
    public float DelayLow { get; set; } = -1;
    public bool DelayOnce { get; set; }
    // Particles per second over the cycle (0..1).
    public VfxValue SpawnRate { get; set; } = VfxValue.Of(10);
    public List<VfxBurst> Bursts { get; set; } = [];
    public int InitialParticles { get; set; }
    // Particles stay in the emitter's frame (they follow it when it moves); off: left behind in the world.
    public bool Local { get; set; }
    // Particles born during a frame are spread along the way the emitter moved in it (the game's
    // UseSubFrameEmission): unbroken trails behind a fast effect.
    public bool SubFrameEmission { get; set; }
    public bool Sorted { get; set; }
    public List<VfxModule> Modules { get; set; } = [];
    public VfxRenderer Renderer { get; set; } = new();

    public VfxEmitter Clone() => new()
    {
        Name = Name, Enabled = Enabled, Solo = false, MaxParticles = MaxParticles, Loops = Loops, Duration = Duration, DurationLow = DurationLow, Delay = Delay, DelayLow = DelayLow, DelayOnce = DelayOnce,
        SpawnRate = SpawnRate.Clone(), Bursts = Bursts.Select(b => b.Clone()).ToList(), InitialParticles = InitialParticles, Local = Local, SubFrameEmission = SubFrameEmission, Sorted = Sorted,
        Modules = Modules.Select(m => m.Clone()).ToList(), Renderer = Renderer.Clone()
    };

    public VfxModule? Find(FxModuleKind kind) => Modules.FirstOrDefault(m => m.Kind == kind);

    // When it emits on the effect's time line: from its delay to the end of its last cycle (End infinite when it loops forever).
    public (float Start, float End) Activity => (Delay, Loops <= 0 ? float.PositiveInfinity : Delay + Duration * Loops);

    internal void Validate()
    {
        Name = string.IsNullOrWhiteSpace(Name) ? "Emitter" : Name.Trim();
        if (Name.Length > 80) Name = Name[..80];
        MaxParticles = Math.Clamp(MaxParticles, 1, 4096);
        Loops = Math.Clamp(Loops, 0, 1000);
        Duration = VfxAsset.Clamp(Duration, .01f, 600, 1);
        DurationLow = DurationLow < 0 || !float.IsFinite(DurationLow) ? -1 : Math.Clamp(DurationLow, .01f, Duration);
        Delay = VfxAsset.Clamp(Delay, 0, 600, 0);
        DelayLow = DelayLow < 0 || !float.IsFinite(DelayLow) ? -1 : Math.Clamp(DelayLow, 0, Delay);
        SpawnRate ??= VfxValue.Of(0); SpawnRate.Validate();
        Bursts ??= []; Bursts.RemoveAll(b => b is null);
        if (Bursts.Count > VfxAsset.MaxBursts) Bursts.RemoveRange(VfxAsset.MaxBursts, Bursts.Count - VfxAsset.MaxBursts);
        foreach (var b in Bursts) { b.Time = VfxAsset.Clamp(b.Time, 0, 600, 0); b.Count = Math.Clamp(b.Count, 0, 4096); b.TimeRange = VfxAsset.Clamp(b.TimeRange, 0, 60, 0); b.Repeat = VfxAsset.Clamp(b.Repeat, 0, 600, 0); }
        InitialParticles = Math.Clamp(InitialParticles, 0, 4096);
        Modules ??= []; Modules.RemoveAll(m => m is null || !Enum.IsDefined(m.Kind) || !VfxCatalog.Has(m.Kind));
        if (Modules.Count > VfxAsset.MaxModules) Modules.RemoveRange(VfxAsset.MaxModules, Modules.Count - VfxAsset.MaxModules);
        foreach (var m in Modules) m.Validate();
        Renderer ??= new(); Renderer.Validate();
    }
}

public sealed class VfxLight
{
    public string Name { get; set; } = "Light";
    public bool Enabled { get; set; } = true;
    public float Begin { get; set; }
    // Seconds; 0: to the end of the effect.
    public float Duration { get; set; }
    public float[] Offset { get; set; } = [0, 0, .5f];
    // Linear 0..1.
    public float[] Color { get; set; } = [1, .55f, .25f];
    // Over the light's time (0..1): radius (metres) and intensity.
    public VfxValue Radius { get; set; } = VfxValue.Of(4);
    public VfxValue Intensity { get; set; } = VfxValue.Of(1);
    public float Ev { get; set; } = 2;

    public VfxLight Clone() => new() { Name = Name, Enabled = Enabled, Begin = Begin, Duration = Duration, Offset = (float[])Offset.Clone(), Color = (float[])Color.Clone(), Radius = Radius.Clone(), Intensity = Intensity.Clone(), Ev = Ev };

    internal void Validate(float length)
    {
        Name = string.IsNullOrWhiteSpace(Name) ? "Light" : Name.Trim();
        Begin = VfxAsset.Clamp(Begin, 0, length, 0); Duration = VfxAsset.Clamp(Duration, 0, 600, 0);
        Offset = Offset is { Length: 3 } o ? o.Select(v => VfxAsset.Clamp(v, -100, 100, 0)).ToArray() : [0, 0, .5f];
        Color = Color is { Length: >= 3 } c ? c.Take(3).Select(v => VfxAsset.Clamp(v, 0, 1, 1)).ToArray() : [1, 1, 1];
        Radius ??= VfxValue.Of(4); Radius.Validate(); Intensity ??= VfxValue.Of(1); Intensity.Validate();
        Ev = VfxAsset.Clamp(Ev, -10, 20, 2);
    }
}

public sealed class VfxSound
{
    // A Wwise event of the game (game_sounds search finds them).
    public string Event { get; set; } = "";
    public float Begin { get; set; }
    public VfxSound Clone() => (VfxSound)MemberwiseClone();
}
