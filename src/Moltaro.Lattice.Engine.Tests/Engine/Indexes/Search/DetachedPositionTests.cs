using System.Runtime.InteropServices;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Indexes;
using Moltaro.Lattice.Engine.Tests.Storage.Values;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Ordered;
using Moltaro.Lattice.Storage.Roots;
using Moltaro.Lattice.Storage.Values;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search;

// A position owns its text, including every shared part (ordered-index.md,
// "How a range is walked"). Array capacity limits one buffer, not the
// sum of the texts. Test the large lengths without ever copying a large value.
public sealed class DetachedPositionTests
{
    [Theory(Skip = TestSupport.CompositeKeys.Pending)]
    [InlineData(true)]
    [InlineData(false)]
    public void Texts_that_fit_individually_can_cross_both_the_array_and_signed_integer_boundaries(bool reference)
    {
        const int Count = 9;
        var ids = Enumerable.Range(1, Count);
        var fields = string.Join(',', ids.Select(id => $$"""{"Id":{{id}},"Name":"K{{id}}","Type":"String"}"""));
        var indexFields = reference ? "10" : string.Join(',', ids);
        var schema = LatticeSchema.Compile($$$"""
            {"EntityTypes":[
              {"Id":1,"Name":"Target","Fields":[{{{fields}}}],"PrimaryKey":[{{{string.Join(',', ids)}}}]},
              {"Id":2,"Name":"Item","Fields":[{{{fields}}},
                {"Id":10,"Name":"Link","Type":"Reference","EntityType":"Target"},
                {"Id":11,"Name":"Id","Type":"Int32"}
              ],"PrimaryKey":[11],"Indexes":[{"Id":1,"Name":"ByText","Fields":[11,{{{indexFields}}}]}]}
            ]}
            """);
        using var item = new RootArena(schema, "Item");
        var layout = IndexLayout.Compile(item.EntityType.Indexes[0], item.Layout);
        var walk = new WalkProgress(new PrimaryKeys(item.EntityType, schema.StringEncoding, seed: 1));
        var entry = new byte[IndexLayout.IdentityBytes + sizeof(int) + Count * IndexLayout.SharedTextBytes];
        foreach (var boundary in new[] { Array.MaxLength, int.MaxValue })
        {
            for (var delta = -1; delta <= 1; delta++)
            {
                var length = (long)boundary + delta;
                var text = length - IndexLayout.IdentityBytes - sizeof(int) - Count * (1 + sizeof(uint));
                var offset = IndexLayout.IdentityBytes + sizeof(int);
                for (var index = 0; index < Count; index++)
                {
                    entry[offset] = IndexLayout.SharedTextHead;
                    var bytes = (uint)(text / Count + (index < text % Count ? 1 : 0));
                    Assert.InRange(bytes, 65U, (uint)ValueBlocks.MostValueBytes);
                    MemoryMarshal.Write(entry.AsSpan(offset + 1), in bytes);
                    offset += IndexLayout.SharedTextBytes;
                }

                var size = layout.DetachedSize(entry, Array.MaxLength);
                Assert.Equal(length, size.Length);
                Assert.Equal(length <= Array.MaxLength ? 0 : Count, size.Segments);
                if (size.Segments == 0)
                {
                    Assert.Equal(2 * length, walk.BytesWithRoomFor(null, size));
                }
                else
                {
                    // A segment includes both the used byte count and the
                    // five bytes that precede the largest detached text.
                    Assert.Equal(sizeof(int) + 1 + sizeof(uint) + ValueBlocks.MostValueBytes, size.SegmentLength);
                    Assert.Equal(Count * ((long)size.SegmentLength + IntPtr.Size), walk.BytesWithRoomFor(null, size));
                }

                Assert.Equal(0, walk.Bytes);
            }
        }

        Assert.Equal(Array.MaxLength, WalkProgress.CapacityFor(1 << 30, (1 << 30) + 1));
    }

