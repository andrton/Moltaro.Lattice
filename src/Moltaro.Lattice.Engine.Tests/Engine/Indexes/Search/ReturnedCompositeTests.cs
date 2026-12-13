using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Tests.Storage.Values;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Roots;
using Moltaro.Lattice.Storage.Values;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search;

// A pass owns the primary key even after the root has gone. Charge the
// arrays that keep it and check the whole key on a hash collision, as for
// scalar keys (queries.md, "Temporary memory of a read").
public sealed class ReturnedCompositeTests
{
    [Theory(Skip = TestSupport.CompositeKeys.Pending)]
    [InlineData("Utf8", 9)]
    [InlineData("Utf16", 18)]
    public void The_room_for_a_key_counts_the_sum_in_UTF16_code_units_without_truncating_it(string encoding, int count)
    {
        var ids = Enumerable.Range(1, count);
        var fields = ids.Select(id => $$"""{"Id":{{id}},"Name":"K{{id}}","Type":"String"}""");
        var schema = LatticeSchema.Compile($$$"""
            {"StringEncoding":"{{{encoding}}}","EntityTypes":[
              {"Id":1,"Name":"Item","Fields":[{{{string.Join(',', fields)}}}],"PrimaryKey":[{{{string.Join(',', ids)}}}]}
            ]}
            """);
        using var item = new RootArena(schema, "Item");
        var keys = new PrimaryKeys(item.EntityType, schema.StringEncoding, seed: 1);
        var returned = new ReturnedKeys(keys);
        var copy = new byte[RootReader.FixedPartLength(item.Layout)];
        const int Bytes = 240_000_000;
        foreach (var field in item.EntityType.PrimaryKey)
        {
            var offset = item.Layout.StoredFieldOf(field).Offset - BlockHeader.Size;
            // A fixed-part reader sees the stored byte length without
            // ever accessing the large text or a native address.
            ResidentDescriptor.Write(copy.AsSpan(offset), new ValueDescriptor { Kind = DescriptorKindEnum.Text, Length = Bytes });
        }

        // Two additional code units hold each length. UTF-8 needs room
        // for its byte count, UTF-16 for half that, before decoding.
        var size = keys.ReturnedSize(new RootReader(item.Layout, copy), Array.MaxLength);
        Assert.Equal(2_160_000_000L + count * 2L, size.Length);
        Assert.Equal(9, size.Segments);
        Assert.Equal(ValueBlocks.MostValueBytes + 4, size.SegmentLength);
        var segmentBytes = IntPtr.Size + 2L * size.SegmentLength;
        var places = ReturnedKeys.PlaceBytes(16, 2);
        Assert.Equal(places + IntPtr.Size + size.Segments * segmentBytes, returned.BytesWithRoomFor(size));
        Assert.Equal(0, returned.Bytes);

        // A returned key can outgrow a legal array before its length
        // overflows an int. Both limits are in code units, even for UTF-16.
        var bytesPerUnit = encoding == "Utf16" ? 2 : 1;
        foreach (var boundary in new[] { Array.MaxLength, int.MaxValue })
        {
            for (var delta = -1; delta <= 1; delta++)
            {
                var length = (long)boundary + delta;
                var text = length - count * 2L;
                for (var index = 0; index < count; index++)
                {
                    var units = text / count + (index < text % count ? 1 : 0);
                    var bytes = checked((uint)(units * bytesPerUnit));
                    Assert.InRange(bytes, 65U, (uint)ValueBlocks.MostValueBytes);
                    var field = item.EntityType.PrimaryKey[index];
                    var offset = item.Layout.StoredFieldOf(field).Offset - BlockHeader.Size;
                    ResidentDescriptor.Write(copy.AsSpan(offset), new ValueDescriptor { Kind = DescriptorKindEnum.Text, Length = bytes });
                }

                var next = keys.ReturnedSize(new RootReader(item.Layout, copy), Array.MaxLength);
                Assert.Equal(length, next.Length);
                Assert.Equal(length <= Array.MaxLength ? 0 : 9, next.Segments);
                var payload = length <= Array.MaxLength ? 2 * length : 9 * segmentBytes;
                Assert.Equal(places + IntPtr.Size + payload, returned.BytesWithRoomFor(next));
                Assert.Equal(0, returned.Bytes);
            }
        }
    }

