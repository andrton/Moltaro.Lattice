using System.Collections.Concurrent;
using Moltaro.Lattice.Engine.Child.Following;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

// A child whose loads fail although its master answers and sends them. The connection, the memory and the answer of the
// master explain nothing, so the status says ReloadFailed, and the read that is refused carries what ended the load.
public sealed class FailedLoadTests
{
    [Theory]
    [InlineData(LoadFailureEnum.DamagedFrame)]
    [InlineData(LoadFailureEnum.MisplacedFrame)]
    [InlineData(LoadFailureEnum.ShortSchema)]
    [InlineData(LoadFailureEnum.ShortChange)]
    [InlineData(LoadFailureEnum.EndBeforeWhatWasShown)]
    [InlineData(LoadFailureEnum.DefectOfTheChild)]
    public async Task A_child_whose_load_fails_says_so_and_a_refused_read_carries_the_failure_until_a_load_succeeds(int failure)
    {
        await using var loads = await FailingLoads.OpenAsync((LoadFailureEnum)failure);

        var cause = await loads.RefusalAsync();
        if ((LoadFailureEnum)failure == LoadFailureEnum.DefectOfTheChild)
        {
            Assert.Equal("A defect of the child.", Assert.IsType<InvalidOperationException>(cause).Message);
        }
        else
        {
            var broken = Assert.IsType<LatticeException>(cause);
            Assert.True(broken.Error is LatticeErrorEnum.ValidationFailed or LatticeErrorEnum.InvalidSchema, $"The load ended with {broken.Error}: {broken.Message}");
        }

        loads.Mend();
        await loads.Nodes.ReloadedAsync();
    }

    // An operator who looks at any moment has to see it, and never the reason of the attempt in between.
    [Fact]
    public async Task The_reason_and_the_failure_stay_during_the_loads_that_follow_and_when_an_attempt_reaches_nobody_or_is_lost()
    {
        await using var loads = await FailingLoads.OpenAsync(LoadFailureEnum.ShortChange);
        var nodes = loads.Nodes;
        var seen = new ConcurrentQueue<LatticeStatusReasonEnum>();
        loads.Passing = Look;
        nodes.Link.Accepted = _ => Look();

        foreach (var moment in new[] { ReloadMomentEnum.Loading, ReloadMomentEnum.CatchingUp })
        {
            using var held = nodes.HoldAt(moment);
            await nodes.ReachedAsync(moment, held);
            Look();
        }

        nodes.Link.Refusing = true;
        await nodes.Link.AttemptAsync(nodes.Link.Attempts + 3);
        Assert.IsType<LatticeException>(await loads.RefusalAsync());

        loads.Lose();
        nodes.Link.Refusing = false;
        await nodes.Link.AttemptAsync(nodes.Link.Attempts + 4);
        Assert.IsType<LatticeException>(await loads.RefusalAsync());

        loads.Passing = null;
        nodes.Link.Accepted = null;
        Assert.All(seen, reason => Assert.Equal(LatticeStatusReasonEnum.ReloadFailed, reason));

        loads.Mend();
        await nodes.ReloadedAsync();

        void Look() => seen.Enqueue(nodes.Child.GetLocalStatus().Reason);
    }

    // What a master answers is more exact than the failure of a load before, whose exception then explains nothing.
    [Theory]
    [InlineData("schema", LatticeStatusReasonEnum.SchemaChanged)]
    [InlineData("name", LatticeStatusReasonEnum.MasterRefused)]
    public async Task The_refusal_of_a_master_takes_the_place_of_the_failure(string difference, LatticeStatusReasonEnum reason)
    {
        await using var loads = await FailingLoads.OpenAsync(LoadFailureEnum.DefectOfTheChild);
        await using var stranger = await Returning.OpenStrangerAsync(difference, PieceSchema.Schema);
        loads.Nodes.Link.LeadTo(stranger.ListenUri!);

        await loads.SaysAsync(reason);
        Assert.Null(await loads.RefusalAsync());

        loads.Nodes.Link.LeadTo(loads.Nodes.Master.ListenUri!);
        await loads.FailedAsync();
        loads.Mend();
        await loads.Nodes.ReloadedAsync();
    }

    // The master it can load from has accepted it and sends nothing yet, and the connection is then lost.
    [Theory]
    [InlineData("schema", LatticeStatusReasonEnum.SchemaChanged)]
    [InlineData("name", LatticeStatusReasonEnum.MasterRefused)]
    public async Task The_refusal_of_a_master_ends_once_a_master_accepts_the_child_also_when_that_connection_is_lost_before_the_load(string difference, LatticeStatusReasonEnum reason)
    {
        await using var loads = await FailingLoads.OpenAsync(LoadFailureEnum.DefectOfTheChild);
        var nodes = loads.Nodes;
        await using var stranger = await Returning.OpenStrangerAsync(difference, PieceSchema.Schema);
        nodes.Link.LeadTo(stranger.ListenUri!);
        await loads.SaysAsync(reason);
        loads.Mend();

        using var accepted = nodes.HoldAt(ReloadMomentEnum.Accepted);
        nodes.Link.LeadTo(nodes.Master.ListenUri!);
        await nodes.ReachedAsync(ReloadMomentEnum.Accepted, accepted);

        // This ends before the wait of the link, whose failure would hide it.
        var saysNothing = loads.SaysAsync(LatticeStatusReasonEnum.None);
        await Task.WhenAny(saysNothing, Task.Delay(Bound / 2));
        Assert.True(saysNothing.IsCompletedSuccessfully, $"The child that a master has accepted is {nodes.Describe()}.");

        nodes.Link.Cut(refusing: true);
        accepted.Release();
        await loads.SaysAsync(LatticeStatusReasonEnum.ConnectionLost);
        nodes.Link.Refusing = false;
        await nodes.ReloadedAsync();
    }

    [Fact]
    public async Task A_child_whose_memory_refuses_the_loads_after_one_that_failed_is_Faulted_for_its_memory()
    {
        await using var loads = await FailingLoads.OpenAsync(LoadFailureEnum.DefectOfTheChild);

        loads.Fail(() => new OutOfMemoryException("The system refuses the memory of the child."));

        await loads.Nodes.UntilAsync(
            () => loads.Nodes.Says(LatticeDatabaseStateEnum.Faulted, LatticeConnectionStateEnum.Disconnected, LatticeStatusReasonEnum.Memory),
            () => $"The child is not Faulted for its memory: {loads.Nodes.Describe()}.");
        Assert.Equal(1, loads.Nodes.StepsAt(ReloadStepEnum.Refused));
    }

    // The end of the connection is no failure of the load.
    [Theory]
    [InlineData(false, LatticeStatusReasonEnum.ConnectionLost)]
    [InlineData(true, LatticeStatusReasonEnum.MasterClosed)]
    public async Task A_child_whose_loads_end_with_the_connection_says_how_it_ended_and_a_refused_read_carries_nothing(bool closes, LatticeStatusReasonEnum reason)
    {
        await using var loads = await FailingLoads.OpenAsync(LoadFailureEnum.DefectOfTheChild);
        loads.Mend();
        await loads.Nodes.ReloadedAsync();

        if (closes)
        {
            loads.Close();
        }
        else
        {
            loads.Lose();
        }

        await loads.Nodes.LoseTooMuchAsync();

        await loads.SaysAsync(reason);
        Assert.Null(await loads.RefusalAsync());
        loads.Mend();
        await loads.Nodes.ReloadedAsync(2);
    }
}
