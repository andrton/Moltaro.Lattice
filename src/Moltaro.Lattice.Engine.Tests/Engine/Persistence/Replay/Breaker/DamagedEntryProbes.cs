using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using Moltaro.Lattice.Engine.Writes.Journaling;
using Moltaro.Lattice.TestSupport.Versions;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover.FailoverNodes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Replay.Breaker;

// Probes against "a transaction of the journal is replayed as it was written or not at all"
// (docs/design/milestone-1-engine-contract.md, "Independent base, journal and recovery"), since its header also names the
// leadership that numbers the states.
public sealed class DamagedEntryProbes
{
    private const uint Nonce = 0x9000_0003;

    [Fact]
    public async Task An_entry_with_any_bit_changed_or_any_part_cut_or_added_is_refused()
    {
        var entry = await WrittenAsync();
        var bytes = entry.Effects.ToArray();
        Assert.True(Opens(bytes));

        for (var place = 0; place < bytes.Length; place++)
        {
            for (var bit = 0; bit < 8; bit++)
            {
                bytes[place] ^= (byte)(1 << bit);
                Assert.False(Opens(bytes), $"An entry with the bit {bit} of the byte {place} of {bytes.Length} changed is read.");
                bytes[place] ^= (byte)(1 << bit);
            }

            Assert.False(Opens(bytes[..place]), $"The first {place} bytes of {bytes.Length} are read as an entry.");
            Assert.False(Opens(bytes[(place + 1)..]), $"The last bytes from {place + 1} of {bytes.Length} are read as an entry.");
            Assert.False(Opens([.. bytes, .. bytes[..(place + 1)]]), $"An entry with {place + 1} bytes more is read.");
        }

        Assert.True(Opens(bytes));

        bool Opens(byte[] effects) => Journal.TryOpen(entry with { Effects = new(effects) }, VersionedTypes.Schema.Version, out _, out _, out _);
    }

    // A store gives an entry in pieces of its choice, so the header can lie across several.
    [Theory]
    [InlineData(1)]
    [InlineData(19)]
    [InlineData(71)]
    [InlineData(73)]
    public async Task An_entry_in_pieces_of_any_length_gives_the_same_leadership_and_effects(int length)
    {
        var entry = await WrittenAsync();
        Assert.True(Journal.TryOpen(entry, VersionedTypes.Schema.Version, out var leadership, out var effects, out var count));
        Assert.Equal(Nonce, (uint)leadership);

        var pieces = entry with { Effects = InPieces(entry.Effects.ToArray(), length) };
        Assert.True(Journal.TryOpen(pieces, VersionedTypes.Schema.Version, out var again, out var inPieces, out var countInPieces));

        Assert.Equal((leadership, count), (again, countInPieces));
        Assert.Equal(effects.ToArray(), inPieces.ToArray());
    }

    // The format before this one had the same header without the leadership. Its entry is whole and has a right digest.
    [Fact]
    public async Task An_entry_of_the_format_without_a_leadership_fails_the_open()
    {
        var store = new ControlledProvider();
        await using (var master = await OpenMasterAsync(store, Nonce, VersionedTypes.Schema))
        {
            await master.Set(VersionedTypes.Numbered).InsertAsync(VersionedTypes.Of(master, VersionedTypes.Numbered, 1, "one"));
        }

        const int LeadershipAt = 20;
        var bytes = store.Journal[0].Effects.ToArray();
        byte[] earlier = [.. bytes[..LeadershipAt], .. bytes[(LeadershipAt + sizeof(long))..]];
        BinaryPrimitives.WriteInt32LittleEndian(earlier.AsSpan(4), Journal.Version - 1);
        SHA256.HashData(earlier.AsSpan(..^SHA256.HashSizeInBytes), earlier.AsSpan(^SHA256.HashSizeInBytes));
        store.Journal[0] = store.Journal[0] with { Effects = new(earlier) };

        await using var reopened = LatticeDatabase.Create(store.Options());
        var refused = await Assert.ThrowsAsync<LatticeException>(() => reopened.OpenAsync().AsTask().WaitAsync(Bound));

        Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
        Assert.True(store.Released);
    }

    // An entry with every kind of effect: an update, a delete, an insert and a replace.
    private static async Task<LatticeJournalEntry> WrittenAsync()
    {
        var store = new ControlledProvider();
        await using var master = await OpenMasterAsync(store, Nonce, VersionedTypes.Schema);
        var set = master.Set(VersionedTypes.Stamped);
        for (var id = 1; id <= 3; id++)
        {
            await set.InsertAsync(VersionedTypes.Of(master, VersionedTypes.Stamped, id, "before"));
        }

        using var batch = master.CreateWriteBatch();
        var update = set.CreateUpdate(1L);
        update.Assign("Name", "updated");
        batch.Update(update);
        batch.Delete(VersionedTypes.Stamped, 2L);
        batch.Insert(VersionedTypes.Of(master, VersionedTypes.Numbered, 4, "inserted"));
        batch.Upsert(VersionedTypes.Of(master, VersionedTypes.Stamped, 3, "replaced"));
        await batch.CommitAsync();

        return store.Journal[^1];
    }

    private static ReadOnlySequence<byte> InPieces(byte[] bytes, int length)
    {
        var first = new Piece(bytes.AsMemory(0, length), previous: null);
        var last = first;
        for (var at = length; at < bytes.Length; at += length)
        {
            last = new Piece(bytes.AsMemory(at, Math.Min(length, bytes.Length - at)), last);
        }

        return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
    }

    private sealed class Piece : ReadOnlySequenceSegment<byte>
    {
        public Piece(ReadOnlyMemory<byte> memory, Piece? previous)
        {
            Memory = memory;
            if (previous is not null)
            {
                previous.Next = this;
                RunningIndex = previous.RunningIndex + previous.Memory.Length;
            }
        }
    }
}
