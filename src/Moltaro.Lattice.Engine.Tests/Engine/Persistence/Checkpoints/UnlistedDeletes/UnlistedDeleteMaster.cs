using System.Buffers;
using System.Buffers.Binary;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Allocation;
using Moltaro.Lattice.TestSupport.Memory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints.UnlistedDeletes;

// A Durable master whose checkpoints only the test starts, with a budget a test can fill: its arena has four
// segments and one MiB and keeps no empty segment. The tests store pieces 1 to Stored, save them in the base,
// and fill the page of deleted IDs the master opened with by one write batch of deletes.
internal static class UnlistedDeleteMaster
{
    public const int Stored = 2 * UnsavedChanges.PageIds + 16;

    // The room a full budget leaves: a delete's estimate and what it retires, less than a page of IDs.
    public const long Room = 6 * 1024;

    public static EngineDatabase Create(ControlledProvider provider, LatticeSchema? schema,
        Func<CancellationToken, Task>? beforeRemovals = null) =>
        EngineDatabase.Create(new LatticeDatabaseOptions
        {
            PersistenceProvider = provider,
            Schema = schema,
            OpenTimeout = Bound,
        }, new EngineTestInputs
        {
            Arena = new ArenaOptions { MemoryLimit = (4L * Segment) + (1024 * 1024), ReservedSegments = 0 },
            Allocator = new NativeAllocator(),
            DisableBackgroundMaintenance = true,
            BeforeCheckpointRemovals = beforeRemovals,
        });

    // Pieces 1 to Stored saved in the base by a checkpoint.
    public static async Task<EngineDatabase> OpenAsync(ControlledProvider provider,
        Func<CancellationToken, Task>? beforeRemovals = null)
    {
        var master = Create(provider, PieceSchema.Schema, beforeRemovals);
        try
        {
            await master.OpenAsync().AsTask().WaitAsync(Bound);
            var batch = master.CreateWriteBatch();
            for (var key = 1L; key <= Stored; key++)
            {
                batch.Insert(PieceSchema.Of(key, 10));
            }

            await batch.CommitAsync().AsTask().WaitAsync(Bound);
            await master.CheckpointAsync().WaitAsync(Bound);
            Assert.Equal(Stored, provider.Base.Count);
            return master;
        }
        catch
        {
            await master.DisposeAsync();
            throw;
        }
    }

    // The store opened again without a schema, as a restart opens it.
    public static async Task<EngineDatabase> ReopenAsync(ControlledProvider provider)
    {
        var master = Create(provider, null);
        try
        {
            await master.OpenAsync().AsTask().WaitAsync(Bound);
            return master;
        }
        catch
        {
            await master.DisposeAsync();
            throw;
        }
    }

    // Deletes the pieces of the keys from first to last: one alone by a single delete, more by one write batch.
    // Returns the position of the write and the stored root IDs its journal entry removes.
    public static async Task<(ulong Position, long[] RootIds)> DeleteAsync(EngineDatabase master,
        ControlledProvider provider, long first, long last)
    {
        LatticeWriteResult deleted;
        if (first == last)
        {
            deleted = await master.Set<PieceSchema.Piece>().DeleteAsync(first).AsTask().WaitAsync(Bound);
        }
        else
        {
            var batch = master.CreateWriteBatch();
            for (var key = first; key <= last; key++)
            {
                batch.Delete("Piece", key);
            }

            deleted = await batch.CommitAsync().AsTask().WaitAsync(Bound);
        }

        Assert.True(deleted.Changed);
        var position = deleted.Position.Sequence;
        var rootIds = RootIdsAt(provider, position);
        Assert.Equal(last - first + 1, rootIds.Length);
        return (position, rootIds);
    }

    // Deletes pieces 1 to UnsavedChanges.PageIds by one write batch, which fills the page of deleted IDs the
    // master opened with.
    public static async Task<long[]> FillThePageAsync(EngineDatabase master, ControlledProvider provider)
    {
        var (_, rootIds) = await DeleteAsync(master, provider, 1, UnsavedChanges.PageIds);
        Assert.Null(master.UnlistedSince);
        return rootIds;
    }

    // Holds the budget full, leaving Room, until disposed.
    public static IDisposable FillTheBudget(EngineDatabase master) => LeaveAbout(master, Room, out _);

    // Holds the budget of an instance that is not Ready yet, leaving Room, until disposed.
    public static IDisposable FillTheBudgetWhileOpening(EngineDatabase node)
    {
        var array = (node.Budget.Limit - node.Budget.Charged - Room) / 8 * 8;
        return node.HoldBudgetBacking(checked((int)(array - RuntimeLayout.ArrayHeaderBytes)));
    }

    // The stored root IDs of the effects of the journal entry at the position, read as recovery reads them.
    public static long[] RootIdsAt(ControlledProvider provider, ulong position)
    {
        var bytes = provider.Journal.Single(entry => entry.Sequence == position).Effects;
        var count = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(Journal.HeaderSize - sizeof(int), sizeof(int)).ToArray());
        var reader = new SequenceReader<byte>(bytes.Slice(Journal.HeaderSize));
        var rootIds = new long[count];
        for (var index = 0; index < count; index++)
        {
            Assert.True(Journal.TryReadEffect(ref reader, out var effect));
            rootIds[index] = effect.RootId;
        }

        return rootIds;
    }

    // The rows of the base that hold any of the stored root IDs.
    public static int RowsOf(ControlledProvider provider, IEnumerable<long> rootIds)
    {
        var wanted = rootIds.ToHashSet();
        return provider.Base.Values.Count(row => wanted.Contains(row.RootId));
    }

    // The keys of 1 to Stored the node holds.
    public static long[] StoredKeys(EngineDatabase node)
    {
        var pieces = node.Set<PieceSchema.Piece>();
        var keys = new List<long>();
        for (var key = 1L; key <= Stored; key++)
        {
            if (pieces.Get(key) is not null)
            {
                keys.Add(key);
            }
        }

        return [.. keys];
    }

    // The pages of deleted IDs the instance holds.
    public static int UnsavedPages(EngineDatabase master) =>
        master.InspectHeld().Arrays.Count(array => array.Owner == nameof(UnsavedChanges) && array.ElementType == typeof(long));
}
