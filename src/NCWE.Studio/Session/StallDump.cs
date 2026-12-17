// SPDX-License-Identifier: GPL-3.0-only
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace NCWE.Studio.Session;

// Diagnostics, off unless NCWE_STALL_DUMP names a folder: when the view has not drawn for a while,
// a small dump of the process is written there (the stacks of its threads), a few times at most.
// Opened in a debugger, it shows what the interface thread was waiting for: the frame's own
// measurements only tell that the time went by outside the frame.
internal static partial class StallDump
{
    private static long _frame = Stopwatch.GetTimestamp();
    private static volatile bool _inside;
    private static Thread? _watch;

    // The frame has begun, and ended (interface thread). Only the time between two frames is watched
    // unless NCWE_STALL_DUMP_INSIDE is set: a long frame is told apart by its own stages.
    public static void FrameStarted() { _inside = true; Volatile.Write(ref _frame, Stopwatch.GetTimestamp()); }
    public static void FrameEnded() { Volatile.Write(ref _frame, Stopwatch.GetTimestamp()); _inside = false; }

    public static void StartIfRequested()
    {
        if (_watch is not null || Environment.GetEnvironmentVariable("NCWE_STALL_DUMP") is not { Length: > 0 } folder) return;
        int threshold = int.TryParse(Environment.GetEnvironmentVariable("NCWE_STALL_DUMP_MS"), out int ms) && ms > 0 ? ms : 150;
        Directory.CreateDirectory(folder);
        _watch = new Thread(() => Watch(folder, threshold)) { IsBackground = true, Name = "NCWE stall watch" };
        _watch.Start();
    }

    private static readonly bool Inside = Environment.GetEnvironmentVariable("NCWE_STALL_DUMP_INSIDE") is { Length: > 0 };

    private static void Watch(string folder, int threshold)
    {
        int written = 0; long last = 0;
        // Not the start of the application: the first frames come seconds apart.
        Thread.Sleep(1000 * (int.TryParse(Environment.GetEnvironmentVariable("NCWE_STALL_DUMP_AFTER"), out int after) && after >= 0 ? after : 30));
        while (written < 6)
        {
            Thread.Sleep(15);
            long frame = Volatile.Read(ref _frame);
            double waited = Stopwatch.GetElapsedTime(frame).TotalMilliseconds;
            if (waited < threshold || frame == last || _inside != Inside) continue;
            last = frame;   // one dump per stall
            string path = Path.Combine(folder, $"stall-{++written}-{(int)waited}ms-{(GcWatch.BackgroundRunning ? "bgc" : "nobgc")}.dmp");
            try
            {
                using var file = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
                using var process = Process.GetCurrentProcess();
                // MiniDumpNormal with thread information: stacks and modules, a few megabytes.
                MiniDumpWriteDump(process.Handle, (uint)process.Id, file.SafeFileHandle.DangerousGetHandle(), 0x1000, 0, 0, 0);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { App.TraceLine("Stall dump: " + ex.Message); }
        }
    }

    [LibraryImport("dbghelp.dll", SetLastError = true)][return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool MiniDumpWriteDump(nint process, uint processId, nint file, uint type, nint exception, nint userStream, nint callback);
}
