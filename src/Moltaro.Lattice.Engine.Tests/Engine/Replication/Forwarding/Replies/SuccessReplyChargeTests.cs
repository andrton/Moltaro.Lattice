using System.Runtime.CompilerServices;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Updates;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Replication.Forwarding;
using Moltaro.Lattice.TestSupport;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Replies;

// The success reply of an update carries an outcome for each of its commands, so it grows with their count. The master
// reserves it when it admits the request and keeps it until the reply is sent: while the sender is held, after the
// request's own charge has gone, the master holds beside its structures at least the bytes of that reply. Two counts
// of commands, each reply at least a bit for each command, pin that growth.
public sealed class SuccessReplyChargeTests
{
    [Theory(Skip = NotBuiltYet.Reason)]
    [InlineData(4096)]
    [InlineData(8192)]
    public async Task A_forwarded_update_keeps_a_charge_of_at_least_the_size_of_its_reply_until_the_reply_is_sent(int commands)
    {
        using var drain = new HeldEngineCallback();
        var holding = 0;
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs
        {
            DisableBackgroundMaintenance = true,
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
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(relay.Address);
        var update = child.Set("Holder").CreateUpdate(1L);
        for (var command = 0; command < commands; command++)
        {
            update.MapSet("Lines", $"line {command}", "text");
        }

        Volatile.Write(ref holding, 1);
        var commit = update.CommitAsync().AsTask();
        long held;
        try
        {
            await drain.ReachedAsync(commit);
            // The decoded commands alone are charged far more than the reply; their charge goes when the write settles.
            await Eventually.HoldsAsync(() => BesideStructures(master) < (long)commands * Unsafe.SizeOf<UpdateCommand>(),
                "The master kept the charge of the request after its write settled.");
            held = BesideStructures(master);
        }
        finally
        {
            drain.Release();
        }

        await commit.WaitAsync(Bound);
        var reply = ForwardPayload.BodyOf([.. relay.FromMaster.Where(frame => frame.Kind == ForwardPayload.WriteReply)]).Length;
        Assert.True(reply >= commands / 8, $"The reply of an update of {commands} commands has {reply} bytes, less than a bit for each command.");
        Assert.True(held >= reply, $"While the reply of an update of {commands} commands waited, the master held {held} bytes beside its structures; the reply has {reply}.");
        await Eventually.HoldsAsync(() => BesideStructures(master) == 0, "The master kept the charge of the reply once it was sent.");
    }

    // What the master has charged beyond its structures and its headroom, which is nothing at rest (HeldInventory.ExpectAtRest).
    private static long BesideStructures(EngineDatabase master)
    {
        var held = master.InspectHeld();
        return held.Charged - (HeldInventory.Inventory(held) + held.Headroom);
    }
}
