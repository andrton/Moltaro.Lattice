using System.Collections.Concurrent;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Returning;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

// A child that has to load again and reaches a master whose database it cannot take: one with another schema, as after a
// deployment, or one of another name. It says so, keeps what it has, and asks again after the longest pause.
public sealed class RefusedLoadTests
{
    private const int Shortest = 100;

    private const int Longest = 5_000;

    private static readonly TimeSpan Timeout = new LatticeDatabaseOptions().ReloadReadTimeout;

    // The child meets the other master at once, or only with the connection of its load, after a master that it could have
    // loaded from told it that it needs a load. The reason stays the same at every later answer, also that of a master whose
    // database is another one as well.
    [Theory]
    [InlineData("schema", false, LatticeStatusReasonEnum.SchemaChanged)]
    [InlineData("schema", true, LatticeStatusReasonEnum.SchemaChanged)]
    [InlineData("name", true, LatticeStatusReasonEnum.MasterRefused)]
    public async Task A_child_that_cannot_take_the_database_of_its_master_says_why_serves_what_it_has_and_asks_again_after_the_longest_pause(
        string difference, bool atTheLoad, LatticeStatusReasonEnum reason)
    {
        await using var nodes = await PausedNodes.OpenAsync(Shortest, Longest);
        await using var before = await OpenMasterAsync();
        await using var other = await OpenStrangerAsync(difference, ReloadSchema.Schema);
        var waiting = nodes.Child.WaitForPositionAsync(Ahead(nodes.Master.Position, 1), ReplicationNodes.BeyondTheBound).AsTask();
        await MeetAsync(nodes, atTheLoad ? before : other, other);
        await ExpectAwayAsync(nodes.Child, reason, held: 1, waiting);

        var seen = new ConcurrentQueue<LatticeStatusReasonEnum>();
        nodes.Link.FromChild = NoteTheReason;
        nodes.Link.FromMaster = NoteTheReason;
        for (var answer = 1; answer <= 3; answer++)
        {
            await MasterServesAsync(other, 0);
            await nodes.PassPauseAsync(Longest);
            await nodes.PauseArmedAsync(Longest);
            await ExpectAwayAsync(nodes.Child, reason, held: 1, waiting);
        }

        Assert.NotEmpty(seen);
        Assert.All(seen, said => Assert.Equal(reason, said));

        ValueTask<WireFrame?> NoteTheReason(LinkPass pass, WireFrame frame)
        {
            seen.Enqueue(nodes.Child.GetLocalStatus().Reason);
            return ValueTask.FromResult<WireFrame?>(frame);
        }
    }

    // The deployment was rolled back, or the address leads to the right master again. The child kept what it had, so it
    // goes on from there, also when it had been told to load and asked for that already.
    [Theory]
    [InlineData("schema", false, LatticeStatusReasonEnum.SchemaChanged)]
    [InlineData("schema", true, LatticeStatusReasonEnum.SchemaChanged)]
    [InlineData("name", false, LatticeStatusReasonEnum.MasterRefused)]
    [InlineData("name", true, LatticeStatusReasonEnum.MasterRefused)]
    public async Task A_child_goes_on_from_its_position_by_itself_once_the_master_it_had_is_back(
        string difference, bool atTheLoad, LatticeStatusReasonEnum reason)
    {
        await using var nodes = await PausedNodes.OpenAsync(Shortest, Longest);
        await using var before = await OpenMasterAsync();
        await using var other = await OpenStrangerAsync(difference, ReloadSchema.Schema);
        await MeetAsync(nodes, atTheLoad ? before : other, other);
        await AwayAsync(nodes.Child, reason);

        var missed = await InsertAsync(nodes.Master, 2);
        nodes.Link.LeadTo(nodes.Master.ListenUri!);
        await nodes.PassPauseAsync(Longest);

        var pass = await ResumedAsync(nodes.Child, nodes.Link, nodes.Link.Attempts);
        await Eventually.AtAsync(nodes.Child, missed.Position);
        Assert.Equal([missed.Position.Sequence], TransactionsOf(pass));
        Assert.Equal([1, 2], KeysOf(nodes.Child));
        var own = await InsertAsync(nodes.Child, 3).WaitAsync(Bound);
        Assert.Equal(nodes.Master.Position, own.Position);
    }

    // The master of the deployment before, opened on its store again. Nothing was written meanwhile, so the child lacks
    // nothing, and no read of it ever waited.
    [Fact]
    public async Task A_child_of_a_durable_master_that_comes_back_with_its_schema_goes_on_without_having_left_Ready()
    {
        var steps = 0;
        var time = new ControlledTime();
        var (store, _) = await FailoverNodes.LedByAsync(1);
        await using var changed = await OpenStrangerAsync("schema", ReloadSchema.Schema);
        await using var master = await FailoverNodes.OpenMasterAsync(store);
        await using var link = ReturningLink.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(
            ChildOptions(link.Address, TimeSpan.FromMilliseconds(Shortest), TimeSpan.FromMilliseconds(Longest)),
            new EngineTestInputs { DeliveryTime = time, AtReloadStep = _ => Interlocked.Increment(ref steps) });
        var last = await InsertAsync(master, 2);
        await Eventually.AtAsync(child, last.Position);
        var waiting = child.WaitForPositionAsync(Ahead(last.Position, 1), ReplicationNodes.BeyondTheBound).AsTask();

        link.LeadTo(changed.ListenUri!);
        await master.CloseAsync().AsTask().WaitAsync(Bound);
        await PausedNodes.PauseArmedAsync(time, Longest);
        await ExpectAwayAsync(child, LatticeStatusReasonEnum.SchemaChanged, held: 2, waiting);

        await using var again = await FailoverNodes.OpenMasterAsync(store);
        link.LeadTo(again.ListenUri!);
        await PausedNodes.PassPauseAsync(link, time, Longest);

        await ResumedAsync(child, link, link.Attempts);
        Assert.Equal(last.Position, child.GetLocalStatus().Position);
        Assert.Equal(0, Volatile.Read(ref steps));
        await InsertAsync(child, 3).WaitAsync(Bound);
        Assert.Equal([1, 2, 3], KeysOf(child));

        // The master before wrote nothing after the last one, so no database has this position any more.
        await ErrorAsync(waiting, LatticeErrorEnum.HistoryMismatch);
    }

