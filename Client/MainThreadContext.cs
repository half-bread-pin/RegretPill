#nullable disable
using System;
using System.Collections.Generic;
using System.Threading;

namespace RegretPill;

// A SynchronizationContext that only queues callbacks. The plugin enters it for its per-frame update
// and for every call that starts an async method, and runs the queue at the start of each frame on
// the game's main thread. A continuation posted by await therefore never depends on which
// SynchronizationContext SPT or another plugin has installed on that thread.
internal sealed class MainThreadContext : SynchronizationContext
{
    private readonly Action<Exception> onError;
    // 1 while RunPending runs, and the managed thread id it runs on.
    private int running, runner;
    private Queue<(SendOrPostCallback Callback, object State)> queue = new();

    public MainThreadContext(Action<Exception> onError)
    {
        this.onError = onError;
    }

    public override void Post(SendOrPostCallback d, object state)
    {
        lock (queue) queue.Enqueue((d, state));
    }

    // Sent from the thread that is running the queue, the callback runs at once. Sent from any other
    // thread it is queued like a posted one, because that thread must not wait for the main thread.
    public override void Send(SendOrPostCallback d, object state)
    {
        if (Volatile.Read(ref running) == 1 && Volatile.Read(ref runner) == Environment.CurrentManagedThreadId) d(state);
        else Post(d, state);
    }

    public override SynchronizationContext CreateCopy() => this;

    // Makes this the current context of the calling thread until the returned scope is disposed,
    // which restores the context that was current on entry.
    public Scope Enter() => new(this);

    // Runs on the calling thread every callback queued so far, oldest first. A callback that throws
    // does not stop the ones after it: its exception goes to onError. Callbacks queued meanwhile,
    // including those a running callback yields to, wait for the next call, so one call never spends
    // the frame on them. A call made while the queue is already running returns at once.
    public void RunPending()
    {
        if (Interlocked.CompareExchange(ref running, 1, 0) != 0) return;
        runner = Environment.CurrentManagedThreadId;
        try
        {
            (SendOrPostCallback Callback, object State)[] batch;
            lock (queue)
            {
                batch = queue.ToArray();
                queue.Clear();
            }
            foreach (var (callback, state) in batch)
            {
                try { callback(state); }
                catch (Exception e) { onError(e); }
            }
        }
        finally
        {
            Volatile.Write(ref runner, 0);
            Volatile.Write(ref running, 0);
        }
    }

    // The period in which a MainThreadContext is the current context of the thread that entered it.
    public readonly struct Scope : IDisposable
    {
        private readonly SynchronizationContext previous;

        internal Scope(SynchronizationContext context)
        {
            previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(context);
        }

        public void Dispose() => SynchronizationContext.SetSynchronizationContext(previous);
    }
}
