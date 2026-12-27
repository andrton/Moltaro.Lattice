using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.LoadingUnderWrites;

// What an application meets that writes, repeats, asks or locks on a child whose load took long, at the instant at which the
// child is Ready: its first confirmation has not reached the master yet. A child draws the IDs of its writes from the time its
// load ended, so only the time after that counts against OperationRetention, here the default of 15 minutes.
public sealed class OperationsAfterALongLoadTests : IDisposable
{
    // A key that neither the base nor a write of the master has.
    private const long First = 100_000;

    private readonly ControlledTime _operations = new();
    private readonly HeldEngineCallback _following = new();
    private BuildingChild? _nodes;

    public void Dispose() => _following.Dispose();

    [Theory]
    [InlineData(false, 14, true)]
    [InlineData(false, 15, false)]
    [InlineData(false, 120, false)]
    [InlineData(true, 14, true)]
    [InlineData(true, 15, false)]
    [InlineData(true, 120, false)]
    public async Task The_first_write_after_a_build_as_long_as_OperationRetention_is_refused_as_expired_and_not_executed_and_the_next_one_succeeds(bool again, int minutes, bool accepted)
    {
        await using var nodes = await OpenAsync(again, new BuildingSetup { OperationTime = _operations, BeforeFollowing = HoldFollowing });
        for (var minute = 0; minute < minutes; minute++)
        {
            _operations.Advance(TimeSpan.FromMinutes(1));
            await nodes.WriteAsync();
        }

        var written = nodes.Master.Position.Sequence;
        var first = await WriteAtReadyAsync(nodes);

        if (accepted)
        {
            Assert.Equal(written + 1, (await first.WaitAsync(Bound)).Position.Sequence);
        }
        else
        {
            await ErrorAsync(first, LatticeErrorEnum.OperationExpired);
            Assert.Equal(written, nodes.Master.Position.Sequence);
        }

        await nodes.FollowsAsync();
        await InsertAsync(nodes.Child, First + 1).WaitAsync(Bound);
        Assert.Equal(accepted, nodes.Master.Set<PieceSchema.Piece>().Get(First) is not null);
        await nodes.ReadyWithOneLoadAsync();
    }

    [Theory]
    [InlineData(false, 20)]
    [InlineData(false, 120)]
    [InlineData(true, 20)]
    [InlineData(true, 120)]
    public async Task The_first_write_after_a_base_longer_than_OperationRetention_succeeds(bool again, int minutes)
    {
        const int Steps = 4;
        var sends = 0;
        await using var nodes = await OpenAsync(again, new BuildingSetup
        {
            OperationTime = _operations,
            LargeBase = true,
            BeforeFollowing = HoldFollowing,
            DuringBase = _ =>
            {
                if (++sends <= Steps)
                {
                    _operations.Advance(TimeSpan.FromMinutes(minutes) / Steps);
                }

                return Task.CompletedTask;
            },
        });
        Assert.True(sends > Steps, $"The master sent the database in {sends} sends, too few for the time to pass between them.");

        var first = await WriteAtReadyAsync(nodes);

        await first.WaitAsync(Bound);
        await nodes.ReadyWithOneLoadAsync();
    }

    // The write was made before the reload, and its caller asks and repeats it as one that has lost the answer does.
    [Theory]
    [InlineData(14, true)]
    [InlineData(20, false)]
    public async Task A_write_repeated_after_a_reload_has_its_first_result_or_is_refused_as_expired_and_is_never_executed_twice(int minutes, bool known)
    {
        LatticeOperationId id = default;
        await using var nodes = await BuildingChild.FollowAsync(new BuildingSetup { OperationTime = _operations, Submitting = submitted => id = submitted });
        var first = await InsertAsync(nodes.Child, First).WaitAsync(Bound);
        var original = id;
        Assert.Equal(LatticeOperationStateEnum.Committed, (await nodes.Child.GetOperationStatusAsync(original).AsTask().WaitAsync(Bound)).State);

        await nodes.LoadAgainAsync();
        Assert.Equal(LatticeOperationStateEnum.Unknown, (await nodes.Child.GetOperationStatusAsync(original).AsTask().WaitAsync(Bound)).State);
        _operations.Advance(TimeSpan.FromMinutes(minutes));
        await nodes.ReadyWithOneLoadAsync();

        var written = nodes.Master.Position;
        var repeat = nodes.Child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(First, 8), original).AsTask();
        if (known)
        {
            Assert.Equal(first, await repeat.WaitAsync(Bound));
        }
        else
        {
            await ErrorAsync(repeat, LatticeErrorEnum.OperationExpired);
        }

        Assert.Equal(written, nodes.Master.Position);
    }

    // The master learns with them, and not later, that the child is Ready.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_lock_and_a_write_requested_at_the_instant_of_Ready_after_a_long_build_are_served(bool again)
    {
        await using var nodes = await OpenAsync(again, new BuildingSetup { BeforeFollowing = HoldFollowing });
        await nodes.WriteAsync();
        LoadingPeer.Pass(nodes.Delivery, TimeSpan.FromHours(1));
        await HeldAtReadyAsync(nodes);

        var locking = nodes.Child.Locks.AcquireExclusiveAsync("ready").AsTask();
        var writing = InsertAsync(nodes.Child, First);
        _following.Release();

        await using var held = await locking.WaitAsync(Bound);
        await writing.WaitAsync(Bound);
        var sent = nodes.Link.Passes[^1].FromChild.Select(frame => frame.Kind).Where(kind => kind is not (FrameKindEnum.Hello or FrameKindEnum.Heartbeat));
        Assert.Equal(FrameKindEnum.Applied, sent.First());
        await nodes.ReadyWithOneLoadAsync();
    }

    // The child is Ready with the load that is held, and has confirmed nothing. The write is in its queue.
    private async Task<Task<LatticeWriteResult>> WriteAtReadyAsync(BuildingChild nodes)
    {
        await HeldAtReadyAsync(nodes);
        var writing = InsertAsync(nodes.Child, First);
        Assert.False(writing.IsCompleted);
        _following.Release();
        return writing;
    }

    // The task that follows the master begins just before the child is Ready.
    private async Task HeldAtReadyAsync(BuildingChild nodes)
    {
        nodes.Release();
        await _following.ReachedAsync();
        await Eventually.HoldsAsync(() => nodes.Child.State == LatticeDatabaseStateEnum.Ready, () => $"The child is not Ready: {Returning.Describe(nodes.Child)}.");
    }

    private async Task<BuildingChild> OpenAsync(bool again, BuildingSetup setup) => _nodes = await BuildingChild.OpenAsync(again, setup);

    // Only of the load that is held: the first one of a child that loads again passes.
    private void HoldFollowing()
    {
        if (_nodes is not null)
        {
            _following.Hold();
        }
    }

    private static Task<LatticeWriteResult> InsertAsync(EngineDatabase child, long key) => child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(key, 8)).AsTask();
}
