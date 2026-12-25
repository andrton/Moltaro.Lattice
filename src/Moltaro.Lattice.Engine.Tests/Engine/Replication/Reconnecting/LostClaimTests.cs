using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Returning;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;

// What a master keeps for a child it lost, and for how long: the changes the child has not confirmed, within the limits a
// connected child has (docs/design/milestone-1-engine-contract.md, "Following the master"). Its clock of delivery moves
// only when a test moves it.
public sealed class LostClaimTests
{
    private const int Limit = 64 * 1024;

    private const int PieceData = 16 * 1024;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan Tick = TimeSpan.FromTicks(1);

    // One change is kept, and more than PendingDeliveryByteLimit are not. No write waits or fails for it.
    [Theory]
    [InlineData(1, true)]
    [InlineData(8, false)]
    public async Task The_changes_kept_for_a_lost_child_are_bounded_by_the_limit_of_pending_delivery(int changes, bool resumes)
    {
        await using var nodes = await ClaimNodes.OpenAsync(Limit);
        await nodes.LoseAsync();
        for (var change = 1; change <= changes; change++)
        {
            await nodes.Master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(100 + change, 8, data: PieceData)).AsTask().WaitAsync(Bound);
        }

        await Eventually.HoldsAsync(() => resumes == nodes.Kept > 0,
            () => $"The master keeps {nodes.Kept} bytes for its lost child after {changes} changes of {PieceData} bytes, with a limit of {Limit}.");
        await nodes.ExpectReturnAsync(resumes, resumes ? changes : null);
    }

    // The change comes when a third of the time since the loss has passed: its own age ends the claim, as it would end
    // a connected child, and not the time since the loss.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_changes_kept_for_a_lost_child_go_when_the_oldest_is_as_old_as_the_SlowPeerTimeout_and_not_a_tick_before(bool before)
    {
        await using var nodes = await ClaimNodes.OpenAsync();
        await nodes.LoseAsync();
        nodes.Pass(Timeout / 3);
        await InsertAsync(nodes.Master, 2);
        nodes.Pass(Timeout / 2);
        await InsertAsync(nodes.Master, 3);

        nodes.Pass((Timeout / 2) - Tick);
        Assert.True(nodes.Kept > 0, "The master let the changes go before the oldest was as old as its SlowPeerTimeout.");
        if (!before)
        {
            nodes.Pass(Tick);
            await Eventually.HoldsAsync(() => nodes.Kept == 0, "The master kept the changes although the oldest was as old as its SlowPeerTimeout.");
        }

        await nodes.ExpectReturnAsync(before, before ? 2 : null);
    }

    // Nothing is kept until the first write, so the claim shows in what the next write leaves.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_lost_child_of_a_master_that_nobody_writes_to_is_kept_for_the_SlowPeerTimeout_after_the_loss(bool before)
    {
        await using var nodes = await ClaimNodes.OpenAsync();
        await nodes.LoseAsync();

        nodes.Pass(Timeout - Tick);
        if (!before)
        {
            nodes.Pass(Tick);
        }

        await InsertAsync(nodes.Master, 2);
        Assert.Equal(before, nodes.Kept > 0);
        await nodes.ExpectReturnAsync(before, before ? 1 : null);
    }

    // It lacks nothing, so it needs nothing kept.
    [Fact]
    public async Task A_child_that_lacks_nothing_resumes_long_after_its_claim_has_ended()
    {
        await using var nodes = await ClaimNodes.OpenAsync();
        await nodes.LoseAsync();
        nodes.Pass(TimeSpan.FromDays(1));

        await nodes.ExpectReturnAsync(resumes: true, changes: 0);
    }

    // Both children applied the first change, and the master heard it from the second alone, so the claim of the first
    // lies one change lower. Whichever returns first can take the higher one, and the other still finds what it needs.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Two_children_that_take_the_claims_of_each_other_both_find_what_they_lack_and_leave_nothing_behind(bool unheardFirst)
    {
        await using var nodes = await ClaimNodes.OpenAsync();
        await using var otherLink = ReturningLink.Start(nodes.Master.ListenUri!);
        await using var other = await OpenChildAsync(otherLink);
        await MasterServesAsync(nodes.Master, 2);
        await Eventually.HoldsAsync(() => nodes.Kept == 0, "The children did not acknowledge what they loaded.");
        var silenced = true;
        nodes.Link.FromChild = (_, frame) =>
            ValueTask.FromResult<WireFrame?>(Volatile.Read(ref silenced) && frame.Kind == FrameKindEnum.Applied ? Heartbeat(frame) : frame);

        var applied = await InsertAsync(nodes.Master, 2);
        await Eventually.AtAsync(nodes.Child, applied.Position);
        await Eventually.AtAsync(other, applied.Position);
        await AcknowledgedAsync(other, otherLink.Passes[0], applied.Position);
        nodes.Link.Cut(refusing: true);
        otherLink.Cut(refusing: true);
        await MasterServesAsync(nodes.Master, 0);
        Volatile.Write(ref silenced, false);
        var missed = await InsertAsync(nodes.Master, 3);

        (EngineDatabase Child, ReturningLink Link)[] order = unheardFirst
            ? [(nodes.Child, nodes.Link), (other, otherLink)]
            : [(other, otherLink), (nodes.Child, nodes.Link)];
        foreach (var (child, link) in order)
        {
            link.Refusing = false;
            var pass = await ResumedAsync(child, link);
            await Eventually.AtAsync(child, missed.Position);
            Assert.Equal([missed.Position.Sequence], TransactionsOf(pass));
        }

        await Eventually.HoldsAsync(() => nodes.Kept == 0, "The master still keeps changes both children have acknowledged.");
        var next = await InsertAsync(nodes.Master, 4);
        await Eventually.AtAsync(nodes.Child, next.Position);
        await Eventually.AtAsync(other, next.Position);
        await Eventually.HoldsAsync(() => nodes.Kept == 0, "A claim that nobody took holds the changes both children have acknowledged.");
    }

    // The child ahead was opened once the child behind had missed its first change, so its claim lies one change higher.
    [Fact]
    public async Task A_child_that_returns_takes_no_claim_another_one_behind_it_still_needs()
    {
        await using var nodes = await ClaimNodes.OpenAsync();
        await nodes.LoseAsync();
        await InsertAsync(nodes.Master, 2);
        await using var aheadLink = ReturningLink.Start(nodes.Master.ListenUri!);
        await using var ahead = await OpenChildAsync(aheadLink);
        aheadLink.Cut(refusing: true);
        await MasterServesAsync(nodes.Master, 0);
        var missed = await InsertAsync(nodes.Master, 3);

        aheadLink.Refusing = false;
        await AcknowledgedAsync(ahead, await ResumedAsync(ahead, aheadLink), missed.Position);
        await InsertAsync(nodes.Master, 4);

        await nodes.ExpectReturnAsync(resumes: true, changes: 3);
    }

    // A child that closes ends its connection in order and does not come back, so nothing is kept for it. Every other end
    // leaves the claim: here the network fails, or the child gives up a master it hears nothing of.
    [Theory]
    [InlineData("the child closes", false)]
    [InlineData("the network fails", true)]
    [InlineData("the child gives up", true)]
    public async Task A_master_keeps_changes_for_a_child_whose_connection_failed_and_none_for_one_that_closed(string end, bool kept)
    {
        var silence = new ControlledTime();
        await using var nodes = await ClaimNodes.OpenAsync(silence: silence);

        if (end == "the child closes")
        {
            await nodes.Child.CloseAsync().AsTask().WaitAsync(Bound);
        }
        else if (end == "the network fails")
        {
            nodes.Link.Cut(refusing: true);
        }
        else
        {
            await GiveUpAsync(nodes.Link, silence);
        }

        await MasterServesAsync(nodes.Master, 0);
        await InsertAsync(nodes.Master, 2);
        Assert.Equal(kept, nodes.Kept > 0);
        if (kept)
        {
            await nodes.ExpectReturnAsync(resumes: true, changes: 1);
        }
    }

    // A master that holds piece 1, whose clock of delivery the test moves, and a child of it behind a link. The master sends
    // no sign of life by itself: one the child has not read when it closes would turn its end in order into a reset.
    private sealed class ClaimNodes : IAsyncDisposable
    {
        private readonly ControlledTime _delivery = new();

        public EngineDatabase Master { get; private set; } = null!;

        public EngineDatabase Child { get; private set; } = null!;

        public ReturningLink Link { get; private set; } = null!;

        // The bytes the master keeps for children that have not confirmed them.
        public long Kept => Master.Counters.PendingDeliveryBytes;

        public static async Task<ClaimNodes> OpenAsync(long? limit = null, ControlledTime? silence = null)
        {
            var nodes = new ClaimNodes();
            try
            {
                nodes.Master = await DeliveryMaster.OpenAsync(limit, timeout: Timeout,
                    inputs: new EngineTestInputs { DeliveryTime = nodes._delivery, SilenceTime = new ControlledTime() });
                await InsertAsync(nodes.Master, 1);
                nodes.Link = ReturningLink.Start(nodes.Master.ListenUri!);
                nodes.Child = await OpenChildAsync(nodes.Link, new EngineTestInputs { SilenceTime = silence ?? new ControlledTime() });
                await ReplicationNodes.WaitForAcknowledgementAsync(nodes.Master);
                return nodes;
            }
            catch
            {
                await nodes.DisposeAsync();
                throw;
            }
        }

        // The child is lost at the present time of the master, and stays away.
        public async Task LoseAsync()
        {
            Link.Cut(refusing: true);
            await MasterServesAsync(Master, 0);
        }

        public void Pass(TimeSpan time)
        {
            _delivery.Advance(time);
            _delivery.DeliverDueTimers();
        }

        // The child returns: it resumes with exactly the changes it lacks, or needs a load.
        public async Task ExpectReturnAsync(bool resumes, int? changes)
        {
            Link.Refusing = false;
            if (!resumes)
            {
                await ResumeDecisionTests.ExpectNeedsALoadAsync(Child, held: 1);
                Assert.Equal([1], KeysOf(Child));
                return;
            }

            var pass = await ResumedAsync(Child, Link);
            await Eventually.AtAsync(Child, Master.Position);
            Assert.Equal(changes, TransactionsOf(pass).Length);
            Assert.Equal(KeysOf(Master), KeysOf(Child));
        }

        public async ValueTask DisposeAsync()
        {
            if (Child is not null)
            {
                await Child.DisposeAsync();
            }

            if (Link is not null)
            {
                await Link.DisposeAsync();
            }

            if (Master is not null)
            {
                await Master.DisposeAsync();
            }
        }
    }
}
