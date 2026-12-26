using Moltaro.Lattice.Access;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Turn;

// A turn of the store asks for the receipts of every retry that waits for it in one query
// (ILatticePersistenceSession.FindReceiptsAsync), and a status request that waits with them goes in the same one. A commit
// is held in the store while they gather, so that they all wait for the next turn.
public sealed class LookupsOfATurnTests
{
    // One place of admission is the held commit's, so 31 retries are the most that wait for one turn.
    [Theory]
    [InlineData(1)]
    [InlineData(31)]
    public async Task The_retries_that_wait_for_one_turn_are_looked_up_in_one_query_and_each_gets_its_original_result(int retries)
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider);
        var originals = await InsertAsync(master, retries);

        var repeats = await GatherAsync(master, provider, () => RepeatAll(master, originals));

        Assert.Equal(originals, await Task.WhenAll(repeats).WaitAsync(Bound));
        Assert.Equal(originals.Select(original => original.OperationId).ToHashSet(), Assert.Single(provider.LookupCalls).ToHashSet());
        Assert.Equal(retries + 1, provider.Journal.Count);
    }

    [Fact]
    public async Task A_status_request_that_waits_for_the_turn_with_retries_goes_in_their_query()
    {
        var waits = 0;
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider, waitingForTurn: () => Interlocked.Increment(ref waits));
        var originals = await InsertAsync(master, 4);
        Task<LatticeOperationStatus> asking = null!;

        var repeats = await GatherAsync(master, provider, () =>
        {
            var before = Volatile.Read(ref waits);
            asking = master.GetOperationStatusAsync(originals[0].OperationId).AsTask();
            Assert.True(Volatile.Read(ref waits) > before, "The status request did not wait for the turn.");
            return RepeatAll(master, originals[1..]);
        });

        Assert.Equal(originals[0], (await asking.WaitAsync(Bound)).Result);
        Assert.Equal(originals[1..], await Task.WhenAll(repeats).WaitAsync(Bound));
        Assert.Equal(originals.Select(original => original.OperationId).ToHashSet(), Assert.Single(provider.LookupCalls).ToHashSet());
    }

    // The turn is held by the query of another status request, the retries wait before the status request does.
    [Fact]
    public async Task A_status_request_that_begins_to_wait_after_the_retries_is_answered_by_their_query()
    {
        var waits = 0;
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider, waitingForTurn: () => Interlocked.Increment(ref waits));
        var originals = await InsertAsync(master, 4);
        using var query = new HeldEngineCallback();
        provider.LookingUp = _ => query.HoldAsync();
        var first = master.GetOperationStatusAsync(originals[0].OperationId).AsTask();
        await query.ReachedAsync(first);
        provider.LookingUp = null;

        var repeats = RepeatAll(master, originals[1..]);
        await Eventually.HoldsAsync(() => Volatile.Read(ref waits) == 1, "The retries did not wait for the turn.");
        var second = master.GetOperationStatusAsync(originals[0].OperationId).AsTask();
        await Eventually.HoldsAsync(() => Volatile.Read(ref waits) == 2, "The status request did not wait for the turn.");
        query.Release();

        Assert.Equal(originals[0], (await first.WaitAsync(Bound)).Result);
        Assert.Equal(originals[0], (await second.WaitAsync(Bound)).Result);
        Assert.Equal(originals[1..], await Task.WhenAll(repeats).WaitAsync(Bound));
        Assert.Equal(2, provider.LookupCalls.Count);
        Assert.Equal(originals.Select(original => original.OperationId).ToHashSet(), provider.LookupCalls[1].ToHashSet());
    }

    // The retry in the middle has an ID the store has no receipt of: the write was never committed.
    [Fact]
    public async Task A_retry_without_a_receipt_runs_as_a_new_write_and_the_others_of_the_turn_get_their_own_original_results()
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider);
        var originals = await InsertAsync(master, 4);
        var unknown = WithoutReceipt(originals[0]);

        var repeats = await GatherAsync(master, provider, () =>
        [
            .. RepeatAll(master, originals[..2]),
            master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(5, 4), unknown).AsTask(),
            .. RepeatAll(master, originals[2..]),
        ]);

        var results = await Task.WhenAll(repeats).WaitAsync(Bound);
        Assert.Equal(originals, [.. results[..2], .. results[3..]]);
        Assert.Equal((true, unknown), (results[2].Changed, results[2].OperationId));
        Assert.NotNull(master.Set<PieceSchema.Piece>().Get(5L));
        Assert.Equal(5, Assert.Single(provider.LookupCalls).Length);
        Assert.Equal(originals.Length + 2, provider.Journal.Count);
    }

    [Fact]
    public async Task A_query_the_store_refuses_ends_every_write_that_waited_for_it_not_executed_and_each_can_be_repeated()
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider);
        var originals = await InsertAsync(master, 4);
        provider.LookingUp = _ =>
        {
            provider.LookingUp = null;
            throw new LatticeException(LatticeErrorEnum.Unavailable, "The store refused the query.");
        };

        var refused = await GatherAsync(master, provider, () => RepeatAll(master, originals));

        foreach (var repeat in refused)
        {
            Assert.Equal(LatticeErrorEnum.Unavailable, (await Assert.ThrowsAsync<LatticeException>(() => repeat.WaitAsync(Bound))).Error);
        }

        Assert.Single(provider.LookupCalls);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        Assert.Equal(originals, await Task.WhenAll(RepeatAll(master, originals)).WaitAsync(Bound));
        Assert.Equal(originals.Length + 1, provider.Journal.Count);
    }

    // The store has no receipt of these writes. The master cannot know that, so it runs none of them.
    [Fact]
    public async Task No_write_runs_whose_receipt_the_store_refused_to_look_up()
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider);
        var pieces = master.Set<PieceSchema.Piece>();
        var original = Assert.Single(await InsertAsync(master, 1));
        var unknown = new[] { WithoutReceipt(original), WithoutReceipt(original), WithoutReceipt(original) };
        provider.LookingUp = _ =>
        {
            provider.LookingUp = null;
            throw new LatticeException(LatticeErrorEnum.Unavailable, "The store refused the query.");
        };

        var refused = await GatherAsync(master, provider, Retry);

        foreach (var retry in refused)
        {
            Assert.Equal(LatticeErrorEnum.Unavailable, (await Assert.ThrowsAsync<LatticeException>(() => retry.WaitAsync(Bound))).Error);
        }

        Assert.Equal([1L], pieces.Enumerate().Select(piece => piece.Id));
        Assert.All(await Task.WhenAll(Retry()).WaitAsync(Bound), written => Assert.True(written.Changed));

        Task<LatticeWriteResult>[] Retry() =>
            [.. unknown.Select((id, place) => pieces.InsertAsync(PieceSchema.Of(place + 2, 4), id).AsTask())];
    }

    // The connection to the store fails under the query. The master takes the store back and asks again for all of them.
    [Fact]
    public async Task A_query_that_lost_the_store_is_made_again_for_every_retry_of_the_turn()
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider);
        var originals = await InsertAsync(master, 4);
        provider.LookingUp = _ =>
        {
            provider.LookingUp = null;
            throw new IOException("The connection to the store failed.");
        };

        var repeats = await GatherAsync(master, provider, () => RepeatAll(master, originals));

        Assert.Equal(originals, await Task.WhenAll(repeats).WaitAsync(Bound));
        Assert.Equal(2, provider.LookupCalls.Count);
        Assert.All(provider.LookupCalls, query => Assert.Equal(originals.Length, query.Length));
        Assert.Equal(originals.Length + 1, provider.Journal.Count);
    }

    // One piece each, from 1.
    private static async Task<LatticeWriteResult[]> InsertAsync(EngineDatabase master, int count)
    {
        var results = new LatticeWriteResult[count];
        for (var place = 0; place < count; place++)
        {
            results[place] = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(place + 1, 4));
        }

        return results;
    }

    // The ID of a write of the same master that was never committed.
    private static LatticeOperationId WithoutReceipt(LatticeWriteResult other) =>
        new(other.OperationId.History, other.OperationId.Generation, Guid.NewGuid());

    private static Task<LatticeWriteResult>[] RepeatAll(EngineDatabase master, LatticeWriteResult[] originals) =>
        [.. originals.Select(original =>
            master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of((long)original.Position.Sequence, 4), original.OperationId).AsTask())];

    // Makes the requests while a commit is held in the store, and lets the commit end.
    private static async Task<Task<LatticeWriteResult>[]> GatherAsync(EngineDatabase master, ControlledProvider provider,
        Func<Task<LatticeWriteResult>[]> request)
    {
        using var commit = new HeldEngineCallback();
        provider.Committing = _ => commit.HoldAsync();
        var held = master.Set("Piece").DeleteAsync(1_000L).AsTask();
        await commit.ReachedAsync(held);
        provider.Committing = null;
        Assert.Empty(provider.LookupCalls);
        var requests = request();
        commit.Release();
        await held.WaitAsync(Bound);
        return requests;
    }
}
