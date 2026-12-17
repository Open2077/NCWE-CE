// SPDX-License-Identifier: GPL-3.0-only
using System.Diagnostics;
using System.Diagnostics.Tracing;

namespace NCWE.Studio.Session;

// Whether a background collection of the oldest generation is running, from the runtime's own
// events (its start and its end). While one runs, XAML holds the lock that guards its objects'
// references for the collector: a call into XAML from the interface thread waits until the
// collection ends (hundreds of milliseconds on a large heap). The frame knows it and leaves the
// interface alone meanwhile (MainWindow.OnFrame), so the view keeps moving.
internal sealed class GcWatch : EventListener
{
    private static GcWatch? _instance;
    private static long _startedAt;          // timestamp of the running background collection (0: none)
    private static long _backgroundCount = -1;
    private static long _completedTicks;     // background collections that ended, in all
    private static int _collections;

    public static void Start() => _instance ??= new GcWatch();

    // A background collection is running now.
    public static bool BackgroundRunning => Volatile.Read(ref _startedAt) != 0;
    public static int BackgroundCollections => Volatile.Read(ref _collections);

    // The time background collections have run in all, the running one included (milliseconds).
    public static double BackgroundMilliseconds
    {
        get
        {
            long started = Volatile.Read(ref _startedAt), total = Interlocked.Read(ref _completedTicks);
            if (started != 0) total += Stopwatch.GetTimestamp() - started;
            return total * 1000.0 / Stopwatch.Frequency;
        }
    }

    // The same, from the collector's own counters and with no delay (the events above reach this
    // listener up to a few hundred milliseconds late, and an interface refresh that slipped in at the
    // start of a collection waited for its end). The count of collections of the oldest generation
    // moves when one starts; a blocking one is over by the time managed code runs again, a
    // background one is over when the collector publishes its figures. Interface thread only.
    private static int _oldestSeen = GC.CollectionCount(2);
    private static long _backgroundSeen = GC.GetGCMemoryInfo(GCKind.Background).Index;
    private static bool _runningNow;
    private static long _runningSince;
    public static bool BackgroundRunningNow()
    {
        int oldest = GC.CollectionCount(2);
        if (!_runningNow)
        {
            if (oldest == _oldestSeen) return false;
            _oldestSeen = oldest;
            long background = GC.GetGCMemoryInfo(GCKind.Background).Index;
            // Its figures are already out: it was short, or the collection was a blocking one.
            if (background != _backgroundSeen) { _backgroundSeen = background; return false; }
            if (GC.GetGCMemoryInfo(GCKind.FullBlocking).Index is var blocking && blocking != _blockingSeen) { _blockingSeen = blocking; return false; }
            _runningNow = true; _runningSince = Environment.TickCount64;
            return true;
        }
        long index = GC.GetGCMemoryInfo(GCKind.Background).Index;
        if (index != _backgroundSeen || Environment.TickCount64 - _runningSince > 5000) { _backgroundSeen = index; _runningNow = false; _blockingSeen = GC.GetGCMemoryInfo(GCKind.FullBlocking).Index; }
        return _runningNow;
    }
    private static long _blockingSeen = GC.GetGCMemoryInfo(GCKind.FullBlocking).Index;

    private static readonly Dictionary<(int Depth, int Type, int Reason), int> Reasons = [];
    // gc_reason in the runtime's gc.h, in its order.
    private static readonly string[] ReasonNames = ["small allocations", "induced", "low memory", "empty", "large allocations", "out of space (small)", "out of space (large)", "induced, not forced",
        "stress", "low memory, blocking", "induced, compacting", "low memory (host)", "provisional mode", "low memory (host, blocking)", "background tuning (small)", "background tuning (large)", "background stepping", "induced, aggressive"];

    // Collections since the start or the last reset, as "generation / kind / reason: count".
    public static object Summary(bool reset)
    {
        lock (Reasons)
        {
            var result = Reasons.OrderByDescending(r => r.Value).Select(r => new
            {
                generation = r.Key.Depth, kind = r.Key.Type switch { 0 => "blocking", 1 => "background", 2 => "during background", _ => "?" },
                reason = r.Key.Reason >= 0 && r.Key.Reason < ReasonNames.Length ? ReasonNames[r.Key.Reason] : r.Key.Reason.ToString(), count = r.Value
            }).ToArray();
            if (reset) Reasons.Clear();
            return result;
        }
    }

