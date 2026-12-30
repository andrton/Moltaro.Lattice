using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Schema;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Memory.Breaker;

// Probes of the breaker, target 5: the reserve for one delete of a child (the brief, step 2, "On the child";
// milestone-1-engine-contract.md, "A write through a child"). Deletes made while the child's budget is full
// (LoadRoom) take the reserve one at a time and each commits; the reserve is whole again after a holder that was
// cancelled before or after its take, and after a close no wait is left and every native byte is returned. A full
// child cannot apply what its master commits, which is not under test, so the room is given back once every
// delete of a probe has chosen the reserve.
public sealed class ChildDeleteReserveProbes
{
    private static readonly LatticeSchema Keys = LatticeSchema.Compile("""
        {
          "EntityTypes": [
            {
              "Id": 1, "Name": "Composite",
              "Fields": [
                { "Id": 1, "Name": "Region", "Type": "String" },
                { "Id": 2, "Name": "Number", "Type": "Int64" },
                { "Id": 3, "Name": "Body", "Type": "String" }
              ],
              "PrimaryKey": [1, 2]
            }
          ]
        }
        """);

    // The first holds the reserve at its admission; the second and the third wait for it.
    [Fact]
    public async Task Three_deletes_on_a_full_child_take_the_reserve_in_turn_and_all_commit_and_the_reserve_is_whole_again()
    {
        await using var nodes = await BreakerNodes.OpenAsync();
        await nodes.StoreAsync(1, 2, 3, 4);
        var pieces = nodes.Child.Set<PieceSchema.Piece>();
        using var held = new HeldEngineCallback();
        var full = LoadRoom.Leave(nodes.Child, 0);

        try
        {
            nodes.AtNextChildAdmission(held.Hold);
            var first = Task.Run(() => pieces.DeleteAsync(1L).AsTask());
            await held.ReachedAsync(first);
            var second = pieces.DeleteAsync(2L).AsTask();
            var third = pieces.DeleteAsync(3L).AsTask();
            Assert.False(second.IsCompleted || third.IsCompleted, "A delete did not wait for the reserve the first holds.");

            full.Dispose();
            held.Release();
            var results = await Task.WhenAll(first, second, third).WaitAsync(Bound);
            Assert.All(results, result => Assert.True(result.Changed));

            // LoadRoom reads the child's charge at rest: the requests of the deletes are released when their sends
            // end, which may come after their replies, and before the next Applied.
            await ReplicationNodes.WaitForAcknowledgementAsync(nodes.Master);
            full = LoadRoom.Leave(nodes.Child, 0);
            nodes.AtNextChildAdmission(full.Dispose);
            Assert.True((await pieces.DeleteAsync(4L).AsTask().WaitAsync(Bound)).Changed);
        }
        finally
        {
            held.Release();
            full.Dispose();
        }

        Assert.Empty(nodes.Master.Set<PieceSchema.Piece>().Enumerate());
        await ExpectAtRestAsync(nodes);
    }

    // The holder is cancelled before it is queued, or after the sender took it and while its request is held in
    // its send; the second delete waits for the reserve meanwhile.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_delete_that_waits_for_the_reserve_commits_after_its_holder_is_cancelled_before_or_after_its_take(bool afterTake)
    {
        using var sends = new ChildSends();
        await using var nodes = await BreakerNodes.OpenAsync(send: sends.SendAsync);
        await nodes.StoreAsync(1, 2);
        var pieces = nodes.Child.Set<PieceSchema.Piece>();
        using var admission = new HeldEngineCallback();
        using var cancellation = new CancellationTokenSource();
        var full = LoadRoom.Leave(nodes.Child, 0);

        try
        {
            Task<LatticeWriteResult> first;
            HeldEngineCallback hold;
            if (afterTake)
            {
                hold = sends.HoldNext();
                first = pieces.DeleteAsync(1L, cancellation.Token).AsTask();
            }
            else
            {
                hold = admission;
                nodes.AtNextChildAdmission(admission.Hold);
                first = Task.Run(() => pieces.DeleteAsync(1L, cancellation.Token).AsTask());
            }

            await hold.ReachedAsync(first);
            var second = pieces.DeleteAsync(2L).AsTask();
            Assert.False(second.IsCompleted, "The second delete did not wait for the reserve the first holds.");

            await cancellation.CancelAsync();
            full.Dispose();
            hold.Release();

            if (afterTake)
            {
                Assert.True((await first.WaitAsync(Bound)).Changed);
                Assert.Null(nodes.Master.Set<PieceSchema.Piece>().Get(1L));
            }
            else
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(Bound));
                Assert.Equal(1L, nodes.Master.Set<PieceSchema.Piece>().Get(1L)?.Id);
            }

