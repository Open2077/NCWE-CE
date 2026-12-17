// SPDX-License-Identifier: GPL-3.0-only
using System.Diagnostics;

namespace NCWE.Studio.Session;

// When the view was shown, whoever drew it (the frame on the interface thread, or the view keeper
// while that thread waits): the intervals between two pictures on screen, which is what the eye
// gets. FrameProfile measures the interface thread's own frames.
internal static class PresentLog
{
    private static readonly List<long> Marks = new(8192);

    public static void Mark()
    {
        long now = Stopwatch.GetTimestamp();
        lock (Marks) { if (Marks.Count < 1 << 20) Marks.Add(now); }
    }

    public static object Report(bool reset)
    {
        long[] marks;
        lock (Marks) { marks = [.. Marks]; if (reset) Marks.Clear(); }
        if (marks.Length < 2) return new { frames = marks.Length };
        var intervals = new double[marks.Length - 1];
        for (int i = 1; i < marks.Length; i++) intervals[i - 1] = Stopwatch.GetElapsedTime(marks[i - 1], marks[i]).TotalMilliseconds;
        var sorted = (double[])intervals.Clone(); Array.Sort(sorted);
        double At(double q) => Math.Round(sorted[Math.Min(sorted.Length - 1, (int)(q * sorted.Length))], 1);
        int Over(double ms) { int n = 0; foreach (double x in intervals) if (x > ms) n++; return n; }
        double lost = 0; foreach (double x in intervals) if (x > 25) lost += x - 25;
        return new
        {
            frames = intervals.Length, seconds = Math.Round(Stopwatch.GetElapsedTime(marks[0], marks[^1]).TotalSeconds, 1),
            p50 = At(.5), p95 = At(.95), p99 = At(.99), max = Math.Round(sorted[^1], 1),
            over = new { ms25 = Over(25), ms50 = Over(50), ms100 = Over(100), ms250 = Over(250) }, lostMs = Math.Round(lost)
        };
    }
}
