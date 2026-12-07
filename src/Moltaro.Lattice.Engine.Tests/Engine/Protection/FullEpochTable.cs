using Moltaro.Lattice.Engine.Protection;
using Moltaro.Lattice.Engine.Tests.Engine.Lifecycle;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Protection;

// Every slot of the epoch table of a database held, each by a read by key held inside the protection of
// reads (HeldRead), so that a read by key, a step of an enumeration or a step of a search that enters the
// protection now waits for a slot (FullEpochTableTests). The number of slots is read from an epoch table
// of this process, which depends on the processors alone (ReadEpochs.SlotCount). The test gives the read
// of each slot, by the number of the slot in the order the slots are held.
//
// A held read stays held until the test lets it go or its hold reaches HeldRead.HoldBound,
// however long holding every slot takes, so a call that waits for a slot cannot find one given back
// before the test gives it. ExpectWaiting states that such a call has not ended; a call that ended is
// reported with how it ended and with the number of held reads that had left their slots and that went on
// by themselves, which tells a call that ended by itself from one that found a slot given back.
// A test that needs one slot given back to a waiting call lets the read held longest go
// (ReleaseOneAsync) and can hold the slot again once it is free (HoldOneAsync). Dispose lets every held
// read go, also when a test fails before.
//
// For the tests of a cancellation inside that wait, ExpectCancelledWhileHeldAsync runs a call on a
// thread of its own, lets it wait for the time given, cancels its token and states that it ends in
// OperationCanceledException while every slot is still held: within ten seconds, far longer than a
// wait that looks at its token takes to see it. A call that does not end is let go with the slots, and
// waited for within the bound, before the failure is reported.
internal sealed class FullEpochTable : IDisposable
{
    private static readonly TimeSpan EndBound = TimeSpan.FromSeconds(10);

    // The held reads, the one held longest first.
    private readonly List<HeldRead> _held = [];

    private readonly EngineDatabase _database;

    private readonly Func<int, long?> _read;

    // The reads held so far, released ones included: the number of the next slot to hold.
    private int _holds;

    private FullEpochTable(EngineDatabase database, Func<int, long?> read)
    {
        _database = database;
        _read = read;
    }

    // Holds every slot of the epoch table, the slot of each number by the read given for it. A read returns
    // the number of the state it found, or null for absence.
    public static async Task<FullEpochTable> StartAsync(EngineDatabase database, Func<int, long?> read)
    {
        var slots = new ReadEpochs(ReadyLifecycle.Of(new object())).SlotCount;
        var table = new FullEpochTable(database, read);

        try
        {
            for (var slot = 0; slot < slots; slot++)
            {
                await table.HoldOneAsync();
            }
        }
        catch
        {
            table.Dispose();
            throw;
        }

        return table;
    }

    // Holds every slot of the epoch table by reads of the stamp of the key, which the database holds.
    public static Task<FullEpochTable> StartAsync(EngineDatabase database, int key)
    {
        var stamps = database.Set<StampSchema.Stamp>();

        return StartAsync(database, _ => StampSchema.NumberOf(key, stamps.Get((long)key)));
    }

    // Lets the read held longest go, at once, and returns what it read once it has left its slot, within
    // the bound.
    public Task<long?> ReleaseOneAsync()
    {
        var read = _held[0];

        _held.RemoveAt(0);

        return read.ReleaseAsync();
    }

    // Holds one more slot, by a read held inside the protection; a slot has to be free.
    public async Task HoldOneAsync()
    {
        var slot = _holds++;

        _held.Add(await HeldRead.StartAsync(_database, () => _read(slot)));
    }

    // States that a call that waits for a slot has not ended while every slot is held.
    public void ExpectWaiting<T>(Task<T> call) => Assert.False(call.IsCompleted, EndedWhileHeld(call));

    // The call waits for a slot on a thread of its own; after the wait given, the token is cancelled.
    // The wait lets the call look at its token before it waits: from outside nothing shows that it
    // waits, and a call that saw the cancellation before it began to wait would not state the wait.
    public async Task ExpectCancelledWhileHeldAsync(Func<object?> call, CancellationTokenSource cancellation, TimeSpan wait)
    {
        using var started = new ManualResetEventSlim();
        var running = OwnThread.Run(
            () =>
            {
                started.Set();

                return call();
            });

        try
        {
            Assert.True(started.Wait(Bound), "The call did not start.");
            await Task.Delay(wait);
            ExpectWaiting(running);

            await cancellation.CancelAsync();

            var failure = await Record.ExceptionAsync(() => running.WaitAsync(EndBound));

            Assert.False(failure is TimeoutException, "The cancelled call did not end while every slot of the epoch table was held.");
            Assert.True(failure is OperationCanceledException, $"The cancelled call ended with {(failure is null ? "a result" : failure.GetType().Name)}, not OperationCanceledException.");
        }
        finally
        {
            if (!running.IsCompleted)
            {
                Dispose();
                await Record.ExceptionAsync(() => running.WaitAsync(Bound));
            }
        }
    }

    // The failure of a call that ended while every slot was held: how it ended, how many held reads had
    // left their slots, and how many of those went on by themselves at the bound of their hold.
    private string EndedWhileHeld<T>(Task<T> call)
    {
        var thrown = call.Exception?.GetBaseException();
        var ending = call.Status switch
        {
            TaskStatus.RanToCompletion => $"it returned {call.Result?.ToString() ?? "null"}",
            TaskStatus.Faulted => $"it threw {thrown!.GetType().Name}: {thrown.Message}",
            _ => $"its task is {call.Status}",
        };

        return $"The call ended while every slot of the epoch table was held: {ending}; " +
            $"{_held.Count(read => read.HasLeft)} of {_held.Count} held reads had left their slots, " +
            $"{_held.Count(read => read.WentOnByItself)} of them by themselves at the bound of their hold.";
    }

    public void Dispose()
    {
        foreach (var read in _held)
        {
            read.Dispose();
        }
    }
}
