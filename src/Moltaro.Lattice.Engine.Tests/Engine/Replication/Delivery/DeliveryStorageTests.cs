using System.Runtime.CompilerServices;
using Moltaro.Lattice.Engine.Delivery;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Replication.Transactions;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery.DeliveryInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery.DeliveryTransactions;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery;

[Collection<ForcedGarbageCollectionCollection>]
public sealed class DeliveryStorageTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(256)]
    public async Task A_fault_during_publication_discards_only_the_uncommitted_delivery_blocks(int committed)
    {
        await using var master = await DeliveryMaster.OpenAsync(memory: 128L * Block,
            inputs: new EngineTestInputs { Time = new StillTime() });
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs { Time = new StillTime() });
        using var pause = child.SuspendApplying();
        var pieces = master.Set<PieceSchema.Piece>();
        for (var id = 1; id <= committed; id++)
        {
            await pieces.InsertAsync(PieceSchema.Of(id, 8)).AsTask().WaitAsync(Bound);
        }

        // Fill a metadata page in one case. A fault after encoding must leave
        // earlier transactions readable while returning every unpublished block.
        var position = master.Position;
        var tail = master.Parts!.Delivery;
        var abandoned = new List<WeakReference>();
        master.ArmPublicationSwitch(PublicationPointEnum.BeforePosition, () =>
        {
            for (var block = tail.TakenBlock; block is not null; block = block.Next)
            {
                abandoned.Add(new WeakReference(block.Bytes));
            }
        });
        master.ArmFault(EngineFaultPointEnum.DuringPublication);
        var failure = await Assert.ThrowsAsync<LatticeException>(() =>
            pieces.InsertAsync(PieceSchema.Of(committed + 1, 8, data: 4 * Block)).AsTask().WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, failure.Error);
        Assert.Equal(LatticeDatabaseStateEnum.Faulted, master.State);
        Assert.True(abandoned.Count >= 4);
        Inspect(committed);
        ExpectCollected([.. abandoned]);

        pause.Dispose();
        if (committed > 0)
        {
            await child.WaitForPositionAsync(position, Bound).AsTask().WaitAsync(Bound);
            Assert.NotNull(child.Set<PieceSchema.Piece>().Get((long)committed));
            await Eventually.HoldsAsync(() =>
            {
                lock (tail.Writes)
                {
                    return tail.PendingBytes == 0;
                }
            }, "The committed prefix was not released after application.");
        }

        Inspect(0);
        Assert.Null(child.Set<PieceSchema.Piece>().Get((long)committed + 1));

        void Inspect(int remaining)
        {
            lock (tail.Writes)
            {
                // A child that has everything leaves the Faulted master, at a moment of its own.
                if (remaining > 0)
                {
                    Assert.Equal(1, tail.CursorCount);
                }

                Assert.Equal(remaining * DeliveryStreamTests.Small, tail.PendingBytes);
                Assert.Null(tail.TakenBlock);
                Check(tail);
                Assert.True(tail.MetadataCapacityBytes <= MetadataBound(tail.ByteLimit, remaining, growing: false));
            }
        }
    }

    [Fact]
    public void Short_final_UTF8_input_can_span_blocks_and_completed_history_stays_within_the_physical_bound()
    {
        var tail = new DeliveryTail();
        Assert.Equal(33_554_432L, tail.ByteLimit);
        var child = tail.Subscribe(0);
        tail.EndCapture(child);
        const int length = Block - 2;
        tail.Begin(1, length - 20);
        TransactionFormat.WriteHeader(tail.GetSpan(20), 1, length - 20, effectCount: 1);
        tail.Advance(20);
        tail.Advance(Block - 3 - 20);
        tail.GetSpan(4)[0] = (byte)'a';
        tail.Advance(1);
        Assert.Equal(2, Blocks(tail).Length);
        Check(tail, writing: length);
        tail.Commit();
        Assert.Equal(length, tail.PendingBytes);

        for (ulong sequence = 2; sequence <= 13; sequence++)
        {
            Append(tail, sequence, Block / 2 + 1 - 20);
            Check(tail);
        }

        Append(tail, 14, 3 * Block);
        Check(tail);
        tail.Unsubscribe(child);
        Check(tail);
    }

    [Fact]
    public void Tiny_changes_grow_and_release_metadata_and_an_evicted_reader_keeps_no_history()
    {
        var tail = new DeliveryTail(16_384, TimeSpan.FromSeconds(30), new Lock(), new ControlledTime());
        var cursor = tail.Subscribe(0);
        var reader = new DeliveryReader(cursor);
        tail.EndCapture(cursor);
        var released = GrowAndDrain(tail, cursor);
        ExpectCollected(released);
        var history = Evict(tail);
        ExpectCollected(history);
        GC.KeepAlive(reader);
        GC.KeepAlive(cursor);
        GC.KeepAlive(tail);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] GrowAndDrain(DeliveryTail tail, DeliveryCursor cursor)
    {
        var observed = new HashSet<Array>();
        long total = 0;
        for (var sequence = 1; sequence <= 768; sequence++)
        {
            // Nine descending lengths force two doublings. Equal minima then fill three FIFO pages.
            var effects = Math.Max(1, 10 - sequence);
            var prior = tail.MetadataArrays().ToArray();
            Append(tail, (ulong)sequence, effects);
            total += 20 + effects;
            Assert.Equal(total, tail.PendingBytes);
            Check(tail);
            var current = tail.MetadataArrays().ToArray();
            Assert.True(tail.MetadataCapacityBytes <= MetadataBound(16_384, sequence, growing: false));
            Assert.True(prior.Union(current).Sum(Bytes) <= MetadataBound(16_384, sequence, growing: true));
            observed.UnionWith(current);
        }

        Assert.True(observed.Count >= 6);
        cursor.Sent = 768;
        Assert.True(tail.Acknowledge(cursor, 767));
        Assert.Equal(21, tail.PendingBytes);
        Check(tail);
        Assert.True(tail.Acknowledge(cursor, 768));
        Assert.Equal(0, tail.PendingBytes);
        Check(tail);
        Assert.True(tail.MetadataCapacityBytes <= MetadataBound(16_384, 0, growing: false));
        observed.ExceptWith(tail.MetadataArrays());
        Assert.True(observed.Count >= 4);
        return [.. observed.Select(array => new WeakReference(array))];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] Evict(DeliveryTail tail)
    {
        Append(tail, 769, 2 * Block);
        Check(tail);
        var held = Blocks(tail).Select(block => new WeakReference(block.Bytes))
            .Concat(tail.MetadataArrays().Select(array => new WeakReference(array))).ToArray();
        Append(tail, 770, 16_384);
        Assert.False(tail.Retains);
        Check(tail);
        return held;
    }

    private static void ExpectCollected(WeakReference[] released)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.All(released, reference => Assert.False(reference.IsAlive));
    }
}