    [Fact(Skip = TestSupport.CompositeKeys.Pending)]
    public void One_directory_slot_per_key_can_reach_every_root_even_at_the_last_doubling()
    {
        var slots = ReturnedKeys.NextDirectoryLength(1 << 30);
        Assert.InRange(slots, RootTable.MostPages * RootTable.EntriesPerPage, Array.MaxLength);
    }

    [Fact(Skip = TestSupport.CompositeKeys.Pending)]
    public void Staging_again_replaces_the_unpublished_key_and_a_collision_checks_parts_in_every_segment()
    {
        using var item = new RootArena(DetachedPositionTests.Mixed, "Target");
        var keys = new PrimaryKeys(item.EntityType, item.Schema.StringEncoding, seed: 1);
        var returned = new ReturnedKeys(keys);
        var unpublished = Write("n", 1);
        var kept = Write("s", ulong.MaxValue);
        var equal = Write("S", ulong.MaxValue);
        var otherText = Write("t", ulong.MaxValue);
        var otherNumber = Write("s", 1);
        var otherOwner = Write("s", ulong.MaxValue, Guid.Parse("01000000-0000-0000-0000-000000000000"));
        var otherFirst = Write("s", ulong.MaxValue, first: 'X');
        var otherLast = Write("s", ulong.MaxValue, last: 'Y');
        var otherSigned = Write("s", ulong.MaxValue, number: short.MinValue + 1);
        var hash = keys.StoredHash(item.Reader(kept));
        Assert.Equal(hash, keys.StoredHash(item.Reader(equal)));

        const int Capacity = 128;
        var size = keys.ReturnedSize(item.Reader(kept), Capacity);
        Assert.Equal(3, size.Segments);
        var segments = 3L * (IntPtr.Size + 2 * Capacity);
        var held = ReturnedKeys.PlaceBytes(16, 2) + IntPtr.Size + segments;
        Assert.Equal(held, returned.BytesWithRoomFor(size));
        returned.MakeRoom(size);
        returned.Stage(hash, item.Reader(unpublished), size);
        Assert.False(returned.Contains(hash, item.Reader(unpublished)));
        Assert.Equal(held, returned.BytesWithRoomFor(size));
        returned.MakeRoom(size);
        returned.Stage(hash, item.Reader(kept), size);
        returned.Commit();
        Assert.Equal(held, returned.Bytes);

        // Recreate the same logical key at another address and spelling,
        // and give all of the different keys the same hash.
        RootStorage.Free(item.Arena, item.Layout, kept);
        Assert.True(returned.Contains(hash, item.Reader(equal)));
        foreach (var address in new[] { unpublished, otherText, otherNumber, otherOwner })
        {
            Assert.False(returned.Contains(hash, item.Reader(address)));
        }

        Assert.False(returned.Contains(hash, item.Reader(otherFirst)));
        Assert.False(returned.Contains(hash, item.Reader(otherLast)));
        Assert.False(returned.Contains(hash, item.Reader(otherSigned)));

        // The second committed key grows the directory to two slots.
        var both = held + IntPtr.Size + segments;
        Assert.Equal(both, returned.BytesWithRoomFor(size));
        returned.MakeRoom(size);
        returned.Stage(hash, item.Reader(otherNumber), size);
        returned.Commit();
        Assert.Equal(both, returned.Bytes);
        Assert.True(returned.Contains(hash, item.Reader(equal)));
        Assert.True(returned.Contains(hash, item.Reader(otherNumber)));
        returned.Clear();
        Assert.Equal(0, returned.Bytes);
        Assert.False(returned.Contains(hash, item.Reader(equal)));

        ArenaAddress Write(string second, ulong unit, Guid owner = default, char first = 'x', char last = 'y', short number = short.MinValue)
        {
            var writer = item.Writer();
            writer.SetString(item.Field("First"), new string(first, 95));
            writer.SetInteger(item.Field("Number"), number);
            writer.SetString(item.Field("Second"), new string(second[0], 96));
            writer.SetGuid(item.Field("Owner"), owner);
            writer.SetString(item.Field("Last"), new string(last, 97));
            writer.SetUnsigned(item.Field("Unit"), unit);
            return writer.Complete();
        }
    }
}
