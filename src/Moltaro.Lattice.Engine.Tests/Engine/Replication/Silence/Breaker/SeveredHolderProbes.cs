using Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.ChildSilence;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.Breaker;

// A child that runs on behind a network that went away, with an exclusive lock its master hands on meanwhile
// (docs/decisions/advisory-locks.md, "Release, uncertain writes and loss").
// The clock of the operations is apart from that of the silence: a request for a lock is seen by the timer it arms there.
public sealed class SeveredHolderProbes
{
    [Theory]
    [InlineData("insert")]
    [InlineData("upsert")]
    [InlineData("delete")]
    [InlineData("batch")]
    [InlineData("larger than the network took")]
    public async Task A_write_made_behind_a_cut_network_that_comes_back_after_the_lock_has_passed_on_is_never_executed(string form)
    {
        var silence = new ControlledTime();
        var operations = new ControlledTime();
        await using var master = await ReplicationNodes.OpenMasterAsync(MasterOptions(PieceSchema.Schema),
            new EngineTestInputs { ChildSilenceTime = silence, OperationTime = operations });
        await using var link = SeveredLink.Start(master.ListenUri!);
        await using var old = await OpenStandingStillAsync(link.Address);
        await using var other = await OpenStandingStillAsync(master.ListenUri!);
        await MasterWaitsAsync(silence, children: 2);
        await using var held = await old.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);

        // The master has the confirmation of this change by the child behind the link, the last that child owes: it waited
        // for both before, and waits at a later time only for one that has sent since.
        await silence.AdvanceOnceArmedAsync(SilenceTimeout, Tick, timers: 2);
        await other.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8)).AsTask().WaitAsync(Bound);
        await MasterWaitsAsync(silence, children: 2);

        link.Sever();
        var before = link.SentBytes;
        var writing = WriteAsync(old, form);
        await Eventually.HoldsAsync(() => link.SentBytes > before, "The child sent nothing of its write.");
        var queued = old.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(9, 8)).AsTask();
        Advance(silence, Interval);
        var waiting = await QueueAsync(other, operations);
        await MasterWaitsAsync(silence);
        Advance(silence, SilenceTimeout - Interval);
        await BoundedWait.ForAsync(waiting, "The wait for the lock of the severed child");
        await using var next = await waiting;

        Assert.False(writing.IsCompleted || queued.IsCompleted, "A write had an outcome before its child could learn one.");
        Assert.False(held.LockLostToken.IsCancellationRequested);
        var position = other.Position;
        Assert.Equal("nnnnnnnn", other.Set<PieceSchema.Piece>().Get(1L)!.Name);

        link.HealToMaster();
        link.HealToChild();
        // The master cannot have had the end of the large request, which never left the child.
        await ErrorAsync(writing, form.StartsWith("larger", StringComparison.Ordinal) ? LatticeErrorEnum.Unavailable : LatticeErrorEnum.IndeterminateOutcome);
        await DisconnectedAsync(old);
        Assert.True(held.LockLostToken.IsCancellationRequested);
        var unsent = await Assert.ThrowsAsync<LatticeException>(() => queued.WaitAsync(Bound));
        Assert.True(unsent.Error is LatticeErrorEnum.Unavailable or LatticeErrorEnum.IndeterminateOutcome, $"The queued write ended in {unsent.Error}.");
        await ErrorAsync(WriteAsync(old, form), LatticeErrorEnum.Unavailable);
        await ErrorAsync(old.Locks.AcquireExclusiveAsync("another").AsTask(), LatticeErrorEnum.Unavailable);

        await MasterServesAsync(master, children: 1);
        var marker = await other.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(100, 8)).AsTask().WaitAsync(Bound);
        Assert.Equal(position.Sequence + 1, marker.Position.Sequence);
        Assert.Equal("nnnnnnnn", master.Set<PieceSchema.Piece>().Get(1L)!.Name);
        Assert.Null(master.Set<PieceSchema.Piece>().Get(2L));
        Assert.Null(master.Set<PieceSchema.Piece>().Get(9L));
        Assert.False(next.LockLostToken.IsCancellationRequested);
    }

    // The clocks of both nodes run together. The last byte of the child came just less than an interval before the cut,
    // the last of the master at the cut.
    [Theory]
    [InlineData(21, 21)]
    [InlineData(6, 21)]
    [InlineData(21, 9)]
    public async Task A_child_cut_off_in_both_directions_at_once_learns_of_its_loss_no_later_than_its_timeout_less_two_thirds_of_the_masters(int master, int child)
    {
        await using var pair = await SeveredPair.OpenAsync(TimeSpan.FromSeconds(master), TimeSpan.FromSeconds(child));
        pair.Pass(pair.MasterTimeout / 3 - Tick);
        pair.Link.SeverToMaster();
        await pair.MasterSpeaksAsync();
        pair.Link.SeverToChild();

        var both = await pair.MeasureBothHoldAsync();

        Assert.Equal(pair.ChildTimeout - (2 * pair.MasterTimeout / 3) - Tick, both);
    }

    // The network loses the bytes of the child first, and those of the master only just before the master gives up: the
    // child has had a sign of life to the end.
    [Fact]
    public async Task A_child_whose_network_fails_in_one_direction_first_learns_of_its_loss_no_later_than_its_own_timeout()
    {
        await using var pair = await SeveredPair.OpenAsync(SilenceTimeout, SilenceTimeout);
        pair.Link.SeverToMaster();
        while (pair.Passed < SilenceTimeout - Interval)
        {
            pair.Pass(Interval - Tick);
            await pair.MasterSpeaksAsync();
        }

        pair.Pass(SilenceTimeout - Tick - pair.Passed);
        await pair.MasterSpeaksAsync();
        pair.Link.SeverToChild();

        var both = await pair.MeasureBothHoldAsync();

        Assert.Equal(SilenceTimeout - Tick, both);
    }

    private static Task<EngineDatabase> OpenStandingStillAsync(Uri address) =>
        ReplicationNodes.OpenChildAsync(ChildOptions(address), new EngineTestInputs { Time = new StillTime() });

    private static async Task WriteAsync(EngineDatabase child, string form)
    {
        var pieces = child.Set<PieceSchema.Piece>();
        switch (form)
        {
            case "insert":
                await pieces.InsertAsync(PieceSchema.Of(2, 8)).AsTask().WaitAsync(Bound);
                break;

            case "upsert":
                await pieces.UpsertAsync(PieceSchema.Of(1, 3)).AsTask().WaitAsync(Bound);
                break;

            case "delete":
                await pieces.DeleteAsync(1L).AsTask().WaitAsync(Bound);
                break;

            case "batch":
                using (var changes = child.CreateWriteBatch())
                {
                    changes.Upsert(PieceSchema.Of(1, 3));
                    changes.Insert(PieceSchema.Of(2, 8));
                    await changes.CommitAsync().AsTask().WaitAsync(Bound);
                }

                break;

            default:
                await pieces.InsertAsync(PieceSchema.Patterned(2, 8 * 1024 * 1024)).AsTask().WaitAsync(Bound);
                break;
        }
    }
}