    // It was opened with that schema and holds a database of its own.
    [Fact]
    public async Task A_child_loads_by_itself_once_its_master_has_the_schema_of_the_child_and_another_database()
    {
        await using var nodes = await PausedNodes.OpenAsync(Shortest, Longest);
        await using var changed = await OpenStrangerAsync("schema", ReloadSchema.Schema);
        await using var next = await OpenMasterAsync();
        await MeetAsync(nodes, changed, changed);
        await AwayAsync(nodes.Child, LatticeStatusReasonEnum.SchemaChanged);

        var written = await InsertAsync(next, 2);
        nodes.Link.LeadTo(next.ListenUri!);

        // The answer that a load is needed is followed by the next attempt at once.
        var pause = TimeSpan.FromMilliseconds(Longest);
        await nodes.Delivery.AdvanceOnceArmedAsync(pause, pause);

        await ReloadsOf.ExpectAsync(nodes.Child, nodes.Link, written.Position);
        Assert.Equal([2], KeysOf(nodes.Child));
        var own = await InsertAsync(nodes.Child, 3).WaitAsync(Bound);
        Assert.Equal(next.Position, own.Position);
    }

    // The connection is lost during the load, and the other master is there when the child comes back. The child has nothing
    // to serve, and its reads wait and fail as they do during every load.
    [Theory]
    [InlineData("schema", LatticeStatusReasonEnum.SchemaChanged)]
    [InlineData("name", LatticeStatusReasonEnum.MasterRefused)]
    public async Task A_child_that_meets_such_a_master_after_its_old_data_has_gone_is_Connecting_for_that_reason_until_there_is_one_it_can_load_from(
        string difference, LatticeStatusReasonEnum reason)
    {
        await using var nodes = await PausedNodes.OpenAsync(Shortest, Longest);
        await using var next = await OpenMasterAsync();
        await using var other = await OpenStrangerAsync(difference, ReloadSchema.Schema);
        var written = await InsertAsync(next, 2);
        var pieces = nodes.Child.Set<PieceSchema.Piece>();
        nodes.Link.FromMaster = async (pass, frame) =>
        {
            if (pass.Number != 3 || frame.Kind != FrameKindEnum.Blocks)
            {
                return frame;
            }

            await Eventually.HoldsAsync(() => nodes.Child.State == LatticeDatabaseStateEnum.Loading, "The child has its old data though the new load has begun.");
            nodes.Link.LeadTo(other.ListenUri!);
            pass.Cut();
            return null;
        };
        nodes.Link.LeadTo(next.ListenUri!);
        nodes.Link.Cut();
        await ReloadsOf.LoadsAgainAsync(nodes.Link, refusedPass: 2);
        await nodes.PassPauseAsync(Shortest);

        for (var answer = 1; answer <= 3; answer++)
        {
            await nodes.PauseArmedAsync(Longest);
            var status = nodes.Child.GetLocalStatus();
            Assert.Equal((LatticeDatabaseStateEnum.Connecting, LatticeConnectionStateEnum.Connecting, reason), (status.State, status.Connection, status.Reason));
            var reading = await BeginReadAsync();
            await nodes.ReadTime.AdvanceOnceArmedAsync(Timeout, Timeout);
            await ErrorAsync(reading, LatticeErrorEnum.Unavailable);
            await ErrorAsync(InsertAsync(nodes.Child, 1_000), LatticeErrorEnum.Unavailable);
            await nodes.PassPauseAsync(Longest);
        }

        await nodes.PauseArmedAsync(Longest);
        var last = await BeginReadAsync();
        nodes.Link.LeadTo(next.ListenUri!);
        await nodes.PassPauseAsync(Longest);
        Assert.Equal(2, (await last.WaitAsync(Bound))?.Id);
        await FollowsAtAsync(nodes.Child, written.Position);

        async Task<Task<PieceSchema.Piece?>> BeginReadAsync()
        {
            var reading = OwnThread.Run(() => pieces.Get(2L));
            await Eventually.HoldsAsync(() => nodes.ReadTime.HasTimerDueIn(Timeout), "The read does not wait for the load.");
            return reading;
        }
    }

    // The child loses its master and is answered by the first of the two, and by the second from its next attempt on. It
    // rests for the longest pause then.
    private static async Task MeetAsync(PausedNodes nodes, EngineDatabase first, EngineDatabase second)
    {
        nodes.Link.LeadTo(first.ListenUri!);
        nodes.Link.Accepted = attempt =>
        {
            if (attempt == 3)
            {
                nodes.Link.LeadTo(second.ListenUri!);
            }
        };
        nodes.Link.Cut();
        await nodes.PauseArmedAsync(Longest);
        nodes.Link.Accepted = null;
    }
}
