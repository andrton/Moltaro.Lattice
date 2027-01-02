using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Child.Following;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;
using Moltaro.Lattice.TestSupport.Indexes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.Counting;

// A count is a read of many steps, which belongs to one load of a child: it never adds what it counted in the load that ended
// to what it finds in the next one.
public sealed class CountOverAReloadTests
{
    // More than two rounds of a step.
    private const int Tallies = (2 * EntityTable.EntriesPerRound) + 88;

    // Beside the entity types of the rounds of a reload.
    private const string Tally = """
        {
          "Id": 3, "Name": "Tally",
          "Fields": [ { "Id": 1, "Name": "Id", "Type": "Int64" }, { "Id": 2, "Name": "Group", "Type": "Int64" } ],
          "PrimaryKey": [1],
          "Indexes": [ { "Id": 1, "Name": "ByGroup", "Fields": [2] } ]
        }
        """;

    [Theory(Skip = BeginningsAndCounts.SkipReason)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Count_that_is_inside_when_its_child_loads_again_ends_with_Unavailable_and_the_next_one_counts_the_new_load(bool wholeIndex)
    {
        await using var nodes = await ReloadingNodes.OpenAsync(new ReloadSetup { Schema = ReloadSchema.With(Tally) });
        await WriteAsync(batch =>
        {
            for (var id = 1L; id <= Tallies; id++)
            {
                batch.Insert(new LatticeRecord(nodes.Master.Set("Tally").EntityType) { ["Id"] = id, ["Group"] = 1L });
            }
        });
        await nodes.FollowsAsync();
        var byGroup = nodes.Child.Set("Tally").Index("ByGroup");
        var key = wholeIndex ? IndexKey.All : IndexKey.Equal(1L);
        Assert.Equal(Tallies, byGroup.Count(key));
        using var inside = new HeldEngineCallback();
        nodes.Child.ArmReadSwitch(_ => inside.Hold());
        var counting = ReadingThread.Run(() => byGroup.Count(key));
        await inside.ReachedAsync(counting);

        await nodes.LoseTooMuchAsync(back: false);
        await WriteAsync(batch => batch.Delete("Tally", 1L));
        nodes.Link.Refusing = false;
        await nodes.StepAsync(ReloadStepEnum.Marked);
        Assert.False(counting.IsCompleted);
        inside.Release();

        var failure = await Assert.ThrowsAsync<LatticeException>(() => counting.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        await nodes.ReloadedAsync();
        Assert.Equal(Tallies - 1, await ReadingThread.Run(() => byGroup.Count(key)).WaitAsync(Bound));

        async Task WriteAsync(Action<ILatticeWriteBatch> members)
        {
            using var batch = nodes.Master.CreateWriteBatch();
            members(batch);
            await batch.CommitAsync().AsTask().WaitAsync(Bound);
        }
    }

    [Fact(Skip = BeginningsAndCounts.SkipReason)]
    public async Task Count_that_begins_while_its_child_loads_again_waits_and_counts_the_new_load()
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        using var held = await nodes.ReloadUntilAsync(ReloadMomentEnum.Loading);
        var counting = ReadingThread.Run(() => nodes.Child.Set("Entry").Index("ByArea").Count(IndexKey.Equal(ReloadSchema.Area, 2L)));

        await nodes.WaitingAsync([counting]);
        held.Release();

        Assert.Equal(ReloadSchema.Entries, await counting.WaitAsync(Bound));
        await nodes.ReloadedAsync();
    }
}
