namespace Moltaro.Lattice.TestSupport.Concurrency;

// The bound of a wait of a test: how long a test waits for what it expects to happen, a task to end, an
// event to be set, a peer to answer, before it fails. It is long enough that such a wait ends within it on
// a machine busy with other builds and suites, so that a wait that reaches it shows that the awaited thing
// did not happen, and short enough that a test that would hang fails instead of holding the run. It is also
// the patience a test gives to a wait of the database that it expects to end, as the timeout of
// WaitForPositionAsync or the SynchronizationTimeout of a session; a test that states what a timeout of the
// database does gives the database a value of its own.
internal static class TestWait
{
    public static readonly TimeSpan Bound = TimeSpan.FromMinutes(1);

    // The bound of a hold that a test keeps inside the engine, such as a read held inside the protection of
    // reads, counted from the start of the hold. It guards against a test that forgets to let go of what it
    // holds and against nothing else: the hold then ends by itself and the run goes on instead of hanging. A
    // test lets go well before it. It is long because a hold has to outlast everything the test does while
    // it counts on the hold, and holding every slot of the epoch table, one read after another, took up to
    // 78 s on a machine under load.
    public static readonly TimeSpan HoldBound = TimeSpan.FromMinutes(10);
}
