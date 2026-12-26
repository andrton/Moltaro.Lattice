using System.Collections.Concurrent;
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
    // loaded from told it that it needs a load. A MemoryOnly master that was opened again with another schema is another
    // database first: it refuses the child for that, and the child learns the schema when it comes to load. The reason stays
    // the same at every later answer.
    [Theory]
    [InlineData("schema", false, LatticeStatusReasonEnum.SchemaChanged)]
    [InlineData("schema", true, LatticeStatusReasonEnum.SchemaChanged)]
    [InlineData("name", true, LatticeStatusReasonEnum.MasterRefused)]
    public async Task A_child_that_cannot_take_the_database_of_its_master_says_why_serves_what_it_has_and_asks_again_after_the_longest_pause(
        string difference, bool atTheLoad, LatticeStatusReasonEnum reason)
    {
        await using var nodes = await PausedNodes.OpenAsync(Shortest, Longest);
        await using var before = await OpenMasterAsync();
        await using var other = await OpenStrangerAsync(difference);
        var waiting = nodes.Child.WaitForPositionAsync(Ahead(nodes.Master.Position, 1), ReplicationNodes.BeyondTheBound).AsTask();
        nodes.Link.LeadTo((atTheLoad ? before : other).ListenUri!);
        nodes.Link.Accepted = attempt =>
        {
            if (attempt == 3)
            {
                nodes.Link.LeadTo(other.ListenUri!);
            }
        };
        nodes.Link.Cut();
        await nodes.PauseArmedAsync(Longest);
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

    // The deployment was rolled back: the master the child had is there again, or one that was opened with that schema and
    // holds a database of its own.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_child_goes_on_by_itself_once_its_master_has_the_schema_of_the_child_again(bool sameDatabase)
    {
        await using var nodes = await PausedNodes.OpenAsync(Shortest, Longest);
        await using var changed = await OpenStrangerAsync("schema");
        await using var another = await OpenMasterAsync();
        nodes.Link.LeadTo(changed.ListenUri!);
        nodes.Link.Cut();
        await nodes.PauseArmedAsync(Longest);
        await AwayAsync(nodes.Child, LatticeStatusReasonEnum.SchemaChanged);

        var next = sameDatabase ? nodes.Master : another;
        var written = await InsertAsync(next, 2);
        nodes.Link.LeadTo(next.ListenUri!);
        nodes.Pass(TimeSpan.FromMilliseconds(Longest));

        await FollowsAtAsync(nodes.Child, written.Position);
        Assert.Equal(sameDatabase ? [1L, 2L] : [2L], KeysOf(nodes.Child));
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
        await using var other = await OpenStrangerAsync(difference);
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
            nodes.ReadTime.Advance(Timeout);
            nodes.ReadTime.DeliverDueTimers();
            await ErrorAsync(reading, LatticeErrorEnum.Unavailable);
            await ErrorAsync(InsertAsync(nodes.Child, 1_000), LatticeErrorEnum.Unavailable);
            await nodes.PassPauseAsync(Longest);
        }

        await nodes.PauseArmedAsync(Longest);
        var last = await BeginReadAsync();
        nodes.Link.LeadTo(next.ListenUri!);
        nodes.Pass(TimeSpan.FromMilliseconds(Longest));
        Assert.Equal(2, (await last.WaitAsync(Bound))?.Id);
        await FollowsAtAsync(nodes.Child, written.Position);

        async Task<Task<PieceSchema.Piece?>> BeginReadAsync()
        {
            var reading = OwnThread.Run(() => pieces.Get(2L));
            await Eventually.HoldsAsync(() => nodes.ReadTime.HasTimerDueIn(Timeout), "The read does not wait for the load.");
            return reading;
        }
    }
}
