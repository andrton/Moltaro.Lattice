using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.ChildSilence;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.Breaker;

// The instant between the last read of a silent child, its reset and the grant of its lock to the next caller, with a
// write of the old holder that arrives there (docs/decisions/advisory-locks.md, "Release, uncertain writes and loss").
// What the next holder reads at its grant is final: a write of the old holder is there then, once, or never.
public sealed class LockHandoffRaceProbes(ITestOutputHelper output)
{
    private const int Rounds = 15;

    // The bytes come around the decision of the master at the deadline: before it looks for bytes, after it, and between.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_write_that_arrives_around_the_deadline_is_read_by_the_next_holder_at_its_grant_or_never_executed(bool batch)
    {
        var silence = new ControlledTime();
        var operations = new ControlledTime();
        var random = new Random(batch ? 1 : 2);
        Action? atDecision = null;
        await using var master = await ReplicationNodes.OpenMasterAsync(MasterOptions(PieceSchema.Schema), new EngineTestInputs
        {
            // Apart: the silence ends the old holder while the request of the other one for the lock has time left.
            ChildSilenceTime = silence,
            OperationTime = operations,
            BeforeMasterReceiveDecision = _ =>
            {
                Interlocked.Exchange(ref atDecision, null)?.Invoke();
                return ValueTask.CompletedTask;
            },
        });
        await using var other = await OpenStandingStillAsync(master.ListenUri!);
        var kept = 0;
        for (var round = 1; round <= Rounds; round++)
        {
            var waits = new ControlledTime();
            await using var link = SeveredLink.Start(master.ListenUri!);
            await using var old = await OpenStandingStillAsync(link.Address, waits);
            await MasterWaitsAsync(silence, children: 2);
            await using var held = await old.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);

            // The master has the confirmation of this change by the child behind the link, the last that child owes: it waited
            // for both before, and waits at a later time only for one that has sent since.
            await silence.AdvanceOnceArmedAsync(SilenceTimeout, Tick, timers: 2);
            await other.Set<PieceSchema.Piece>().UpsertAsync(PieceSchema.Of(1, 8)).AsTask().WaitAsync(Bound);
            await MasterWaitsAsync(silence, children: 2);
            link.SeverToMaster();
            var before = link.SentBytes;
            var write = WriteAsync(old, round, batch);
            await Eventually.HoldsAsync(() => link.SentBytes > before, "The child sent nothing of its write.");
            Advance(silence, Interval);
            var waiting = await QueueAsync(other, operations);
            await MasterWaitsAsync(silence);

            var spins = random.Next(4) switch { 0 => 0, 1 => random.Next(200), 2 => random.Next(2_000), _ => random.Next(20_000) };
            var pause = random.Next(4) == 0 ? 0 : random.Next(80_000);
            var healing = new Task(() =>
            {
                Thread.SpinWait(spins);
                link.HealToMaster();
            });
            Volatile.Write(ref atDecision, () =>
            {
                healing.Start(TaskScheduler.Default);
                Thread.SpinWait(pause);
            });
            Advance(silence, SilenceTimeout - Interval);

            // The clock stands: a child whose write succeeds has kept its connection, and any other loses its lock.
            await Task.WhenAny(waiting, write).WaitAsync(Bound);
            await healing.WaitAsync(Bound);
            var survived = write.IsCompletedSuccessfully;
            if (survived)
            {
                kept++;
                Assert.False(waiting.IsCompleted);
                Assert.False(held.LockLostToken.IsCancellationRequested);
                await held.DisposeAsync().AsTask().WaitAsync(Bound);
            }

            await ExpectFinalAsync(master, other, await waiting.WaitAsync(Bound), write, waits, round, batch, survived);
            await old.DisposeAsync().AsTask().WaitAsync(Bound);
            await MasterServesAsync(master, children: 1);
        }

