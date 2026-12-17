// SPDX-License-Identifier: GPL-3.0-only
namespace NCWE.Studio.Session;

// UI-thread stage timings between two automation reads: the average hides hitches,
// so each stage keeps its maximum too. Snapshot(reset) starts a new window.
internal static class FrameProfile
{
    private sealed class Stage { public double Sum, Max; public int Count; }
    private static readonly Dictionary<string, Stage> Stages = new(StringComparer.Ordinal);

    public static void Record(string name, double milliseconds)
    {
        if (!Stages.TryGetValue(name, out var stage)) Stages[name] = stage = new();
        stage.Sum += milliseconds; stage.Count++;
        if (milliseconds > stage.Max) stage.Max = milliseconds;
        Frame[name] = Frame.GetValueOrDefault(name) + milliseconds;
    }

    public static object Snapshot(bool reset)
    {
        var result = Stages.OrderBy(s => s.Key, StringComparer.Ordinal).ToDictionary(s => s.Key,
            s => new { avg = s.Value.Count == 0 ? 0 : Math.Round(s.Value.Sum / s.Value.Count, 2), max = Math.Round(s.Value.Max, 1), n = s.Value.Count });
        if (reset) Stages.Clear();
        return result;
    }

    // --- Long frames ----------------------------------------------------------------------------
    // A freeze is one long interval between two rendered frames. Each interval is kept (for the
    // percentiles), and the long ones with what every stage cost during them, so that a hitch
    // names its cause: a stage of the frame, a collection, or time spent outside the frame
    // (the interface's own work on this thread).

    public sealed record Hitch(double At, double IntervalMs, KeyValuePair<string, double>[] Stages, float[] Position, string Note);
    private static readonly Dictionary<string, double> Frame = new(StringComparer.Ordinal);
    private static readonly List<Hitch> Long = [];
    private static readonly List<float> Intervals = [];
    private static TimeSpan _pauses = GC.GetTotalPauseDuration();
    private static double _background;
    private static int _oldest = GC.CollectionCount(2);
    public static double HitchMilliseconds { get; set; } = 25;
    private const int MaximumHitches = 4000, MaximumIntervals = 2_000_000;

    // Called as a frame begins, with the time since the previous frame began: what was recorded
    // in between belongs to that interval.
    public static void CloseFrame(double at, double intervalMs, System.Numerics.Vector3 position, Func<string> note)
    {
        var pauses = GC.GetTotalPauseDuration();
        double paused = (pauses - _pauses).TotalMilliseconds; _pauses = pauses;
        // How long a background collection ran during the interval, and how many collections of the oldest generation began.
        double background = GcWatch.BackgroundMilliseconds, ran = background - _background; _background = background;
        int oldest = GC.CollectionCount(2), collected = oldest - _oldest; _oldest = oldest;
        if (intervalMs > 0 && intervalMs < 60_000)
        {
            if (Intervals.Count < MaximumIntervals) Intervals.Add((float)intervalMs);
            if (intervalMs >= HitchMilliseconds && Long.Count < MaximumHitches)
            {
                Frame["gc.paused"] = paused; Frame["gc.background"] = Math.Max(0, ran); Frame["gc.gen2"] = collected;
                // The parts of a total that have no stage of their own.
                double Of(string name) => Frame.GetValueOrDefault(name);
                Frame["plan.set"] = Math.Max(0, Of("plan") - Of("plan.choose"));
                Frame["attach.sectors"] = Math.Max(0, Of("attach") - Of("att.assets") - Of("att.bend") - Of("att.setworld"));
                Frame["publish.other"] = Math.Max(0, Of("publish") - Of("pub.build") - Of("pub.groups"));
                Frame["tick.other"] = Math.Max(0, Of("tick") - Of("plan") - Of("advance") - Of("attach") - Of("publish"));
                Frame["scene.other"] = Math.Max(0, Of("scene") - Of("cull") - Of("submit"));
                // What the frame's own stages and the shell do not explain: the interface's work between two frames, and waiting.
                Frame["outside"] = Math.Max(0, intervalMs - Frame.GetValueOrDefault("frame") - Frame.GetValueOrDefault("shell"));
                Long.Add(new(Math.Round(at, 3), Math.Round(intervalMs, 1),
                    [.. Frame.Where(s => s.Value >= .3).OrderByDescending(s => s.Value).Select(s => KeyValuePair.Create(s.Key, Math.Round(s.Value, 1)))],
                    [MathF.Round(position.X, 1), MathF.Round(position.Y, 1), MathF.Round(position.Z, 1)], note()));
            }
        }
        Frame.Clear();
    }

