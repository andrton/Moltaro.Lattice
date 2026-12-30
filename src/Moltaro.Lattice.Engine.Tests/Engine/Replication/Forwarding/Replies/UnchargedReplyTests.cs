using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Updates;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Replication.Forwarding;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.TestSupport;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Replies;

// A reply the master cannot charge, to a status request answered in place at a full budget or to a write it refuses
// for memory, is owed one at a time: the master reads no request after it until the reply is sent. The sender is
// held before it takes the reply.
public sealed class UnchargedReplyTests
{
    // The map commands of an update whose request fits in the room of its decoded commands, which then do not fit
    // beside the request.
    private const int Commands = 1024;

    [Fact]
    public async Task At_a_full_budget_the_master_reads_no_request_after_a_status_request_until_its_reply_is_sent()
    {
        using var drain = new HeldEngineCallback();
        await using var nodes = await ReplyNodes.OpenAsync(beforeReplyDrain: async _ => await drain.HoldAsync());
        var taken = nodes.Accepted;
        using var left = LoadRoom.Leave(nodes.Master, 0);

        try
        {
            await nodes.SendStatusRequestsAsync(1, 3);
            await drain.ReachedAsync();
            await Eventually.HoldsAsync(() => nodes.Accepted - taken == 3 || nodes.Paused,
                "The master neither paused its reading nor took the three status requests.");
            Assert.Equal(1, nodes.Accepted - taken);
        }
        finally
        {
            drain.Release();
        }

        var frames = await nodes.Peer.Peer.ReceiveUntilAsync(frame => ReplyNodes.EndsTheReply(frame, 3));
        Assert.Equal([1UL, 2UL, 3UL], frames.Where(frame => frame.Kind == ForwardPayload.WriteReply && frame.EndsABody).Select(frame => frame.CorrelationId));
        Assert.Equal(3, nodes.Accepted - taken);
    }

    // A child sends three updates whose decoded commands do not fit beside their requests, with nothing in flight that
    // would free memory: the master refuses each for memory once it has read it.
    [Fact]
    public async Task At_a_budget_that_refuses_forwarded_updates_for_memory_the_master_reads_no_request_after_a_refusal_until_its_reply_is_sent()
    {
        using var drain = new HeldEngineCallback();
        var holding = 0;
        var accepted = 0;
        var operations = new ControlledTime();
        await using var master = await ReplicationNodes.OpenMasterAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = PieceSchema.Schema,
            ListenUri = LoopbackAddresses.NextListenUri(),
            SlowPeerTimeout = ReplyNodes.SlowPeerTimeout,
            // A limit that a held array can fill (LoadRoom).
            MemoryLimit = 16L * InstanceBudget.Segment,
        }, new EngineTestInputs
        {
            OperationTime = operations,
            DisableBackgroundMaintenance = true,
            ObserveMasterRequestFrame = _ => Interlocked.Increment(ref accepted),
            BeforeMasterReplyDrain = async _ =>
            {
                if (Volatile.Read(ref holding) == 1)
                {
                    await drain.HoldAsync();
                }
            },
        });
        var holders = master.Set("Holder");
        await holders.InsertAsync(new LatticeRecord(holders.EntityType) { ["Id"] = 1L, ["Lines"] = new Dictionary<string, string>() });
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs { Time = new StillTime() });
        var taken = Volatile.Read(ref accepted);
        using var left = LoadRoom.Leave(master, MemoryBudget.ArrayBytes<UpdateCommand>(Commands));
        Volatile.Write(ref holding, 1);
        Task[] updates;

        try
        {
            updates = [.. Enumerable.Range(0, 3).Select(_ => Update(child).CommitAsync().AsTask())];
            await drain.ReachedAsync();
            // The pause of the reading arms a timer due in SlowPeerTimeout on the operation clock, which does not move.
            await Eventually.HoldsAsync(() => Volatile.Read(ref accepted) - taken == 3 || operations.HasTimerDueIn(ReplyNodes.SlowPeerTimeout),
                "The master neither paused its reading nor took the three updates.");
            Assert.Equal(1, Volatile.Read(ref accepted) - taken);
        }
        finally
        {
            drain.Release();
        }

        foreach (var update in updates)
        {
            var refusal = await Assert.ThrowsAsync<LatticeException>(() => update.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.WriteRejected, refusal.Error);
            Assert.Equal(LatticeLimitEnum.Memory, refusal.Limit);
        }

        Assert.Equal(3, Volatile.Read(ref accepted) - taken);
    }

    private static LatticeUpdate Update(ILatticeDatabase child)
    {
        var update = child.Set("Holder").CreateUpdate(1L);
        for (var command = 0; command < Commands; command++)
        {
            update.MapSet("Lines", $"line {command}", "text");
        }

        return update;
    }
}
