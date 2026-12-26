using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Returning;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;

// Whether a master lets a child that comes back go on from its position: only when what the child holds is a state this
// master had, and everything after it is still there. Otherwise the child says ReloadRequired, serves what it has and
// goes on asking. Two masters of one history and leadership are made of two copies of one store and one random half.
public sealed class ResumeDecisionTests
{
    private const uint Nonce = 7;

    [Fact]
    public async Task A_child_exactly_at_the_position_of_its_master_resumes_and_receives_nothing_again()
    {
        await using var master = await OpenMasterAsync();
        await InsertAsync(master, 1);
        await using var link = ReturningLink.Start(master.ListenUri!);
        await using var child = await OpenChildAsync(link);

        link.Cut();

        var pass = await ResumedAsync(child, link);
        Assert.Empty(TransactionsOf(pass));
        var next = await InsertAsync(master, 2);
        await Eventually.AtAsync(child, next.Position);
        Assert.Equal([next.Position.Sequence], TransactionsOf(pass));
    }

    // Two children are lost one change apart. The claim of the first ends with the age of the change it lacks, so the
    // tail begins with the next one: the first is one short of it, and the second lacks exactly its first change.
    [Fact]
    public async Task A_child_whose_next_change_is_the_first_the_master_kept_resumes_and_one_that_lacks_the_change_before_it_needs_a_load()
    {
        var delivery = new ControlledTime();
        var timeout = TimeSpan.FromSeconds(30);
        await using var master = await DeliveryMaster.OpenAsync(timeout: timeout, inputs: new EngineTestInputs { DeliveryTime = delivery });
        await InsertAsync(master, 1);
        await using var shortLink = ReturningLink.Start(master.ListenUri!);
        await using var exactLink = ReturningLink.Start(master.ListenUri!);
        await using var oneShort = await OpenChildAsync(shortLink);
        await using var exact = await OpenChildAsync(exactLink);

        shortLink.Cut(refusing: true);
        await MasterServesAsync(master, 1);
        var gone = await InsertAsync(master, 2);
        await Eventually.AtAsync(exact, gone.Position);
        var ofOneChange = master.Counters.PendingDeliveryBytes;
        await AcknowledgedAsync(exact, exactLink.Passes[0], gone.Position);
        delivery.Advance(timeout / 2);
        exactLink.Cut(refusing: true);
        await MasterServesAsync(master, 0);
        var kept = await InsertAsync(master, 3);
        Assert.True(master.Counters.PendingDeliveryBytes > ofOneChange, "The master kept nothing for its lost children.");
        delivery.Advance(timeout / 2);
        delivery.DeliverDueTimers();
        await Eventually.HoldsAsync(() => master.Counters.PendingDeliveryBytes <= ofOneChange, "The claim of the first child did not end with the age of the change it lacks.");

        // The one that is short asks first, while the master still holds the change after the one it lacks.
        shortLink.Refusing = false;
        await ExpectNeedsALoadAsync(oneShort, held: 1);
        exactLink.Refusing = false;
        var pass = await ResumedAsync(exact, exactLink);
        await Eventually.AtAsync(exact, kept.Position);
        Assert.Equal([kept.Position.Sequence], TransactionsOf(pass));
    }

    // The master did not hear that the child applied the last change. The child says what it applied, so it is not sent
    // the change a second time.
    [Fact]
    public async Task A_child_says_what_it_has_applied_and_not_what_its_master_last_heard()
    {
        await using var master = await OpenMasterAsync();
        await InsertAsync(master, 1);
        await using var link = ReturningLink.Start(master.ListenUri!);
        var silenced = false;
        link.FromChild = (_, frame) =>
            ValueTask.FromResult<WireFrame?>(Volatile.Read(ref silenced) && frame.Kind == FrameKindEnum.Applied ? Heartbeat(frame) : frame);
        await using var child = await OpenChildAsync(link);
        await ReplicationNodes.WaitForAcknowledgementAsync(master);

        Volatile.Write(ref silenced, true);
        var unheard = await InsertAsync(master, 2);
        await Eventually.AtAsync(child, unheard.Position);
        Assert.True(master.Counters.PendingDeliveryBytes > 0);
        link.Cut(refusing: true);
        var missed = await InsertAsync(master, 3);
        Volatile.Write(ref silenced, false);
        link.Refusing = false;

        var pass = await ResumedAsync(child, link);
        await Eventually.AtAsync(child, missed.Position);
        Assert.Equal([missed.Position.Sequence], TransactionsOf(pass));
        await ReplicationNodes.WaitForAcknowledgementAsync(master);
    }

