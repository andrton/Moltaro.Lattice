using System.Buffers;
using System.Buffers.Binary;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Primary;

public sealed class CompositeCollisionTests
{
    [Fact(Skip = TestSupport.CompositeKeys.Pending)]
    public async Task Distinct_composite_keys_with_the_same_primary_hash_still_resolve_independently()
    {
        const ulong seed = 0x7F39AB5D;
        var schema = CompositeRow.Schema("1,3");
        var (left, right) = FindCollision(schema, seed);
        await using var database = await EngineMaster.OpenAsync(schema, seed);
        var rows = database.Set<CompositeRow>();
        await rows.InsertAsync(new CompositeRow { Number = left, Rank = 1 });
        await rows.InsertAsync(new CompositeRow { Number = right, Rank = 2 });
        var first = PrimaryKey.Create(left, 2U);
        var second = PrimaryKey.Create(right, 2L);
        Assert.Equal(1, rows.Get(first)!.Rank);
        Assert.Equal(2, rows.Get(second)!.Rank);
        Assert.Equal(2, rows.Enumerate().Count());
        await rows.DeleteAsync(first);
        Assert.Null(rows.Get(first));
        Assert.Equal(2, rows.Get(second)!.Rank);
    }

    // Use the actual 32-bit index hash, not the CLR hash of PrimaryKey.
    // Probe a fixed sequence of distinct Int64 values so this is repeatable.
    private static (long Left, long Right) FindCollision(LatticeSchema schema, ulong seed)
    {
        var keys = new PrimaryKeys(schema.EntityTypes[0], schema.StringEncoding, seed);
        var seen = new Dictionary<uint, long>();
        var bytes = new byte[16];
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(8), 2);
        for (var i = 1; i <= 1_000_000; i++)
        {
            var number = unchecked(i * 6_364_136_223_846_793_005L);
            BinaryPrimitives.WriteInt64LittleEndian(bytes, number);
            var input = new SequenceReader<byte>(new ReadOnlySequence<byte>(bytes));
            var hash = keys.HashOf(keys.ReadKey(ref input));
            if (!seen.TryAdd(hash, number))
            {
                return (seen[hash], number);
            }
        }

        throw new InvalidOperationException("The selected corpus did not exercise an index hash collision.");
    }
}