    [Fact(Skip = TestSupport.CompositeKeys.Pending)]
    public void A_growth_or_a_failed_build_preserves_the_previous_position_and_the_next_step_can_replace_it()
    {
        using var item = new RootArena(Mixed, "Item");
        var layout = IndexLayout.Compile(item.EntityType.Indexes[0], item.Layout);
        var order = new IndexOrder(layout, item.Arena);
        var walk = new WalkProgress(new PrimaryKeys(item.EntityType, item.Schema.StringEncoding, seed: 1));
        var first = Entry(null);
        var a = Entry("a");
        var b = Entry("b");
        var c = Entry("c", 118);
        const int Capacity = 128;
        var small = layout.DetachedSize(first, Capacity);
        var three = layout.DetachedSize(a, Capacity);
        var four = layout.DetachedSize(c, Capacity);
        Assert.Equal(0, small.Segments);
        Assert.Equal(3, three.Segments);
        Assert.Equal(4, four.Segments);

        // The small entry holds a null composite and a following null.
        // Its two 64-byte arrays are both live while staging grows.
        MakeRoom(small, 128);
        Stage(first, small);
        walk.Commit();
        Compare(first, 0);
        Compare(a, 1);

        const int OneSegment = Capacity + sizeof(long);
        MakeRoom(three, 128 + 3 * OneSegment);
        Stage(a, three);
        Compare(first, 0);
        Assert.Equal(64 + 3 * OneSegment, walk.Bytes);

        // The constructor failed. A new stage supersedes it and needs
        // a larger directory, still beside the committed small entry.
        MakeRoom(four, 64 + 7 * OneSegment);
        Stage(c, four);
        Compare(first, 0);
        Assert.Equal(64 + 4 * OneSegment, walk.Bytes);
        walk.Commit();
        Compare(c, 0);
        Compare(b, 1);
        Compare(first, -1);

        // The first differing part lies in the second segment. Check
        // both sides of that position after the next successful build.
        MakeRoom(three, 64 + 7 * OneSegment);
        Stage(b, three);
        Compare(c, 0);
        walk.Commit();
        Compare(a, 1);
        Compare(b, 0);
        Compare(c, -1);

        MakeRoom(small, 64 + 7 * OneSegment);
        Stage(first, small);
        Compare(b, 0);
        walk.Commit();
        Compare(first, 0);
        Compare(c, 1);

        void MakeRoom(PartSizes size, long peak)
        {
            var held = walk.Bytes;
            Assert.Equal(peak, walk.BytesWithRoomFor(null, size));
            var limited = Search(peak - 1);
            var refusal = Assert.Throws<LatticeException>(() => limited.MakeRoom(null, size, default, "Item", "ByLink"));
            Assert.Equal(LatticeErrorEnum.ReadLimitExceeded, refusal.Error);
            Assert.Equal(LatticeLimitEnum.ReadMemory, refusal.Limit);
            Assert.Null(limited.Progress);
            Assert.Equal(held, walk.Bytes);
            var again = Assert.Throws<LatticeException>(() => limited.CheckRound(0, default, "Item", "ByLink"));
            Assert.Equal(refusal.Limit, again.Limit);

            var enough = Search(peak);
            enough.MakeRoom(null, size, default, "Item", "ByLink");
        }

        IndexSearch Search(long limit) => new()
        {
            Limits = new ReadLimits(new ReadSettings(new LatticeDatabaseOptions { ReadMemoryLimit = limit }, null)),
            Progress = walk,
        };

        void Stage(byte[] entry, PartSizes size) => walk.StageEntry(layout, item.Arena, entry, RootArena.Handle, size);

        void Compare(byte[] entry, int sign) =>
            Assert.Equal(sign, Math.Sign(order.Compare(walk.Last, entry, walk.LastSegments)));

        byte[] Entry(string? second, int length = 96)
        {
            var writer = item.Writer();
            writer.SetInteger(item.Field("Id"), 1);
            writer.SetNull(item.Field("Ticket"));
            if (second is null)
            {
                writer.SetNull(item.Field("Link"));
            }
            else
            {
                var key = PrimaryKey.Create(new string('x', 95), short.MinValue, new string(second[0], length),
                    Guid.Empty, new string('y', 97), ulong.MaxValue);
                writer.SetReference(item.Field("Link"), key);
            }

            return IndexEntries.EntryOf(item, layout, item.Publish(writer.Complete()), RootArena.Handle);
        }
    }

    internal static LatticeSchema Mixed { get; } = LatticeSchema.Compile("""
        {"EntityTypes":[
          {"Id":1,"Name":"Target","Fields":[
            {"Id":1,"Name":"First","Type":"String"},
            {"Id":2,"Name":"Number","Type":"Int16"},
            {"Id":3,"Name":"Second","Type":"String","Comparison":"OrdinalIgnoreCase"},
            {"Id":4,"Name":"Owner","Type":"Guid"},
            {"Id":5,"Name":"Last","Type":"String"},
            {"Id":6,"Name":"Unit","Type":"UInt64"}
          ],"PrimaryKey":[1,2,3,4,5,6]},
          {"Id":2,"Name":"Item","Fields":[
            {"Id":1,"Name":"Id","Type":"Int32"},
            {"Id":2,"Name":"Link","Type":"Reference","EntityType":"Target","Nullable":true},
            {"Id":3,"Name":"Ticket","Type":"Int32","Nullable":true}
          ],"PrimaryKey":[1],"Indexes":[{"Id":1,"Name":"ByLink","Fields":[2,3,1]}]}
        ]}
        """);
}
