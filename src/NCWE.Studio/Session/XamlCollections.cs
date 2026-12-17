// SPDX-License-Identifier: GPL-3.0-only
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using NCWE.Core;

namespace NCWE.Studio.Session;

// XAML asks the runtime for collections of its own. Each time it draws the interface it looks, one
// time in fifty, at the memory the process holds (CCoreServices::TrackMemory), and when that grew
// by more than 50 MB it calls IReferenceTrackerHost::DisconnectUnusedReferenceSources, which .NET
// answers with GC.Collect(): every generation, at once, every thread stopped. A world streaming in
// grows the process by that much every few seconds, and each of these collections held the view
// for 150 to 400 ms on the editor's heap (the "blocking, induced" ones in the profile).
//
// Here the runtime's host is wrapped: XAML is given a host whose functions are the runtime's own,
// but for that one request, which is only noted. It is served when the view rests (Serve, from the
// frame), with a collection in the background, unless the collector went through the oldest
// generation by itself meanwhile. Started at once, even in the background, it ran while XAML was
// at work, and XAML waits for the end of a collection as soon as it touches one of its objects
// held by managed code: two stalls of 430 and 475 ms in one flight over a district.
// The request made when the application is suspended still goes to the runtime.
// The runtime's host is found by name inside it: when it is not the one expected (another runtime),
// nothing is changed. NCWE_PERF_OFF=xaml-collections leaves XAML's host as it is too.
internal static unsafe partial class XamlCollections
{
    // windows.ui.xaml.hosting.referencetracker.h
    private static readonly Guid TrackerIid = new("11D3B13A-180E-4789-A8BE-7712882893E6");
    private static readonly Guid HostIid = new("29A71C6A-3C42-4416-A39D-E2825A07A773");
    private const int HostSlots = 9, DisconnectSlot = 3;      // IReferenceTrackerHost: IUnknown, then six functions
    private const int ManagerOfTrackerSlot = 6;               // IReferenceTracker::GetReferenceTrackerManager
    private const int SetHostSlot = 6;                        // IReferenceTrackerManager::SetReferenceTrackerHost
    private const uint Suspend = 1;                           // XAML_REFERENCETRACKER_DISCONNECT_SUSPEND

    private static nint* _host;                               // ours, never freed: XAML keeps it
    private static delegate* unmanaged[MemberFunction]<nint, uint, int> _runtime;
    private static int _requests, _collections, _pending, _oldestAtRequest;

    public static string State { get; private set; } = "not installed";
    // What XAML asked for since the start, and the background collections started for it.
    public static int Requests => Volatile.Read(ref _requests);
    public static int Collections => Volatile.Read(ref _collections);

    // Every frame, from the interface thread: a noted request is served once the view rests.
    public static void Serve(bool calm)
    {
        if (Volatile.Read(ref _pending) == 0) return;
        // The collector went through the oldest generation since: what XAML asked for is done.
        if (GC.CollectionCount(2) != Volatile.Read(ref _oldestAtRequest)) { Volatile.Write(ref _pending, 0); return; }
        if (!calm) return;
        Volatile.Write(ref _pending, 0);
        Interlocked.Increment(ref _collections);
        // The collector decides whether it is worth it, and the threads keep running.
        GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
    }

