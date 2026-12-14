using System.Security.Cryptography;
using Moltaro.Lattice.TestSupport.PartialUpdates;
using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints;

// A base that cannot be loaded exactly fails the open: a damaged image is never skipped, and a
// base saved for another schema or by a build of another layout is never read as this one
// (docs/design/checkpoint-and-load.md).
public sealed class RecoveryTests
{
    private const int Digest = 32;

    // A saved root opens with its entity type (4 bytes), its root ID (8), its last mutation (8) and
    // its member (4), then the image, whose first 4 bytes are the layout version, and ends with the
    // SHA-256 of all before it.
    private const int ImageLayoutOffset = 24;

    // The base state opens with its own format version (4 bytes), then the layout version, and ends
    // with the SHA-256 of all before it.
    private const int StateLayoutOffset = 4;

    [Theory(Skip = SavedBase.NotBuilt)]
    [InlineData("flipped")]
    [InlineData("truncated")]
    [InlineData("duplicated")]
    [InlineData("other layout")]
    public async Task A_damaged_saved_root_fails_the_open_and_is_never_skipped(string damage)
    {
        var provider = new ControlledProvider();
        await using (var master = await CheckpointMaster.OpenAsync(provider, PieceSchema.Schema))
        {
            var pieces = master.Set<PieceSchema.Piece>();
            await pieces.InsertAsync(PieceSchema.Of(1, 4, note: 3));
            await pieces.InsertAsync(PieceSchema.Of(2, 4));
            await master.CheckpointAsync();
        }

        var (key, row) = provider.Base.First();
        var image = row.Image.ToArray();
        switch (damage)
        {
            case "flipped":
                image[image.Length / 2] ^= 1;
                provider.Base[key] = row with { Image = image };
                break;
            case "truncated":
                provider.Base[key] = row with { Image = image[..^1] };
                break;
            case "duplicated":
                // The same root a second time, as if it were saved under another key.
                provider.Base[(key.TypeId, key.Key + "00")] = row;
                break;
            default:
                image[ImageLayoutOffset] ^= 0x10;
                SHA256.HashData(image.AsSpan(..^Digest), image.AsSpan(^Digest));
                provider.Base[key] = row with { Image = image };
                break;
        }

        var failure = await Assert.ThrowsAsync<LatticeException>(() => CheckpointMaster.ReopenAsync(provider));
        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
    }

    [Fact(Skip = SavedBase.NotBuilt)]
    public async Task A_base_whose_state_was_saved_for_another_schema_fails_the_open()
    {
        var provider = new ControlledProvider();
        await using (var master = await CheckpointMaster.OpenAsync(provider, PieceSchema.Schema))
        {
            await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4));
            await master.CheckpointAsync();
        }

        var other = new ControlledProvider();
        await using (var master = await CheckpointMaster.OpenAsync(other, UpdateSchema.Schema))
        {
            await master.Set<UpdateItem>().InsertAsync(UpdateSchema.Item("Ada"));
            await master.CheckpointAsync();
        }

        // A genuine state at the same position, of a database with another schema.
        Assert.Equal(provider.Head.BaseSequence, other.Head.BaseSequence);
        provider.Head = provider.Head with { BaseState = other.Head.BaseState };
        var failure = await Assert.ThrowsAsync<LatticeException>(() => CheckpointMaster.ReopenAsync(provider));
        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
    }

    [Theory(Skip = SavedBase.NotBuilt)]
    [InlineData("flipped")]
    [InlineData("other layout")]
    [InlineData("missing")]
    public async Task A_base_state_that_is_damaged_of_another_layout_or_missing_while_the_position_moved_fails_the_open(string damage)
    {
        var provider = new ControlledProvider();
        await using (var master = await CheckpointMaster.OpenAsync(provider, PieceSchema.Schema))
        {
            await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4));
            await master.CheckpointAsync();
        }

        var state = provider.Head.BaseState.ToArray();
        switch (damage)
        {
            case "flipped":
                state[^1] ^= 1;
                break;
            case "other layout":
                state[StateLayoutOffset] ^= 1;
                SHA256.HashData(state.AsSpan(..^Digest), state.AsSpan(^Digest));
                break;
            default:
                state = [];
                break;
        }

        provider.Head = provider.Head with { BaseState = state };
        var failure = await Assert.ThrowsAsync<LatticeException>(() => CheckpointMaster.ReopenAsync(provider));
        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
    }
}
