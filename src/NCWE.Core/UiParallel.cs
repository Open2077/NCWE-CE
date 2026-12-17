// SPDX-License-Identifier: GPL-3.0-only
using System.Runtime.ExceptionServices;

namespace NCWE.Core;

// Parallel loop safe to call from a XAML UI (STA) thread. Parallel.For blocks the caller
// while helpers finish, and a blocking wait on an STA thread pumps window messages: inside
// a XAML callback that re-enters the dispatcher, which WinUI 3 answers with a fail-fast
// (0xC000027B, E_UNEXPECTED from CXcpDispatcher::OnWindowMessage). Here the caller takes
// items itself and only spins (no Sleep(1), no kernel wait) for items helpers already claimed.
// Helpers that start late find no work left, so a busy thread pool cannot delay the caller.
//
// The helpers are threads of their own, a little above the normal priority: the pool's threads
// are the ones that read and convert the world while it streams in, and a frame's loops (the
// cull, the recording of the draws) waited behind them, or for a helper the system had set aside
// in the middle of its share. NCWE_PERF_OFF=frame-crew takes the pool's threads, as before. A
// loop started while another one runs (from another thread) takes the pool's too.
public static class UiParallel
{
    private static readonly bool OwnHelpers = PerfSwitches.On("frame-crew");
    private static readonly Lazy<Crew> Helpers = new(() => new Crew(Math.Clamp(Environment.ProcessorCount / 2 - 1, 1, 11)));
    private static int _busy;

    public static void For(int count, Action<int> body, int maximumDegree = 0)
    {
        if (count <= 0) return;
        if (count == 1) { body(0); return; }
        int degree = maximumDegree > 0 ? maximumDegree : Environment.ProcessorCount;
        int helpers = Math.Min(count, degree) - 1;
        var state = new LoopState(count, body);
        if (OwnHelpers && Interlocked.CompareExchange(ref _busy, 1, 0) == 0)
        {
            try
            {
                Helpers.Value.Offer(state, helpers);
                state.Run();
                var wait = new SpinWait();
                while (Volatile.Read(ref state.InFlight) > 0) wait.SpinOnce(sleep1Threshold: -1);
            }
            finally { Helpers.Value.Withdraw(); Volatile.Write(ref _busy, 0); }
            if (state.Error is { } failed) ExceptionDispatchInfo.Throw(failed);
            return;
        }
        for (int i = 0; i < helpers; i++) ThreadPool.UnsafeQueueUserWorkItem(static s => s.Run(), state, preferLocal: false);
        state.Run();
        var spin = new SpinWait();
        while (Volatile.Read(ref state.InFlight) > 0) spin.SpinOnce(sleep1Threshold: -1);
        if (state.Error is { } error) ExceptionDispatchInfo.Throw(error);
    }

    private sealed class LoopState(int count, Action<int> body)
    {
        private int _next = -1;
        public int InFlight;
        public Exception? Error;

        public void Run()
        {
            while (true)
            {
                // Announce before claiming: the caller then cannot observe zero while an
                // item is claimed but not finished.
                Interlocked.Increment(ref InFlight);
                int index = Interlocked.Increment(ref _next);
                if (index >= count) { Interlocked.Decrement(ref InFlight); return; }
                try { body(index); }
                catch (Exception ex) { Interlocked.CompareExchange(ref Error, ex, null); Volatile.Write(ref _next, count); }
                finally { Interlocked.Decrement(ref InFlight); }
            }
        }
    }

    // Threads that wait for a loop to help with. One loop at a time (the caller holds _busy): a
    // helper woken late finds the loop finished, or the next one, and either is right.
    private sealed class Crew
    {
        private readonly SemaphoreSlim _signal = new(0);
        private readonly int _size;
        private volatile LoopState? _current;

        public Crew(int size)
        {
            _size = size;
            for (int i = 0; i < size; i++)
                new Thread(Work) { IsBackground = true, Name = $"NCWE frame helper {i + 1}", Priority = ThreadPriority.AboveNormal }.Start();
        }

        public void Offer(LoopState state, int helpers)
        {
            _current = state;
            int wanted = Math.Min(helpers, _size);
            if (wanted > 0) _signal.Release(wanted);
        }

        public void Withdraw() => _current = null;

        private void Work()
        {
            while (true)
            {
                _signal.Wait();
                _current?.Run();
            }
        }
    }
}
