using System.Buffers.Binary;
using System.Security.Cryptography;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints;

// A reopen places the saved base many roots at a time; each root keeps the revision it had, and a key
// held twice fails the open even when both rows are placed together (docs/design/checkpoint-and-load.md,
// "Fast loading").
public sealed class BaseLoadTests
{
    // A saved row opens with its entity type (4 bytes), then its root ID (8), and ends with the SHA-256
    // of all before it.
    private const int RootIdOffset = 4;

    private const int Digest = 32;

    [Fact]
    public async Task Every_root_of_a_base_of_thousands_reopens_with_the_revision_it_had()
    {
        var provider = new ControlledProvider();
        Dictionary<long, LatticeRevision> revisions;
        await using (var master = await CheckpointMaster.OpenAsync(provider, PieceSchema.Schema))
        {
            var pieces = master.Set<PieceSchema.Piece>();
            for (var id = 1; id <= 1_500; id++)
            {
                await pieces.InsertAsync(PieceSchema.Of(id, 4));
            }

            // Members of one batch share a sequence and differ by their member.
            for (var first = 1_501; first <= 2_500; first += 100)
            {
                using var batch = master.CreateWriteBatch();
                for (var id = first; id < first + 100; id++)
                {
                    batch.Insert(PieceSchema.Of(id, 5));
                }

                await batch.CommitAsync();
            }

            for (var id = 7; id <= 2_500; id += 7)
            {
                await pieces.ReplaceAsync(PieceSchema.Of(id, 6));
            }

            await master.CheckpointAsync();
            revisions = pieces.Enumerate().ToDictionary(piece => piece.Id, piece => Revision(pieces, piece.Id));
        }

        await using var reopened = await CheckpointMaster.ReopenAsync(provider);
        var recovery = Assert.NotNull(reopened.Recovery);
        Assert.Equal(2_500, recovery.BaseRoots);
        Assert.Equal(0, recovery.Entries);
        var reopenedPieces = reopened.Set<PieceSchema.Piece>();
        Assert.Equal(2_500, reopenedPieces.Enumerate().Count());
        foreach (var (id, revision) in revisions)
        {
            Assert.Equal(revision, Revision(reopenedPieces, id));
        }
    }

    [Fact]
    public async Task A_key_saved_under_two_root_ids_fails_the_open()
    {
        var provider = new ControlledProvider();
        await using (var master = await CheckpointMaster.OpenAsync(provider, PieceSchema.Schema))
        {
            var pieces = master.Set<PieceSchema.Piece>();
            for (var id = 1; id <= 3; id++)
            {
                await pieces.InsertAsync(PieceSchema.Of(id, 4));
            }

            await pieces.DeleteAsync(1L);
            await master.CheckpointAsync();
        }

        // The row of piece 3 again, as the root ID of the deleted piece 1 and under another key of the store.
        var (key, row) = provider.Base.Last();
        var image = row.Image.ToArray();
        BinaryPrimitives.WriteInt64LittleEndian(image.AsSpan(RootIdOffset), 1);
        SHA256.HashData(image.AsSpan(..^Digest), image.AsSpan(^Digest));
        provider.Base[(key.TypeId, key.Key + "00")] = row with { RootId = 1, Image = image };

        var failure = await Assert.ThrowsAsync<LatticeException>(() => CheckpointMaster.ReopenAsync(provider));
        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
    }

    private static LatticeRevision Revision(ILatticeSet<PieceSchema.Piece> pieces, long id)
    {
        Assert.True(pieces.TryGet(id, out _, out var revision));
        return revision;
    }
}
