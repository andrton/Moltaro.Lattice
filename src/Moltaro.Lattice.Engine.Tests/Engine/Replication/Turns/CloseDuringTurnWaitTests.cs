using Moltaro.Lattice.Engine.Protection;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Storage.Budgeting;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;

// The close of a master, and the abort of its connections after a fault, end a connection that waits for a
// turn or for memory at once, without the grace of SlowPeerTimeout (TurnMaster): the master holds nothing
// more, its port is free, and the child fails its open with Unavailable at its OpenTimeout. The fault is a
// breach of retirement on a delete, which the reserve for one delete admits even when no memory is left
// (EngineTestInputs.BeforeRetirement).
public sealed class CloseDuringTurnWaitTests
{
    private static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData("turn", "close")]
    [InlineData("turn", "abort")]
    [InlineData("memory", "close")]
    [InlineData("memory", "abort")]
    public async Task Close_or_abort_ends_a_child_waiting_for_a_turn_or_for_memory_without_the_grace_and_frees_the_port(string waitingFor, string end)
    {
        var allocator = new CountingNativeAllocator();
        var faulting = false;
        var attempts = 0;
        var childTime = new ControlledTime();
        var master = await TurnMaster.OpenAsync(limit: 1, new EngineTestInputs
        {
            Time = new StillTime(),
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
            BeforeChildLoadReservation = _ => Interlocked.Increment(ref attempts),
            BeforeRetirement = kind =>
            {
                if (Volatile.Read(ref faulting) && kind is RetiredKindEnum.Root or RetiredKindEnum.DeletedRoot)
                {
                    throw new RetirementInvariantException();
                }
            },
        }, memoryLimit: 8L * InstanceBudget.Segment);
        var address = master.ListenUri!;
        var pieces = master.Set<PieceSchema.Piece>();
        await Pieces.InsertBeyondALinkAsync(master);

        TurnChild? holder = null;
        IDisposable? room = null;

        try
        {
            if (waitingFor == "turn")
            {
                holder = TurnChild.Start(master, new EngineTestInputs { Time = new StillTime() });
                await holder.LoadingAsync();
            }
            else
            {
                room = HeldInventory.LeaveAbout(master, 0, out _);
            }

            await using var child = TurnChild.Start(master, new EngineTestInputs { DeliveryTime = childTime }, OpenTimeout);

            if (waitingFor == "turn")
            {
                await TurnMaster.WaitingAsync(master, 1);
            }
            else
            {
                await Eventually.HoldsAsync(() => Volatile.Read(ref attempts) == 1 && master.LoadTurns!.Held == 1,
                    "The child whose turn came did not try to reserve the memory of its load.");
            }

            if (end == "abort")
            {
                Volatile.Write(ref faulting, true);
                await Assert.ThrowsAsync<LatticeException>(() => pieces.DeleteAsync(1L).AsTask().WaitAsync(Bound));
                Assert.Equal(LatticeDatabaseStateEnum.Faulted, master.State);
            }

            await master.CloseAsync().AsTask().WaitAsync(Bound);
            allocator.ExpectEverythingReturned();

            // The child has lost its connection and pauses before it tries the address again.
            await childTime.AdvanceOnceArmedAsync(new LatticeDatabaseOptions().ShortestReconnectPause, OpenTimeout);
            await Eventually.HoldsAsync(() =>
            {
                childTime.DeliverDueTimers();
                return child.Opening.IsCompleted;
            }, "The open of the child did not end at its OpenTimeout once its master had gone.");
            var failure = await Assert.ThrowsAsync<LatticeException>(() => child.Opening);
            Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
            Assert.False(child.Replied);

            await using var second = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, address, new EngineTestInputs { Time = new StillTime() });
            Assert.Equal(address, second.ListenUri);
        }
        finally
        {
            room?.Dispose();

            if (holder is not null)
            {
                await holder.DisposeAsync().AsTask().WaitAsync(Bound);
            }

            await master.DisposeAsync().AsTask().WaitAsync(Bound);
        }
    }
}
