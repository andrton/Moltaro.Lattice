using Moltaro.Lattice.Access;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures;

// A group whose first send never reached the store is sent again once the leadership is confirmed. The deadline of the
// recovery (LatticeDatabaseOptions.PersistenceRecoveryTimeout) bounds the start of that send; one begun before it ends as
// a first send does, by PersistenceAttemptTimeout from its last progress
// (docs/design/milestone-1-engine-contract.md, "How a failure of the store ends").
public sealed class ResentGroupTests
{
    private static readonly TimeSpan Attempt = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Recovery = TimeSpan.FromSeconds(30);

    // Shorter than an attempt: the time between two reports of progress.
    private static readonly TimeSpan Step = TimeSpan.FromSeconds(5);

    private readonly ControlledProvider _provider = new();
    private readonly ControlledTime _time = new();
    private readonly ControlledTime _leadership = new();
    private readonly List<LatticeOperationId> _ids = [];
    private readonly TaskCompletionSource<CancellationToken> _resent = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _taken = new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task A_group_sent_again_whose_transfer_passes_the_recovery_deadline_while_it_makes_progress_commits_and_the_master_stays_Ready()
    {
        await using var master = await OpenAsync();
        var write = Insert(master, 1);
        var token = await _resent.Task.WaitAsync(Bound);

        for (var moved = TimeSpan.Zero; moved <= 2 * Recovery; moved += Step)
        {
            _provider.CommitProgress!();
            Advance(Step);
            Assert.False(token.IsCancellationRequested, $"The send ended {(moved + Step).TotalSeconds} s after its start while it made progress.");
        }

        _taken.SetResult();
        Assert.Equal(1UL, (await write.WaitAsync(Bound)).Position.Sequence);
        Assert.Equal(2, _provider.Commits.Count);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        Assert.Equal(2UL, (await Insert(master, 2).WaitAsync(Bound)).Position.Sequence);
    }

    [Fact]
    public async Task A_group_sent_again_that_stops_making_progress_after_the_recovery_deadline_ends_within_the_attempt_and_the_master_faults()
    {
        await using var master = await OpenAsync();
        var write = Insert(master, 1);
        var token = await _resent.Task.WaitAsync(Bound);
        _leadership.Advance(Recovery + Step);
        _leadership.DeliverDueTimers();
        _provider.CommitProgress!();
        _time.Advance(Attempt - Tick);
        _time.DeliverDueTimers();
        Assert.False(token.IsCancellationRequested, "The send ended before PersistenceAttemptTimeout from its last progress.");

        _time.Advance(Tick);
        _time.DeliverDueTimers();
        await FailureAsync(write, LatticeErrorEnum.IndeterminateOutcome, _ids[0]);
        Assert.Equal(2, _provider.Commits.Count);
        Assert.Equal(LatticeDatabaseStateEnum.Faulted, master.State);
    }

    [Fact]
    public async Task A_store_that_drops_every_transfer_half_way_gets_no_send_after_the_recovery_deadline()
    {
        await using var master = await OpenAsync();
        var started = new List<TimeSpan>();
        var begun = _leadership.GetTimestamp();
        _provider.Committing = _ =>
        {
            started.Add(_leadership.GetElapsedTime(begun));
            _leadership.Advance(Step);
            _leadership.DeliverDueTimers();
            throw new IOException("The connection ended in the middle of the transfer.");
        };

        var arms = _leadership.ArmCount;
        var write = Insert(master, 1);
        await DriveAsync(_leadership, arms, write, TimeSpan.FromSeconds(1));
        await FailureAsync(write, LatticeErrorEnum.IndeterminateOutcome, _ids[0]);
        Assert.Equal(LatticeDatabaseStateEnum.Faulted, master.State);

        // The deadline counts from the end of the first transfer.
        Assert.True(started.Count > 2, "The store got no more than one send again.");
        Assert.All(started, start => Assert.True(start < Step + Recovery, $"A send started {start.TotalSeconds} s after the first."));
    }

    [Fact]
    public async Task A_group_whose_recovery_deadline_passes_just_before_it_is_sent_again_ends_with_Unavailable_and_the_master_stays_Ready()
    {
        await using var master = await OpenAsync();
        _provider.LookingUp = _ =>
        {
            _provider.LookingUp = null;
            _leadership.Advance(Recovery);
            _leadership.DeliverDueTimers();
            return Task.CompletedTask;
        };

        await FailureAsync(Insert(master, 1), LatticeErrorEnum.Unavailable, _ids[0]);
        Assert.Single(_provider.Commits);
        Assert.Empty(_provider.Journal);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);

        _taken.SetResult();
        Assert.Equal(1UL, (await Insert(master, 2).WaitAsync(Bound)).Position.Sequence);
    }

    [Fact]
    public async Task A_close_during_a_group_sent_again_waits_for_it_as_for_a_first_send()
    {
        await using var master = await OpenAsync();
        var write = Insert(master, 1);
        var token = await _resent.Task.WaitAsync(Bound);

        var close = master.CloseAsync().AsTask();
        await Eventually.HoldsAsync(() => master.State != LatticeDatabaseStateEnum.Ready, "The close did not begin.");
        Assert.False(token.IsCancellationRequested, "The close ended the send.");
        Assert.False(close.IsCompleted);

        _taken.SetResult();
        Assert.Equal(1UL, (await write.WaitAsync(Bound)).Position.Sequence);
        await close.WaitAsync(Bound);
    }

    // A master whose first send of a group never arrives. The second is held until _taken; ended by its token, it may
    // have committed.
    private async Task<EngineDatabase> OpenAsync()
    {
        var master = await DurableMaster.OpenAsync(_provider, _time, _ids.Add, attempt: Attempt, leadership: _leadership,
            recovery: Recovery, interval: TimeSpan.FromDays(1));
        _provider.Committing = _ =>
        {
            _provider.Committing = HoldAsync;
            throw new IOException("The connection ended before the commit arrived.");
        };
        return master;
    }

    private async Task HoldAsync(CancellationToken token)
    {
        _resent.TrySetResult(token);
        try
        {
            await _taken.Task.WaitAsync(token);
        }
        catch (OperationCanceledException error)
        {
            throw new LatticeException(LatticeErrorEnum.IndeterminateOutcome, "The commit was cancelled after it was sent.", error);
        }
    }

    private void Advance(TimeSpan step)
    {
        _time.Advance(step);
        _time.DeliverDueTimers();
        _leadership.Advance(step);
        _leadership.DeliverDueTimers();
    }

    private static Task<LatticeWriteResult> Insert(EngineDatabase master, long id) =>
        master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(id, 4)).AsTask();
}