    // The first master wrote on after the store of the second one was copied: the same history and the same leadership.
    [Fact]
    public async Task A_child_ahead_of_its_master_needs_a_load()
    {
        var store = await LedStoreAsync();
        var second = store.Copy();
        await using var ahead = await FailoverNodes.OpenMasterAsync(store, Nonce);
        await using var behind = await FailoverNodes.OpenMasterAsync(second, Nonce);
        Assert.Equal(ahead.Position, behind.Position);
        await using var link = ReturningLink.Start(ahead.ListenUri!);
        await using var child = await OpenChildAsync(link);
        var lost = await InsertAsync(ahead, 2);
        await Eventually.AtAsync(child, lost.Position);

        link.LeadTo(behind.ListenUri!);
        link.Cut();

        await ExpectNeedsALoadAsync(child, held: 2);
        Assert.Equal(lost.Position, child.Position);
    }

    // As a MemoryOnly master that was opened again.
    [Fact]
    public async Task A_child_of_another_history_needs_a_load()
    {
        await using var first = await OpenMasterAsync();
        await using var second = await OpenMasterAsync();
        await InsertAsync(first, 1);
        await InsertAsync(second, 2);
        await using var link = ReturningLink.Start(first.ListenUri!);
        await using var child = await OpenChildAsync(link);
        Assert.Equal(first.Position.Sequence, second.Position.Sequence);

        link.LeadTo(second.ListenUri!);
        link.Cut();

        await ExpectNeedsALoadAsync(child, held: 1);
        Assert.Equal([1], KeysOf(child));
    }

    // The store failed over to a copy without the last change of the first master, taken while that master led or before.
    // The next master wrote changes of its own, so the sequences are equal, and only the leadership tells the two states
    // apart: it ended before the child's sequence, or the next master never knew it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_child_whose_leadership_ended_before_its_sequence_or_is_unknown_to_its_master_needs_a_load(bool known)
    {
        var store = await LedStoreAsync();
        var earlier = store.Copy();
        await using var first = await FailoverNodes.OpenMasterAsync(store);
        await using var link = ReturningLink.Start(first.ListenUri!);
        await using var child = await OpenChildAsync(link);
        await Eventually.AtAsync(child, (await InsertAsync(first, 2)).Position);
        var standby = known ? store.Copy() : earlier;
        var lost = await InsertAsync(first, 3);
        await Eventually.AtAsync(child, lost.Position);

        await using var next = await FailoverNodes.OpenMasterAsync(standby);
        for (var key = 4; next.Position.Sequence < lost.Position.Sequence; key++)
        {
            await InsertAsync(next, key);
        }

        Assert.Equal(lost.Position.Sequence, next.Position.Sequence);
        link.LeadTo(next.ListenUri!);
        link.Cut();

        await ExpectNeedsALoadAsync(child, held: 3);
        Assert.Equal([1, 2, 3], KeysOf(child));
    }

    [Fact]
    public async Task A_child_whose_leadership_ended_at_its_sequence_resumes_under_the_next_one()
    {
        var store = await LedStoreAsync();
        await using var first = await FailoverNodes.OpenMasterAsync(store);
        await using var link = ReturningLink.Start(first.ListenUri!);
        await using var child = await OpenChildAsync(link);
        var last = await InsertAsync(first, 2);
        await Eventually.AtAsync(child, last.Position);
        var standby = store.Copy();

        await using var next = await FailoverNodes.OpenMasterAsync(standby);
        link.LeadTo(next.ListenUri!);
        link.Cut();

        var pass = await ResumedAsync(child, link);
        var written = await InsertAsync(next, 3);
        Assert.NotEqual(last.Position.Leadership, written.Position.Leadership);
        await Eventually.AtAsync(child, written.Position);
        Assert.Equal([written.Position.Sequence], TransactionsOf(pass));
        FailoverNodes.ExpectApplied(child, last.Position);
    }