    protected override void OnEventSourceCreated(EventSource source)
    {
        // GC keyword (0x1) at informational level: starts and ends of collections, a few per second at most.
        if (source.Name == "Microsoft-Windows-DotNETRuntime") EnableEvents(source, EventLevel.Informational, (EventKeywords)0x1);
    }

    // The anatomy of the pauses: for each time the threads were stopped, how long stopping them took,
    // how long the collection itself ran, what it collected and how much survived, by the kind of
    // root that kept it alive. The longest ones since the last reset are kept (profile op).
    public sealed record Pause(double At, double Milliseconds, double SuspendMilliseconds, double CollectMilliseconds, int Generation, string Kind, string Reason,
        double PromotedMb, double FromStacksMb, double FromHandlesMb, double FromOlderMb, double FromFinalizersMb, double FromDependentMb,
        double Survived0Mb, double Survived1Mb, double Survived2Mb, double SurvivedLargeMb, long Handles, long Pinned,
        // Between the threads stopped and the collection's start, and between its end and the threads running again.
        double BeforeMilliseconds, double AfterMilliseconds, int Collections);
    private static int _pauseCollections;
    private static readonly long[] _survived = new long[4];
    private static long _handles, _pinned;
    private static readonly List<Pause> Pauses = [];
    private static long _suspendBegin, _suspendEnd, _collectBegin, _collectEnd;
    private static int _pauseDepth = -1, _pauseType = -1, _pauseReason = -1;
    private static long _promoted;
    private static readonly long[] _byRoot = new long[8];
    private static readonly long Origin = DateTime.UtcNow.Ticks;

    public static object LongestPauses(bool reset, int take = 12)
    {
        lock (Pauses)
        {
            var result = Pauses.OrderByDescending(x => x.Milliseconds).Take(take).ToArray();
            if (reset) Pauses.Clear();
            return result;
        }
    }

