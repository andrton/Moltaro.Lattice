using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Indexes;
using Moltaro.Lattice.Engine.Tests.Storage.Values;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Ordered;
using Moltaro.Lattice.Storage.Roots;
using Moltaro.Lattice.Storage.Values;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search;

// A partial-key search keeps both the keys it returned and its exact
// position in the index (ordered-index.md, "How a range is walked").
public sealed class SegmentedWalkTests
{
    private const int Capacity = 128;

    private static readonly string Prefix = new('f', 95);

    private static readonly LatticeSchema Schema = LatticeSchema.Compile("""
        {"StringEncoding":"Utf8","EntityTypes":[
          {"Id":1,"Name":"Item","Fields":[
            {"Id":1,"Name":"Id","Type":"Int32"},
            {"Id":2,"Name":"First","Type":"String"},
            {"Id":3,"Name":"Second","Type":"String"},
            {"Id":4,"Name":"Owner","Type":"Guid"},
            {"Id":5,"Name":"Last","Type":"String"}
          ],"PrimaryKey":[1,2,3,4,5],"Indexes":[{"Id":1,"Name":"ByText","Fields":[2,3,4,5]}]}
        ]}
        """);

    [Fact(Skip = TestSupport.CompositeKeys.Pending)]
    public void The_limit_counts_the_answer_the_returned_key_and_the_position_before_either_store_grows()
    {
        using var parts = new StandaloneIndex(Schema, "Item", "ByText");
        var item = parts.Item;
        var layout = parts.Index.Layout;
        var handle = RootArena.Handle;
        var address = Write(item, handle, 'b');
        var entry = IndexEntries.EntryOf(item, layout, address, handle);
        var reader = item.Reader(address);
        var keys = new PrimaryKeys(item.EntityType, Schema.StringEncoding, seed: 1);
        var hash = keys.StoredHash(reader);
        var key = keys.ReturnedSize(reader, Capacity);
        var position = layout.DetachedSize(entry, Capacity);
        Assert.Equal(3, key.Segments);
        Assert.Equal(3, position.Segments);

        var progress = new WalkProgress(keys);
        const long Answer = 4 * sizeof(long);
        progress.Hold(Answer);
        var keyBytes = ReturnedKeys.PlaceBytes(16, 2) + IntPtr.Size + 3L * (IntPtr.Size + 2 * Capacity);
        var entryBytes = 3L * (IntPtr.Size + Capacity);
        var peak = Answer + keyBytes + entryBytes;
        Assert.Equal(peak, progress.BytesWithRoomFor(key, position));

        var limited = Search(progress, peak - 1);
        var error = Assert.Throws<LatticeException>(() => limited.MakeRoom(key, position, default, "Item", "ByText"));
        Assert.Equal(LatticeErrorEnum.ReadLimitExceeded, error.Error);
        Assert.Equal(LatticeLimitEnum.ReadMemory, error.Limit);
        Assert.Null(limited.Progress);
        Assert.Equal(0, progress.Bytes);
        Assert.Equal(Answer, progress.Held);
        Assert.True(progress.Last.IsEmpty);

        var exact = Search(progress, peak);
        exact.MakeRoom(key, position, default, "Item", "ByText");
        Assert.Same(progress, exact.Progress);
        progress.StageKey(hash, reader, key);
        progress.StageEntry(layout, item.Arena, entry, handle, position);
        Assert.False(progress.Returned.Contains(hash, reader));
        Assert.True(progress.Last.IsEmpty);
        progress.Commit();
        Assert.True(progress.Returned.Contains(hash, reader));
        Assert.Equal(0, parts.Index.Order.Compare(progress.Last, entry, progress.LastSegments));
        Assert.Equal(keyBytes, progress.Returned.Bytes);
        Assert.Equal(peak, progress.Bytes + progress.Held);
    }

    [Theory(Skip = TestSupport.CompositeKeys.Pending)]
    [InlineData(false)]
    [InlineData(true)]
    public void A_prefix_walk_resumes_among_equal_entries_and_follows_the_last_text_across_leaves(bool reverse)
    {
        using var parts = new StandaloneIndex(Schema, "Item", "ByText");
        var item = parts.Item;
        var index = parts.Index;

        // The middle three entries tie on every part. The other two
        // groups sort on opposite sides by text and by identity.
        int[] ordered = [.. Enumerable.Range(18, 14), 15, 16, 17, .. Enumerable.Range(1, 14)];
        byte[] center = [];
        foreach (var slot in ordered)
        {
            var handle = new RootHandle(1, (uint)slot);
            var suffix = slot switch
            {
                >= 18 => 'a',
                <= 14 => 'c',
                _ => 'b',
            };
            var address = Write(item, handle, suffix);
            var entry = IndexEntries.EntryOf(item, index.Layout, address, handle);
            Assert.True(index.Tree.TryReserve(inserts: 1, removes: 0));
            index.Tree.Insert(entry);
            parts.Retired.Drain();
            if (slot == 16)
            {
                center = entry;
            }
        }

        Assert.Contains(index.Tree.Nodes(), node => node.Level > 0);
        var progress = new WalkProgress(new PrimaryKeys(item.EntityType, Schema.StringEncoding, seed: 1));
        var size = index.Layout.DetachedSize(center, Capacity);
        Assert.Equal(3, size.Segments);
        var search = Search(progress, progress.BytesWithRoomFor(null, size));
        search.MakeRoom(null, size, default, "Item", "ByText");
        var source = IndexLayout.IdentityOf(center);
        progress.StageEntry(index.Layout, item.Arena, center, reverse ? source : source.Next, size);
        progress.Commit();

        var prefix = IndexKey.Equal(Prefix);
        Assert.False(IndexWalk.IsFullKey(index.Layout, prefix));
        Span<byte> scratch = stackalloc byte[2 * SearchKey.ScratchBytes];
        var walk = new IndexWalk(index, prefix, false, reverse, default, progress.Last, scratch, progress.LastSegments);
        var expected = reverse ? ordered.Take(15).Reverse().ToArray() : ordered.Skip(16).ToArray();
        for (var step = 0; step < expected.Length; step++)
        {
            Assert.True(walk.TryNext(out var entry, out var ends));
            Assert.Equal(new RootHandle(1, (uint)expected[step]), IndexLayout.IdentityOf(entry));
            Assert.Equal(step == expected.Length - 1, ends);
        }

        Assert.False(walk.TryNext(out _, out _));
    }

    private static IndexSearch Search(WalkProgress progress, long limit) => new()
    {
        Limits = new ReadLimits(new ReadSettings(new LatticeDatabaseOptions { ReadMemoryLimit = limit }, null)),
        Progress = progress,
    };

    private static ArenaAddress Write(RootArena item, RootHandle handle, char suffix)
    {
        var writer = new RootWriter(item.Arena, item.Layout, handle);
        writer.SetInteger(item.Field("Id"), handle.Slot);
        writer.SetString(item.Field("First"), Prefix);
        // The second segment ends exactly after the shared text, with
        // four bytes for the used count and five for its text header.
        writer.SetString(item.Field("Second"), new string('s', 119));
        writer.SetGuid(item.Field("Owner"), Guid.Empty);
        writer.SetString(item.Field("Last"), new string(suffix, 97));
        return item.Publish(writer.Complete());
    }
}
