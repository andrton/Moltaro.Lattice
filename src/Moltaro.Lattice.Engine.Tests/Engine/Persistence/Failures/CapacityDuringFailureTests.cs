using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures;

// The slots of admission while the store fails: a write that waits for room keeps its own admission deadline
// (LatticeDatabaseOptions.OperationAdmissionTimeout) while the master waits for its store, and the room a
// definite rollback gives back is neither lost nor counted twice when a waiting write gives up at that moment.
public sealed class CapacityDuringFailureTests
{
    private static readonly TimeSpan AdmissionTimeout = TimeSpan.FromSeconds(1);

    [Fact]
    public async Task A_write_whose_admission_deadline_passes_while_the_master_waits_for_its_store_is_refused_and_never_runs_when_the_store_returns()
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        var leadership = new ControlledTime();
        var ids = new List<LatticeOperationId>();
        await using var master = await OpenAsync(provider, time, leadership, ids.Add);
        using var held = new HeldEngineCallback();
        var writes = await FillAsync(master, provider, held);
        var unreachable = true;
        provider.Confirming = _ => unreachable
            ? throw new LatticeException(LatticeErrorEnum.Unavailable, "The store cannot be reached.")
            : Task.FromResult(true);
        provider.Committed = () =>
        {
            provider.Committed = null;
            throw new LatticeException(LatticeErrorEnum.IndeterminateOutcome, "Lost reply.");
        };

        var later = master.Set("Piece").DeleteAsync(100L).AsTask();
        var arms = leadership.ArmCount;
        held.Release();
        await Eventually.HoldsAsync(() => provider.Confirmations > 0, "The master did not try to reach its store.");

        time.Advance(AdmissionTimeout);
        time.DeliverDueTimers();
        await FailureAsync(later, LatticeErrorEnum.Unavailable, default);

        unreachable = false;
        await DriveAsync(leadership, arms, Task.WhenAll(writes), TimeSpan.FromSeconds(1));
        await Task.WhenAll(writes).WaitAsync(Bound);
        Assert.Equal(CommitGroup.MaxOperations, ids.Count);
        Assert.Equal(CommitGroup.MaxOperations, provider.Journal.Count);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        Assert.Equal(0, master.Counters.QueuedWrites);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Room_given_back_by_a_definite_rollback_while_a_waiting_write_gives_up_is_neither_lost_nor_counted_twice(bool expires)
    {
        for (var round = 0; round < 10; round++)
        {
            var provider = new ControlledProvider();
            var time = new ControlledTime();
            var ids = new List<LatticeOperationId>();
            await using var master = await OpenAsync(provider, time, new ControlledTime(), ids.Add);
            using (var held = new HeldEngineCallback())
            {
                var writes = await FillAsync(master, provider, held, rollBack: true);
                using var caller = new CancellationTokenSource();
                var later = master.Set("Piece").DeleteAsync(100L, caller.Token).AsTask();

                // The rollback gives the room back while the waiting write gives up.
                using var start = new Barrier(2);
                var release = Task.Run(() =>
                {
                    start.SignalAndWait(Bound);
                    held.Release();
                });
                var giveUp = Task.Run(() =>
                {
                    start.SignalAndWait(Bound);
                    if (expires)
                    {
                        time.Advance(AdmissionTimeout);
                        time.DeliverDueTimers();
                    }
                    else
                    {
                        caller.Cancel();
                    }
                });
                await Task.WhenAll(release, giveUp).WaitAsync(Bound);

                await FailureAsync(writes[0], LatticeErrorEnum.Unavailable, ids[0]);
                await Task.WhenAll(writes[1..]).WaitAsync(Bound);
                var outcome = await Record.ExceptionAsync(() => later.WaitAsync(Bound));
                Assert.Equal(outcome is null, ids.Count > CommitGroup.MaxOperations && provider.Receipts.ContainsKey(ids[^1]));
                Assert.True(outcome is null or OperationCanceledException or LatticeException { Error: LatticeErrorEnum.Unavailable },
                    $"The waiting write ended with {outcome}.");
                Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
                Assert.Equal(0, master.Counters.QueuedWrites);
            }

            // Every slot is free again, and only every slot: a full group admits one more write only after it.
            using var again = new HeldEngineCallback();
            var full = await FillAsync(master, provider, again);
            var extra = master.Set("Piece").DeleteAsync(200L).AsTask();
            Assert.Equal(CommitGroup.MaxOperations, master.Counters.QueuedWrites);
            Assert.False(extra.IsCompleted);
            again.Release();
            await Task.WhenAll(full).WaitAsync(Bound);
            await extra.WaitAsync(Bound);
        }
    }

    private static async Task<EngineDatabase> OpenAsync(ControlledProvider provider, ControlledTime time,
        ControlledTime leadership, Action<LatticeOperationId> capture)
    {
        var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Schema = PieceSchema.Schema,
            PersistenceProvider = provider,
            OperationSubmitting = capture,
            OperationAdmissionTimeout = AdmissionTimeout,
            LeadershipCheckInterval = TimeSpan.FromDays(1),
        }, new EngineTestInputs
        {
            OperationTime = time,

            // Apart: the admission deadline of a write passes while the master goes on waiting for its store.
            LeadershipTime = leadership,
            DisableBackgroundMaintenance = true,
        });
        await master.OpenAsync().AsTask().WaitAsync(Bound);
        return master;
    }
}
