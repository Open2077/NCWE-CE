// SPDX-License-Identifier: GPL-3.0-only
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using NCWE.Core.Animation;
using NCWE.Formats.Animation;

namespace NCWE.Studio.Session;

// Animation files are read by Assimp in a child process (this executable with
// --anim-import-worker), on a desktop of its own that nobody sees. The native Assimp shipped
// with AssimpNet 5.0 keeps its debug assertions, and one of its FBX converter's checks reads a
// dangling value (NeedsComplexTransformationChain, Mixamo files): an assertion box that stops
// the process. In the child, the box opens on the hidden desktop and is answered Ignore, as a
// release build of Assimp would go on; a file that crashes the reader anyway never takes the
// Studio with it, and is tried again.
internal static class AnimationImportWorker
{
    private const int Attempts = 4;

    // The child's side: read, write the source next to the request, exit (0 read, 2 not readable).
    public static int Run(string[] args)
    {
        int at = Array.IndexOf(args, "--anim-import-worker");
        if (at < 0 || at + 2 >= args.Length) return 3;
        string input = args[at + 1], output = args[at + 2];
        try
        {
            var source = AnimationImporter.Read(input);
            using (var stream = File.Create(output + ".tmp")) AnimSourceFile.Write(source, stream);
            File.Move(output + ".tmp", output, true);
            return 0;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            File.WriteAllText(output + ".error", ex.Message);
            return 2;
        }
    }

    // The Studio's side. Falls back to reading in this process when no child can be started.
    public static AnimSource Read(string path, CancellationToken cancel = default)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("The animation file is missing.", path);
        string exe = Environment.ProcessPath ?? "";
        if (!OperatingSystem.IsWindows() || !exe.EndsWith("NCWE.Studio.exe", StringComparison.OrdinalIgnoreCase)) return AnimationImporter.Read(path, cancel);
        string folder = Path.Combine(Path.GetTempPath(), "ncwe-anim-import");
        Directory.CreateDirectory(folder);
        string output = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".animsource");
        // Big files take longer to convert; a stuck child is stopped after this.
        var limit = TimeSpan.FromSeconds(90 + new FileInfo(path).Length / (1024.0 * 1024.0) * 6);
        string? stopped = null;
        try
        {
            for (int attempt = 1; attempt <= Attempts; attempt++)
            {
                cancel.ThrowIfCancellationRequested();
                var outcome = RunChild(exe, path, output, limit, cancel);
                if (outcome == Outcome.Read)
                {
                    using var stream = File.OpenRead(output);
                    return AnimSourceFile.Read(stream);
                }
                if (outcome == Outcome.Unreadable)
                    throw new InvalidDataException(File.Exists(output + ".error") ? File.ReadAllText(output + ".error") : "The file could not be read.");
                stopped = outcome == Outcome.Timeout ? "it took too long" : "the file reader stopped";
                App.TraceLine($"Animation import of {path}: attempt {attempt} failed ({outcome}).");
            }
            throw new InvalidDataException($"The file could not be read: {stopped} ({Attempts} attempts).");
        }
        finally
        {
            foreach (var f in new[] { output, output + ".tmp", output + ".error" }) try { File.Delete(f); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private enum Outcome { Read, Unreadable, Crashed, Timeout }

    private static Outcome RunChild(string exe, string input, string output, TimeSpan limit, CancellationToken cancel)
    {
        string desktopName = "ncwe-anim-import-" + Environment.ProcessId;
        nint desktop = CreateDesktopW(desktopName, 0, 0, 0, GenericAll, 0);
        if (desktop == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "A desktop for the file reader could not be made.");
        try
        {
            var si = new StartupInfo { cb = Marshal.SizeOf<StartupInfo>(), lpDesktop = desktopName };
            string commandLine = $"{Quote(exe)} --anim-import-worker {Quote(input)} {Quote(output)}";
            if (!CreateProcessW(null, commandLine, 0, 0, false, CreateNoWindow, 0, AppContext.BaseDirectory, ref si, out var pi))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "The file reader could not be started.");
            CloseHandle(pi.hThread);
            try
            {
                using var process = Process.GetProcessById(pi.dwProcessId);
                var clock = Stopwatch.StartNew();
                int ignored = 0;
                while (!process.WaitForExit(100))
                {
                    if (cancel.IsCancellationRequested) { Kill(process); cancel.ThrowIfCancellationRequested(); }
                    if (clock.Elapsed > limit) { Kill(process); return Outcome.Timeout; }
                    // Any window of the child is an assertion box (it opens none otherwise): Ignore.
                    ignored += IgnoreAssertions(desktop, (uint)pi.dwProcessId);
                    if (ignored > 1000) { Kill(process); return Outcome.Crashed; }
                }
                if (ignored > 0) App.TraceLine($"Animation import of {input}: {ignored} reader assertions ignored.");
                GetExitCodeProcess(pi.hProcess, out uint code);
                return code switch { 0 when File.Exists(output) => Outcome.Read, 2 => Outcome.Unreadable, _ => Outcome.Crashed };
            }
            finally { CloseHandle(pi.hProcess); }
        }
        finally { CloseDesktop(desktop); }
    }

    private static void Kill(Process process)
    {
        try { process.Kill(); process.WaitForExit(5000); } catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
    }

    // The CRT's Abort / Retry / Ignore box: its Ignore button (IDIGNORE) lets the reader go on.
    private static int IgnoreAssertions(nint desktop, uint pid)
    {
        var boxes = new List<nint>();
        EnumDesktopWindows(desktop, (hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out uint owner);
            if (owner == pid && IsWindowVisible(hwnd)) boxes.Add(hwnd);
            return true;
        }, 0);
        foreach (var box in boxes) PostMessageW(box, WmCommand, IdIgnore, 0);
        return boxes.Count;
    }

    private static string Quote(string s) => "\"" + s.Replace("\"", "\\\"") + "\"";

    private const uint GenericAll = 0x10000000, CreateNoWindow = 0x08000000, WmCommand = 0x0111;
    private const nint IdIgnore = 5;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int cb; public string? lpReserved; public string? lpDesktop; public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public nint lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation { public nint hProcess, hThread; public int dwProcessId, dwThreadId; }

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint CreateDesktopW(string name, nint device, nint devmode, uint flags, uint access, nint attributes);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll")] private static extern bool EnumDesktopWindows(nint desktop, EnumWindowsProc callback, nint lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool PostMessageW(nint hwnd, uint message, nint wParam, nint lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string? application, string commandLine, nint processAttributes, nint threadAttributes, bool inherit, uint flags, nint environment, string directory, ref StartupInfo startup, out ProcessInformation info);
    [DllImport("kernel32.dll")] private static extern bool GetExitCodeProcess(nint process, out uint code);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
}
