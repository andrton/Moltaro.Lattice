using Moltaro.Lattice.Storage;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Protection;

// One read by key that a test holds inside the protection of reads, through the switch of the engine
// (EngineDatabase.ArmReadSwitch): the read runs on a thread of its own, finds its root in the index
// and stops before it copies it, until the test releases it. The waits of the test are bounded:
// StartAsync fails when the read does not stop within the bound, and ReleaseAsync when the released
// read does not end within it. The held read itself waits for the test within HoldBound,
// counted from the start of the hold. That bound guards only against a test that forgets to let the
// read go, and is far longer than a test that runs slowly under load counts on the hold: a read whose
// hold reaches it goes on by itself, gives its slot back, and is marked so (WentOnByItself), which a
// failure can report. The test lets every held read go: by ReleaseAsync, or by Dispose through using or
// finally; StartAsync lets the read go itself when it fails. The mark is written by the thread of the
// read and read by the test, so it is volatile.
internal sealed class HeldRead : IDisposable
{
    // The bound of the hold, counted from its start. It guards against a test that forgets to let go of a
    // held read and against nothing else: the hold then ends by itself and the run goes on instead of
    // hanging. A test lets go well before it. It is long because a hold has to outlast everything the test
    // does while it counts on the hold, and holding every slot of the epoch table, one read after another,
    // took up to 78 s on a machine under load.
    public static readonly TimeSpan HoldBound = TimeSpan.FromMinutes(10);

    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Task<long?> _read = Task.FromResult<long?>(null);

    private volatile bool _wentOnByItself;

    private HeldRead()
    {
    }

    // The handle of the root entry the read found.
    public RootHandle Handle { get; private set; }

    // The hold reached HoldBound before the test let the read go, and the read went on by itself.
    public bool WentOnByItself => _wentOnByItself;

    // The read has gone on and left the protection, and its slot of the epoch table with it, or it went on
    // by itself and is leaving.
    public bool HasLeft => _wentOnByItself || _read.IsCompleted;

    // Arms the switch, starts the read and returns once the read is held. The read returns the number
    // of the state it found, or null for absence, as StampSchema.NumberOf gives it after its checks.
    public static async Task<HeldRead> StartAsync(EngineDatabase database, Func<long?> read)
    {
        var held = new HeldRead();
        var inside = new TaskCompletionSource<RootHandle>(TaskCreationOptions.RunContinuationsAsynchronously);

        database.ArmReadSwitch(handle =>
        {
            inside.TrySetResult(handle);

            // Runs on the thread of the read, inside the protection, until the test lets it go or the hold
            // reaches its bound.
            if (!held._released.Task.Wait(HoldBound))
            {
                held._wentOnByItself = true;
            }
        });

        held._read = OwnThread.Run(read);

        try
        {
            var first = await Task.WhenAny(inside.Task, held._read).WaitAsync(Bound);

            Assert.True(first == inside.Task, "The read did not stop inside the protection.");
            held.Handle = await inside.Task;
        }
        catch
        {
            // The test does not get this read, so it cannot let it go: a read that stops after this
            // goes on at once.
            held.Dispose();
            throw;
        }

        return held;
    }

    // Lets the read go on and returns what it read, within the bound.
    public async Task<long?> ReleaseAsync()
    {
        _released.TrySetResult();

        return await _read.WaitAsync(Bound);
    }

    // Starts an observer and waits until it has found its root. The read itself is
    // allowed to proceed, so a held publication is the only reason it can still wait.
    public static async Task<Task<T>> StartAtTheRootAsync<T>(EngineDatabase database, Func<T> read)
    {
        var inside = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        database.ArmReadSwitch(_ => inside.TrySetResult());

        var started = OwnThread.Run(read);
        await inside.Task.WaitAsync(Bound);
        return started;
    }

    // Starts the read on a thread of its own and returns once it has taken its first root inside the engine,
    // or ended: the read switch tells the first.
    public static async Task<Task<T>> StartAtTheRootOrTheEndAsync<T>(EngineDatabase database, Func<T> read)
    {
        var inside = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        database.ArmReadSwitch(_ => inside.TrySetResult());

        var started = OwnThread.Run(read);

        await Task.WhenAny(inside.Task, started).WaitAsync(Bound);

        return started;
    }

    public void Dispose() => _released.TrySetResult();
}
