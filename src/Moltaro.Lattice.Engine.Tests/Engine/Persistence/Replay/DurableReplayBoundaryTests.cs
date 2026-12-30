using System.Buffers;
using System.Security.Cryptography;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Replay;

public sealed class DurableReplayBoundaryTests
{
    [Fact]
    public async Task A_command_result_remains_immutable_through_the_collection_synchronization_object()
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider);
        var pieces = master.Set<PieceSchema.Piece>();
        await pieces.InsertAsync(PieceSchema.Of(1, 3));
        var update = pieces.CreateUpdate(1L);
        update.Assign("Count", 99);
        var changed = await update.CommitAsync();
        var status = await master.GetOperationStatusAsync(changed.OperationId);
        Assert.Equal([true], status.CommandChanges);

        if (status.CommandChanges is System.Collections.ICollection changes && changes.SyncRoot is bool[] mutable)
        {
            mutable[0] = false;
        }

        Assert.Equal([true], (await master.GetOperationStatusAsync(changed.OperationId)).CommandChanges);
        Assert.Equal([true], status.CommandChanges);
    }

    [Fact]
    public async Task Two_journal_entries_cannot_assign_the_same_operation_two_positions()
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        await using var master = await OpenAsync(provider, time);
        var pieces = master.Set<PieceSchema.Piece>();
        var first = await pieces.InsertAsync(PieceSchema.Of(1, 3)).AsTask().WaitAsync(Bound);
        var second = await pieces.InsertAsync(PieceSchema.Of(2, 4)).AsTask().WaitAsync(Bound);
        await master.CloseAsync().AsTask().WaitAsync(Bound);

        // Keep the entry internally consistent so only the repeated operation ID is wrong.
        var entry = provider.Journal[1];
        var bytes = entry.Effects.ToArray();
        var at = bytes.AsSpan().IndexOf(second.OperationId.Value.ToByteArray(bigEndian: true));
        Assert.True(at >= 0);
        first.OperationId.Value.ToByteArray(bigEndian: true).CopyTo(bytes, at);
        const int Digest = SHA256.HashSizeInBytes;
        SHA256.HashData(bytes.AsSpan(..^Digest), bytes.AsSpan(^Digest));
        provider.Journal[1] = entry with { OperationId = first.OperationId, Effects = new ReadOnlySequence<byte>(bytes) };

        await using var reopened = EngineDatabase.Create(provider.Options(), new EngineTestInputs { OperationTime = time });
        var failure = await Assert.ThrowsAsync<LatticeException>(() => reopened.OpenAsync().AsTask().WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        Assert.True(provider.Released);
    }
}
