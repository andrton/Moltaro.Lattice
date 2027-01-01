using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Faults;

// A master that says it has ended says with it that every write without a reply did not run. So a Faulted master says it
// to a child only once the reply of every write of that child that it has decided is recorded
// (docs/design/milestone-1-engine-contract.md, "Why Closed is true when it is sent").
public sealed class RepliesBeforeTheEndTests
{
    // The store has refused the write, and its turn is free: a check of the leadership on another thread faults the master.
    [Fact]
    public async Task A_child_hears_the_refusal_of_its_write_before_the_end_of_a_master_that_another_thread_faulted()
    {
        await using var nodes = await HeldReplyNodes.OpenAsync(FaultKindEnum.ReplacedMaster);
        await Returning.InsertAsync(nodes.Child, 1);
        var writing = await nodes.HoldTheReplyAsync(child => Returning.InsertAsync(child, 1));

        await nodes.Faulting.FaultAsync(id: 2);

        await nodes.ExpectNotToldOfTheEndAsync(writing);
        nodes.LetTheReplyGo();
        await ErrorAsync(writing, LatticeErrorEnum.DuplicateKey);
        await nodes.ExpectToldOfTheEndLastAsync();
    }

    // The thread that faults the master has the outcome to tell: the store holds the write and its answer was lost, or the
    // publication failed on the thread that received the write.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_child_hears_that_the_outcome_of_its_write_is_unknown_before_the_end_of_the_master_that_faulted_with_it(bool durable)
    {
        await using var nodes = await HeldReplyNodes.OpenAsync(durable ? FaultKindEnum.ReplacedMaster : FaultKindEnum.FailedPublication);
        await Returning.InsertAsync(nodes.Child, 1);
        nodes.Faulting.FaultWithTheNextWrite();
        var writing = await nodes.HoldTheReplyAsync(child => Returning.InsertAsync(child, 2));

        await nodes.Faulting.FaultedAsync();

        await nodes.ExpectNotToldOfTheEndAsync(writing);
        nodes.LetTheReplyGo();
        await ErrorAsync(writing, LatticeErrorEnum.IndeterminateOutcome);
        await nodes.ExpectToldOfTheEndLastAsync();
        Assert.Equal(durable ? 2 : 0, nodes.Faulting.Store.Journal.Count);
    }

    // The write stands since its first call, so the worst the child could hear of the repeat is that nothing ran.
    [Fact]
    public async Task A_child_that_repeats_a_committed_write_hears_its_result_before_the_end_of_a_master_that_faults_meanwhile()
    {
        await using var nodes = await HeldReplyNodes.OpenAsync(FaultKindEnum.FailedPublication);
        var first = await Returning.InsertAsync(nodes.Child, 1);
        var repeating = await nodes.HoldTheReplyAsync(child =>
            child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8), first.OperationId).AsTask());

        await nodes.Faulting.FaultAsync(id: 2);

        await nodes.ExpectNotToldOfTheEndAsync(repeating);
        nodes.LetTheReplyGo();
        Assert.Equal(first, await repeating.WaitAsync(Bound));
        await nodes.ExpectToldOfTheEndLastAsync();
    }

    // A reply that stays away ends the connection without a word of the end, so the child does not know whether its write ran.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_child_whose_reply_stays_away_loses_a_Faulted_master_by_a_reset_at_the_time_of_a_slow_peer_or_at_an_uncertain_retirement(bool uncertain)
    {
        await using var nodes = await HeldReplyNodes.OpenAsync(FaultKindEnum.ReplacedMaster);
        await Returning.InsertAsync(nodes.Child, 1);
        var writing = await nodes.HoldTheReplyAsync(child => Returning.InsertAsync(child, 1));
        await nodes.Faulting.FaultAsync(id: 2);
        await nodes.ExpectNotToldOfTheEndAsync(writing);
        await nodes.Faulting.StoreReleasedAsync();

        if (uncertain)
        {
            LoseTheRetirement(nodes.Master);
        }
        else
        {
            Advance(nodes.Delivery, ReplicationNodes.BeyondTheBound - Tick);
            nodes.ExpectNotToldOfTheEnd();
            Assert.Equal(1, ConnectionProbe.Count(nodes.Master));
            Advance(nodes.Delivery, Tick);
        }

        await ExpectLostWithTheReplyAsync(nodes, writing);
    }

    // The master cannot say which writes ran, so it waits for no reply and for no clock.
    [Fact]
    public async Task A_child_loses_a_master_that_faults_with_an_uncertain_retirement_by_a_reset_at_once()
    {
        await using var nodes = await HeldReplyNodes.OpenAsync(FaultKindEnum.ReplacedMaster);
        await Returning.InsertAsync(nodes.Child, 1);
        var writing = await nodes.HoldTheReplyAsync(child => Returning.InsertAsync(child, 1));

        LoseTheRetirement(nodes.Master);

        await ExpectLostWithTheReplyAsync(nodes, writing);
        Assert.Equal(LatticeDatabaseStateEnum.Faulted, nodes.Master.State);
    }

    // The connection ends while the reply is held.
    private static async Task ExpectLostWithTheReplyAsync(HeldReplyNodes nodes, Task writing)
    {
        await ErrorAsync(writing, LatticeErrorEnum.IndeterminateOutcome);
        nodes.LetTheReplyGo();
        await ConnectionProbe.NoneAsync(nodes.Master);
        nodes.ExpectNotToldOfTheEnd();
        await Returning.AwayAsync(nodes.Child, LatticeStatusReasonEnum.ConnectionLost);
    }

    // What a turn of the maintenance does that cannot tell whether memory it retired is still read.
    private static void LoseTheRetirement(EngineDatabase master)
    {
        var parts = master.Parts!;
        Action notify;
        lock (parts.Writes)
        {
            notify = parts.Coordinator.FaultMaintenance();
        }

        notify();
    }
}
