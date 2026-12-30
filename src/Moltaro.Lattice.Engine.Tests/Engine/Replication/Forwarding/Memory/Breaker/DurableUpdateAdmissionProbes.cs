using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Updates;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Memory.Breaker;

// Probes of the breaker, target 7: on a durable master too an update takes no memory before its admission (the
// brief, step 2, "The estimate": "the record of its changed fields counts in the estimate or is made after it";
// storage-and-maintenance.md, "The balance"). The master stores through ControlledProvider. Its budget leaves the
// room of the record of the outcomes of one command, or one byte less, when the update reaches it: the update is
// refused for memory, the charge is what it was before, nothing is journaled, and once the room is given back
// the charge is that of before the update and the update then commits. A durable master is not compared with
// its inventory (HeldInventory.ExpectAtRest): it charges bytes the inventory does not report.
public sealed class DurableUpdateAdmissionProbes
{
    private static readonly long Record = MemoryBudget.ArrayBytes<byte>(UpdateOutcome.BitmapLength(1));

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, -1)]
    [InlineData(true, 0)]
    [InlineData(true, -1)]
    public async Task An_update_on_a_full_durable_master_is_refused_for_memory_and_keeps_nothing_of_its_record(bool forwarded, int beside)
    {
        var provider = new ControlledProvider();
        var allocator = new CountingNativeAllocator();
        Action? atRequestFrame = null;
        await using var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = provider,
            Schema = PieceSchema.Schema,
            ListenUri = LoopbackAddresses.NextListenUri(),
            MemoryLimit = ForwardingNodes.Limit,
        }, new EngineTestInputs
        {
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
            ObserveMasterRequestFrame = _ => Interlocked.Exchange(ref atRequestFrame, null)?.Invoke(),
        });
        await ListenFailure.ExplainAsync(BoundedWait.ForAsync(master.OpenAsync().AsTask(), "The open of the master"));
        await using var child = await ReplicationNodes.OpenChildAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = master.ListenUri,
            SynchronizationTimeout = Bound,
        }, new EngineTestInputs { DisableBackgroundMaintenance = true });
        var stored = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8)).AsTask().WaitAsync(Bound);
        await child.WaitForPositionAsync(stored.Position, Bound);
        await Settled.WaitAsync(master, child);
        var rest = master.Budget.Charged;
        var granted = allocator.OutstandingBytes;
        var sender = forwarded ? child : master;
        var journaled = provider.Journal.Count;
        var room = Record + beside;
        LoadRoom? full = null;
        long charged = 0;

        try
        {
            void Fill()
            {
                full = LoadRoom.Leave(master, room);
                charged = master.Budget.Charged;
            }

            Task<LatticeWriteResult> updating;
            if (forwarded)
            {
                Volatile.Write(ref atRequestFrame, Fill);
                updating = Update(sender).CommitAsync().AsTask();
            }
            else
            {
                Fill();
                updating = Update(sender).CommitAsync().AsTask();
            }

            var failure = await Assert.ThrowsAsync<LatticeException>(() => updating.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.WriteRejected, failure.Error);
            Assert.Equal(LatticeLimitEnum.Memory, failure.Limit);
            Assert.NotNull(full);
            Assert.True(master.Budget.Charged <= charged, $"The refused update kept {master.Budget.Charged - charged} bytes charged.");
        }
        finally
        {
            full?.Dispose();
        }

        Assert.Equal(stored.Position, master.Position);
        Assert.Equal(journaled, provider.Journal.Count);
        Assert.Equal(PieceSchema.Of(1, 8).Name, master.Set<PieceSchema.Piece>().Get(1L)?.Name);
        await Settled.WaitAsync(master, child);
        Assert.Equal(rest, master.Budget.Charged);
        Assert.Equal(granted, allocator.OutstandingBytes);

        var written = await Update(sender).CommitAsync().AsTask().WaitAsync(Bound);
        Assert.Equal(stored.Position.Sequence + 1, written.Position.Sequence);
    }

    private static LatticeUpdate Update(ILatticeDatabase node)
    {
        var update = node.Set<PieceSchema.Piece>().CreateUpdate(1L);
        update.Assign("Name", "updated");
        return update;
    }
}
