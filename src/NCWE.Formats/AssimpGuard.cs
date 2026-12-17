// SPDX-License-Identifier: GPL-3.0-only
using System.Runtime.InteropServices;

namespace NCWE.Formats;

// The native Assimp shipped with AssimpNet 5.0 keeps its debug assertions (with its own static
// C runtime, out of reach of this process), and some of them fail on ordinary files: the FBX
// converter's NeedsComplexTransformationChain check reads a dangling value on Mixamo files. Each
// opens an Abort / Retry / Ignore box on the reading thread; Abort ends the process. While a file
// is read through Run, such a box of the reading thread is answered Ignore at once, as a release
// build of Assimp would go on.
public static class AssimpGuard
{
    private static readonly HashSet<uint> Readers = [];
    private static Thread? _watcher;
    private static int _ignored;
    // Boxes answered so far (diagnostics, tests).
    public static int Ignored => Volatile.Read(ref _ignored);

    public static T Run<T>(Func<T> read)
    {
        if (!OperatingSystem.IsWindows()) return read();
        uint thread = GetCurrentThreadId();
        lock (Readers)
        {
            Readers.Add(thread);
            if (_watcher is null) { _watcher = new Thread(Watch) { IsBackground = true, Name = "Assimp assertion guard" }; _watcher.Start(); }
            Monitor.PulseAll(Readers);
        }
        try { return read(); }
        finally { lock (Readers) Readers.Remove(thread); }
    }

    private static void Watch()
    {
        while (true)
        {
            uint[] readers;
            lock (Readers)
            {
                while (Readers.Count == 0) Monitor.Wait(Readers);
                readers = [.. Readers];
            }
            foreach (var thread in readers)
                EnumThreadWindows(thread, (hwnd, _) =>
                {
                    // The CRT's assertion box: a dialog (#32770) titled "Microsoft Visual C++ Runtime Library".
                    var title = new System.Text.StringBuilder(128);
                    GetWindowTextW(hwnd, title, title.Capacity);
                    if (title.ToString().StartsWith("Microsoft Visual C++ Runtime Library", StringComparison.Ordinal))
                    {
                        PostMessageW(hwnd, 0x0111, 5, 0);  // WM_COMMAND, IDIGNORE
                        Interlocked.Increment(ref _ignored);
                    }
                    return true;
                }, 0);
            Thread.Sleep(15);
        }
    }

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool EnumThreadWindows(uint thread, EnumWindowsProc callback, nint lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(nint hwnd, System.Text.StringBuilder text, int count);
    [DllImport("user32.dll")] private static extern bool PostMessageW(nint hwnd, uint message, nint wParam, nint lParam);
}
