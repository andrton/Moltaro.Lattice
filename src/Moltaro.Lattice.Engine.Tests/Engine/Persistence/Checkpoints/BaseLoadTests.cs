using System.Buffers.Binary;
using System.Security.Cryptography;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Persistence;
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

    // More pieces than one run of the load holds.
    private const int Pieces = 1_500;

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

    [Fact]
    public async Task A_row_of_the_second_run_that_repeats_the_key_of_a_row_of_the_first_fails_the_open()
    {
        var provider = await BaseOfTwoRunsAsync(deleteLast: true);

        // The row of piece 1, read in the first run, again under the root ID of the deleted last piece, in the
        // place of its removed row, which the second run reads.
        var (key, row) = provider.Base.First();
        provider.Base[(key.TypeId, key.Key + "00")] = WithRootId(row, Pieces);
        Assert.Equal(Pieces, provider.Base.Values.ToList().FindIndex(saved => saved.RootId == Pieces) + 1);

        await ExpectDamagedAsync(provider);
    }

    [Fact]
    public async Task A_row_of_the_second_run_that_repeats_the_root_id_of_a_row_of_the_first_fails_the_open()
    {
        var provider = await BaseOfTwoRunsAsync(deleteLast: false);

        // The row of the last piece, read in the second run, under the root ID of piece 1, read in the first.
        var (key, row) = provider.Base.Last();
        provider.Base[key] = WithRootId(row, 1);

        await ExpectDamagedAsync(provider);
    }

    [Fact]
    public async Task A_row_of_the_second_run_with_a_flipped_digest_fails_the_open_after_the_first_run_was_handed_over()
    {
        var provider = await BaseOfTwoRunsAsync(deleteLast: false);

        var (key, row) = provider.Base.Last();
        var image = row.Image.ToArray();
        image[^1] ^= 1;
        provider.Base[key] = row with { Image = image };

        await ExpectDamagedAsync(provider);
        Assert.True(provider.BaseImagesRead > CheckpointBatch.MostRoots);
    }

    // A base of more pieces than one run holds, saved in the order of their root IDs; with deleteLast the
    // last piece is deleted, and its row removed, before the checkpoint.
    private static async Task<ControlledProvider> BaseOfTwoRunsAsync(bool deleteLast)
    {
        var provider = new ControlledProvider();
        await using (var master = await CheckpointMaster.OpenAsync(provider, PieceSchema.Schema))
        {
            for (var first = 1; first <= Pieces; first += 100)
            {
                using var batch = master.CreateWriteBatch();
                for (var id = first; id < first + 100; id++)
                {
                    batch.Insert(PieceSchema.Of(id, 4));
                }

                await batch.CommitAsync();
            }

            await master.CheckpointAsync();
            if (deleteLast)
            {
                await master.Set<PieceSchema.Piece>().DeleteAsync((long)Pieces);
                await master.CheckpointAsync();
            }
        }

        Assert.True(Pieces > CheckpointBatch.MostRoots);
        return provider;
    }

    // The saved row with the root ID given in its header and beside it, sealed again.
    private static ControlledProvider.SavedRow WithRootId(ControlledProvider.SavedRow row, long rootId)
    {
        var image = row.Image.ToArray();
        BinaryPrimitives.WriteInt64LittleEndian(image.AsSpan(RootIdOffset), rootId);
        SHA256.HashData(image.AsSpan(..^Digest), image.AsSpan(^Digest));
        return row with { RootId = rootId, Image = image };
    }

    private static async Task ExpectDamagedAsync(ControlledProvider provider)
    {
        var failure = await Assert.ThrowsAsync<LatticeException>(() => CheckpointMaster.ReopenAsync(provider));
        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        Assert.True(provider.Released);
    }

    private static LatticeRevision Revision(ILatticeSet<PieceSchema.Piece> pieces, long id)
    {
        Assert.True(pieces.TryGet(id, out _, out var revision));
        return revision;
    }
}