    // Another child loads and holds the one turn.
    [Fact]
    public async Task A_child_that_resumes_does_not_wait_for_a_turn_of_the_ConcurrentChildLoadLimit()
    {
        using var loading = new HeldEngineCallback();
        Action? atLoad = null;
        await using var master = await TurnMaster.OpenAsync(limit: 1,
            new EngineTestInputs { BeforeChildLoadReservation = _ => Interlocked.Exchange(ref atLoad, null)?.Invoke() });
        await using var link = ReturningLink.Start(master.ListenUri!);
        await using var child = await OpenChildAsync(link);
        link.Cut(refusing: true);
        await MasterServesAsync(master, 0);
        Volatile.Write(ref atLoad, loading.Hold);
        var opening = ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs());
        await loading.ReachedAsync(opening);

        link.Refusing = false;
        await ResumedAsync(child, link);
        Assert.False(loading.HasContinued);

        loading.Release();
        await (await opening).DisposeAsync();
    }

    // The connection is cut at any frame while the master writes. It writes no further ahead of the child than a small part
    // of its PendingDeliveryByteLimit, at which it would let the changes go.
    [Fact]
    public async Task Losses_under_constant_writes_lose_no_change_and_apply_none_twice()
    {
        const int losses = 20;
        await using var master = await OpenMasterAsync();
        await using var link = ReturningLink.Start(master.ListenUri!);
        await using var child = await OpenChildAsync(link);
        using var stop = new CancellationTokenSource();
        var writing = Task.Run(async () =>
        {
            var key = 0L;
            while (!stop.IsCancellationRequested)
            {
                await InsertAsync(master, ++key);
                while (master.Counters.PendingDeliveryBytes > 1024 * 1024 && !stop.IsCancellationRequested)
                {
                    await Task.Yield();
                }
            }
        });

        try
        {
            for (var loss = 1; loss <= losses; loss++)
            {
                await (loss == 1 ? BackAsync(child, link, loss) : ResumedAsync(child, link, loss));
                var seen = child.Position.Sequence + (ulong)loss;
                await Eventually.HoldsAsync(() => child.Position.Sequence > seen, "The child applied nothing on its new connection.");
                link.Cut();
            }
        }
        finally
        {
            await stop.CancelAsync();
            await writing.WaitAsync(Bound);
        }

        await ResumedAsync(child, link, losses + 1);
        await Eventually.AtAsync(child, master.Position);
        Assert.Equal(KeysOf(master), KeysOf(child));
        foreach (var (earlier, later) in link.Passes.Zip(link.Passes.Skip(1)))
        {
            var sent = TransactionsOf(later);
            Assert.Equal(sent, sent.Select((_, place) => sent[0] + (ulong)place));
            Assert.True(TransactionsOf(earlier) is not { Length: > 0 } before || sent is not [var first, ..] || first <= before[^1] + 1,
                "A change is missing between two connections.");
        }
    }

    // The row of a child that lacks too much, whose wait for a position goes on.
    internal static async Task ExpectNeedsALoadAsync(EngineDatabase child, long held)
    {
        var waiting = child.WaitForPositionAsync(Ahead(child.Position, 100), ReplicationNodes.BeyondTheBound).AsTask();
        await ExpectAwayAsync(child, LatticeStatusReasonEnum.ReloadRequired, held, waiting);
    }

    // A closed store in which one master wrote piece 1.
    private static async Task<ControlledProvider> LedStoreAsync() => (await FailoverNodes.LedByAsync(1)).Store;
}
