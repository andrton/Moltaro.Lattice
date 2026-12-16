using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Batches;

// A publication that a test holds between two of its steps, through the switch of the engine
// (EngineDatabase.ArmPublicationSwitch, exception X3): the next publication that passes the place given
// stops there on the publishing thread until the test lets it go on or makes it fail. The lock of the
// writes is held except at AfterFault on the master. Meanwhile the test reads on other threads. Every wait
// is bounded: ReachedAsync fails when no publication reaches the place within the bound, and a publication
// the test never lets go goes on after it. Dispose lets it go on, so that a test that fails first does not
// keep it.
internal sealed class HeldPublication : IDisposable
{
    private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // True when the publication goes on, false when it fails.
    private readonly TaskCompletionSource<bool> _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private bool _hasContinued;

    private HeldPublication()
    {
    }

    public static HeldPublication Arm(EngineDatabase database, PublicationPointEnum point)
    {
        var held = new HeldPublication();

        database.ArmPublicationSwitch(point, () =>
        {
            held._reached.TrySetResult();

            // On the publishing thread until the test decides.
            var released = held._released.Task.Wait(Bound);
            Volatile.Write(ref held._hasContinued, true);

            if (released && !held._released.Task.Result)
            {
                throw new InvalidOperationException("The test failed the publication it held.");
            }
        });

        return held;
    }

    // Completes once a publication stands at the place, within the bound.
    public Task ReachedAsync() => _reached.Task.WaitAsync(Bound);

    // Completes once a publication stands at the place, within the bound given, for a test whose
    // publication comes after more work than the bound of the tests allows; the state joins a timeout.
    public Task ReachedAsync(TimeSpan bound, Func<string> state) =>
        BoundedWait.ForAsync(_reached.Task, "A publication at the place held", bound, state);

    // The safety bound can let the publication continue without the test releasing it.
    public bool HasContinued => Volatile.Read(ref _hasContinued);

    public void Release() => _released.TrySetResult(true);

    // The publication fails at the place, as at a fault point, and the instance faults.
    public void Fail() => _released.TrySetResult(false);

    public void Dispose() => Release();
}
