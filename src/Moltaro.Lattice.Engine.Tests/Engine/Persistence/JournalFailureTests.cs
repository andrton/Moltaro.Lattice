using System.Buffers;
using System.Security.Cryptography;
using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence;

public sealed class JournalFailureTests
{
    [Theory(Skip = PersistenceSkip.DurableCommit)]
    [InlineData("gap")]
    [InlineData("duplicate")]
    [InlineData("out of order")]
    [InlineData("cut short")]
    [InlineData("past head")]
    [InlineData("wrong operation")]
    [InlineData("wrong sequence")]
    [InlineData("truncated")]
    [InlineData("extra bytes")]
    [InlineData("bad digest")]
    [InlineData("bad header")]
    [InlineData("bad text")]
    [InlineData("root counter too low")]
    [InlineData("root counter too high")]
    public async Task Reopen_rejects_a_broken_prefix_and_releases_the_store_without_exposing_a_partial_batch(string damage)
    {
        var provider = new ControlledProvider();
        await using (var master = await LatticeDatabase.OpenAsync(provider.Options(PieceSchema.Schema)))
        {
            await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 1));
            using var batch = master.CreateWriteBatch();
            batch.Insert(PieceSchema.Of(2, 1));
            batch.Insert(PieceSchema.Of(3, 10));
            await batch.CommitAsync();
            await master.Set("Piece").DeleteAsync(3);
        }

        Assert.Equal(3, provider.Head.LastRootId);
        var journal = provider.Journal;
        var entry = journal[1];
        var bytes = entry.Effects.ToArray();
        const int Digest = SHA256.HashSizeInBytes;
        Assert.Equal(SHA256.HashData(bytes[..^Digest]), bytes[^Digest..]);
        switch (damage)
        {
            case "gap":
                journal.RemoveAt(1);
                break;
            case "duplicate":
                journal.Insert(1, journal[0]);
                break;
            case "out of order":
                (journal[0], journal[1]) = (journal[1], journal[0]);
                break;
            case "cut short":
                journal.RemoveAt(2);
                break;
            case "past head":
                provider.Head = provider.Head with { Sequence = 2 };
                break;
            case "wrong operation":
                journal[1] = entry with { OperationId = journal[0].OperationId };
                break;
            case "wrong sequence":
                journal[1] = journal[0] with { Sequence = 2 };
                break;
            case "truncated":
                Replace(bytes[..^1]);
                break;
            case "extra bytes":
                Replace([.. bytes, 0]);
                break;
            case "bad digest":
                bytes[^1] ^= 1;
                Replace(bytes);
                break;
            case "bad header":
                bytes[0] ^= 1;
                Reseal();
                break;
            case "bad text":
                var offset = bytes.AsSpan().IndexOf("nnnnnnnnnn"u8);
                Assert.True(offset >= 0);
                bytes[offset] = 0xff;
                Reseal();
                break;
            case "root counter too low":
                // Both living roots fit this counter. The third has been deleted.
                provider.Head = provider.Head with { LastRootId = 2 };
                break;
            case "root counter too high":
                provider.Head = provider.Head with { LastRootId = 4 };
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(damage));
        }

        await using var reopened = LatticeDatabase.Create(provider.Options());
        var failure = await Assert.ThrowsAsync<LatticeException>(() => reopened.OpenAsync().AsTask().WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, reopened.State);
        Assert.True(provider.Released);
        Assert.Equal(2, provider.CloseCalls);

        void Replace(byte[] payload) => journal[1] = entry with { Effects = new ReadOnlySequence<byte>(payload) };

        void Reseal()
        {
            SHA256.HashData(bytes.AsSpan(..^Digest), bytes.AsSpan(^Digest));
            Replace(bytes);
        }
    }

    [Theory(Skip = PersistenceSkip.DurableCommit)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reading_the_journal_obeys_the_original_open_deadline_and_caller_cancellation(bool cancel)
    {
        var time = new ControlledTime();
        var provider = new ControlledProvider
        {
            Acquiring = _ =>
            {
                time.Advance(TimeSpan.FromSeconds(7));
                return Task.CompletedTask;
            },
        };
        await using (var master = await LatticeDatabase.OpenAsync(provider.Options(PieceSchema.Schema)))
        {
            await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 1));
        }

        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.Reading = token =>
        {
            reading.SetResult();
            return Task.Delay(Bound, token);
        };
        using var caller = new CancellationTokenSource();
        await using var reopened = EngineDatabase.Create(provider.Options(timeout: TimeSpan.FromSeconds(10)),
            new EngineTestInputs { DeliveryTime = time });
        var opening = reopened.OpenAsync(caller.Token).AsTask();
        await reading.Task.WaitAsync(Bound);
        Assert.False(opening.IsCompleted);
        if (cancel)
        {
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening.WaitAsync(Bound));
        }
        else
        {
            time.Advance(TimeSpan.FromSeconds(3));
            time.DeliverDueTimers();
            var failure = await Assert.ThrowsAsync<LatticeException>(() => opening.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        }

        Assert.Equal(LatticeDatabaseStateEnum.Closed, reopened.State);
        Assert.True(provider.CancelledAtClose);
        Assert.True(provider.Released);
        Assert.Equal(2, provider.CloseCalls);
    }
}