    public static object Hitches(bool reset, int take)
    {
        var sorted = Intervals.Order().ToArray();
        double P(double p) => sorted.Length == 0 ? 0 : Math.Round(sorted[(int)Math.Min(sorted.Length - 1, Math.Ceiling(p * sorted.Length) - 1)], 2);
        int Over(double ms) { int i = Array.BinarySearch(sorted, (float)ms); if (i < 0) i = ~i; else while (i < sorted.Length && sorted[i] <= ms) i++; return sorted.Length - i; }
        var result = new
        {
            frames = sorted.Length, seconds = Math.Round(sorted.Sum(v => (double)v) / 1000, 2), threshold = HitchMilliseconds,
            p50 = P(.5), p95 = P(.95), p99 = P(.99), p999 = P(.999), max = sorted.Length == 0 ? 0 : Math.Round(sorted[^1], 1),
            over = new { ms17 = Over(16.7), ms25 = Over(25), ms33 = Over(33.4), ms50 = Over(50), ms100 = Over(100), ms250 = Over(250), ms500 = Over(500) },
            // The time lost to long frames: what a steady frame rate would not have spent.
            lostMs = Math.Round(sorted.Where(v => v >= HitchMilliseconds).Sum(v => (double)v - P(.5)), 0),
            kept = Long.Count,
            hitches = Long.OrderByDescending(h => h.IntervalMs).Take(take).Select(h => new { at = h.At, ms = h.IntervalMs, position = h.Position, note = h.Note, stages = h.Stages.ToDictionary(s => s.Key, s => s.Value) }).ToArray(),
            // Every long frame in the order it happened, as [seconds, milliseconds, the stage that cost most].
            timeline = Long.Select(h => new object[] { h.At, h.IntervalMs, Culprit(h) }).ToArray()
        };
        if (reset) { Long.Clear(); Intervals.Clear(); }
        return result;
    }

    // The stage that explains a long frame best: the largest among those that are costs of their
    // own (totals such as "frame" or "tick" contain the others and are skipped).
    private static readonly HashSet<string> Totals = new(StringComparer.Ordinal) { "frame", "interval", "tick", "scene", "plan", "attach", "publish", "gcPause", "gc.paused", "gc.eph", "gc.bg", "gc.full", "gc.background", "gc.gen2",
        "alloc.all", "alloc.ui", "pub.mb", "slots.mb", "slots.repack", "slots.fresh.k", "pub.n.sectors", "pub.n.dirty", "pub.n.redrawn", "pub.n.groups", "pub.n.sets", "pub.n.rest", "att.n.whole", "world.n.gone", "gc.full.load%", "gc.full.high%", "gc.full.heapMB", "gc.full.compacted", "gpu.scene", "gpu.frame", "cullpar" };
    private static string Culprit(Hitch h)
    {
        // A collection stops every thread: the stage it fell in is not the cause.
        if (h.Stages.FirstOrDefault(s => s.Key == "gc.paused").Value >= h.IntervalMs * .5) return "gc";
        foreach (var (name, _) in h.Stages) if (!Totals.Contains(name)) return name;
        return h.Stages.Length > 0 ? h.Stages[0].Key : "";
    }
}
