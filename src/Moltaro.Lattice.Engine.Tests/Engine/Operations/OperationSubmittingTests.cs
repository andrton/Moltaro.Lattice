using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Operations;

// OperationSubmitting gives a write its ID before the write can execute; a callback that throws fails the write, which
// never executes (LatticeDatabaseOptions.OperationSubmitting).
public sealed class OperationSubmittingTests
{
    private const long Key = 100;

    // The callback looks at the master while it runs. On a durable master the write first waits for its slot, behind a
    // full group whose first commit is held.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task No_write_executes_before_its_OperationSubmitting_has_run_and_a_write_whose_callback_throws_fails_and_never_executes(bool durable, bool throws)
    {
        var failure = new InvalidOperationException("Cannot save the ID.");
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        var watching = false;
        EngineDatabase? node = null;
        (LatticeOperationId Id, bool Executed)? seen = null;

        void Submitting(LatticeOperationId id)
        {
            if (!Volatile.Read(ref watching))
            {
                return;
            }

            seen = (id, node!.Set<PieceSchema.Piece>().Get(Key) is not null);
            if (throws)
            {
                throw failure;
            }
        }

        await using var master = durable
            ? await DurableMaster.OpenAsync(provider, time, Submitting)
            : await OperationMaster.OpenAsync(time, Submitting);
        node = master;
        using var held = new HeldEngineCallback();
        var others = durable ? await DurableMaster.FillAsync(master, provider, held) : [];
        Volatile.Write(ref watching, true);
        var write = master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(Key, 8)).AsTask();
        held.Release();
        await Task.WhenAll(others).WaitAsync(Bound);

        if (throws)
        {
            Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => write.WaitAsync(Bound)));
            Assert.Null(master.Set<PieceSchema.Piece>().Get(Key));
            Assert.NotNull(seen);
            Assert.Equal(LatticeOperationStateEnum.Unknown, (await master.GetOperationStatusAsync(seen.Value.Id).AsTask().WaitAsync(Bound)).State);
            if (durable)
            {
                Assert.False(provider.Receipts.ContainsKey(seen.Value.Id));
                Assert.DoesNotContain(provider.Journal, entry => entry.OperationId == seen.Value.Id);
            }
        }
        else
        {
            var result = await write.WaitAsync(Bound);
            Assert.NotNull(seen);
            Assert.Equal(result.OperationId, seen.Value.Id);
        }

        Assert.False(seen.Value.Executed, "The write had executed when its OperationSubmitting ran.");
    }

    // A repeat of the new ID that the callback makes before it returns is the same write: it joins the write, which is
    // executed once and gives both calls its result.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_repeat_made_while_OperationSubmitting_runs_joins_the_write_which_is_executed_once(bool durable)
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        EngineDatabase? node = null;
        Task<LatticeWriteResult>? repeat = null;

        void Submitting(LatticeOperationId id) =>
            repeat ??= node!.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(Key, 8), id).AsTask();

        await using var master = durable
            ? await DurableMaster.OpenAsync(provider, time, Submitting)
            : await OperationMaster.OpenAsync(time, Submitting);
        node = master;

        var result = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(Key, 8)).AsTask().WaitAsync(Bound);

        Assert.Equal(result, await repeat!.WaitAsync(Bound));
        Assert.Equal(result.Position, master.Position);
        if (durable)
        {
            Assert.Single(provider.Journal, entry => entry.OperationId == result.OperationId);
            Assert.DoesNotContain(result.OperationId, provider.Lookups);
        }
    }

    // The callback rethrows the refusal of an earlier write, which carries that write's ID, after it has made a repeat of
    // the new ID. The write fails with that exception unchanged, the ID it carries included: on a durable master the
    // repeat joins the write and fails with it too, on a MemoryOnly master it executes.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_callback_that_rethrows_the_refusal_of_an_earlier_write_fails_the_write_with_it_and_its_ID_unchanged(bool durable)
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        EngineDatabase? node = null;
        LatticeException? earlier = null;
        Task<LatticeWriteResult>? repeat = null;

        void Submitting(LatticeOperationId id)
        {
            if (earlier is null)
            {
                return;
            }

            repeat = node!.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(Key + 1, 8), id).AsTask();
            throw earlier;
        }

        await using var master = durable
            ? await DurableMaster.OpenAsync(provider, time, Submitting)
            : await OperationMaster.OpenAsync(time, Submitting);
        node = master;
        var pieces = master.Set<PieceSchema.Piece>();
        await pieces.InsertAsync(PieceSchema.Of(Key, 8)).AsTask().WaitAsync(Bound);
        var refused = await Assert.ThrowsAsync<LatticeException>(() =>
            pieces.InsertAsync(PieceSchema.Of(Key, 8)).AsTask().WaitAsync(Bound));
        var earlierId = refused.OperationId;
        Assert.NotNull(earlierId);
        earlier = refused;

        var failure = await Assert.ThrowsAsync<LatticeException>(() =>
            pieces.InsertAsync(PieceSchema.Of(Key + 1, 8)).AsTask().WaitAsync(Bound));
        if (durable)
        {
            Assert.Same(earlier, await Assert.ThrowsAsync<LatticeException>(() => repeat!.WaitAsync(Bound)));
        }
        else
        {
            await repeat!.WaitAsync(Bound);
        }

        Assert.Same(earlier, failure);
        Assert.Equal(earlierId, failure.OperationId);
    }
}
