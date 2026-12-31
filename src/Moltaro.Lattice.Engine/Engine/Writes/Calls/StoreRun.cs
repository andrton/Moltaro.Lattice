using System.Runtime.CompilerServices;

namespace Moltaro.Lattice.Engine.Writes.Calls;

// One run of the writes through the store (WriteCoordinator.RunDurableAsync), whose calls start on its own threads. A provider
// may block the thread that calls it, so no caller may be below its call on the stack. Each part of the run goes on inside
// GoOn and returns once the run waits; only then the call it has started is made. A hand-over to the pool instead costs a
// commit of 1 KiB 13 to 44 µs, 12 % of it on a fast ARM64 machine. Whoever has no run starts its calls on the pool.
internal sealed class StoreRun : IThreadPoolWorkItem
{
    private readonly Lock _gate = new();

    // Let go once the run begins: a provider can hold a thread, and this object with it, long after the master has closed.
    private Func<StoreRun, Task>? _body;

    // Under _gate: a part of the run goes on, and the call that waits for its end.
    private bool _goesOn;
    private IThreadPoolWorkItem? _call;

    private StoreRun(Func<StoreRun, Task> body) => _body = body;

    // Runs it on a thread of the pool, without the ambient values of the caller.
    public static void Begin(Func<StoreRun, Task> body) => ThreadPool.UnsafeQueueUserWorkItem(new StoreRun(body), preferLocal: true);

    void IThreadPoolWorkItem.Execute() => GoOn(BeginRun);

    // Lets the run go on, on this thread and until it waits, and then makes the call it has started. No part throws: what
    // fails in the run fails its task.
    public void GoOn(Action part)
    {
        lock (_gate)
        {
            _goesOn = true;
        }

        InvokeInOwnFrame(part);

        IThreadPoolWorkItem? call;
        lock (_gate)
        {
            _goesOn = false;
            (call, _call) = (_call, null);
        }

        // The callers of the group before may still wait for this thread. If the provider blocks it while every other one is
        // busy, they hear their outcome late; nothing is lost or told twice.
        call?.Execute();
    }

    // The part that goes on makes the call at its end, whichever thread the run has come to since. So the run may not block its
    // thread on a call it has started: the call would fail at the end of its attempt, though nothing would hang. When no part
    // goes on, or it has a call already, the pool makes the call.
    public void Start(IThreadPoolWorkItem call)
    {
        lock (_gate)
        {
            if (_goesOn && _call is null)
            {
                _call = call;
                return;
            }
        }

        ThreadPool.UnsafeQueueUserWorkItem(call, preferLocal: false);
    }

    // Never inlined: as a part of GoOn, the start of the run would leave its state, which reaches the whole database, on the
    // stack below the call for as long as a provider blocks the thread.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void InvokeInOwnFrame(Action part) => part();

    private void BeginRun()
    {
        var body = _body!;
        _body = null;
        _ = body(this);
    }
}
