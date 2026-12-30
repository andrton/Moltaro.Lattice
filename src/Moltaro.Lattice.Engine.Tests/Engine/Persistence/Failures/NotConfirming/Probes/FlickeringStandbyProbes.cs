using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.NotConfirming.Probes;

// A standby that is back for one answer and gone again before the next call, over many windows.
public sealed class FlickeringStandbyProbes
{
    private readonly StoreWithStandby _store = new();

    // Every third question is confirmed, and the lookup of the told write that follows finds the connection gone.
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task A_told_write_whose_lookup_never_follows_a_confirmation_is_settled_once_and_nothing_is_sent_before(bool throughAChild, bool reaches)
    {
        const int Windows = 12;
        await using var master = await _store.OpenAsync(listens: true);
        await using var child = await _store.OpenChildAsync(master);
        var node = throughAChild ? child : master;
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8)).AsTask().WaitAsync(Bound);
        _store.LoseStandby(reaches);
        var id = await _store.TellAsync(master, node.Set<PieceSchema.Piece>().ReplaceAsync(PieceSchema.Of(1, 4)).AsTask());

        // A rotation of the generation is due as well. It is a commit of the master's own, and none goes before the told write.
        _store.Time.Advance(3 * WriteCoordinator.GenerationDuration);
        _store.Time.DeliverDueTimers();
        var own = _store.Provider.StateCommits;
        var flickers = true;
        var asked = 0;
        var confirmed = 0;
        var (confirming, looking) = (_store.Provider.Confirming!, _store.Provider.LookingUp!);
        _store.Provider.Confirming = token =>
        {
            if (Volatile.Read(ref flickers) && ++asked % 3 == 0)
            {
                confirmed++;
                _store.ReturnStandby();
            }

            return confirming(token);
        };
        _store.Provider.LookingUp = token =>
        {
            if (Volatile.Read(ref flickers))
            {
                _store.LoseStandby(reaches);
                _store.Disconnect();
            }

            return looking(token);
        };

        var repeat = node.Set<PieceSchema.Piece>().ReplaceAsync(PieceSchema.Of(1, 4), id).AsTask();
        await _store.PassWindowsAsync(node, Windows);
        Assert.True(confirmed >= Windows, $"The store confirmed only {confirmed} times.");
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        Assert.False(repeat.IsCompleted, "The repeat ended before the write was settled.");
        Assert.Equal(1UL, master.Position.Sequence);
        Assert.Equal(2, _store.Provider.Commits.Count);
        Assert.Equal(own, _store.Provider.StateCommits);

        Volatile.Write(ref flickers, false);
        _store.ReturnStandby();
        if (reaches)
        {
            Assert.Equal(2UL, (await _store.DriveToResultAsync(repeat)).Position.Sequence);
        }
        else
        {
            await _store.DriveToFailureAsync(repeat, LatticeErrorEnum.Unavailable, id);
        }

        var next = await _store.DriveToResultAsync(node.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 4)).AsTask());
        Assert.Equal(reaches ? 3UL : 2UL, next.Position.Sequence);
        Assert.Equal(reaches ? 4 : 8, node.Set<PieceSchema.Piece>().Get(1L)?.Name.Length);
        Assert.Equal(1, _store.Sends(id));
        Assert.Equal(0, master.Counters.QueuedWrites);
    }

    // Each write is told and settled, alone or as a batch, whose input is charged on its own. What the first rounds left behind
    // is all that ever is.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Forty_absences_with_a_told_write_and_refused_ones_in_each_leave_no_memory_and_no_place_behind(bool throughAChild, bool batched)
    {
        const int Warm = 8;
        const int Absences = 40;
        const int Length = 50_000;
        await using var master = await _store.OpenAsync(UniqueSchema.Schema, listens: true);
        await using var child = await _store.OpenChildAsync(master);
        var node = throughAChild ? child : master;
        var accounts = node.Set<UniqueSchema.Account>();
        var (warm, warmArena) = (master.InspectHeld(), master.Counters.Arena);
        for (var absence = 0; absence < Absences; absence++)
        {
            if (absence == Warm)
            {
                (warm, warmArena) = (master.InspectHeld(), master.Counters.Arena);
            }

            // Half of the told writes are in the store. The login of the absent ones is free again.
            var reaches = absence % 2 == 0;
            _store.LoseStandby(reaches);
            var told = await _store.TellAsync(master, InsertAsync(1, "ann"));
            for (var window = 0; window < 3; window++)
            {
                var other = InsertAsync(2 + window, $"other {window}");
                var otherId = _store.LastId;
                await Eventually.HoldsAsync(() => master.Counters.QueuedWrites == 2, () => $"Beside the told write {master.Counters.QueuedWrites - 1} wait at the master, not 1.");
                await _store.DriveToFailureAsync(other, LatticeErrorEnum.Unavailable, otherId);
                Assert.Equal(0, _store.Sends(otherId));
            }

            _store.ReturnStandby();

            // A new write beside the told group can be refused at the end of a window although the standby is back.
            await _store.DriveAsync(() => master.GetLocalStatus() is { Reason: LatticeStatusReasonEnum.None, QueuedWrites: 0 }, "The told write was not settled.");
            var next = InsertAsync(1, "ann");
            await _store.DriveAsync(next);
            if (reaches)
            {
                await FailureAsync(next, LatticeErrorEnum.DuplicateKey, _store.LastId);
            }
            else
            {
                Assert.True((await next).Changed);
            }

            Assert.Equal([1L], UniqueSchema.OwnersOf(accounts, "ann"));
            Assert.True((await accounts.DeleteAsync(1L).AsTask().WaitAsync(Bound)).Changed);
            Assert.Equal(1, _store.Sends(told));

            // The list of what is retired grows with what one round leaves in it and not with the rounds.
            master.DrainRetired();
        }

        var held = master.Drained(master.InspectHeld);
        Assert.True(held.Charged == warm.Charged, $"{held.Charged - warm.Charged:N0} bytes more after {Absences} absences than after {Warm}: " +
            $"{string.Join(", ", held.Arrays.Except(warm.Arrays))}, where there was {string.Join(", ", warm.Arrays.Except(held.Arrays))}.");

        // Of the memory of the values, whose segments are charged whole: less than one of the told or refused ones.
        var arena = master.Counters.Arena;
        Assert.True(arena.LiveBytes + arena.PreparedBytes - warmArena.LiveBytes - warmArena.PreparedBytes < Length, $"{arena}, where there was {warmArena}.");
        Assert.Equal(0, master.Counters.QueuedWrites);

        async Task<LatticeWriteResult> InsertAsync(int id, string login)
        {
            var account = UniqueSchema.Of(id, login, data: Length);
            if (!batched)
            {
                return await accounts.InsertAsync(account).AsTask().WaitAsync(Bound);
            }

            using var batch = node.CreateWriteBatch();
            batch.Insert(account);
            return await batch.CommitAsync().AsTask().WaitAsync(Bound);
        }
    }
}
