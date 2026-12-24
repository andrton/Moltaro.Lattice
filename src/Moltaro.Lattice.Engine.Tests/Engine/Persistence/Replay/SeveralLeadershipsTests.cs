using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using Moltaro.Lattice.Engine.Writes.Journaling;
using Moltaro.Lattice.TestSupport.Versions;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover.FailoverNodes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Replay;

// The members of a batch are numbered from 1 in the journal, and recovery checks that the numbers ascend. What a state is
// numbered by takes the random half of its leadership besides, which orders nothing: with 7 the numbers 1, 2 and 3
// become 6, 5 and 4, and with 3 they become 2, 1 and 0.
public sealed class SeveralLeadershipsTests
{
    [Fact]
    public async Task A_journal_of_several_leaderships_is_replayed_whole_after_a_kill()
    {
        var store = new ControlledProvider();
        var written = new List<KeptState>();
        foreach (var nonce in new uint[] { 7, 3, 0x1_0001 })
        {
            await using var master = await OpenMasterAsync(store, nonce, VersionedTypes.Schema);
            var set = master.Set(VersionedTypes.Numbered);
            var before = written.Count;
            await set.InsertAsync(VersionedTypes.Of(master, VersionedTypes.Numbered, before + 1, "single"));
            await InsertThreeAsync(master, before + 2);
            written.AddRange(Enumerable.Range(before + 1, 4).Select(id => VersionedTypes.Read(master, VersionedTypes.Numbered, id)));
            Assert.Equal(3, written.TakeLast(3).Select(member => member.Revision).Distinct().Count());

            // The kill: what the store holds while the master is open.
            store = store.Copy();
        }

        Assert.Equal(0ul, store.Head.BaseSequence);
        await using var next = await OpenMasterAsync(store, schema: VersionedTypes.Schema);

        Assert.Equal(12, next.Set(VersionedTypes.Numbered).Enumerate().Count());
        Assert.Equal(written, written.Select(state => VersionedTypes.Read(next, VersionedTypes.Numbered, state.Id)));
    }

    // The numbers of the batch are put in the opposite order, which with the random half 7 is an ascending one.
    [Fact]
    public async Task A_batch_whose_members_are_out_of_order_in_the_journal_is_refused_under_a_leadership_as_without_one()
    {
        var store = new ControlledProvider();
        await using (var master = await OpenMasterAsync(store, nonce: 7, VersionedTypes.Schema))
        {
            await InsertThreeAsync(master, 1);
        }

        var entry = store.Journal[0];
        var bytes = entry.Effects.ToArray();
        var at = Journal.HeaderSize;
        foreach (var number in new[] { 3, 2, 1 })
        {
            // An effect of an insert: its code, its type, its member at 5, two numbers, then the length of its image and
            // the image.
            Assert.Equal(4 - number, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(at + 5)));
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(at + 5), number);
            at += Journal.EffectSize;
            at += sizeof(long) + (int)BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(at));
        }

        Assert.Equal(bytes.Length - SHA256.HashSizeInBytes, at);
        SHA256.HashData(bytes.AsSpan(..at), bytes.AsSpan(at));
        store.Journal[0] = entry with { Effects = new ReadOnlySequence<byte>(bytes) };

        await using var reopened = LatticeDatabase.Create(store.Options());
        var refused = await Assert.ThrowsAsync<LatticeException>(() => reopened.OpenAsync().AsTask().WaitAsync(Bound));

        Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
    }

    private static async Task InsertThreeAsync(EngineDatabase master, int firstId)
    {
        using var batch = master.CreateWriteBatch();
        for (var id = firstId; id < firstId + 3; id++)
        {
            batch.Insert(VersionedTypes.Of(master, VersionedTypes.Numbered, id, "member"));
        }

        await batch.CommitAsync();
    }
}
