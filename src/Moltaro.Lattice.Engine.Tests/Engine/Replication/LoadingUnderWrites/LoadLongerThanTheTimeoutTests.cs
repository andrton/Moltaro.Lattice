using Moltaro.Lattice.Engine.Delivery;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery.DeliveryStreamTests;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.LoadingUnderWrites.LoadingPeer;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.LoadingUnderWrites;

// A child that loads confirms nothing before it is Ready. Its master does not take that for a child that has stopped: what is
// written meanwhile has no age until the child is Ready, however long that takes.
//
// The time passes on the master's clock of delivery alone, so that nothing else ends the load: every send of the base ends
// well within the timeout, and the clocks of the silence stand still.
public sealed class LoadLongerThanTheTimeoutTests
{
    private static readonly TimeSpan Timeout = BuildingChild.Timeout;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_child_that_is_sent_its_database_for_longer_than_the_timeout_becomes_ready_with_a_write_made_meanwhile(bool again)
    {
        const int Steps = 4;
        var sends = 0;

        await using var nodes = await BuildingChild.OpenAsync(again, new BuildingSetup
        {
            LargeBase = true,
            DuringBase = loading =>
            {
                if (++sends <= Steps)
                {
                    Pass(loading.Delivery, Timeout / 3);
                }

                return Task.CompletedTask;
            },
        });

        Assert.True(sends > Steps, $"The master sent the database in {sends} sends, too few for the time to pass between them.");
        await nodes.ReadyWithOneLoadAsync();
    }

    // The child is held one step before the build: a master cannot tell the two apart.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_child_that_builds_its_indexes_for_longer_than_the_timeout_becomes_ready_with_a_write_made_meanwhile(bool again, bool durable)
    {
        await using var nodes = await BuildingChild.OpenAsync(again, new BuildingSetup { Store = durable ? new ControlledProvider() : null });
        await nodes.WriteAsync();
        await nodes.SentAsync();

        Pass(nodes.Delivery, TimeSpan.FromHours(1));

        await nodes.ReadyWithOneLoadAsync();
    }

    // What the sockets do not hold waits on the master, whose send stands still until the child reads again.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_child_whose_master_writes_more_than_the_sockets_hold_during_the_build_becomes_ready_with_all_of_it(bool again)
    {
        const int MiB = 1024 * 1024;
        await using var nodes = await BuildingChild.OpenAsync(again);
        await Pieces.InsertAsync(nodes.Master, 2_000, 24, dataBytes: MiB);

        Pass(nodes.Delivery, Timeout);
        Pass(nodes.Delivery, TimeSpan.FromHours(1));

        Assert.True(nodes.Master.Counters.PendingDeliveryBytes > 24 * MiB);
        await nodes.ReadyWithOneLoadAsync();
    }

    // Forty minutes of base, in which every send ends within 20 s, and twenty of build. The limit holds every change but the
    // largest, so one more would have ended the child, and the tail takes no more than that and a block at either end.
    [Fact]
    public async Task A_load_of_an_hour_with_a_write_every_second_ends_ready_at_the_first_attempt_and_takes_the_limit_and_one_change()
    {
        const int Seconds = 3_600;
        const int SecondsOfTheBase = 2_400;
        const int SecondsOfASend = 20;

        // The change that every load of these nodes begins with comes beside them, and the largest one beside the limit.
        const long Limit = Seconds * Small;
        var written = 0;
        await using var nodes = await BuildingChild.OpenAsync(again: false, new BuildingSetup
        {
            LargeBase = true,
            Limit = Limit,
            DuringBase = loading => WriteEverySecondAsync(loading, Math.Min(SecondsOfASend, SecondsOfTheBase - written)),
        });
        Assert.Equal(SecondsOfTheBase, written);

        await WriteEverySecondAsync(nodes, Seconds - written);

        Assert.Equal((1, Limit + Small), (nodes.Cursors, nodes.Master.Counters.PendingDeliveryBytes));
        var held = nodes.Master.InspectHeld();
        Assert.InRange(held.DeliveryCapacityBytes + held.DeliveryMetadataCapacityBytes, 0, Limit + Small + (2 * DeliveryTail.BlockSize));
        await nodes.ReadyWithOneLoadAsync();

        async Task WriteEverySecondAsync(BuildingChild loading, int seconds)
        {
            for (var second = 0; second < seconds; second++)
            {
                await loading.WriteAsync();
                Pass(loading.Delivery, TimeSpan.FromSeconds(1));
                written++;
            }
        }
    }
}
