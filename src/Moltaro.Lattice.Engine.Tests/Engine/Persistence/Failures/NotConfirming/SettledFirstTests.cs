using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.NotConfirming;

// A told group is settled before anything else of this master goes to the store, and by its receipt alone, however old its
// ID is (LatticeDatabaseOptions.OperationRetention).
public sealed class SettledFirstTests
{
    // Not due before the first window has ended, and due before the second one does.
    private static readonly TimeSpan Interval = 1.5 * StoreWithStandby.Recovery;

    // What the check of the leadership, armed at the open, still has when the first window has ended.
    private static readonly TimeSpan LeftAfterAWindow = Interval - StoreWithStandby.Recovery;

    private static readonly TimeSpan Retention = new LatticeDatabaseOptions().OperationRetention;

    private readonly StoreWithStandby _store = new();

    // A group of refusals alone does not move the position, so no other commit of the master would be out of sequence. When
    // another window ends meanwhile, the check and the status go on waiting behind the group.
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public async Task A_store_that_confirms_again_is_asked_for_the_told_group_before_anything_else_that_is_due(bool refused, int windows)
    {
        await using var master = await _store.OpenAsync(interval: Interval);
        var pieces = master.Set<PieceSchema.Piece>();
        var stored = await pieces.InsertAsync(PieceSchema.Of(1, 8)).AsTask().WaitAsync(Bound);
        _store.LoseStandby();
        var id = await _store.TellAsync(master, pieces.InsertAsync(PieceSchema.Of(refused ? 1 : 2, 4)).AsTask());
        var calls = _store.Provider.Calls.Count;

        // The check of the leadership, a rotation and a retirement are due, and somebody asks for the status of another ID.
        var waits = _store.TurnWaits;
        _store.Time.Advance(Retention + (3 * WriteCoordinator.GenerationDuration));
        _store.Time.DeliverDueTimers();
        await _store.Leadership.AdvanceOnceArmedAsync(LeftAfterAWindow, LeftAfterAWindow);
        var status = master.GetOperationStatusAsync(stored.OperationId).AsTask();
        await Eventually.HoldsAsync(() => _store.TurnWaits >= waits + 4, () => $"Of four, {_store.TurnWaits - waits} wait for the told group.");
        await _store.PassWindowsAsync(master, windows);
        Assert.Equal(calls, _store.Provider.Calls.Count);

        _store.ReturnStandby();
        var later = await _store.DriveToResultAsync(pieces.InsertAsync(PieceSchema.Of(3, 4)).AsTask());
        Assert.Equal(LatticeOperationStateEnum.Expired, (await status.WaitAsync(Bound)).State);
        var (call, ids) = _store.Provider.Calls[calls];
        Assert.Equal(StoreCallEnum.Lookup, call);
        Assert.Equal([id], ids);
        Assert.False(_store.Provider.CameOutOfSequence, "A commit did not begin where the store ended.");
        Assert.Equal(refused ? 2UL : 3UL, later.Position.Sequence);
        Assert.Equal(1, _store.Sends(id));
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_told_write_is_published_or_given_back_although_its_id_expired_while_the_standby_was_away(bool reaches)
    {
        await using var master = await _store.OpenAsync();
        var pieces = master.Set<PieceSchema.Piece>();
        _store.LoseStandby(reaches);
        var id = await _store.TellAsync(master, pieces.InsertAsync(PieceSchema.Of(1, 4)).AsTask());
        var calls = _store.Provider.Calls.Count;

        // The rotation and the retirement are due, and are refused when the window ends.
        _store.Time.Advance(2 * Retention);
        _store.Time.DeliverDueTimers();
        await _store.PassWindowsAsync(master, windows: 2);
        Assert.Equal(calls, _store.Provider.Calls.Count);

        _store.ReturnStandby();
        var later = await _store.DriveToResultAsync(pieces.InsertAsync(PieceSchema.Of(2, 4)).AsTask());
        Assert.Equal(StoreCallEnum.Lookup, _store.Provider.Calls[calls].Call);
        Assert.Equal(reaches ? 2UL : 1UL, later.Position.Sequence);
        Assert.Equal(reaches ? 4 : null, pieces.Get(1L)?.Name.Length);

        // The ID itself gives no outcome any more, and nothing runs under it.
        Assert.Equal(LatticeOperationStateEnum.Expired, (await master.GetOperationStatusAsync(id).AsTask().WaitAsync(Bound)).State);
        var repeat = await Assert.ThrowsAsync<LatticeException>(() => pieces.InsertAsync(PieceSchema.Of(1, 4), id).AsTask().WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.OperationExpired, repeat.Error);
        Assert.Contains("earlier call may have run", repeat.Message, StringComparison.Ordinal);
        Assert.Equal(later.Position, master.Position);
        Assert.Equal(1, _store.Sends(id));
    }

    // A child gives a new write the generation its master told it last, which has expired by then. With a told group, and
    // with nothing but what the master does by itself.
    public static TheoryData<bool, int> Told => new MatrixTheoryData<bool, int>([true], [.. Enumerable.Range(0, int.Parse(Environment.GetEnvironmentVariable("LATTICE_TOLD_ROUNDS") ?? "1"))]);

    [Theory]
    [MemberData(nameof(Told))]
    public async Task The_first_new_write_of_a_child_is_taken_once_the_standby_is_back_although_it_was_away_longer_than_ids_last(bool told, int round)
    {
        Assert.True(round >= 0);
        await using var master = await _store.OpenAsync(listens: true, interval: Interval);
        await using var child = await _store.OpenChildAsync(master);
        var before = child.Forwarder!.Generation;
        _store.LoseStandby();
        if (told)
        {
            await _store.TellAsync(master, master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask());
        }
        else
        {
            _store.Disconnect();
        }

        _store.Time.Advance(2 * Retention);
        _store.Time.DeliverDueTimers();
        await _store.PassWindowsAsync(master, windows: 1);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        Assert.Equal(before, child.Forwarder.Generation);

        // The clock of the generations stands still from here, so the master does not begin a new one by the time.
        _store.ReturnStandby();
        if (!told)
        {
            // Nothing but the check of the leadership goes to the store now.
            await _store.Leadership.AdvanceOnceArmedAsync(LeftAfterAWindow, Interval);
        }

        await _store.DriveAsync(() => child.Forwarder.Generation > before, "The child was not told of a new generation.");
        var write = await _store.DriveToResultAsync(child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 4)).AsTask());
        Assert.Equal(told ? 2UL : 1UL, write.Position.Sequence);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
    }

    // The standby was away a little longer than the ID a child was told lasts. The repeat is of a write whose receipt still
    // holds, so it is answered and nothing is stored for it. No check of the leadership is due, and the clock of the
    // generations stands still, so the master does not begin a new one by the time.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_child_is_told_of_a_new_generation_whichever_call_finds_out_that_the_standby_is_back(bool repeats)
    {
        await using var master = await _store.OpenAsync(listens: true);
        await using var child = await _store.OpenChildAsync(master);
        var pieces = master.Set<PieceSchema.Piece>();
        var before = child.Forwarder!.Generation;
        _store.Time.Advance(WriteCoordinator.GenerationDuration / 2);
        var stored = await pieces.InsertAsync(PieceSchema.Of(1, 4)).AsTask().WaitAsync(Bound);
        _store.LoseStandby();
        _store.Disconnect();
        _store.Time.Advance(Retention - (WriteCoordinator.GenerationDuration / 4));
        _store.Time.DeliverDueTimers();

        // The rotation that was due has the turn, and is refused when its window ends.
        await _store.NotConfirmedAsync();
        await _store.PassWindowsAsync(master, windows: 1);
        Assert.Equal(before, child.Forwarder.Generation);

        _store.ReturnStandby();
        var found = await _store.DriveToResultAsync(repeats
            ? pieces.InsertAsync(PieceSchema.Of(1, 4), stored.OperationId).AsTask()
            : pieces.InsertAsync(PieceSchema.Of(2, 4)).AsTask());
        Assert.Equal(repeats ? 1UL : 2UL, found.Position.Sequence);

        await Eventually.HoldsAsync(() => child.Forwarder.Generation > before, "The child was not told of a new generation.");
        var write = await _store.DriveToResultAsync(child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(3, 4)).AsTask());
        Assert.Equal(repeats ? 2UL : 3UL, write.Position.Sequence);
    }

    // It carries the generation the child was told last, which has expired. Refused, it is nowhere, and what is sent as a new
    // write is there once.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_new_write_of_a_child_that_waited_when_the_standby_came_back_after_so_long_never_ran_and_is_taken_as_a_new_one(bool told)
    {
        await using var master = await _store.OpenAsync(listens: true);
        await using var child = await _store.OpenChildAsync(master);
        var before = child.Forwarder!.Generation;
        _store.LoseStandby();
        if (told)
        {
            await _store.TellAsync(master, master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 4)).AsTask());
        }
        else
        {
            _store.Disconnect();
        }

        _store.Time.Advance(2 * Retention);
        _store.Time.DeliverDueTimers();
        await _store.PassWindowsAsync(master, windows: 1);
        var answers = _store.Answers;
        var queued = master.Counters.QueuedWrites;
        var write = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask();
        var id = _store.LastId;
        await Eventually.HoldsAsync(() => master.Counters.QueuedWrites > queued || (!told && _store.Answers > answers),
            "The write of the child did not reach the master.");

        _store.ReturnStandby();
        var refused = await _store.DriveToFailureAsync(write, LatticeErrorEnum.OperationExpired, id);
        await Eventually.HoldsAsync(() => child.Forwarder.Generation > before, "The child was not told of a new generation.");
        var stored = told ? 1 : 0;
        await ExpectAsync(stored, name: null);
        Assert.Equal(0, _store.Sends(id));
        Assert.False(_store.Provider.Receipts.ContainsKey(id));

        var again = await _store.DriveToResultAsync(child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask());
        Assert.NotEqual(id, again.OperationId);
        await child.WaitForPositionAsync(again.Position, Bound).AsTask().WaitAsync(Bound);
        await ExpectAsync(stored + 1, name: 4);
        Assert.Contains("never executed", refused.Message, StringComparison.Ordinal);
        Assert.Contains("again as a new write", refused.Message, StringComparison.Ordinal);

        // Neither the refusal nor the generation says that the child has applied what the master has published.
        async Task ExpectAsync(int writes, int? name)
        {
            Assert.Equal(writes, _store.Provider.Journal.Count);
            Expect("master", master, writes, name);
            await child.WaitForPositionAsync(master.Position, Bound).AsTask().WaitAsync(Bound);
            Expect("child", child, writes, name);
        }

        static void Expect(string role, EngineDatabase node, int writes, int? name)
        {
            var (sequence, length) = (node.Position.Sequence, node.Set<PieceSchema.Piece>().Get(1L)?.Name.Length);
            Assert.True(sequence == (ulong)writes, $"The {role} is at {sequence} and not at {writes}.");
            Assert.True(length == name, $"The name of piece 1 on the {role} has the length {length?.ToString() ?? "none"} and not {name?.ToString() ?? "none"}.");
        }
    }
}
