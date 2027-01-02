using Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.ChildSilence;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.Breaker;

// Once an exclusive lock is granted again, a write of the lost holder whose outcome is unknown to it is there for the
// new holder, or it never runs (docs/decisions/advisory-locks.md, "Release, uncertain writes and loss").
public sealed class UnknownWriteHandoffTests
{
    private const long Key = 7;
    private const string Part = "the master has a part of it";
    private const string Unregistered = "the master has it whole and has not registered it";
    private const string Unpublished = "the master has registered it and has not published it";

    // Into the last frame of the write, which the child has then sent as far as it knows.
    private const int PassedOfPart = 99_000;

    // The holder falls silent, but for the second place: a master that is at work on a request waits for no byte, so
    // there the holder is lost because it confirms no change for SlowPeerTimeout.
    [Theory]
    [InlineData(Part)]
    [InlineData(Unregistered)]
    [InlineData(Unpublished)]
    public async Task A_write_stopped_on_its_way_when_its_child_is_lost_is_read_by_the_next_exclusive_holder_or_never_runs(string place)
    {
        var silence = new ControlledTime();
        var operations = new ControlledTime();
        var delivery = new ControlledTime();
        var storage = new HeldPersistence(holding: false);
        using var registration = new HeldEngineCallback();
        var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var frames = 0;
        await using var master = await ReplicationNodes.OpenMasterAsync(MasterOptions(PieceSchema.Schema), new EngineTestInputs
        {
            // Apart: the holder is lost by one of the two ways alone, and the request of the next holder is seen by the timer
            // it arms on the clock of the operations.
            ChildSilenceTime = silence,
            OperationTime = operations,
            DeliveryTime = delivery,
            Persistence = storage,
            ObserveMasterRequestFrame = _ => Interlocked.Increment(ref frames),
            BeforeForwardedRegistration = _ =>
            {
                if (place == Unregistered)
                {
                    registration.Hold();
                }
            },
            AfterForwardedRegistration = (_, _) => registered.TrySetResult(),
        });
        await using var link = SeveredLink.Start(master.ListenUri!);
        var id = default(LatticeOperationId);
        await using var old = await ReplicationNodes.OpenChildAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = link.Address,
            PeerSilenceTimeout = TimeSpan.FromDays(1),
            OperationSubmitting = submitted => id = submitted,
        }, new EngineTestInputs { Time = new StillTime() });
        await using var other = await ReplicationNodes.OpenChildAsync(ChildOptions(master.ListenUri!), new EngineTestInputs { Time = new StillTime() });
        try
        {
            await using var held = await old.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
            await MasterWaitsAsync(silence, children: 2);

            // The write is stopped.
            var sent = link.SentBytes;
            if (place == Part)
            {
                link.SeverToMaster(after: PassedOfPart);
            }
            else if (place == Unpublished)
            {
                storage.Hold();
            }

            Advance(silence, Tick);
            var write = old.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Patterned(Key, 100_000)).AsTask();
            await Eventually.HoldsAsync(() => link.SentBytes - sent > PassedOfPart && Volatile.Read(ref frames) > 0, "The write did not reach the master.");
            var waiting = await QueueAsync(other, operations);
            if (place == Unpublished)
            {
                await storage.NextAsync();
            }

            // Its holder is lost.
            if (place == Unregistered)
            {
                await registration.ReachedAsync(write);

                // The master waits for the other child since its request for the lock: the next wait at a later time shows
                // that the child has confirmed the change.
                await silence.AdvanceOnceArmedAsync(SilenceTimeout, Tick);
                await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
                await MasterWaitsAsync(silence);
                Advance(delivery, new LatticeDatabaseOptions().SlowPeerTimeout);
            }
            else
            {
                await MasterWaitsAsync(silence, children: 2);
                if (place == Unpublished)
                {
                    link.SeverToMaster();
                }

                await LoseToSilenceAsync(master, silence, other);
            }

            // The lock is granted, for a registered write not before it has published.
            if (place == Unpublished)
            {
                await MasterServesAsync(master, children: 1);
                await Task.WhenAny(waiting, Task.Delay(200, TestContext.Current.CancellationToken));
                Assert.False(waiting.IsCompleted, "The lock was granted before the write of its lost holder had published.");
                storage.ReleaseAll();
            }

            await BoundedWait.ForAsync(waiting, "The wait for the lock of the lost child");
            await using var next = await waiting;
            await ExpectAsync(other, id, runs: place == Unpublished);

            // The write goes on, and others publish after it.
            link.HealToMaster();
            registration.Release();
            if (place == Unregistered)
            {
                await registered.Task.WaitAsync(Bound);
            }

            await ErrorAsync(write, LatticeErrorEnum.IndeterminateOutcome);
            Assert.True(held.LockLostToken.IsCancellationRequested);
            await MasterServesAsync(master, children: 1);
            var position = master.Position.Sequence;
            for (var key = 100L; key < 103; key++)
            {
                await other.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(key, 8)).AsTask().WaitAsync(Bound);
            }

            Assert.Equal(position + 3, master.Position.Sequence);
            await ExpectAsync(other, id, runs: place == Unpublished);
        }
        finally
        {
            registration.Release();
            storage.ReleaseAll();
        }
    }

    // The other child gives a sign of life in every interval until the master has given up the lost one. The wait for the
    // lost one begins with the last of its bytes, which can reach the master after the clock has moved, so the test does
    // not name its end. The exact deadline is in SilentChildLockTests.
    private static Task LoseToSilenceAsync(EngineDatabase master, ControlledTime silence, EngineDatabase other) =>
        Eventually.HoldsAsync(async limit =>
        {
            Advance(silence, Interval);
            await using (await other.Locks.AcquireExclusiveAsync("a sign of life", cancellationToken: limit))
            {
            }

            return ConnectionProbe.Count(master) == 1;
        }, "The master did not give up the silent child.");

    private static async Task ExpectAsync(EngineDatabase holder, LatticeOperationId id, bool runs)
    {
        Assert.Equal(runs, holder.Set<PieceSchema.Piece>().Get(Key) is not null);
        var status = await holder.GetOperationStatusAsync(id).AsTask().WaitAsync(Bound);
        Assert.Equal(runs ? LatticeOperationStateEnum.Committed : LatticeOperationStateEnum.Unknown, status.State);
    }
}
