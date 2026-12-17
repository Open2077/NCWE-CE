// SPDX-License-Identifier: GPL-3.0-only
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NCWE.Core;

namespace NCWE.Studio.Viewport;

// While the view is moved with the keys, XAML is not handed their repeats: the view reads the keys
// from the system on each frame, and each repeat that XAML works through makes it touch its
// tracked references, which waits for as long as a background collection of the oldest generation
// runs (see ViewportController's view keeper). The repeats are dropped as the interface thread
// takes them from its queue; the first press and the release still go through.
// (The pointer cannot be kept from XAML this way: its moves do not come as window messages, and
// disabling the window that carries XAML's content does not stop them either. Both were tried.)
// NCWE_PERF_OFF=quiet-input hands XAML every repeat, as before.
internal static unsafe partial class QuietInput
{
    private const int GetMessageHook = 3, Remove = 1;
    private const uint KeyDown = 0x0100, SystemKeyDown = 0x0104;

    [StructLayout(LayoutKind.Sequential)]
    private struct Message { public nint Window; public uint Id; public nuint WParam; public nint LParam; public uint Time; public int X, Y; public uint Private; }

    private static nint _hook;

    // The view reads the keys that move it from the system on each frame.
    public static bool Moving { get; set; }
    public static bool Installed => _hook != 0;
    public static long DroppedRepeats { get; private set; }

    // From the interface thread, once.
    public static void Install()
    {
        if (_hook != 0 || !PerfSwitches.On("quiet-input")) return;
        _hook = SetWindowsHookExW(GetMessageHook, &OnMessage, 0, GetCurrentThreadId());
        if (_hook == 0) App.TraceLine($"The key repeat filter could not be installed (error {Marshal.GetLastPInvokeError()}).");
    }

    public static void Uninstall()
    {
        if (_hook != 0) { UnhookWindowsHookEx(_hook); _hook = 0; }
        Moving = false;
    }

    // The keys that move the view, by their place on the keyboard (NativeInput), and the modifiers held with them.
    private static bool MovesTheView(uint scan) => scan is NativeInput.ScanForward or NativeInput.ScanLeft or NativeInput.ScanBack or NativeInput.ScanRight
        or NativeInput.ScanDown or NativeInput.ScanUp or NativeInput.ScanSpace or NativeInput.ScanC or 0x2A or 0x36 or 0x38;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint OnMessage(int code, nuint wParam, nint lParam)
    {
        if (code >= 0 && wParam == Remove && lParam != 0 && Moving)
        {
            var message = (Message*)lParam;
            uint id = message->Id;
            // Bit 30: the key was already down (a repeat). Bits 16 to 23: its place on the keyboard.
            if ((id == KeyDown || id == SystemKeyDown) && ((ulong)message->LParam & (1UL << 30)) != 0 && MovesTheView((uint)(((ulong)message->LParam >> 16) & 0xFF)))
            {
                message->Id = 0; DroppedRepeats++;
            }
        }
        return CallNextHookEx(0, code, wParam, lParam);
    }

    [LibraryImport("user32.dll", SetLastError = true)] private static partial nint SetWindowsHookExW(int kind, delegate* unmanaged[Stdcall]<int, nuint, nint, nint> procedure, nint module, uint thread);
    [LibraryImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static partial bool UnhookWindowsHookEx(nint hook);
    [LibraryImport("user32.dll")] private static partial nint CallNextHookEx(nint hook, int code, nuint wParam, nint lParam);
    [LibraryImport("kernel32.dll")] private static partial uint GetCurrentThreadId();
}