            Assert.True((await second.WaitAsync(Bound)).Changed);
        }
        finally
        {
            admission.Release();
            full.Dispose();
        }

        Assert.Null(nodes.Master.Set<PieceSchema.Piece>().Get(2L));
        await ExpectAtRestAsync(nodes);
    }

    // The holder's request is held in its send, so that the master never receives it; the second waits for the
    // reserve. The child closes: both end at once, and the child returns every native byte.
    [Fact]
    public async Task A_close_of_a_child_while_one_delete_holds_the_reserve_and_another_waits_ends_both_and_returns_everything()
    {
        using var sends = new ChildSends();
        await using var nodes = await BreakerNodes.OpenAsync(send: sends.SendAsync);
        await nodes.StoreAsync(1, 2);
        var pieces = nodes.Child.Set<PieceSchema.Piece>();
        var position = nodes.Master.Position;
        Task<LatticeWriteResult> first;
        Task<LatticeWriteResult> second;

        using (LoadRoom.Leave(nodes.Child, 0))
        {
            var held = sends.HoldNext();
            first = pieces.DeleteAsync(1L).AsTask();
            await held.ReachedAsync(first);
            second = pieces.DeleteAsync(2L).AsTask();
            Assert.False(second.IsCompleted, "The second delete did not wait for the reserve the first holds.");
        }

        await nodes.Child.CloseAsync().AsTask().WaitAsync(Bound);

        var holder = await Record.ExceptionAsync(() => first.WaitAsync(Bound));
        var waiter = await Record.ExceptionAsync(() => second.WaitAsync(Bound));
        Assert.NotNull(holder);
        Assert.NotNull(waiter);
        Assert.IsNotType<TimeoutException>(holder);
        Assert.IsNotType<TimeoutException>(waiter);
        TestContext.Current.TestOutputHelper?.WriteLine($"The holder ended with {Describe(holder)}; the waiter with {Describe(waiter)}.");
        nodes.ChildAllocator.ExpectEverythingReturned();
        Assert.Equal(position, nodes.Master.Position);
    }

    // A composite key of a String and an Int64, whose text makes the request of its delete exactly one frame, or
    // one byte over. One frame commits on a full child; over one frame is refused for memory, not executed, and the
    // child keeps nothing (docs/decisions/write-admission.md, the bound of one frame).
    [Fact]
    public async Task A_composite_delete_of_exactly_one_frame_commits_on_a_full_child_and_one_byte_over_is_rejected_for_memory_as_longer_than_one_frame_and_not_executed()
    {
        using var sends = new ChildSends();
        await using var nodes = await BreakerNodes.OpenAsync(Keys, send: sends.SendAsync);
        var records = nodes.Child.Set("Composite");
        var length = OneFrameRegion();
        await ExpectFramesAsync(sends, records, length, 1);
        await ExpectFramesAsync(sends, records, length + 1, 2);

        var batch = nodes.Master.CreateWriteBatch();
        batch.Insert(RecordOf(nodes.Master.Set("Composite"), length, 1));
        batch.Insert(RecordOf(nodes.Master.Set("Composite"), length + 1, 1));
        var stored = await batch.CommitAsync().AsTask().WaitAsync(Bound);
        await nodes.Child.WaitForPositionAsync(stored.Position, Bound).AsTask().WaitAsync(Bound);

        // LoadRoom reads the child's charge at rest. The child's sender releases the request of a delete when its send
        // ends, which may come after the reply, and sends the next Applied after that release.
        await ReplicationNodes.WaitForAcknowledgementAsync(nodes.Master);

        // The two long roots leave idle pieces in the child's buffer of transactions, which a write takes back before
        // the reserve (MemoryBudget.TryReserveTakingIdle); given back first, they leave the delete only the reserve,
        // whose bytes lent pass the limit.
        nodes.Child.Follower!.Assembler.ReturnIdlePieces();
        var full = LoadRoom.Leave(nodes.Child, 0);
        var lent = false;
        try
        {
            nodes.AtNextChildAdmission(() =>
            {
                lent = nodes.Child.Budget.Charged > nodes.Child.Counters.MemoryLimit;
                full.Dispose();
            });
            Assert.True((await records.DeleteAsync(KeyOf(length, 1)).AsTask().WaitAsync(Bound)).Changed);
            Assert.True(lent, "The delete of one frame did not take the reserve.");
        }
        finally
        {
            full.Dispose();
        }

        await ReplicationNodes.WaitForAcknowledgementAsync(nodes.Master);
        var position = nodes.Master.Position;
        LatticeException over;
        using (LoadRoom.Leave(nodes.Child, 0))
        {
            over = await Assert.ThrowsAsync<LatticeException>(() => records.DeleteAsync(KeyOf(length + 1, 1)).AsTask().WaitAsync(Bound));
        }

        Assert.Equal(LatticeErrorEnum.WriteRejected, over.Error);
        Assert.Equal(LatticeLimitEnum.Memory, over.Limit);
        Assert.Contains("takes more than one frame", over.Message);
        Assert.Equal(position, nodes.Master.Position);
        Assert.NotNull(nodes.Master.Set("Composite").Get(KeyOf(length + 1, 1)));

        await ExpectAtRestAsync(nodes);
    }

    // The longest region whose delete is one frame: a payload of the announced length and a body of the head, the
    // kind, the type id, the expected revision, the width the caller gave the number, the length of the text, the
    // text and the number (Engine.Writes.RequestEncoding).
    private static int OneFrameRegion()
    {
        const int body = 32 + 8 + 1 + 4 + 1 + 1 + 4 + 8;
        return Protocol.MaxDataPayload - sizeof(ulong) - body;
    }

    // A delete of an absent key of the region of the length given, on a child with room, is sent in the frames
    // given.
    private static async Task ExpectFramesAsync(ChildSends sends, ILatticeSet records, int length, int frames)
    {
        var before = sends.Frames;
        Assert.False((await records.DeleteAsync(KeyOf(length, 2)).AsTask().WaitAsync(Bound)).Changed);
        Assert.Equal(frames, sends.Frames - before);
    }

    private static PrimaryKey KeyOf(int length, long number) => PrimaryKey.Create(new string('r', length), number);

    private static LatticeRecord RecordOf(ILatticeSet records, int length, long number) =>
        new(records.EntityType) { ["Region"] = new string('r', length), ["Number"] = number, ["Body"] = "body" };

    private static string Describe(Exception? exception) => exception switch
    {
        null => "success",
        LatticeException lattice => $"{lattice.Error} ({lattice.Limit?.ToString() ?? "no limit"}): {lattice.Message}",
        _ => $"{exception.GetType().Name}: {exception.Message}",
    };

    private static async Task ExpectAtRestAsync(BreakerNodes nodes)
    {
        await nodes.Child.WaitForPositionAsync(nodes.Master.Position, Bound).AsTask().WaitAsync(Bound);
        await ReplicationNodes.WaitForAcknowledgementAsync(nodes.Master);
        nodes.Child.ResetBudgetPeak();
        ExpectAtRest(nodes.Child, nodes.ChildAllocator);
    }
}