    // Once, from the interface thread, with any element of a window (the runtime has met XAML by then).
    public static void Install(DependencyObject element)
    {
        if (_host != null || State != "not installed") return;
        if (!PerfSwitches.On("xaml-collections")) { State = "off"; return; }
        try { State = TryInstall(element); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { State = "failed: " + ex.Message; }
        App.TraceLine("XAML's collection requests: " + State);
    }

    private static string TryInstall(DependencyObject element)
    {
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
        var type = typeof(object).Assembly.GetType("System.Runtime.InteropServices.ReferenceTrackerHost");
        if (type?.GetField("s_globalHostServices", hidden)?.GetValue(null) is not nint table || table == 0) return "the runtime's host was not found";
        if (type.GetMethod("IReferenceTrackerHost_DisconnectUnusedReferenceSources", hidden) is not { } request) return "the runtime's request handler was not found";
        if (!Readable(table, HostSlots * sizeof(nint))) return "the runtime's host cannot be read";
        var runtime = (nint*)table;
        for (int i = 0; i < HostSlots; i++) if (runtime[i] == 0) return "the runtime's host is not the one expected";
        if (runtime[DisconnectSlot] != request.MethodHandle.GetFunctionPointer()) return "the runtime's host is not the one expected";

        var functions = (nint*)NativeMemory.Alloc(HostSlots, (nuint)sizeof(nint));
        var host = (nint*)NativeMemory.Alloc(1, (nuint)sizeof(nint));
        bool kept = false;
        try
        {
            for (int i = 0; i < HostSlots; i++) functions[i] = runtime[i];
            functions[DisconnectSlot] = (nint)(delegate* unmanaged[MemberFunction]<nint, uint, int>)&OnDisconnect;
            *host = (nint)functions;
            _runtime = (delegate* unmanaged[MemberFunction]<nint, uint, int>)runtime[DisconnectSlot];

            // It answers as the runtime's does: asked for the host's interface, it gives itself.
            Guid iid = HostIid; nint itself = 0;
            int hr = ((delegate* unmanaged[MemberFunction]<nint, Guid*, nint*, int>)functions[0])((nint)host, &iid, &itself);
            if (hr != 0 || itself != (nint)host) return "the runtime's host does not answer as expected";

            nint unknown = ((WinRT.IWinRTObject)element).NativeObject.ThisPtr;
            if (Marshal.QueryInterface(unknown, in TrackerIid, out nint tracker) != 0) return "XAML's reference tracker was not found";
            nint manager = 0;
            try { hr = ((delegate* unmanaged[MemberFunction]<nint, nint*, int>)(*(nint**)tracker)[ManagerOfTrackerSlot])(tracker, &manager); }
            finally { Marshal.Release(tracker); }
            if (hr != 0 || manager == 0) return $"XAML's reference manager was not found (0x{hr:X8})";
            try { hr = ((delegate* unmanaged[MemberFunction]<nint, nint, int>)(*(nint**)manager)[SetHostSlot])(manager, (nint)host); }
            finally { Marshal.Release(manager); }
            if (hr != 0) return $"XAML refused the host (0x{hr:X8})";
            _host = host; kept = true;
            return "installed";
        }
        finally { if (!kept) { NativeMemory.Free(host); NativeMemory.Free(functions); } }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int OnDisconnect(nint self, uint flags)
    {
        if ((flags & Suspend) != 0) return _runtime(self, flags);
        try
        {
            Interlocked.Increment(ref _requests);
            if (Volatile.Read(ref _pending) == 0) { Volatile.Write(ref _oldestAtRequest, GC.CollectionCount(2)); Volatile.Write(ref _pending, 1); }
            return 0;
        }
        catch (Exception ex) { return Marshal.GetHRForException(ex); }
    }

    // The pages hold committed memory that can be read (a pointer taken from the runtime's own data, checked before it is followed).
    private static bool Readable(nint address, int bytes)
    {
        if (VirtualQuery(address, out var info, (nuint)sizeof(MemoryInformation)) == 0) return false;
        const uint committed = 0x1000, noAccess = 0x01, guard = 0x100;
        if (info.State != committed || (info.Protect & (noAccess | guard)) != 0 || info.Protect == 0) return false;
        return (ulong)address + (ulong)bytes <= (ulong)info.BaseAddress + info.RegionSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryInformation
    {
        public nint BaseAddress, AllocationBase;
        public uint AllocationProtect; public ushort PartitionId;
        public nuint RegionSize;
        public uint State, Protect, Type;
    }

    [LibraryImport("kernel32.dll")] private static partial nuint VirtualQuery(nint address, out MemoryInformation information, nuint length);
}
