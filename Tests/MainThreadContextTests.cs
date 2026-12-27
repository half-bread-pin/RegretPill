using RegretPill;

namespace RegretPill.Tests;

// The plugin's main-thread context: what Post and Send queue, what RunPending runs and when, and
// that an async method started while the context is entered resumes on the thread that runs the queue.
internal static class MainThreadContextTests
{
    // Bounds every wait that would hang if a callback ran, or blocked, where it must not.
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    public static Task Run(Action<bool, string> check)
    {
        int here = Environment.CurrentManagedThreadId;
        var context = new MainThreadContext(_ => { });

        var ran = new List<(int Number, int Thread, object? State)>();
        var posted = new ManualResetEventSlim();
        int poster = 0;
        var posterThread = new Thread(() =>
        {
            poster = Environment.CurrentManagedThreadId;
            context.Post(s => ran.Add((1, Environment.CurrentManagedThreadId, s)), "first");
            context.Post(s => ran.Add((2, Environment.CurrentManagedThreadId, s)), "second");
            posted.Set();
        });
        posterThread.Start();
        Wait(posted);
        posterThread.Join();
        check(poster != here && ran.Count == 0, "callbacks posted from another thread wait for RunPending");
        context.RunPending();
        check(ran.Select(r => r.Number).SequenceEqual([1, 2]) && ran.All(r => r.Thread == here) &&
              ran.Select(r => r.State).SequenceEqual(["first", "second"]),
            "RunPending runs the queued callbacks in post order, with their state, on its calling thread");

        var sent = new List<(int Number, int Thread)>();
        context.Post(_ => context.Send(_ => sent.Add((1, Environment.CurrentManagedThreadId)), null), null);
        context.RunPending();
        check(sent.Count == 1 && sent[0] == (1, here), "Send from the thread running the queue runs the callback at once");
        var sentOut = new ManualResetEventSlim();
        var senderThread = new Thread(() =>
        {
            context.Send(_ => sent.Add((2, Environment.CurrentManagedThreadId)), null);
            sentOut.Set();
        });
        senderThread.Start();
        check(sentOut.Wait(Limit), "Send from another thread returns without waiting for the queue");
        senderThread.Join();
        check(sent.Count == 1, "Send from another thread runs nothing there");
        context.RunPending();
        check(sent.Count == 2 && sent[1] == (2, here), "the callback sent from another thread runs on the next RunPending");
        context.Send(_ => sent.Add((3, Environment.CurrentManagedThreadId)), null);
        check(sent.Count == 2, "Send outside RunPending is queued even on the thread that runs the queue");
        context.RunPending();
        check(sent.Count == 3 && sent[2] == (3, here), "and runs on the next RunPending");

        // Send from a thread other than the one running the queue stays queued even while RunPending
        // is executing a callback: the running thread's callbacks must never run on the sender's thread.
        var duringSent = new List<(int Number, int Thread)>();
        var helperReturned = new ManualResetEventSlim();
        int helperThread = 0;
        Thread? helper = null;
        context.Post(_ =>
        {
            helper = new Thread(() =>
            {
                helperThread = Environment.CurrentManagedThreadId;
                context.Send(_ => duringSent.Add((1, Environment.CurrentManagedThreadId)), null);
                helperReturned.Set();
            });
            helper.Start();
            Wait(helperReturned);
        }, null);
        context.RunPending();
        check(helper!.Join(Limit) && helperThread != here && duringSent.Count == 0,
            "Send from another thread while the queue is running waits instead of running the callback there");
        context.RunPending();
        check(duringSent.Count == 1 && duringSent[0] == (1, here),
            "the callback sent while the queue was running runs on the next RunPending");

        var errors = new List<Exception>();
        var order = new List<int>();
        var reporting = new MainThreadContext(errors.Add);
        reporting.Post(_ => order.Add(1), null);
        reporting.Post(_ => throw new InvalidOperationException("first"), null);
        reporting.Post(_ => order.Add(2), null);
        reporting.Post(_ => throw new ArgumentException("second"), null);
        reporting.Post(_ => order.Add(3), null);
        reporting.RunPending();
        check(order.SequenceEqual([1, 2, 3]) && errors.Select(e => e.Message).SequenceEqual(["first", "second"]),
            "a throwing callback is reported to onError and the callbacks after it still run");

        var trace = new List<string>();
        context.Post(_ =>
        {
            trace.Add("outer");
            context.Post(_ => trace.Add("inner"), null);
            context.RunPending();
            trace.Add("back");
        }, null);
        context.RunPending();
        check(trace.SequenceEqual(["outer", "back"]),
            "RunPending called from a running callback returns without running what was queued meanwhile");
        context.RunPending();
        check(trace.SequenceEqual(["outer", "back", "inner"]),
            "a callback posted while the queue runs waits for the next RunPending");

        int yields = 0;
        void Yielding(object? _)
        {
            if (++yields < 4) context.Post(Yielding, null);
        }
        context.Post(Yielding, null);
        context.RunPending();
        check(yields == 1, "a callback that posts itself again runs once per RunPending");
        for (int frame = 0; frame < 3; frame++) context.RunPending();
        int finished = yields;
        context.RunPending();
        check(finished == 4 && yields == 4, "and goes on once per call until it stops posting itself");

        check(ReferenceEquals(context.CreateCopy(), context), "CreateCopy returns the same instance");

        var before = SynchronizationContext.Current;
        using (context.Enter())
            check(ReferenceEquals(SynchronizationContext.Current, context), "Enter makes the context current");
        check(ReferenceEquals(SynchronizationContext.Current, before), "leaving the scope restores the context found on entry");
        try
        {
            using (context.Enter()) throw new InvalidOperationException("body");
        }
        catch (InvalidOperationException) { }
        check(ReferenceEquals(SynchronizationContext.Current, before), "the scope restores the context when its block throws");

        // An async method as the plugin starts it. Like the plugin's frame, Frame runs the queue with
        // the context entered, so every later await of the method captures it again: it resumes on
        // the thread that runs the queue, after Task.Yield and after a task completed on another thread.
        void Frame()
        {
            using var scope = context.Enter();
            context.RunPending();
        }
        var gate = new TaskCompletionSource<bool>();
        var resumed = new List<int>();
        async Task StepsAsync()
        {
            resumed.Add(Environment.CurrentManagedThreadId);
            await Task.Yield();
            resumed.Add(Environment.CurrentManagedThreadId);
            await gate.Task;
            resumed.Add(Environment.CurrentManagedThreadId);
            await Task.Yield();
            resumed.Add(Environment.CurrentManagedThreadId);
        }
        Task steps;
        using (context.Enter()) steps = StepsAsync();
        check(resumed.SequenceEqual([here]) && !steps.IsCompleted, "an async method started inside the scope stops at its first yield");
        Frame();
        check(resumed.SequenceEqual([here, here]) && !steps.IsCompleted,
            "its continuation after Task.Yield runs on the thread that runs the queue");
        var completed = new ManualResetEventSlim();
        var completerThread = new Thread(() => { gate.SetResult(true); completed.Set(); });
        completerThread.Start();
        Wait(completed);
        completerThread.Join();
        check(resumed.Count == 2 && !steps.IsCompleted, "a task completed on another thread leaves its continuation queued");
        Frame();
        check(resumed.Count == 3 && resumed[2] == here && !steps.IsCompleted,
            "the continuation after that task runs on the thread that runs the queue");
        Frame();
        check(steps.IsCompletedSuccessfully && resumed.SequenceEqual([here, here, here, here]),
            "the method finishes on the thread that runs the queue");

        // Without the context the same first yield leaves the thread: Task.Yield goes to the thread pool.
        var elsewhere = new List<int>();
        async Task UncontrolledAsync()
        {
            await Task.Yield();
            elsewhere.Add(Environment.CurrentManagedThreadId);
        }
        SynchronizationContext.SetSynchronizationContext(null);
        Task uncontrolled = UncontrolledAsync();
        SynchronizationContext.SetSynchronizationContext(before);
        check(uncontrolled.Wait(Limit) && elsewhere.Count == 1 && elsewhere[0] != here,
            "started with no context, the same method resumes on a thread-pool thread");
        return Task.CompletedTask;
    }

    private static void Wait(ManualResetEventSlim signal)
    {
        if (!signal.Wait(Limit)) throw new TimeoutException("A thread of the test did not reach its signal.");
    }
}