    private void Anatomy(string name, EventWrittenEventArgs e)
    {
        long at = e.TimeStamp.Ticks;
        if (name.StartsWith("GCSuspendEEBegin", StringComparison.Ordinal)) { _suspendBegin = at; _suspendEnd = 0; _collectBegin = _collectEnd = 0; _pauseDepth = -1; _promoted = 0; _pauseCollections = 0; Array.Clear(_byRoot); Array.Clear(_survived); }
        else if (name.StartsWith("GCSuspendEEEnd", StringComparison.Ordinal)) _suspendEnd = at;
        else if (name.StartsWith("GCStart", StringComparison.Ordinal))
        {
            // The first collection of this pause names it (a background one starts others during its own pauses).
            if (_collectBegin == 0) _collectBegin = at;
            _pauseCollections++;
            for (int i = 0; i < e.PayloadNames!.Count; i++)
                switch (e.PayloadNames[i])
                {
                    case "Depth": if (_pauseDepth < 0) _pauseDepth = Convert.ToInt32(e.Payload![i]); break;
                    case "Type": _pauseType = Convert.ToInt32(e.Payload![i]); break;
                    case "Reason": _pauseReason = Convert.ToInt32(e.Payload![i]); break;
                }
        }
        else if (name.StartsWith("GCEnd", StringComparison.Ordinal)) _collectEnd = at;
        else if (name.StartsWith("GCHeapStats", StringComparison.Ordinal))
        {
            for (int i = 0; i < e.PayloadNames!.Count; i++)
                switch (e.PayloadNames[i])
                {
                    case "TotalPromotedSize0": _survived[0] = Convert.ToInt64(e.Payload![i]); break;
                    case "TotalPromotedSize1": _survived[1] = Convert.ToInt64(e.Payload![i]); break;
                    case "TotalPromotedSize2": _survived[2] = Convert.ToInt64(e.Payload![i]); break;
                    case "TotalPromotedSize3": _survived[3] = Convert.ToInt64(e.Payload![i]); break;
                    case "GCHandleCount": _handles = Convert.ToInt64(e.Payload![i]); break;
                    case "PinnedObjectCount": _pinned = Convert.ToInt64(e.Payload![i]); break;
                }
        }
        else if (name.StartsWith("GCMarkWithType", StringComparison.Ordinal))
        {
            int type = -1; long promoted = 0;
            for (int i = 0; i < e.PayloadNames!.Count; i++)
                switch (e.PayloadNames[i])
                {
                    case "Type": type = Convert.ToInt32(e.Payload![i]); break;
                    case "Promoted": promoted = Convert.ToInt64(e.Payload![i]); break;
                }
            if (type >= 0 && type < _byRoot.Length) _byRoot[type] += promoted;
            _promoted += promoted;
        }
        else if (name.StartsWith("GCRestartEEEnd", StringComparison.Ordinal) && _suspendBegin != 0)
        {
            double total = (at - _suspendBegin) / 10000.0;
            if (total >= 8 && _pauseDepth >= 0)
            {
                const double mb = 1048576.0;
                var pause = new Pause(Math.Round((_suspendBegin - Origin) / 1e7, 2), Math.Round(total, 1), Math.Round(_suspendEnd == 0 ? 0 : (_suspendEnd - _suspendBegin) / 10000.0, 1),
                    Math.Round(_collectBegin == 0 || _collectEnd == 0 ? 0 : (_collectEnd - _collectBegin) / 10000.0, 1), _pauseDepth,
                    _pauseType switch { 0 => "blocking", 1 => "background", 2 => "during background", _ => "?" },
                    _pauseReason >= 0 && _pauseReason < ReasonNames.Length ? ReasonNames[_pauseReason] : _pauseReason.ToString(),
                    Math.Round(_promoted / mb, 1), Math.Round(_byRoot[0] / mb, 1), Math.Round(_byRoot[2] / mb, 1), Math.Round(_byRoot[3] / mb, 1), Math.Round(_byRoot[1] / mb, 1), Math.Round(_byRoot[6] / mb, 1),
                    Math.Round(_survived[0] / mb, 1), Math.Round(_survived[1] / mb, 1), Math.Round(_survived[2] / mb, 1), Math.Round(_survived[3] / mb, 1), _handles, _pinned,
                    Math.Round(_collectBegin == 0 || _suspendEnd == 0 ? 0 : (_collectBegin - _suspendEnd) / 10000.0, 1), Math.Round(_collectEnd == 0 ? 0 : (at - _collectEnd) / 10000.0, 1), _pauseCollections);
                lock (Pauses) { Pauses.Add(pause); if (Pauses.Count > 4096) Pauses.RemoveRange(0, 2048); }
            }
            _suspendBegin = 0;
        }
    }

    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        if (e.EventName is not { } name || e.Payload is null || e.PayloadNames is null) return;
        Anatomy(name, e);
        bool start = name.StartsWith("GCStart", StringComparison.Ordinal);
        if (!start && !name.StartsWith("GCEnd", StringComparison.Ordinal)) return;
        long count = -1; int type = -1, depth = -1, reason = -1;
        for (int i = 0; i < e.PayloadNames.Count; i++)
            switch (e.PayloadNames[i])
            {
                case "Count": count = Convert.ToInt64(e.Payload[i]); break;
                case "Type": type = Convert.ToInt32(e.Payload[i]); break;
                case "Depth": depth = Convert.ToInt32(e.Payload[i]); break;
                case "Reason": reason = Convert.ToInt32(e.Payload[i]); break;
            }
        // Why collections began, by kind (blocking ones of the oldest generation are the long pauses).
        if (start) lock (Reasons) { var key = (depth, type, reason); Reasons[key] = Reasons.GetValueOrDefault(key) + 1; }
        // Type 1: background. Ephemeral collections that run during it (type 2) start and end on their own.
        if (start && type == 1)
        {
            _backgroundCount = count; Interlocked.Increment(ref _collections);
            Volatile.Write(ref _startedAt, Stopwatch.GetTimestamp());
        }
        else if (!start && count == _backgroundCount && Volatile.Read(ref _startedAt) is var began && began != 0)
        {
            Interlocked.Add(ref _completedTicks, Math.Max(0, Stopwatch.GetTimestamp() - began));
            _backgroundCount = -1; Volatile.Write(ref _startedAt, 0);
        }
    }
}