        output.WriteLine($"{Rounds} rounds: the write came in time in {kept}.");
    }

    // The end comes from another thread, as the end of a slow child or of a close does, while the receiver registers the
    // write it has read: the one place where the two run side by side. A durable store commits late, and now and then
    // refuses the write.
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task A_write_registered_while_another_thread_ends_the_connection_is_read_by_the_next_holder_at_its_grant_or_never_executed(bool batch, bool after, bool durable)
    {
        var operations = new ControlledTime();
        var random = new Random(3);
        var racing = false;
        var raced = false;
        var accepted = 0;
        var refused = 0;
        var race = Task.CompletedTask;
        var storing = false;
        var store = new ControlledProvider
        {
            Committing = async token =>
            {
                if (Volatile.Read(ref storing))
                {
                    await Task.Delay(Random.Shared.Next(4), token);
                    if (Random.Shared.Next(3) == 0)
                    {
                        Interlocked.Increment(ref refused);
                        throw new LatticeException(LatticeErrorEnum.Unavailable, "Definite rollback.");
                    }
                }
            },
        };
        void Race(Action reset)
        {
            if (!Volatile.Read(ref racing))
            {
                return;
            }

            Volatile.Write(ref racing, false);
            raced = true;
            var there = random.Next(2) == 0 ? random.Next(1_000) : random.Next(20_000);
            var here = random.Next(2) == 0 ? random.Next(300) : random.Next(5_000);
            using var ready = new ManualResetEventSlim();
            var resetting = new Task(() =>
            {
                ready.Set();
                Thread.SpinWait(there);
                reset();
            });
            Volatile.Write(ref race, resetting);
            resetting.Start(TaskScheduler.Default);
            ready.Wait(Bound);
            Thread.SpinWait(here);
        }

        await using var master = await ReplicationNodes.OpenMasterAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = durable ? LatticePersistenceModeEnum.Durable : LatticePersistenceModeEnum.MemoryOnly,
            PersistenceProvider = durable ? store : null,
            Schema = PieceSchema.Schema,
            ListenUri = LoopbackAddresses.NextListenUri(),
            PeerSilenceTimeout = SilenceTimeout,
        }, new EngineTestInputs
        {
            OperationTime = operations,
            BeforeForwardedRegistration = reset =>
            {
                if (!after)
                {
                    Race(reset);
                }
            },
            AfterForwardedRegistration = (registered, reset) =>
            {
                if (after)
                {
                    Race(reset);
                }

                accepted += raced && registered ? 1 : 0;
                raced = false;
            },
        });
        await using var other = await OpenStandingStillAsync(master.ListenUri!);
        for (var round = 1; round <= Rounds; round++)
        {
            // Behind a link the old holder stays without its master.
            var waits = new ControlledTime();
            await using var link = new LoopbackLink(master.ListenUri!, LoopbackLink.CopyAsync);
            await using var old = await OpenStandingStillAsync(link.Address, waits);
            await using var held = await old.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
            var waiting = await QueueAsync(other, operations);
            Volatile.Write(ref storing, true);
            Volatile.Write(ref racing, true);
            var write = WriteAsync(old, round, batch);
            var grant = await waiting.WaitAsync(Bound);
            await Volatile.Read(ref race).WaitAsync(Bound);
            Volatile.Write(ref storing, false);
            await ExpectFinalAsync(master, other, grant, write, waits, round, batch, survived: false);
            await DisconnectedAsync(old);
            Assert.True(held.LockLostToken.IsCancellationRequested);
        }

        output.WriteLine($"{Rounds} rounds: the write was registered before the end in {accepted}, and the store refused {refused}.");
    }

    private static Task<EngineDatabase> OpenStandingStillAsync(Uri address, ControlledTime? waits = null) =>
        ReplicationNodes.OpenChildAsync(ChildOptions(address), new EngineTestInputs { Time = new StillTime(), PositionWaitTime = waits });

    private static async Task ExpectFinalAsync(EngineDatabase master, EngineDatabase other, ILatticeLockHandle grant, Task write, ControlledTime waits,
        int round, bool batch, bool survived)
    {
        var pieces = other.Set<PieceSchema.Piece>();
        var first = pieces.Get(1000L + round) is not null;
        var second = pieces.Get(1_000_000L + round) is not null;
        var at = other.Position;
        Assert.Equal(first && batch, second);
        LatticeErrorEnum? error = null;
        LatticePosition? committed = null;

        // A child that knows its write committed waits for the change until the time of the wait is up, over its loss.
        await Eventually.HoldsAsync(() => write.IsCompleted || waits.ArmedTimers == 1, "The write neither ended nor waits for its change.");
        waits.Advance(Bound);
        waits.DeliverDueTimers();
        try
        {
            await write.WaitAsync(Bound);
        }
        catch (LatticeException exception)
        {
            error = exception.Error;
            committed = exception.CommittedPosition;
        }

        Assert.True(error switch
        {
            null => first,
            LatticeErrorEnum.IndeterminateOutcome => true,
            LatticeErrorEnum.Unavailable => !first,

            // The master executed it and said so, and the child lost its connection before it could follow.
            LatticeErrorEnum.SynchronizationTimeout => first && committed?.Sequence <= at.Sequence,
            _ => false,
        }, $"Round {round}: the write ended in {error?.ToString() ?? "a success"}, and the next holder found it {(first ? "there" : "absent")}.");
        Assert.True(!survived || first, $"Round {round}: the child kept its connection, and its write is not there.");

        await Task.Delay(2);
        var marker = await pieces.UpsertAsync(PieceSchema.Of(1, 8)).AsTask().WaitAsync(Bound);
        Assert.True(marker.Position.Sequence == at.Sequence + 1, $"Round {round}: {marker.Position.Sequence - at.Sequence} changes since the grant, not one.");
        Assert.Equal(first, master.Set<PieceSchema.Piece>().Get(1000L + round) is not null);
        await grant.DisposeAsync().AsTask().WaitAsync(Bound);
    }

    private static async Task WriteAsync(EngineDatabase child, int round, bool batch)
    {
        if (!batch)
        {
            await child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1000L + round, 8)).AsTask().WaitAsync(Bound);
            return;
        }

        using var changes = child.CreateWriteBatch();
        changes.Insert(PieceSchema.Patterned(1000L + round, 90_000));
        changes.Insert(PieceSchema.Of(1_000_000L + round, 8));
        await changes.CommitAsync().AsTask().WaitAsync(Bound);
    }
}
