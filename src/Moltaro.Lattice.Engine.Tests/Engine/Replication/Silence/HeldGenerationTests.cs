using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.ForwardingDeadline;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.MasterSilence;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence;

// An idle child of a MemoryOnly master holds a generation the master still admits (docs/design/operation-retry-protocol.md,
// "Expiry, cleanup and crash ordering"), also when a holder of the lock of the writes kept the master's sender from
// advancing a due generation: once the lock is free, the child has the next generation before its own closes. The test
// owns the clocks of the operations and of the silence on both sides; the master's clock of the silence runs half a
// generation duration behind its clock of the operations.
public sealed class HeldGenerationTests
{
    // A heartbeat every two minutes, so that an idle sender wakes only once a generation duration.
    private static readonly TimeSpan SilenceTimeout = TimeSpan.FromMinutes(6);

    private static readonly TimeSpan Half = WriteCoordinator.GenerationDuration / 2;

    // The first generation starts when the master opens, S. The sender's idle wait ends at S + 90 s, inside the second
    // generation, while a holder that publishes nothing keeps the lock from before the due time S + 60 s. Just before
    // S + 120 s, where the first generation closes, the child must hold the second.
    [Fact]
    public Task A_forwarded_write_of_an_idle_child_is_admitted_after_a_generation_boundary_when_a_holder_of_the_lock_kept_the_sender_from_advancing_the_generation_due_before_it() =>
        ExpectAdmittedAfterTheBoundaryAsync(advancedAtTheWake: false);

    // As above, but the holder ends, and the generation advances as a maintenance turn advances it, after the sender has
    // read the generation it gives its child and before it decides how long to wait.
    [Fact]
    public Task A_forwarded_write_of_an_idle_child_is_admitted_after_a_generation_boundary_when_the_generation_advances_between_the_senders_reading_of_it_and_its_wait() =>
        ExpectAdmittedAfterTheBoundaryAsync(advancedAtTheWake: true);

    private static async Task ExpectAdmittedAfterTheBoundaryAsync(bool advancedAtTheWake)
    {
        var operation = new ControlledTime();
        var sending = new ControlledTime();
        var receiving = new ControlledTime();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs
        {
            OperationTime = operation,
            SilenceTime = sending,
        });
        var first = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4));
        await using var child = await ReplicationNodes.OpenChildAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = master.ListenUri!,
            PeerSilenceTimeout = SilenceTimeout,
            SynchronizationTimeout = Bound,
        }, new EngineTestInputs { SilenceTime = receiving });
        await child.WaitForPositionAsync(first.Position, Bound).AsTask().WaitAsync(Bound);
        await AwaitReceiveAsync(receiving);
        await Eventually.HoldsAsync(() => sending.ArmedTimers == 1, "The connection never went idle.");
        operation.Advance(Half);

        var writes = master.Parts!.Delivery.Writes;
        HeldWrites? held = HeldWrites.Start(writes);
        try
        {
            operation.Advance(WriteCoordinator.GenerationDuration);
            var previous = sending.ArmCount;
            sending.Advance(WriteCoordinator.GenerationDuration);
            if (advancedAtTheWake)
            {
                // The sender reads its clock of the silence, for the time to its heartbeat, after the generation and
                // before it decides how long to wait.
                sending.OnNextTimestamp(() =>
                {
                    Interlocked.Exchange(ref held, null)?.Dispose();
                    lock (writes)
                    {
                        master.Parts!.Coordinator.MaintainReceipts();
                    }
                });
            }

            Assert.Equal(1, await Task.Run(sending.DeliverDueTimers).WaitAsync(Bound));
            await Eventually.HoldsAsync(() => sending.ArmCount > previous && sending.ArmedTimers == 1,
                "The sender did not wait idle again after its wake.");
            Assert.Equal(advancedAtTheWake, held is null);
        }
        finally
        {
            Interlocked.Exchange(ref held, null)?.Dispose();
        }

        // Another holder, such as the master's acknowledgement of the child's first Applied, can still keep the
        // sender's next wake from advancing the generation, and that sender tries again a second later: the test's
        // one wake needs the generation the master's maintenance advances once the lock is free.
        await Eventually.HoldsAsync(() => master.Parts!.Coordinator.HasAdvertised(first.OperationId.Generation + 1),
            "The master did not advance the generation once the holder let go.");

        var received = receiving.ArmCount;
        operation.Advance(Half - Tick);
        sending.Advance(Half - Tick);
        await Task.Run(sending.DeliverDueTimers).WaitAsync(Bound);
        await AwaitReceiveAsync(receiving, received);

        operation.Advance(Tick);
        sending.Advance(Tick);
        var forwarded = await child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 4)).AsTask().WaitAsync(Bound);

        Assert.True(forwarded.Changed);
        Assert.Equal(first.OperationId.Generation + 1, forwarded.OperationId.Generation);
    }
}
