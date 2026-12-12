using System.Runtime.CompilerServices;
using Moltaro.Lattice.Engine.Delivery;
using Moltaro.Lattice.Replication.Transactions;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery.DeliveryInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery.DeliveryTransactions;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery;

[Collection<ForcedGarbageCollectionCollection>]
public sealed class DeliveryStorageTests
{
    [Fact(Skip = ReplicationNodes.DeliveryPending)]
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

    [Fact(Skip = ReplicationNodes.DeliveryPending)]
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
