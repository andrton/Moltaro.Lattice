using Moltaro.Lattice.Engine.Child.Following;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.LoadingUnderWrites;

// A child that loads confirms nothing before it is Ready. Its master must not take that for a child that has stopped, as long
// as the load goes on: SlowPeerTimeout then has to count from something else than the oldest change published meanwhile.
//
// The time passes on the master's clock of delivery alone, so that nothing else ends the load: every send ends well within
// the timeout, the clocks of the silence of both sides are the real ones, and the child waits for no byte for long.
public sealed class LoadLongerThanTheTimeoutTests
{
    private const string GivenUp = "Not built: a master gives up a child whose load takes longer than SlowPeerTimeout while the application writes, though the load goes on.";

    private static readonly TimeSpan Timeout = new LatticeDatabaseOptions().SlowPeerTimeout;

    private readonly ControlledTime _delivery = new();

    [Fact(Skip = GivenUp)]
    public async Task A_child_that_is_sent_its_database_for_longer_than_the_timeout_becomes_ready_with_a_write_made_meanwhile()
    {
        const int Steps = 4;
        var sends = -1;
        EngineDatabase? master = null;
        await using var opened = await DeliveryMaster.OpenAsync(inputs: new EngineTestInputs
        {
            DeliveryTime = _delivery,
            BeforeMasterSend = async (_, _) =>
            {
                if (master is null || ++sends > Steps)
                {
                    return;
                }

                if (sends == 0)
                {
                    await master.Set<PieceSchema.Piece>().InsertAsync(Pieces.Versioned(1000, version: 1, dataBytes: 16));
                    return;
                }

                Pass(Timeout / 3);
            },
        });
        await Pieces.InsertBeyondALinkAsync(opened);
        master = opened;

        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!);

        Assert.True(sends > Steps, $"The master sent the database in {sends} sends, too few for the time to pass between them.");
        await Eventually.AtAsync(child, master.Position);
        Pieces.ExpectSameAt(master, child);
    }

    // The child is held one step after the build: a master cannot tell the two apart.
    [Fact(Skip = GivenUp)]
    public async Task A_child_that_builds_its_indexes_for_longer_than_the_timeout_becomes_ready_with_a_write_made_meanwhile()
    {
        using var built = new HeldEngineCallback();
        var loads = 0;
        await using var master = await DeliveryMaster.OpenAsync(limit: 1, inputs: new EngineTestInputs { DeliveryTime = _delivery });
        await Pieces.InsertAsync(master, 1, 16, dataBytes: 16);
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs
        {
            AtReloadStep = step =>
            {
                if (step == ReloadStepEnum.CaughtUp && Interlocked.Increment(ref loads) == 1)
                {
                    built.Hold();
                }
            },
        });

        // The master keeps one change for a child that confirms nothing, and gives it up at the second.
        using (child.SuspendApplying())
        {
            await Pieces.InsertAsync(master, 17, 2, dataBytes: 16);
        }

        await built.ReachedAsync();
        await Pieces.InsertAsync(master, 1000, 1, dataBytes: 16);
        await Eventually.HoldsAsync(() => _delivery.ArmedTimers == 1, "The master has not sent the change, or does not count its age.");
        Pass(Timeout);
        built.Release();

        await Eventually.HoldsAsync(() => child.GetLocalStatus().Position == master.Position, () => $"The child is not back: {child.GetLocalStatus()}.");
        Pieces.ExpectSameAt(master, child);
        Assert.True(Volatile.Read(ref loads) == 1, $"The child loaded the database {loads} times: the master gave it up during the first load.");
    }

    private void Pass(TimeSpan time)
    {
        _delivery.Advance(time);
        _delivery.DeliverDueTimers();
    }
}
